using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Parley.Cli;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;
using Parley.Pty;
using Parley.Server;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

public sealed class ParleyDaemonIntegrationTests : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _appDataRoot = string.Empty;
    private string _vaultRoot = string.Empty;
    private ParleyServerApp _server = null!;
    private FakePtyManager _ptyManager = null!;
    private HttpClient _httpClient = null!;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"parley_it_{Guid.NewGuid():N}");
        _appDataRoot = Path.Combine(_tempRoot, "appdata");
        _vaultRoot = Path.Combine(_tempRoot, "vault");

        Directory.CreateDirectory(_appDataRoot);
        Directory.CreateDirectory(_vaultRoot);
        Directory.CreateDirectory(Path.Combine(_vaultRoot, ".obsidian"));

        _ptyManager = new FakePtyManager();
        ParleyServerOptions options = new(
            AppDataRoot: _appDataRoot,
            Port: 0,
            FixedToken: null,
            IdleTimeout: TimeSpan.FromMinutes(10));

        _server = ParleyServerApp.Create(options, ptyManager: _ptyManager);
        await _server.StartAsync();

        _httpClient = new HttpClient
        {
            BaseAddress = _server.BaseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task DisposeAsync()
    {
        _httpClient.Dispose();
        await _server.DisposeAsync();

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup on Windows.
        }
    }

    [Fact]
    public async Task AuthAndOriginBoundary_EnforcesBearerAndObsidianOrigin()
    {
        // 1. Missing token -> 401 Unauthorized
        using (HttpRequestMessage missingTokenReq = new(HttpMethod.Get, "/v1/health"))
        using (HttpResponseMessage missingTokenResp = await _httpClient.SendAsync(missingTokenReq))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missingTokenResp.StatusCode);
        }

        // 2. Wrong token -> 401 Unauthorized
        using (HttpRequestMessage wrongTokenReq = new(HttpMethod.Get, "/v1/health"))
        {
            wrongTokenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong_token_value");
            using HttpResponseMessage wrongTokenResp = await _httpClient.SendAsync(wrongTokenReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongTokenResp.StatusCode);
        }

        // 3. Disallowed browser Origin -> 403 Forbidden (even with valid bearer token)
        using (HttpRequestMessage evilOriginReq = new(HttpMethod.Get, "/v1/health"))
        {
            evilOriginReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _server.BearerToken);
            evilOriginReq.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            using HttpResponseMessage evilOriginResp = await _httpClient.SendAsync(evilOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilOriginResp.StatusCode);
        }

        // 4. Allowed Obsidian Origin + valid bearer -> 200 OK
        using (HttpRequestMessage obsidianReq = new(HttpMethod.Get, "/v1/health"))
        {
            obsidianReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _server.BearerToken);
            obsidianReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using HttpResponseMessage obsidianResp = await _httpClient.SendAsync(obsidianReq);
            Assert.Equal(HttpStatusCode.OK, obsidianResp.StatusCode);

            await using Stream body = await obsidianResp.Content.ReadAsStreamAsync();
            HealthResponse? health = await JsonSerializer.DeserializeAsync(
                body,
                ParleyJsonContext.Default.HealthResponse);
            Assert.NotNull(health);
            Assert.Equal(1, health.ProtocolVersion);
            Assert.Equal(Environment.ProcessId, health.Pid);
        }

        // 5. Runtime lockfile exists while running and matches server info
        string runtimeJsonPath = ParleyPaths.GetRuntimeLockPath(_appDataRoot);
        Assert.True(File.Exists(runtimeJsonPath));
        string runtimeText = await File.ReadAllTextAsync(runtimeJsonPath);
        RuntimeLockInfo? runtimeInfo = JsonSerializer.Deserialize(runtimeText, ParleyJsonContext.Default.RuntimeLockInfo);
        Assert.NotNull(runtimeInfo);
        Assert.Equal(_server.Port, runtimeInfo.Port);
        Assert.Equal(_server.BearerToken, runtimeInfo.Token);
    }

    [Fact]
    public async Task WebSocketEventStream_SubProtocolAuth_ReceivesHelloLiveEventsAndReplay()
    {
        VaultRegistrationEntry vault = await RegisterVaultViaRestAsync();
        string mdPath = Path.Combine(_vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Architecture\n\nThe lease expires after 30 seconds.\n");

        using ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{_server.BearerToken}");

        Uri wsUri = new($"ws://127.0.0.1:{_server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(wsUri, cts.Token);

        Assert.Equal("parley.v1", ws.SubProtocol);

        DomainEventEnvelope hello = await ReceiveNextWsEnvelopeAsync(ws, cts.Token);
        Assert.Equal("hello", hello.Event);
        Assert.Equal(vault.VaultId, hello.VaultId);

        // Create thread -> expect thread.created over WS
        ThreadSummaryDto created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new CreateThreadRequest
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording.",
                AuthorRole = AuthorRole.User,
                AuthorName = "reviewer",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        DomainEventEnvelope createdEvt = await ReceiveUntilEventAsync(ws, "thread.created", cts.Token);
        Assert.Equal(created.Thread.Id, createdEvt.ThreadId);
        Assert.Equal("notes.md", createdEvt.FilePath);
        Assert.True(createdEvt.Seq >= 1);

        // Add suggestion -> expect suggestion.added over WS
        _ = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/suggestions",
            new AddSuggestionRequest
            {
                AuthorName = "omp",
                ReplacementText = "The lease expires after 30 seconds of monotonic silence.",
                Body = "Clarify clock source."
            },
            ParleyJsonContext.Compact.AddSuggestionRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        DomainEventEnvelope suggestionEvt = await ReceiveUntilEventAsync(ws, "suggestion.added", cts.Token);
        Assert.Equal(created.Thread.Id, suggestionEvt.ThreadId);
        Assert.True(suggestionEvt.Seq > createdEvt.Seq);

        // Reconnect with ?since_seq=<createdEvt.Seq> -> receives hello + replayed suggestion.added
        using ClientWebSocket replayWs = new();
        replayWs.Options.AddSubProtocol("parley.v1");
        replayWs.Options.AddSubProtocol($"bearer.{_server.BearerToken}");
        Uri replayUri = new($"ws://127.0.0.1:{_server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&since_seq={createdEvt.Seq}");
        await replayWs.ConnectAsync(replayUri, cts.Token);

        DomainEventEnvelope replayHello = await ReceiveNextWsEnvelopeAsync(replayWs, cts.Token);
        Assert.Equal("hello", replayHello.Event);

        DomainEventEnvelope replayed = await ReceiveUntilEventAsync(replayWs, "suggestion.added", cts.Token);
        Assert.Equal(suggestionEvt.Seq, replayed.Seq);
        Assert.Equal(created.Thread.Id, replayed.ThreadId);
    }

    [Fact]
    public async Task EndToEndOrcaReviewLoop_CliBatchAndThreadVerbs_PreservesZeroVaultMutationUntilAccept()
    {
        string specRelPath = "specs/distributed-lock.md";
        string specFullPath = Path.Combine(_vaultRoot, "specs", "distributed-lock.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specFullPath)!);

        const string originalMarkdown =
            "# Distributed Lock\n\n" +
            "## Lease Renewal\n" +
            "Clients renew every 10s.\n" +
            "The lease expires after 30 seconds without heartbeat.\n\n" +
            "## Retry Policy\n" +
            "Retries use fixed 100ms intervals.\n";

        await File.WriteAllTextAsync(specFullPath, originalMarkdown);

        // 1. Register vault
        VaultRegistrationEntry vault = await RegisterVaultViaRestAsync();

        // 2. Create 2 draft threads on the .md file
        ThreadSummaryDto thread1 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new CreateThreadRequest
            {
                FilePath = specRelPath,
                Quote = "The lease expires after 30 seconds without heartbeat.",
                Body = "Is 30s safe during GC pauses? Clarify monotonic clock tracking.",
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        ThreadSummaryDto thread2 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new CreateThreadRequest
            {
                FilePath = specRelPath,
                Quote = "Retries use fixed 100ms intervals.",
                Body = "Should this use jittered exponential backoff instead?",
                AuthorRole = AuthorRole.User,
                AuthorName = "alice",
                PendingState = PendingState.Draft
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        // Attach a fake running PTY session to verify batch prompt injection
        FakePtySession fakeSession = _ptyManager.AddRunningSession("pty_test01", vault.VaultId, _vaultRoot);

        // 3. Create batch targeting the running PTY session
        ReviewBatchManifest batch = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new CreateBatchRequest
            {
                ThreadIds = [thread1.Thread.Id, thread2.Thread.Id],
                TargetPtySessionId = fakeSession.SessionId,
                AutoSubmit = true
            },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        Assert.Equal(2, batch.Items.Count);
        Assert.Single(fakeSession.InjectedPrompts);
        Assert.Contains(batch.BatchId, fakeSession.InjectedPrompts[0].PromptText, StringComparison.Ordinal);
        Assert.True(fakeSession.InjectedPrompts[0].AutoSubmit);

        // Configure CLI options pointing at our isolated AppDataRoot + Vault working directory (testing runtime.json + registry.json discovery!)
        CliEnvironmentOptions cliOptions = new()
        {
            AppDataRoot = _appDataRoot,
            WorkingDirectory = _vaultRoot,
            AllowAutoSpawnDaemon = false
        };

        // 4. Run `parley batch get <batch_id>` via CliRunner
        (int batchExit, string batchOut, string batchErr) = await RunCliAsync(
            ["batch", "get", batch.BatchId],
            cliOptions);
        Assert.Equal(0, batchExit);
        Assert.Equal(string.Empty, batchErr);
        Assert.Contains($"BATCH {batch.BatchId}", batchOut, StringComparison.Ordinal);
        Assert.Contains(thread1.Thread.Id, batchOut, StringComparison.Ordinal);
        Assert.Contains(thread2.Thread.Id, batchOut, StringComparison.Ordinal);
        Assert.Contains("The lease expires after 30 seconds without heartbeat.", batchOut, StringComparison.Ordinal);

        // 5. Run `parley thread reply` on thread 1 & `parley thread suggest` on thread 2
        (int replyExit, string _, string replyErr) = await RunCliAsync(
            [
                "thread", "reply", thread1.Thread.Id,
                "--body", "30s with 10s heartbeat is standard when paired with local monotonic deadline checks.",
                "--author", "omp"
            ],
            cliOptions);
        Assert.Equal(0, replyExit);
        Assert.Equal(string.Empty, replyErr);

        const string suggestedReplacement = "Retries use full-jitter exponential backoff starting at 100ms (max 5s).";
        (int suggestExit, string suggestJsonOut, string suggestErr) = await RunCliAsync(
            [
                "thread", "suggest", thread2.Thread.Id,
                "--replace", suggestedReplacement,
                "--body", "Prevent retry storms under contention.",
                "--author", "omp",
                "--json"
            ],
            cliOptions);
        Assert.Equal(0, suggestExit);
        Assert.Equal(string.Empty, suggestErr);

        ThreadSummaryDto? suggestedThread = JsonSerializer.Deserialize(
            suggestJsonOut,
            ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.NotNull(suggestedThread);
        Assert.NotNull(suggestedThread.Thread.Suggestion);
        Assert.Equal(SuggestionStatus.Pending, suggestedThread.Thread.Suggestion.Status);

        // 6. Verify .md file on disk is STILL completely untouched (Zero Implicit File Mutation invariant!)
        string diskBeforeAccept = await File.ReadAllTextAsync(specFullPath);
        Assert.Equal(originalMarkdown, diskBeforeAccept);
        Assert.Empty(Directory.GetFiles(_vaultRoot, "*.threads.json", SearchOption.AllDirectories));

        // 7. Accept suggestion via REST -> verify .md file on disk updated cleanly
        string suggestionId = suggestedThread.Thread.Suggestion.Id;
        ThreadSummaryDto acceptedThread = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{thread2.Thread.Id}/suggestions/{suggestionId}/decision",
            new SuggestionDecisionRequest
            {
                Action = "accept",
                AlreadyAppliedInEditor = false
            },
            ParleyJsonContext.Compact.SuggestionDecisionRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.NotNull(acceptedThread.Thread.Suggestion);
        Assert.Equal(SuggestionStatus.Accepted, acceptedThread.Thread.Suggestion.Status);

        string diskAfterAccept = await File.ReadAllTextAsync(specFullPath);
        Assert.Contains(suggestedReplacement, diskAfterAccept, StringComparison.Ordinal);
        Assert.DoesNotContain("Retries use fixed 100ms intervals.", diskAfterAccept, StringComparison.Ordinal);
        Assert.Contains("The lease expires after 30 seconds without heartbeat.", diskAfterAccept, StringComparison.Ordinal);

        // 8. Verify `parley thread resolve` and `parley thread list`
        (int resolveExit, string _, string resolveErr) = await RunCliAsync(
            ["thread", "resolve", thread2.Thread.Id, "--body", "Suggestion accepted."],
            cliOptions);
        Assert.Equal(0, resolveExit);
        Assert.Equal(string.Empty, resolveErr);

        (int listExit, string listOut, string listErr) = await RunCliAsync(
            ["thread", "list", "--file", specRelPath, "--status", "open"],
            cliOptions);
        Assert.Equal(0, listExit);
        Assert.Equal(string.Empty, listErr);
        Assert.Contains(thread1.Thread.Id, listOut, StringComparison.Ordinal);
        Assert.DoesNotContain(thread2.Thread.Id, listOut, StringComparison.Ordinal);
    }

    private Task<VaultRegistrationEntry> RegisterVaultViaRestAsync() =>
        PostAuthedAsync(
            "/v1/vaults/register",
            new RegisterVaultRequest { VaultPath = _vaultRoot },
            ParleyJsonContext.Compact.RegisterVaultRequest,
            ParleyJsonContext.Default.VaultRegistrationEntry);

    private async Task<TResponse> PostAuthedAsync<TRequest, TResponse>(
        string path,
        TRequest payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> reqInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> respInfo)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, reqInfo);
        using HttpRequestMessage req = new(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(utf8)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _server.BearerToken);
        req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

        using HttpResponseMessage resp = await _httpClient.SendAsync(req);
        string rawBody = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"Expected 2xx for POST {path}, got {(int)resp.StatusCode}: {rawBody}");

        TResponse? parsed = JsonSerializer.Deserialize(rawBody, respInfo);
        Assert.NotNull(parsed);
        return parsed;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string[] args,
        CliEnvironmentOptions options)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        int exitCode = await CliRunner.RunAsync(args, stdout, stderr, options, CancellationToken.None);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task<DomainEventEnvelope> ReceiveUntilEventAsync(
        ClientWebSocket ws,
        string expectedEventName,
        CancellationToken ct)
    {
        for (int i = 0; i < 16; i++)
        {
            DomainEventEnvelope env = await ReceiveNextWsEnvelopeAsync(ws, ct);
            if (string.Equals(env.Event, expectedEventName, StringComparison.Ordinal))
            {
                return env;
            }
        }

        throw new InvalidOperationException($"Did not receive expected WebSocket event '{expectedEventName}'.");
    }

    private static async Task<DomainEventEnvelope> ReceiveNextWsEnvelopeAsync(
        ClientWebSocket ws,
        CancellationToken ct)
    {
        ArrayBufferWriter<byte> writer = new(512);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult res = await ws.ReceiveAsync(chunk.AsMemory(), ct);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    throw new InvalidOperationException("WebSocket closed unexpectedly while waiting for event.");
                }

                writer.Write(chunk.AsSpan(0, res.Count));
                if (res.EndOfMessage)
                {
                    break;
                }
            }

            DomainEventEnvelope? env = JsonSerializer.Deserialize(
                writer.WrittenSpan,
                ParleyJsonContext.Default.DomainEventEnvelope);
            Assert.NotNull(env);
            return env;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private sealed class FakePtyManager : IPtyManager
    {
        private readonly Dictionary<string, FakePtySession> _sessions = new(StringComparer.Ordinal);

        public FakePtySession AddRunningSession(string sessionId, string vaultId, string workingDirectory)
        {
            FakePtySession session = new(sessionId, vaultId, workingDirectory);
            _sessions[sessionId] = session;
            return session;
        }

        public IReadOnlyList<IPtySession> ListSessions(string? vaultId = null)
        {
            if (string.IsNullOrWhiteSpace(vaultId))
            {
                return [.. _sessions.Values];
            }

            List<IPtySession> filtered = [];
            foreach (FakePtySession session in _sessions.Values)
            {
                if (string.Equals(session.VaultId, vaultId, StringComparison.Ordinal))
                {
                    filtered.Add(session);
                }
            }

            return filtered;
        }

        public IPtySession? GetSession(string sessionId) =>
            _sessions.TryGetValue(sessionId, out FakePtySession? session) ? session : null;

        public Task<IPtySession> CreateSessionAsync(
            string vaultId,
            string workingDirectory,
            string? shellOrCommand,
            string? label,
            int columns,
            int rows,
            IReadOnlyDictionary<string, string>? environmentOverrides,
            CancellationToken cancellationToken = default)
        {
            FakePtySession session = AddRunningSession($"pty_{Guid.NewGuid():N}", vaultId, workingDirectory);
            return Task.FromResult<IPtySession>(session);
        }

        public Task<bool> TerminateSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            if (_sessions.TryGetValue(sessionId, out FakePtySession? session))
            {
                session.MarkExited(0);
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePtySession(string sessionId, string vaultId, string workingDirectory) : IPtySession
    {
        public string SessionId { get; } = sessionId;
        public string VaultId { get; } = vaultId;
        public string Label => "omp";
        public string WorkingDirectory { get; } = workingDirectory;
        public int Columns { get; private set; } = 120;
        public int Rows { get; private set; } = 36;
        public bool IsRunning { get; private set; } = true;
        public int? ExitCode { get; private set; }
        public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;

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

        public void MarkExited(int code)
        {
            IsRunning = false;
            ExitCode = code;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
