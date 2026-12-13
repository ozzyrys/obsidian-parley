using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Parley.Core.Models;
using Parley.Server;
using Parley.Core.Serialization;
using Parley.Pty;
using Parley.Server.Models;
using Parley.Server.Pty;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

public sealed class ParleyPtyIntegrationTests : IAsyncLifetime
{
    private const string ShellCommand = "pwsh.exe -NoLogo -NoProfile";
    private static readonly ConditionalWeakTable<ClientWebSocket, ReadState> ReadStates = new();

    private string tempRoot = string.Empty;
    private string appDataRoot = string.Empty;
    private string vaultRoot = string.Empty;
    private ParleyServerApp server = null!;
    private HttpClient httpClient = null!;

    public async Task InitializeAsync()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"parley_pty_it_{Guid.NewGuid():N}");
        appDataRoot = Path.Combine(tempRoot, "appdata");
        vaultRoot = Path.Combine(tempRoot, "vault");

        Directory.CreateDirectory(appDataRoot);
        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(Path.Combine(vaultRoot, ".obsidian"));

        ParleyServerOptions options = new(
            AppDataRoot: appDataRoot,
            Port: 0,
            FixedToken: null,
            IdleTimeout: TimeSpan.FromMinutes(10));

        server = ParleyServerApp.Create(options);
        await server.StartAsync();

        httpClient = new()
        {
            BaseAddress = server.BaseUri,
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public async Task DisposeAsync()
    {
        httpClient.Dispose();
        await server.DisposeAsync();

        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup on Windows.
        }
    }

    [Fact]
    public async Task PtySession_SpawnsRealShell_InjectsEnvStreamsAndTerminates()
    {
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);

        using var ws = ConnectPtyStream(sessionId, replay: false);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        var ct = cts.Token;

        // The shell echoes the resolved PARLEY_VAULT_ID back once we query it.
        await SendPtyInputAsync(ws, "$env:PARLEY_VAULT_ID\r", ct);
        var output = await ReadUntilContainsAsync(ws, vault.VaultId, 4000, ct);
        Assert.Contains(vault.VaultId, output);

        // Verify the actual terminal dimensions, not merely acceptance of the control JSON.
        await SendPtyResizeAsync(ws, 101, 37, ct);
        await SendPtyInputAsync(ws, "Write-Output ('SIZE=' + [Console]::WindowWidth + 'x' + [Console]::WindowHeight)\r", ct);
        Assert.Contains("SIZE=101x37", await ReadUntilContainsAsync(ws, "SIZE=101x37", 4000, ct));

        // DELETE terminates the session; the stream then emits an exited control frame.
        using (HttpRequestMessage del = new(HttpMethod.Delete, $"/v1/pty/sessions/{sessionId}"))
        {
            del.Headers.Authorization = new("Bearer", server.BearerToken);
            del.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var resp = await httpClient.SendAsync(del, ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var control = await ReadUntilControlAsync(ws, "exited", 4000, ct);
        using var exited = JsonDocument.Parse(control);
        Assert.Equal(JsonValueKind.Number, exited.RootElement.GetProperty("exit_code").ValueKind);
        await CompleteCloseHandshakeAsync(ws, ct);
    }

    [Fact]
    public async Task PtySession_ListExposesLastOutputUtc_AfterFirstOutputBytes()
    {
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);
        using var ws = ConnectPtyStream(sessionId, replay: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await SendPtyInputAsync(ws, "Write-Output ('ACTIVITY_' + 'READY')\r", cts.Token);
        await ReadUntilContainsAsync(ws, "ACTIVITY_READY", 4000, cts.Token);

        using HttpRequestMessage req = new(HttpMethod.Get, $"/v1/pty/sessions?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        req.Headers.Authorization = new("Bearer", server.BearerToken);
        req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var resp = await httpClient.SendAsync(req, cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        var session = doc.RootElement.EnumerateArray().Single(s => s.GetProperty("session_id").GetString() == sessionId);

        // The property must be present on the wire, and stamped once real output has flowed.
        var lastOutput = session.GetProperty("last_output_utc");
        Assert.Equal(JsonValueKind.String, lastOutput.ValueKind);
        Assert.True(DateTimeOffset.Parse(lastOutput.GetString()!) > DateTimeOffset.UnixEpoch);

        await DeleteSessionAsync(sessionId);
    }

    [Theory]
    [InlineData(".cmd")]
    [InlineData(".bat")]
    public async Task PtySession_QuotedWindowsWrapper_PreservesArgumentsAndCanonicalVaultRoot(string extension)
    {
        var vault = await RegisterVaultAsync();
        var toolsDirectory = Path.Combine(tempRoot, "wrapper tools");
        var workingDirectory = Path.Combine(vaultRoot, "nested working directory");
        Directory.CreateDirectory(toolsDirectory);
        Directory.CreateDirectory(workingDirectory);
        var wrapper = Path.Combine(toolsDirectory, "parley wrapper" + extension);
        await File.WriteAllTextAsync(wrapper,
            "@echo off\r\necho ARG1=[%~1]\r\necho ARG2=[%2]\r\necho ROOT=[%PARLEY_VAULT_ROOT%]\r\necho CWD=[%CD%]\r\necho VAULT=[%PARLEY_VAULT_ID%]\r\nexit /b 23\r\n");

        var sessionId = await CreatePtySessionAsync(vault.VaultId, $"\"{wrapper}\" \"argument with spaces\" \"a&b\"", workingDirectory);
        using var ws = ConnectPtyStream(sessionId, replay: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = await ReadTranscriptUntilExitAsync(ws, 23, cts.Token);
        Assert.Contains("ARG1=[argument with spaces]", output);
        Assert.Contains("ARG2=[\"a&b\"]", output);
        Assert.Contains($"ROOT=[{vault.CanonicalPath}]", output);
        Assert.Contains($"CWD=[{workingDirectory}]", output);
        Assert.Contains($"VAULT=[{vault.VaultId}]", output);
        await DeleteSessionAsync(sessionId);
    }

    [Theory]
    [InlineData(".BAT;.CMD", "bat")]
    [InlineData(".CMD;.BAT", "cmd")]
    public async Task PtySession_WindowsPathAndPathExt_ResolveWrapperWithoutChangingArguments(string pathExt, string expected)
    {
        var vault = await RegisterVaultAsync();
        var toolsDirectory = Path.Combine(tempRoot, "path tools");
        Directory.CreateDirectory(toolsDirectory);
        await File.WriteAllTextAsync(Path.Combine(toolsDirectory, "parley-wrapper.bat"), "@echo off\r\necho bat:[%~1]:[%2]\r\nexit /b 24\r\n");
        await File.WriteAllTextAsync(Path.Combine(toolsDirectory, "parley-wrapper.cmd"), "@echo off\r\necho cmd:[%~1]:[%2]\r\nexit /b 24\r\n");
        var session = await server.PtyManager.CreateSessionAsync(
            vault.VaultId, vault.CanonicalPath, vaultRoot,
            "parley-wrapper \"argument with spaces\" \"a&b\"", null, 120, 30,
            new Dictionary<string, string> { ["PATH"] = toolsDirectory, ["PATHEXT"] = pathExt });
        using var ws = ConnectPtyStream(session.SessionId, replay: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = await ReadTranscriptUntilExitAsync(ws, 24, cts.Token);
        Assert.Contains($"{expected}:[argument with spaces]:[\"a&b\"]", output);
        await DeleteSessionAsync(session.SessionId);
    }

    [Fact]
    public async Task PtySession_QuotedNativeExecutablePath_PreservesNativeCommandArguments()
    {
        var vault = await RegisterVaultAsync();
        var toolsDirectory = Path.Combine(tempRoot, "native tools");
        Directory.CreateDirectory(toolsDirectory);
        var executable = Path.Combine(toolsDirectory, "shell copy.exe");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), executable);
        var sessionId = await CreatePtySessionAsync(vault.VaultId, $"\"{executable}\" /d /c \"echo NATIVE_QUOTED_PATH_OK & exit /b 19\"");
        using var ws = ConnectPtyStream(sessionId, replay: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Contains("NATIVE_QUOTED_PATH_OK", await ReadTranscriptUntilExitAsync(ws, 19, cts.Token));
        await DeleteSessionAsync(sessionId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("nested working directory")]
    public async Task PtySession_DefaultAndRelativeWorkingDirectory_UseNativeVaultPaths(string relativeDirectory)
    {
        var vault = await RegisterVaultAsync();
        var expectedDirectory = Path.Combine(vaultRoot, relativeDirectory);
        Directory.CreateDirectory(expectedDirectory);
        var command = "pwsh.exe -NoLogo -NoProfile -Command \"[Console]::Out.WriteLine('CWD=[' + [Environment]::CurrentDirectory + ']'); exit 21\"";
        var sessionId = await CreatePtySessionAsync(vault.VaultId, command, relativeDirectory);
        using var ws = ConnectPtyStream(sessionId, replay: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Contains($"CWD=[{expectedDirectory}]", await ReadTranscriptUntilExitAsync(ws, 21, cts.Token));
        Assert.Equal(expectedDirectory, server.PtyManager.GetSession(sessionId)!.WorkingDirectory);
        await DeleteSessionAsync(sessionId);
    }

    [Fact]
    public async Task PtySession_WorkingDirectory_RejectsTraversalAbsoluteOutsideAndJunctionEscape()
    {
        var vault = await RegisterVaultAsync();
        var outsideDirectory = Path.Combine(tempRoot, "vault-outside");
        var junction = Path.Combine(vaultRoot, "outside-junction");
        Directory.CreateDirectory(outsideDirectory);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var startInfo = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add($"$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path '{junction.Replace("'", "''")}' -Target '{outsideDirectory.Replace("'", "''")}' | Out-Null");
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync(cts.Token);
        Assert.Equal(0, process.ExitCode);

        foreach (var workingDirectory in new[] { "../vault-outside", outsideDirectory, "outside-junction", Path.Combine(junction, "nested") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/pty/sessions")
            {
                Content = new StringContent($"{{\"vault_id\":\"{EscapeJson(vault.VaultId)}\",\"working_directory\":\"{EscapeJson(workingDirectory)}\",\"command\":\"{ShellCommand}\"}}", Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new("Bearer", server.BearerToken);
            request.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var response = await httpClient.SendAsync(request, cts.Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            Assert.Equal("path_traversal", error.RootElement.GetProperty("code").GetString());
        }

        Assert.Empty(server.PtyManager.ListSessions(vault.VaultId));
    }

    [Fact]
    public async Task PtySession_QueuedWindowsInput_PreservesByteOrder()
    {
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);
        var session = server.PtyManager.GetSession(sessionId)!;
        using var ws = ConnectPtyStream(sessionId, replay: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await SendPtyInputAsync(ws, "Write-Output ('INPUT_' + 'READY')\r", cts.Token);
        await ReadUntilContainsAsync(ws, "INPUT_READY", 4000, cts.Token);

        // Hold the real input gate to queue both calls before native pool work can run.
        // This forces the overlap without a sleep or a production-only testing hook.
        var gate = GetWindowsInputGate(session);
        await gate.WaitAsync(cts.Token);
        Task first;
        Task second;
        try
        {
            first = session.WriteInputAsync(Encoding.UTF8.GetBytes("Write-Output ('ORDER_' + '"), cts.Token).AsTask();
            second = session.WriteInputAsync(Encoding.UTF8.GetBytes("PRESERVED')\r"), cts.Token).AsTask();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(first, second).WaitAsync(cts.Token);
        Assert.Contains("ORDER_PRESERVED", await ReadUntilContainsAsync(ws, "ORDER_PRESERVED", 4000, cts.Token));
        await DeleteSessionAsync(sessionId);
    }

    [Fact]
    public async Task PtySession_WindowsTermination_RemovesBeforeInputCleanupAndAllowsLateAttach()
    {
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);
        var session = server.PtyManager.GetSession(sessionId)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = session.SubscribeOutput(_ => { }, code => exited.TrySetResult(code), out _);
        var gate = GetWindowsInputGate(session);
        await gate.WaitAsync(cts.Token);
        Task<bool> termination;
        Task queuedInput;
        Task queuedPaste;
        try
        {
            queuedInput = session.WriteInputAsync(Encoding.UTF8.GetBytes("Write-Output 'must not run'\r"), cts.Token).AsTask();
            queuedPaste = session.InjectPromptAsync("must not run", autoSubmit: true, cts.Token).AsTask();
            Assert.False(queuedInput.IsCompleted);
            Assert.False(queuedPaste.IsCompleted);
            termination = server.PtyManager.TerminateSessionAsync(sessionId, cts.Token);
            Assert.Null(server.PtyManager.GetSession(sessionId));
            Assert.DoesNotContain(server.PtyManager.ListSessions(), s => s.SessionId == sessionId);
            // Final exit proves ClosePseudoConsole drained while the input gate was held.
            // Cleanup must still wait for that gate, never close a handle owned by a writer.
            await exited.Task.WaitAsync(cts.Token);
            Assert.False(termination.IsCompleted);
            Assert.True(session.Stopping.IsCancellationRequested);
            session.SendSignal("SIGINT");
            await session.WriteInputAsync(Encoding.UTF8.GetBytes("late input"), cts.Token);
        }
        finally
        {
            gate.Release();
        }

        Assert.True(await termination.WaitAsync(cts.Token));
        await Task.WhenAll(queuedInput, queuedPaste).WaitAsync(cts.Token);
        Assert.False(await server.PtyManager.TerminateSessionAsync(sessionId, cts.Token));
        Assert.True(session.Stopping.IsCancellationRequested);
        var exitCode = await exited.Task;
        Assert.Equal(exitCode, session.ExitCode);

        using var socket = new StreamWebSocket();
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: true, cts.Token);
        var start = await socket.ReadSentAsync(cts.Token);
        using (var replay = JsonDocument.Parse(start.Payload.AsMemory(1)))
        {
            Assert.Equal("replay_start", replay.RootElement.GetProperty("type").GetString());
            Assert.Equal(0, replay.RootElement.GetProperty("buffered_bytes").GetInt32());
        }

        var end = await socket.ReadSentAsync(cts.Token);
        using (var replay = JsonDocument.Parse(end.Payload.AsMemory(1)))
        {
            Assert.Equal("replay_end", replay.RootElement.GetProperty("type").GetString());
        }

        await ReadExitAndCloseAsync(socket, handler, exitCode, cts.Token);
    }

    private static SemaphoreSlim GetWindowsInputGate(IPtySession session) =>
        Assert.IsType<SemaphoreSlim>(session.GetType().GetField("inputGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session));


    [Fact]
    public async Task PtyStream_ReconnectWithReplay_ReturnsScrollback()
    {
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);

        // First connection: drive some output into the scrollback ring.
        using (var ws = ConnectPtyStream(sessionId, replay: false))
        using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(30)))
        {
            await SendPtyInputAsync(ws, "Write-Output ('PARLEY_' + 'SCROLLBACK_MARKER')\r", cts.Token);
            Assert.Contains("PARLEY_SCROLLBACK_MARKER", await ReadUntilContainsAsync(ws, "PARLEY_SCROLLBACK_MARKER", 4000, cts.Token));
        }

        // Reconnect with replay=true: the marker must come back through the replay chunks.
        using var ws2 = ConnectPtyStream(sessionId, replay: true);
        using CancellationTokenSource cts2 = new(TimeSpan.FromSeconds(30));
        var replayed = await ReadReplayUntilContainsAsync(ws2, "PARLEY_SCROLLBACK_MARKER", 4000, cts2.Token);
        Assert.Contains("PARLEY_SCROLLBACK_MARKER", replayed);

        await DeleteSessionAsync(sessionId);
    }

    [Fact]
    public async Task PtyInject_WritesBracketedPasteAndAutoSubmits()
    {
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);

        using var ws = ConnectPtyStream(sessionId, replay: false);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        await SendPtyInputAsync(ws, "Write-Output ('PASTE_' + 'READY')\r", cts.Token);
        await ReadUntilContainsAsync(ws, "PASTE_READY", 4000, cts.Token);

        using (HttpRequestMessage inject = new(HttpMethod.Post, $"/v1/pty/sessions/{sessionId}/inject"))
        {
            inject.Headers.Authorization = new("Bearer", server.BearerToken);
            inject.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            inject.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(
                $"{{\"prompt_text\":\"{EscapeJson("Write-Output ('PARLEY_' + 'INJECT_OK')")}\",\"auto_submit\":true}}"));
            inject.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };

            using var resp = await httpClient.SendAsync(inject);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var output = await ReadUntilContainsAsync(ws, "PARLEY_INJECT_OK", 4000, cts.Token);
        Assert.Contains("PARLEY_INJECT_OK", output);

        await DeleteSessionAsync(sessionId);
    }

    [Fact]
    public async Task PtySession_NaturalExit_DrainsLargeOutputBeforeExitCodeAndClose()
    {
        var vault = await RegisterVaultAsync();
        var command = "pwsh.exe -NoLogo -NoProfile -Command \"[Console]::Out.Write(('N' * 700000)); [Console]::Out.Write('FINAL_OUTPUT_MARKER'); exit 17\"";
        var sessionId = await CreatePtySessionAsync(vault.VaultId, command);
        using var ws = ConnectPtyStream(sessionId, replay: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = new StringBuilder();
        var sawReplayStart = false;
        var sawReplayEnd = false;
        while (true)
        {
            var (type, payload) = await ReadPtyFrameAsync(ws, cts.Token);
            if (type == 0x00)
            {
                Assert.True(sawReplayStart);
                output.Append(Encoding.UTF8.GetString(payload));
                continue;
            }

            Assert.Equal(0x01, type);
            using var control = JsonDocument.Parse(payload);
            var controlType = control.RootElement.GetProperty("type").GetString();
            if (controlType == "replay_start")
            {
                Assert.False(sawReplayStart);
                sawReplayStart = true;
            }
            else if (controlType == "replay_end")
            {
                Assert.True(sawReplayStart);
                Assert.False(sawReplayEnd);
                sawReplayEnd = true;
            }
            else
            {
                Assert.Equal("exited", controlType);
                Assert.True(sawReplayEnd);
                Assert.Equal(17, control.RootElement.GetProperty("exit_code").GetInt32());
                break;
            }
        }

        var transcript = output.ToString();
        var finalOutputIndex = transcript.LastIndexOf("FINAL_OUTPUT_MARKER", StringComparison.Ordinal);
        Assert.True(finalOutputIndex >= 0, "The final output marker must arrive before exited.");
        // ConPTY emits VT screen updates and can redraw N-filled rows. Keep the
        // large-output drain check while allowing those repeated presentation bytes.
        Assert.True(transcript.AsSpan(0, finalOutputIndex).Count('N') >= 700000);
        await CompleteCloseHandshakeAsync(ws, cts.Token);
        await DeleteSessionAsync(sessionId);
    }

    [Fact]
    public async Task PtyStream_CumulativeAcks_ResumeOnlyBelowLowWatermark()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var session = new StreamSession();
        using var socket = new StreamWebSocket();
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: false, cts.Token);
        session.Emit(new byte[PtyWebSocketHandler.HighWatermark]);
        await ReadRawBytesAsync(socket, PtyWebSocketHandler.HighWatermark, cts.Token);
        session.Emit(Encoding.ASCII.GetBytes("tail"));
        socket.FeedControl($"{{\"type\":\"ack\",\"bytes\":{PtyWebSocketHandler.HighWatermark / 2}}}");
        socket.FeedControl($"{{\"type\":\"ack\",\"bytes\":{PtyWebSocketHandler.HighWatermark / 2}}}");
        socket.FeedControl("{\"type\":\"resize\",\"cols\":90,\"rows\":30}");
        await session.Resized.Task.WaitAsync(cts.Token);
        await AssertNoSentFrameAsync(socket);

        socket.FeedControl($"{{\"type\":\"ack\",\"bytes\":{PtyWebSocketHandler.HighWatermark / 2 + 1}}}");
        var tail = await socket.ReadSentAsync(cts.Token);
        Assert.Equal("tail", Encoding.ASCII.GetString(tail.Payload.AsSpan(1)));
        session.Exit(7);
        await ReadExitAndCloseAsync(socket, handler, 7, cts.Token);
    }

    [Fact]
    public async Task PtyStream_Replay_AcceptsAcksAndPrecedesLiveOutput()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var session = new StreamSession();
        var replay = Enumerable.Repeat((byte)'R', PtyWebSocketHandler.HighWatermark + 100).ToArray();
        session.Emit(replay);
        using var socket = new StreamWebSocket();
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: true, cts.Token);
        var start = await socket.ReadSentAsync(cts.Token);
        using (var control = JsonDocument.Parse(start.Payload.AsMemory(1)))
        {
            Assert.Equal(0x01, start.Payload[0]);
            Assert.Equal("replay_start", control.RootElement.GetProperty("type").GetString());
            Assert.Equal(replay.Length, control.RootElement.GetProperty("buffered_bytes").GetInt32());
        }

        session.Emit(Encoding.ASCII.GetBytes("LIVE"));
        // Replay chunks need not divide the window evenly; acknowledge each received
        // chunk cumulatively so a non-empty replay can finish before live delivery.
        var received = 0;
        while (received < replay.Length)
        {
            var frame = await socket.ReadSentAsync(cts.Token);
            Assert.Equal(0x00, frame.Payload[0]);
            Assert.True(frame.Payload.AsSpan(1).SequenceEqual(replay.AsSpan(received, frame.Payload.Length - 1)));
            received += frame.Payload.Length - 1;
            socket.FeedControl($"{{\"type\":\"ack\",\"bytes\":{received}}}");
        }

        Assert.Equal(replay.Length, received);
        var end = await socket.ReadSentAsync(cts.Token);
        Assert.Equal(0x01, end.Payload[0]);
        using (var control = JsonDocument.Parse(end.Payload.AsMemory(1)))
        {
            Assert.Equal("replay_end", control.RootElement.GetProperty("type").GetString());
        }

        var live = await socket.ReadSentAsync(cts.Token);
        Assert.Equal(0x00, live.Payload[0]);
        Assert.Equal("LIVE", Encoding.ASCII.GetString(live.Payload.AsSpan(1)));
        session.Exit(0);
        await ReadExitAndCloseAsync(socket, handler, 0, cts.Token);
    }

    [Fact]
    public async Task PtyStream_Stopping_DrainsOutputBeyondTheLiveWindowBeforeExited()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var session = new StreamSession();
        using var socket = new StreamWebSocket();
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: false, cts.Token);
        session.Emit(new byte[PtyWebSocketHandler.HighWatermark]);
        await ReadRawBytesAsync(socket, PtyWebSocketHandler.HighWatermark, cts.Token);
        session.Emit(Encoding.ASCII.GetBytes("FINAL"));
        await AssertNoSentFrameAsync(socket);

        session.Exit(17);
        var final = await socket.ReadSentAsync(cts.Token);
        Assert.Equal("FINAL", Encoding.ASCII.GetString(final.Payload.AsSpan(1)));
        await ReadExitAndCloseAsync(socket, handler, 17, cts.Token);
    }

    [Fact]
    public async Task PtyStream_SlowClient_DroppedOnOverflow_HealthyCoSubscriberKeepsFlowing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = new StreamSession();
        using var slowSocket = new StreamWebSocket { BlockSends = true };
        using var fastSocket = new StreamWebSocket();
        var slowHandler = PtyWebSocketHandler.HandleAsync(slowSocket, session, replay: false, cts.Token);
        var fastHandler = PtyWebSocketHandler.HandleAsync(fastSocket, session, replay: false, cts.Token);

        session.Emit(new byte[16 * 1024]);
        await slowSocket.SendBlocked.Task.WaitAsync(cts.Token);

        // Produce in batches past the ~3 MiB delivery-queue capacity. The producer must
        // never block on the stalled client (the old contract wedged the ring lock here),
        // and the healthy co-subscriber must keep receiving live output.
        const int batchBytes = 256 * 1024;
        var emitted = 16 * 1024;
        var received = 0;
        for (var batch = 0; batch < 16; batch++)
        {
            session.Emit(new byte[batchBytes]);
            emitted += batchBytes;
            while (received < emitted)
            {
                var frame = await fastSocket.ReadSentAsync(cts.Token);
                Assert.Equal(0x00, frame.Payload[0]);
                received += frame.Payload.Length - 1;
                fastSocket.FeedControl($"{{\"type\":\"ack\",\"bytes\":{received}}}");
            }
        }

        // The stalled client was dropped while the session and the co-subscriber survived.
        await slowHandler.WaitAsync(cts.Token);
        Assert.Equal(WebSocketState.Aborted, slowSocket.State);
        Assert.True(session.IsRunning);

        session.Exit(0);
        await ReadExitAndCloseAsync(fastSocket, fastHandler, 0, cts.Token);
    }

    [Fact]
    public async Task PtyStream_ReplayReconnect_AfterSlowClientDrop_RecoversMissedOutput()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = new StreamSession();
        using var slowSocket = new StreamWebSocket { BlockSends = true };
        var slowHandler = PtyWebSocketHandler.HandleAsync(slowSocket, session, replay: false, cts.Token);

        // Overflow the stalled client's delivery queue; the drop must not block the
        // producer or the ring buffer.
        var producer = Task.Run(() => session.Emit(new byte[8 * 1024 * 1024]), cts.Token);
        await producer.WaitAsync(TimeSpan.FromMilliseconds(500));
        await slowHandler.WaitAsync(cts.Token);
        Assert.Equal(WebSocketState.Aborted, slowSocket.State);

        // Output produced after the drop only reaches a reconnected client via the ring.
        session.Emit(Encoding.ASCII.GetBytes("MISSED_MARKER"));

        using var replaySocket = new StreamWebSocket();
        var replayHandler = PtyWebSocketHandler.HandleAsync(replaySocket, session, replay: true, cts.Token);
        var start = await replaySocket.ReadSentAsync(cts.Token);
        Assert.Equal(0x01, start.Payload[0]);
        using (var control = JsonDocument.Parse(start.Payload.AsMemory(1)))
        {
            Assert.Equal("replay_start", control.RootElement.GetProperty("type").GetString());
        }

        var replayed = new ArrayBufferWriter<byte>();
        var acknowledged = 0L;
        while (true)
        {
            var frame = await replaySocket.ReadSentAsync(cts.Token);
            if (frame.Payload[0] == 0x01)
            {
                using var end = JsonDocument.Parse(frame.Payload.AsMemory(1));
                Assert.Equal("replay_end", end.RootElement.GetProperty("type").GetString());
                break;
            }

            Assert.Equal(0x00, frame.Payload[0]);
            replayed.Write(frame.Payload.AsSpan(1));
            acknowledged += frame.Payload.Length - 1;
            replaySocket.FeedControl($"{{\"type\":\"ack\",\"bytes\":{acknowledged}}}");
        }

        Assert.Contains("MISSED_MARKER", Encoding.ASCII.GetString(replayed.WrittenSpan));

        session.Exit(0);
        await ReadExitAndCloseAsync(replaySocket, replayHandler, 0, cts.Token);
    }

    [Fact]
    public async Task PtyStream_PassiveClient_CannotWedgeTheRingBufferLock()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = new StreamSession();
        using var passiveSocket = new StreamWebSocket { BlockSends = true };
        var passiveHandler = PtyWebSocketHandler.HandleAsync(passiveSocket, session, replay: false, cts.Token);

        session.Emit(new byte[16 * 1024]);
        await passiveSocket.SendBlocked.Task.WaitAsync(cts.Token);

        // A direct ring subscriber proves output keeps flowing while the passive
        // WebSocket client's delivery queue overflows. Its callback runs synchronously
        // under the ring lock, so the count is deterministic once Emit returns.
        var directReceived = 0;
        using var directSubscription = session.SubscribeOutput(
            chunk => Interlocked.Add(ref directReceived, chunk.Length),
            _ => { },
            out _);

        // Produce past the passive client's queue capacity. Every Emit must return
        // without blocking on the ring lock.
        const int batchBytes = 512 * 1024;
        var produced = 16 * 1024;
        for (var batch = 0; batch < 12; batch++)
        {
            var producer = Task.Run(() => session.Emit(new byte[batchBytes]), CancellationToken.None);
            await producer.WaitAsync(TimeSpan.FromMilliseconds(500));
            produced += batchBytes;
        }

        // Subscribe/unsubscribe must stay responsive regardless of the passive client's
        // state (attached, overflowing, or already dropped).
        var ringProbe = Task.Run(() =>
        {
            using IDisposable subscription = session.SubscribeOutput(_ => { }, _ => { }, out _);
        });
        await ringProbe.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(directReceived >= produced - 16 * 1024, $"Direct subscriber saw {directReceived} of the expected {produced - 16 * 1024} bytes after subscription.");

        await passiveHandler.WaitAsync(cts.Token);
        Assert.Equal(WebSocketState.Aborted, passiveSocket.State);
    }

    [Fact]
    public async Task PtyStream_StoppingSlowClient_AbortsInsteadOfReportingExited()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var session = new StreamSession();
        using var socket = new StreamWebSocket { BlockSends = true };
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: false, cts.Token);

        // A small emit stays far below both the 512 KiB ack gate and the ~3 MiB
        // delivery-queue capacity, so the client is never dropped by overflow —
        // it simply blocks on the socket send (PtyWebSocketHandler.cs:104 stop deadline).
        session.Emit(Encoding.ASCII.GetBytes("PENDING_OUTPUT"));
        await socket.SendBlocked.Task.WaitAsync(cts.Token);

        // The session stops while the client is blocked: the 5 s stop-deadline must
        // abort the stream rather than discard undelivered output and report a clean
        // exit — a deadline must not look like a successful drain.
        session.BeginStopping();
        await handler.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);

        Assert.Equal(WebSocketState.Aborted, socket.State);
        Assert.False(socket.TryReadSent(out _));
    }

    [Fact]
    public async Task PtyStream_MalformedControlFrames_AreIgnoredAndConnectionStaysAlive()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var session = new StreamSession();
        using var socket = new StreamWebSocket();
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: false, cts.Token);

        // Each frame would throw out of DispatchControlFrame against a real session:
        // out-of-range resize (ArgumentOutOfRangeException, or Win32Exception on Unix),
        // unknown signal (ArgumentException), malformed JSON (JsonException) and
        // non-numeric fields (JsonException). StreamSession tolerates cols=0, so the
        // remaining frames carry the throws; all must be ignored, not fatal (BUG-09).
        socket.FeedControl("{\"type\":\"resize\",\"cols\":0,\"rows\":0}");
        socket.FeedControl("{\"type\":\"signal\",\"signal\":\"SIGKILL\"}");
        socket.FeedControl("{not json");
        socket.FeedControl("{\"type\":\"resize\",\"cols\":\"wide\",\"rows\":30}");
        socket.FeedControl("{\"type\":\"ack\",\"bytes\":\"lots\"}");

        // A valid frame afterwards proves the connection survived every malformed one.
        socket.FeedControl("{\"type\":\"resize\",\"cols\":90,\"rows\":30}");
        using var aliveCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (session.Columns != 90)
            {
                await Task.Delay(25, aliveCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("The valid resize frame was never processed: a malformed control frame tore down the connection.");
        }

        Assert.Equal(90, session.Columns);
        Assert.Equal(30, session.Rows);

        session.Exit(0);
        await ReadExitAndCloseAsync(socket, handler, 0, cts.Token);
    }

    [Fact]
    public async Task PtyStream_UnexpectedSessionFailure_Propagates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failure = new InvalidOperationException("input failed");
        await using var session = new StreamSession { InputFailure = failure };
        using var socket = new StreamWebSocket();
        var handler = PtyWebSocketHandler.HandleAsync(socket, session, replay: false, cts.Token);
        socket.FeedInput("input");
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => handler.WaitAsync(cts.Token)));
    }

    [Fact]
    public async Task PtySession_SendSignalSigInt_ReturnsWithinBoundedWait()
    {
        // MIN-PTY-2: SIGINT is delivered as an injected Ctrl-C with a bounded wait, so even a blocked
        // ConPTY input pipe must not hang the caller (e.g. the WS control-frame dispatch) forever.
        var vault = await RegisterVaultAsync();
        var sessionId = await CreatePtySessionAsync(vault.VaultId);
        var session = server.PtyManager.GetSession(sessionId)!;

        // Run on a worker so a regression to an unbounded wait fails via timeout instead of hanging
        // the whole test run.
        var sendTask = Task.Run(() => session.SendSignal("SIGINT"));
        var completed = await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(15))) == sendTask;
        Assert.True(completed, "SendSignal(\"SIGINT\") did not return within the bounded wait.");
        await sendTask; // Surface any exception from the signal delivery itself.

        await DeleteSessionAsync(sessionId);
    }

    [Fact]
    public async Task PtySession_LateAttachAfterDispose_DeliversExitCodeWithoutThrowing()
    {
        // NIT-PTY-4 / MIN-PTY-3: a stream may attach after the session was removed and disposed. The
        // late-attach path must deliver an empty replay plus the terminal exit code (standardized on
        // `code ?? 0`) instead of throwing into the WS handler.
        var vault = await RegisterVaultAsync();
        var session = await server.PtyManager.CreateSessionAsync(
            vault.VaultId, vault.CanonicalPath, vaultRoot, ShellCommand, null, 80, 24, null);

        await server.PtyManager.TerminateSessionAsync(session.SessionId);

        int? observedExitCode = null;
        var threw = false;
        try
        {
            session.SubscribeOutput(_ => { }, code => observedExitCode = code, out var replaySnapshot);
            Assert.Empty(replaySnapshot);
        }
        catch (Exception)
        {
            threw = true;
        }

        Assert.False(threw, "Late attach after dispose must not throw.");
        Assert.NotNull(observedExitCode); // 0 for a null exit code, otherwise the real terminal code.
    }

    private async Task<VaultRegistrationEntry> RegisterVaultAsync()
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(
            new() { VaultPath = vaultRoot },
            ParleyJsonContext.Compact.RegisterVaultRequest);
        using HttpRequestMessage req = new(HttpMethod.Post, "/v1/vaults/register")
        {
            Content = new ByteArrayContent(utf8)
        };
        req.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        req.Headers.Authorization = new("Bearer", server.BearerToken);
        req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

        using var resp = await httpClient.SendAsync(req);
        var rawBody = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"Vault register failed: {(int)resp.StatusCode} {rawBody}");

        var parsed = JsonSerializer.Deserialize(rawBody, ParleyJsonContext.Default.VaultRegistrationEntry);
        Assert.NotNull(parsed);

        return parsed;
    }

    private async Task<string> CreatePtySessionAsync(string vaultId, string command = ShellCommand, string? workingDirectory = null)
    {
        var body = $"{{\"vault_id\":\"{EscapeJson(vaultId)}\",\"working_directory\":\"{EscapeJson(workingDirectory ?? vaultRoot)}\",\"command\":\"{EscapeJson(command)}\",\"columns\":120,\"rows\":30}}";
        using HttpRequestMessage req = new(HttpMethod.Post, "/v1/pty/sessions")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body))
        };
        req.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        req.Headers.Authorization = new("Bearer", server.BearerToken);
        req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

        using var resp = await httpClient.SendAsync(req);
        var rawBody = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.Created, $"Create PTY session failed: {(int)resp.StatusCode} {rawBody}");

        using var doc = JsonDocument.Parse(rawBody);

        return doc.RootElement.GetProperty("session_id").GetString()!;
    }

    private async Task DeleteSessionAsync(string sessionId)
    {
        using HttpRequestMessage del = new(HttpMethod.Delete, $"/v1/pty/sessions/{sessionId}");
        del.Headers.Authorization = new("Bearer", server.BearerToken);
        del.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var resp = await httpClient.SendAsync(del);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private static string EscapeJson(string value) => JsonSerializer.Serialize(value)[1..^1];

    private ClientWebSocket ConnectPtyStream(string sessionId, bool replay)
    {
        ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{server.BearerToken}");

        Uri uri = new($"ws://127.0.0.1:{server.Port}/v1/pty/{sessionId}/stream?replay={replay.ToString().ToLowerInvariant()}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        ws.ConnectAsync(uri, cts.Token).GetAwaiter().GetResult();

        Assert.Equal("parley.v1", ws.SubProtocol);

        return ws;
    }

    private static async Task SendPtyInputAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var frame = new byte[payload.Length + 1];
        frame[0] = 0x00;
        payload.CopyTo(frame, 1);
        await ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
    }

    private static async Task SendPtyResizeAsync(ClientWebSocket ws, int cols, int rows, CancellationToken ct)
    {
        var json = Encoding.UTF8.GetBytes($"{{\"type\":\"resize\",\"cols\":{cols},\"rows\":{rows}}}");
        var frame = new byte[json.Length + 1];
        frame[0] = 0x01;
        json.CopyTo(frame, 1);
        await ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
    }

    private static async Task<(byte Type, byte[] Payload)> ReadPtyFrameAsync(ClientWebSocket ws, CancellationToken ct)
    {
        ArrayBufferWriter<byte> writer = new(512);
        var chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                var res = await ws.ReceiveAsync(chunk.AsMemory(), ct);

                if (res.MessageType == WebSocketMessageType.Close)
                {
                    throw new InvalidOperationException("PTY WebSocket closed unexpectedly.");
                }

                Assert.Equal(WebSocketMessageType.Binary, res.MessageType);

                writer.Write(chunk.AsSpan(0, res.Count));

                if (res.EndOfMessage)
                {
                    break;
                }
            }

            var data = writer.WrittenSpan.ToArray();
            Assert.True(data.Length >= 1, "PTY frame was empty.");

            if (data[0] == 0x00)
            {
                var state = ReadStates.GetValue(ws, _ => new());
                state.Received += data.Length - 1;
                var ack = Encoding.UTF8.GetBytes($"\u0001{{\"type\":\"ack\",\"bytes\":{state.Received}}}");
                await ws.SendAsync(ack, WebSocketMessageType.Binary, true, ct);
            }
            return (data[0], data[1..]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static async Task<string> ReadUntilContainsAsync(ClientWebSocket ws, string needle, int maxFrames, CancellationToken ct)
    {
        StringBuilder sb = new();

        for (var i = 0; i < maxFrames; i++)
        {
            var (type, payload) = await ReadPtyFrameAsync(ws, ct);

            if (type == 0x00)
            {
                sb.Append(Encoding.UTF8.GetString(payload));

                if (sb.ToString().Contains(needle, StringComparison.Ordinal))
                {
                    return sb.ToString();
                }
            }
        }

        throw new InvalidOperationException($"Did not observe '{needle}' in PTY output. Got: {Truncate(sb.ToString())}");
    }

    private static async Task<string> ReadTranscriptUntilExitAsync(ClientWebSocket ws, int expectedExitCode, CancellationToken ct)
    {
        var output = new StringBuilder();
        while (true)
        {
            var (type, payload) = await ReadPtyFrameAsync(ws, ct);
            if (type == 0x00)
            {
                output.Append(Encoding.UTF8.GetString(payload));
                continue;
            }

            Assert.Equal(0x01, type);
            using var control = JsonDocument.Parse(payload);
            if (control.RootElement.GetProperty("type").GetString() == "exited")
            {
                Assert.Equal(expectedExitCode, control.RootElement.GetProperty("exit_code").GetInt32());
                await CompleteCloseHandshakeAsync(ws, ct);
                return output.ToString();
            }
        }
    }

    private static async Task<string> ReadUntilControlAsync(ClientWebSocket ws, string controlType, int maxFrames, CancellationToken ct)
    {
        for (var i = 0; i < maxFrames; i++)
        {
            var (type, payload) = await ReadPtyFrameAsync(ws, ct);

            if (type == 0x01)
            {
                var json = Encoding.UTF8.GetString(payload);
                using var control = JsonDocument.Parse(json);
                if (control.RootElement.GetProperty("type").GetString() == controlType)
                {
                    return json;
                }
            }
        }

        throw new InvalidOperationException($"Did not observe control frame '{controlType}'.");
    }

    private static async Task<string> ReadReplayUntilContainsAsync(ClientWebSocket ws, string needle, int maxFrames, CancellationToken ct)
    {
        var (startType, startPayload) = await ReadPtyFrameAsync(ws, ct);
        Assert.Equal(0x01, startType);
        using var start = JsonDocument.Parse(startPayload);
        Assert.Equal("replay_start", start.RootElement.GetProperty("type").GetString());
        var expectedBytes = start.RootElement.GetProperty("buffered_bytes").GetInt32();
        var output = new ArrayBufferWriter<byte>();
        for (var i = 0; i < maxFrames; i++)
        {
            var (type, payload) = await ReadPtyFrameAsync(ws, ct);
            if (type == 0x00)
            {
                output.Write(payload);
                continue;
            }

            Assert.Equal(0x01, type);
            using var control = JsonDocument.Parse(payload);
            Assert.Equal("replay_end", control.RootElement.GetProperty("type").GetString());
            Assert.Equal(expectedBytes, output.WrittenCount);
            var text = Encoding.UTF8.GetString(output.WrittenSpan);
            Assert.Contains(needle, text);
            return text;
        }

        throw new InvalidOperationException("Replay did not finish.");
    }

    private static string Truncate(string value) => value.Length <= 512 ? value : value[..512];

    private static async Task CompleteCloseHandshakeAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var close = await ws.ReceiveAsync(new(new byte[128]), ct);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, close.CloseStatus);
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "acknowledged", ct);
    }

    private static async Task ReadRawBytesAsync(StreamWebSocket socket, int expected, CancellationToken ct)
    {
        var received = 0;
        while (received < expected)
        {
            var frame = await socket.ReadSentAsync(ct);
            Assert.Equal(WebSocketMessageType.Binary, frame.Type);
            Assert.Equal(0x00, frame.Payload[0]);
            received += frame.Payload.Length - 1;
        }

        Assert.Equal(expected, received);
    }

    private static async Task AssertNoSentFrameAsync(StreamWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => socket.ReadSentAsync(timeout.Token));
    }

    private static async Task ReadExitAndCloseAsync(StreamWebSocket socket, Task handler, int expectedCode, CancellationToken ct)
    {
        var exited = await socket.ReadSentAsync(ct);
        Assert.Equal(0x01, exited.Payload[0]);
        using var control = JsonDocument.Parse(exited.Payload.AsMemory(1));
        Assert.Equal("exited", control.RootElement.GetProperty("type").GetString());
        Assert.Equal(expectedCode, control.RootElement.GetProperty("exit_code").GetInt32());
        Assert.Equal(WebSocketMessageType.Close, (await socket.ReadSentAsync(ct)).Type);
        socket.FeedClose();
        await handler.WaitAsync(ct);
    }

    private sealed class ReadState
    {
        public long Received;
    }

    private sealed class StreamSession : IPtySession
    {
        private readonly PtyRingBuffer buffer = new();
        private readonly CancellationTokenSource stoppingCts = new();
        public string SessionId => "stream";
        public string VaultId => "vault";
        public string Label => "stream";
        public string WorkingDirectory => ".";
        public int Columns { get; private set; } = 80;
        public int Rows { get; private set; } = 24;
        public bool IsRunning { get; private set; } = true;
        public int? ExitCode { get; private set; }
        public DateTimeOffset CreatedAtUtc => DateTimeOffset.UnixEpoch;
        public DateTimeOffset? LastOutputUtc => buffer.LastOutputUtc;
        public CancellationToken Stopping => stoppingCts.Token;
        public Exception? InputFailure { get; init; }
        public TaskCompletionSource Resized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Emit(ReadOnlyMemory<byte> chunk) => buffer.Write(chunk);
        public void BeginStopping() => stoppingCts.Cancel();
        public void Exit(int code)
        {
            BeginStopping();
            IsRunning = false;
            ExitCode = code;
            buffer.NotifyExited(code);
        }

        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
            InputFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(InputFailure);

        public ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default) =>
            BracketedPaste.InjectAsync(this, promptText, autoSubmit, cancellationToken);

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
            Resized.TrySetResult();
        }

        public void SendSignal(string signalName) => throw new NotSupportedException();
        public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot) =>
            buffer.SubscribeOutput(onOutput, code => onExited?.Invoke(code ?? 0), out replaySnapshot);

        public ValueTask DisposeAsync()
        {
            if (IsRunning)
            {
                Exit(0);
            }

            buffer.Dispose();
            stoppingCts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private readonly record struct SocketFrame(WebSocketMessageType Type, byte[] Payload);

    private sealed class StreamWebSocket : WebSocket
    {
        private readonly Channel<SocketFrame> incoming = Channel.CreateUnbounded<SocketFrame>();
        private readonly Channel<SocketFrame> outgoing = Channel.CreateUnbounded<SocketFrame>();
        private volatile WebSocketState state = WebSocketState.Open;
        public bool BlockSends { get; init; }
        public TaskCompletionSource SendBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override WebSocketCloseStatus? CloseStatus => state == WebSocketState.Closed ? WebSocketCloseStatus.NormalClosure : null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => "parley.v1";

        public void FeedControl(string json) => FeedInputFrame(Encoding.UTF8.GetBytes($"\u0001{json}"));
        public void FeedInput(string input) => FeedInputFrame(Encoding.UTF8.GetBytes($"\u0000{input}"));
        private void FeedInputFrame(byte[] payload) => incoming.Writer.TryWrite(new(WebSocketMessageType.Binary, payload));
        public void FeedClose() => incoming.Writer.TryWrite(new(WebSocketMessageType.Close, []));
        public Task<SocketFrame> ReadSentAsync(CancellationToken ct) => outgoing.Reader.ReadAsync(ct).AsTask();
        public bool TryReadSent(out SocketFrame frame) => outgoing.Reader.TryRead(out frame);

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var frame = await incoming.Reader.ReadAsync(cancellationToken);
            frame.Payload.AsSpan().CopyTo(buffer.AsSpan());
            if (frame.Type == WebSocketMessageType.Close)
            {
                state = state == WebSocketState.CloseSent ? WebSocketState.Closed : WebSocketState.CloseReceived;
            }

            return new(frame.Payload.Length, frame.Type, true);
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (BlockSends)
            {
                SendBlocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await outgoing.Writer.WriteAsync(new(messageType, buffer.AsSpan().ToArray()), cancellationToken);
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            state = state == WebSocketState.CloseReceived ? WebSocketState.Closed : WebSocketState.CloseSent;
            return outgoing.Writer.WriteAsync(new(WebSocketMessageType.Close, []), cancellationToken).AsTask();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Abort() => state = WebSocketState.Aborted;
        public override void Dispose()
        {
            state = WebSocketState.Closed;
            incoming.Writer.TryComplete();
            outgoing.Writer.TryComplete();
        }
    }
}
