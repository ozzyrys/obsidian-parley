using System.Text;
using System.Text.Json;
using Parley.Cli;
using Parley.Core.Models;
using Parley.Core.Serialization;
using Parley.Pty;
using Parley.Server;
using Parley.Server.Models;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

public sealed class ParleyWatchIntegrationTests : IAsyncLifetime
{
    private string tempRoot = string.Empty;
    private string appDataRoot = string.Empty;
    private string vaultRoot = string.Empty;
    private ParleyServerApp server = null!;
    private FakePtyManager ptyManager = null!;
    private HttpClient httpClient = null!;

    public async Task InitializeAsync()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"parley_it_{Guid.NewGuid():N}");
        appDataRoot = Path.Combine(tempRoot, "appdata");
        vaultRoot = Path.Combine(tempRoot, "vault");

        Directory.CreateDirectory(appDataRoot);
        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(Path.Combine(vaultRoot, ".obsidian"));

        ptyManager = new();
        ParleyServerOptions options = new(
            AppDataRoot: appDataRoot,
            Port: 0,
            FixedToken: null,
            IdleTimeout: TimeSpan.FromMinutes(10));

        server = ParleyServerApp.Create(options, ptyManager: ptyManager);
        await server.StartAsync();

        httpClient = new()
        {
            BaseAddress = server.BaseUri,
            Timeout = TimeSpan.FromSeconds(15)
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
    public async Task WatchJson_EmitsNdJsonLinePerHeadlessBatch()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\nRetries use fixed 100ms intervals.\n");

        var thread1 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording.",
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var thread2 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "Retries use fixed 100ms intervals.",
                Body = "Add jitter to avoid retry storms.",
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        TaskCompletionSource<long> helloGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LineCapturingWriter stdout = new();
        using StringWriter stderr = new();

        var watchTask = WatchRunner.RunAsync(
            ["--json"],
            stdout,
            stderr,
            CreateCliOptions(),
            cts.Token,
            seq => helloGate.TrySetResult(seq));

        await WaitForWatchConnectedAsync(watchTask, helloGate, cts.Token);

        var manifest = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new()
            {
                ThreadIds = [thread1.Thread.Id, thread2.Thread.Id],
                AutoSubmit = false
            },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        var line = await stdout.WaitForLineAsync(cts.Token);
        var payload = JsonSerializer.Deserialize(line, ParleyJsonContext.Default.BatchDispatchedPayload);
        Assert.NotNull(payload);
        Assert.Equal(manifest.BatchId, payload!.BatchId);
        Assert.Equal(2, payload.ThreadCount);
        Assert.Contains("notes.md", payload.Files, StringComparer.Ordinal);
        Assert.Null(payload.TargetPtySessionId);

        await cts.CancelAsync();

        try
        {
            var exit = await watchTask;
            Assert.Equal(0, exit);
        }
        catch (OperationCanceledException)
        {
            // Expected: outer cancellation propagates out of RunAsync.
        }
    }

    [Fact]
    public async Task WatchOnce_ExitsZeroAfterFirstHeadlessBatch()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\nRetries use fixed 100ms intervals.\n");

        var thread1 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording.",
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var thread2 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "Retries use fixed 100ms intervals.",
                Body = "Add jitter to avoid retry storms.",
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        TaskCompletionSource<long> helloGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LineCapturingWriter stdout = new();
        using StringWriter stderr = new();

        var watchTask = WatchRunner.RunAsync(
            ["--json", "--once"],
            stdout,
            stderr,
            CreateCliOptions(),
            cts.Token,
            seq => helloGate.TrySetResult(seq));

        await WaitForWatchConnectedAsync(watchTask, helloGate, cts.Token);

        var manifest = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new()
            {
                ThreadIds = [thread1.Thread.Id, thread2.Thread.Id],
                AutoSubmit = false
            },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        var finished = await Task.WhenAny(watchTask, Task.Delay(TimeSpan.FromSeconds(15), cts.Token));
        Assert.True(ReferenceEquals(finished, watchTask), "'parley watch --once' did not exit within 15s.");

        var exit = await watchTask;
        Assert.Equal(0, exit);

        var lines = stdout.Lines;
        Assert.Single(lines);

        var payload = JsonSerializer.Deserialize(lines[0], ParleyJsonContext.Default.BatchDispatchedPayload);
        Assert.NotNull(payload);
        Assert.Equal(manifest.BatchId, payload!.BatchId);

        await cts.CancelAsync();
    }

    [Fact]
    public async Task WatchAutoClaim_SkipsPtyTargetedBatches()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(
            mdPath,
            "# Notes\n\n" +
            "The lease expires after 30 seconds.\n" +
            "Retries use fixed 100ms intervals.\n" +
            "Heartbeats are sent every 10s.\n" +
            "The circuit breaker opens after five failures.\n");

        var thread1 = await CreateDraftThreadAsync(vault.VaultId, "The lease expires after 30 seconds.", "Tighten wording.");
        var thread2 = await CreateDraftThreadAsync(vault.VaultId, "Retries use fixed 100ms intervals.", "Add jitter to avoid retry storms.");
        var thread3 = await CreateDraftThreadAsync(vault.VaultId, "Heartbeats are sent every 10s.", "Clarify the heartbeat source.");
        var thread4 = await CreateDraftThreadAsync(vault.VaultId, "The circuit breaker opens after five failures.", "Is five too aggressive?");

        ptyManager.AddRunningSession("pty_w1", vault.VaultId, vaultRoot);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        TaskCompletionSource<long> helloGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LineCapturingWriter stdout = new();
        using StringWriter stderr = new();

        var watchTask = WatchRunner.RunAsync(
            ["--json", "--auto-claim"],
            stdout,
            stderr,
            CreateCliOptions(),
            cts.Token,
            seq => helloGate.TrySetResult(seq));

        await WaitForWatchConnectedAsync(watchTask, helloGate, cts.Token);

        // Batch #1 targets the running PTY session -> --auto-claim must skip it (no NDJSON line).
        var manifest1 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new()
            {
                ThreadIds = [thread1.Thread.Id, thread2.Thread.Id],
                TargetPtySessionId = "pty_w1",
                AutoSubmit = false
            },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        var waitForLine = stdout.WaitForLineAsync(cts.Token);
        var withinWindow = await Task.WhenAny(waitForLine, Task.Delay(TimeSpan.FromSeconds(2), cts.Token));
        Assert.False(
            ReferenceEquals(withinWindow, waitForLine),
            "--auto-claim emitted an NDJSON line for a PTY-targeted batch.");

        // Batch #2 is headless -> the single pending waiter must receive exactly its payload.
        var manifest2 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new()
            {
                ThreadIds = [thread3.Thread.Id, thread4.Thread.Id],
                AutoSubmit = false
            },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        var line = await waitForLine;
        var payload = JsonSerializer.Deserialize(line, ParleyJsonContext.Default.BatchDispatchedPayload);
        Assert.NotNull(payload);
        Assert.Equal(manifest2.BatchId, payload!.BatchId);
        Assert.NotEqual(manifest1.BatchId, payload.BatchId);
        Assert.Null(payload.TargetPtySessionId);

        await cts.CancelAsync();

        try
        {
            _ = await watchTask;
        }
        catch (OperationCanceledException)
        {
            // Expected: outer cancellation propagates out of RunAsync.
        }
    }

    [Fact]
    public async Task WatchExec_RunsSequentiallyWithSingleFlightAndInjectsEnvVars()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\nRetries use fixed 100ms intervals.\n");

        var thread1 = await CreateDraftThreadAsync(vault.VaultId, "The lease expires after 30 seconds.", "Tighten wording.");
        var thread2 = await CreateDraftThreadAsync(vault.VaultId, "Retries use fixed 100ms intervals.", "Add jitter to avoid retry storms.");

        var execLogPath = Path.Combine(tempRoot, "execlog.txt");
        var envFilePath = Path.Combine(tempRoot, "envfile.txt");

        // {batch_id} stays for WatchRunner substitution; the $env: lookups read the injected child env.
        var template =
            $"Add-Content -LiteralPath \"{execLogPath}\" -Value \"start {{batch_id}}\"; " +
            "Start-Sleep -Milliseconds 400; " +
            $"Add-Content -LiteralPath \"{execLogPath}\" -Value \"end {{batch_id}}\"; " +
            $"\"$env:PARLEY_BATCH_ID|$env:PARLEY_VAULT_ID\" | Out-File -LiteralPath \"{envFilePath}\" -Append";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        TaskCompletionSource<long> helloGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LineCapturingWriter stdout = new();
        using StringWriter stderr = new();

        var watchTask = WatchRunner.RunAsync(
            ["--exec", template],
            stdout,
            stderr,
            CreateCliOptions(),
            cts.Token,
            seq => helloGate.TrySetResult(seq));

        await WaitForWatchConnectedAsync(watchTask, helloGate, cts.Token);

        // Dispatch two headless batches back-to-back; single-flight must serialize their execs.
        var manifest1 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new() { ThreadIds = [thread1.Thread.Id], AutoSubmit = false },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        var manifest2 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new() { ThreadIds = [thread2.Thread.Id], AutoSubmit = false },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        // Poll the exec log until batch #2 finished (100ms interval, 15s budget).
        string[] logLines = [];
        for (var attempt = 0; ; attempt++)
        {
            if (File.Exists(execLogPath))
            {
                logLines = await File.ReadAllLinesAsync(execLogPath, cts.Token);

                if (logLines.Contains($"end {manifest2.BatchId}", StringComparer.Ordinal))
                {
                    break;
                }
            }

            Assert.True(
                attempt < 150,
                $"Timed out waiting for exec of batch '{manifest2.BatchId}'. Log so far: [{string.Join(", ", logLines)}]");
            await Task.Delay(100, cts.Token);
        }

        // Exact ordered sequence proves no interleaving between the two execs (single-flight).
        string[] expected =
        [
            $"start {manifest1.BatchId}",
            $"end {manifest1.BatchId}",
            $"start {manifest2.BatchId}",
            $"end {manifest2.BatchId}"
        ];
        Assert.Equal(expected, logLines);

        var envLines = await File.ReadAllLinesAsync(envFilePath, cts.Token);
        Assert.Contains($"{manifest1.BatchId}|{vault.VaultId}", envLines, StringComparer.Ordinal);
        Assert.Contains($"{manifest2.BatchId}|{vault.VaultId}", envLines, StringComparer.Ordinal);

        await cts.CancelAsync();

        try
        {
            _ = await watchTask;
        }
        catch (OperationCanceledException)
        {
            // Expected: outer cancellation propagates out of RunAsync.
        }
    }

    [Fact]
    public async Task Watch_UnknownFlag_FailsWithValidationError()
    {
        var (exit, _, err) = await RunCliAsync(["watch", "--bogus"], CreateCliOptions());

        Assert.NotEqual(0, exit);
        Assert.Contains("validation_error", err, StringComparison.Ordinal);
    }

    private CliEnvironmentOptions CreateCliOptions() => new()
    {
        AppDataRoot = appDataRoot,
        WorkingDirectory = vaultRoot,
        DaemonUrl = server.BaseUri.ToString(),
        DaemonToken = server.BearerToken,
        AllowAutoSpawnDaemon = false
    };

    private Task<VaultRegistrationEntry> RegisterVaultViaRestAsync() =>
        PostAuthedAsync(
            "/v1/vaults/register",
            new() { VaultPath = vaultRoot },
            ParleyJsonContext.Compact.RegisterVaultRequest,
            ParleyJsonContext.Default.VaultRegistrationEntry);

    private Task<ThreadSummaryDto> CreateDraftThreadAsync(string vaultId, string quote, string body) =>
        PostAuthedAsync(
            $"/v1/vaults/{vaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = quote,
                Body = body,
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

    private async Task<TResponse> PostAuthedAsync<TRequest, TResponse>(
        string path,
        TRequest payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> reqInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> respInfo)
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, reqInfo);
        using HttpRequestMessage req = new(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(utf8)
        };
        req.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        req.Headers.Authorization = new("Bearer", server.BearerToken);
        req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

        using var resp = await httpClient.SendAsync(req);
        var rawBody = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"Expected 2xx for POST {path}, got {(int)resp.StatusCode}: {rawBody}");

        var parsed = JsonSerializer.Deserialize(rawBody, respInfo);
        Assert.NotNull(parsed);

        return parsed;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string[] args,
        CliEnvironmentOptions options)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        var exitCode = await CliRunner.RunAsync(args, stdout, stderr, options, CancellationToken.None);

        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>
    /// Gates the test until the watch runner's event stream is live (first hello), so a batch
    /// dispatched afterwards can never be missed. If the watch task faults first, its exception
    /// is rethrown; otherwise the assertion fails with a clear message.
    /// </summary>
    private static async Task WaitForWatchConnectedAsync(
        Task watchTask,
        TaskCompletionSource<long> helloGate,
        CancellationToken ct)
    {
        var connected = await Task.WhenAny(helloGate.Task, watchTask, Task.Delay(TimeSpan.FromSeconds(10), ct));

        if (ReferenceEquals(connected, watchTask))
        {
            await watchTask; // Rethrow the underlying failure.
        }

        Assert.True(
            ReferenceEquals(connected, helloGate.Task),
            "'parley watch' did not connect to the daemon event stream within 10s.");
    }

    /// <summary>
    /// Thread-safe line-capturing TextWriter: partial lines are buffered until a newline arrives.
    /// Sequential <see cref="WaitForLineAsync"/> calls each receive the next complete line exactly
    /// once (a waiting reader is completed by the line that finishes after it registered; if a
    /// line already exists beyond the consumed index the call completes immediately).
    /// </summary>
    private sealed class LineCapturingWriter : TextWriter
    {
        private readonly object gate = new();
        private readonly List<string> lines = [];
        private readonly StringBuilder partialLine = new();
        private int consumedIndex;
        private TaskCompletionSource<string>? pendingLineTcs;

        public override Encoding Encoding => Encoding.UTF8;

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (gate)
                {
                    return [.. lines];
                }
            }
        }

        public Task<string> WaitForLineAsync(CancellationToken ct)
        {
            TaskCompletionSource<string> tcs;

            lock (gate)
            {
                if (consumedIndex < lines.Count)
                {
                    var ready = lines[consumedIndex++];
                    return Task.FromResult(ready);
                }

                pendingLineTcs ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = pendingLineTcs;
            }

            return AwaitWithCancellationAsync(tcs, ct);
        }

        public override void Write(char value)
        {
            lock (gate)
            {
                AppendChar(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            lock (gate)
            {
                foreach (var c in value)
                {
                    AppendChar(c);
                }
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // Called with gate held.
        private void AppendChar(char c)
        {
            if (c == '\n')
            {
                lines.Add(partialLine.ToString());
                partialLine.Clear();

                if (pendingLineTcs is { } tcs)
                {
                    pendingLineTcs = null;
                    var line = lines[consumedIndex++];
                    tcs.TrySetResult(line);
                }
            }
            else if (c != '\r')
            {
                partialLine.Append(c);
            }
        }

        private static async Task<string> AwaitWithCancellationAsync(TaskCompletionSource<string> tcs, CancellationToken ct) =>
            await tcs.Task.WaitAsync(ct);
    }

    private sealed class FakePtyManager : IPtyManager
    {
        private readonly Dictionary<string, FakePtySession> sessions = new(StringComparer.Ordinal);

        public FakePtySession AddRunningSession(string sessionId, string vaultId, string workingDirectory)
        {
            FakePtySession session = new(sessionId, vaultId, workingDirectory);
            sessions[sessionId] = session;

            return session;
        }

        public IReadOnlyList<IPtySession> ListSessions(string? vaultId = null)
        {
            if (string.IsNullOrWhiteSpace(vaultId))
            {
                return [.. sessions.Values];
            }

            List<IPtySession> filtered = [];

            foreach (var session in sessions.Values)
            {
                if (string.Equals(session.VaultId, vaultId, StringComparison.Ordinal))
                {
                    filtered.Add(session);
                }
            }

            return filtered;
        }

        public IPtySession? GetSession(string sessionId) =>
            sessions.TryGetValue(sessionId, out var session) ? session : null;

        public Task<IPtySession> CreateSessionAsync(
            string vaultId,
            string vaultRoot,
            string workingDirectory,
            string? shellOrCommand,
            string? label,
            int columns,
            int rows,
            IReadOnlyDictionary<string, string>? environmentOverrides,
            CancellationToken cancellationToken = default)
        {
            var session = AddRunningSession($"pty_{Guid.NewGuid():N}", vaultId, workingDirectory);
            return Task.FromResult<IPtySession>(session);
        }

        public Task<bool> TerminateSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            if (sessions.TryGetValue(sessionId, out var session))
            {
                session.MarkExited(0);

                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }

        public event Action<IPtySession>? SessionStateChanged { add { } remove { } }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePtySession(string sessionId, string vaultId, string workingDirectory) : IPtySession
    {
        private readonly CancellationTokenSource stoppingCts = new();
        public string SessionId { get; } = sessionId;
        public string VaultId { get; } = vaultId;
        public string Label => "omp";
        public string WorkingDirectory { get; } = workingDirectory;
        public int Columns { get; private set; } = 120;
        public int Rows { get; private set; } = 36;
        public bool IsRunning { get; private set; } = true;
        public int? ExitCode { get; private set; }
        public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? LastOutputUtc => null;
        public CancellationToken Stopping => stoppingCts.Token;

        public List<(string PromptText, bool AutoSubmit)> InjectedPrompts { get; } = [];

        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default)
        {
            InjectedPrompts.Add((promptText, autoSubmit));

            return ValueTask.CompletedTask;
        }

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
        }

        public void SendSignal(string signalName) { }

        public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot)
        {
            replaySnapshot = [];
            return NoopDisposable.Instance;
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static NoopDisposable Instance { get; } = new();
            public void Dispose() { }
        }

        public void MarkExited(int code)
        {
            IsRunning = false;
            ExitCode = code;
            stoppingCts.Cancel();
        }

        public ValueTask DisposeAsync()
        {
            stoppingCts.Cancel();
            stoppingCts.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
