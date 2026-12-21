using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Parley.Cli;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;
using Parley.Pty;
using Parley.Server;
using Parley.Server.Models;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

public sealed class ParleyDaemonIntegrationTests : IAsyncLifetime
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
    public async Task AuthAndOriginBoundary_EnforcesBearerAndObsidianOrigin()
    {
        // 1. Missing token -> 401 Unauthorized
        using (HttpRequestMessage missingTokenReq = new(HttpMethod.Get, "/v1/health"))
        using (var missingTokenResp = await httpClient.SendAsync(missingTokenReq))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missingTokenResp.StatusCode);
        }

        // 2. Wrong token -> 401 Unauthorized
        using (HttpRequestMessage wrongTokenReq = new(HttpMethod.Get, "/v1/health"))
        {
            wrongTokenReq.Headers.Authorization = new("Bearer", "wrong_token_value");
            using var wrongTokenResp = await httpClient.SendAsync(wrongTokenReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongTokenResp.StatusCode);
        }

        // 3. Disallowed browser Origin -> 403 Forbidden (even with valid bearer token)
        using (HttpRequestMessage evilOriginReq = new(HttpMethod.Get, "/v1/health"))
        {
            evilOriginReq.Headers.Authorization = new("Bearer", server.BearerToken);
            evilOriginReq.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            using var evilOriginResp = await httpClient.SendAsync(evilOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilOriginResp.StatusCode);
        }

        // 4. Allowed Obsidian Origin + valid bearer -> 200 OK
        using (HttpRequestMessage obsidianReq = new(HttpMethod.Get, "/v1/health"))
        {
            obsidianReq.Headers.Authorization = new("Bearer", server.BearerToken);
            obsidianReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var obsidianResp = await httpClient.SendAsync(obsidianReq);
            Assert.Equal(HttpStatusCode.OK, obsidianResp.StatusCode);

            await using var body = await obsidianResp.Content.ReadAsStreamAsync();
            var health = await JsonSerializer.DeserializeAsync(
                body,
                ParleyJsonContext.Default.HealthResponse);
            Assert.NotNull(health);
            Assert.Equal(1, health.ProtocolVersion);
            Assert.Equal(Environment.ProcessId, health.Pid);
        }

        // 5. Runtime lockfile exists while running and matches server info
        var runtimeJsonPath = ParleyPaths.GetRuntimeLockPath(appDataRoot);
        Assert.True(File.Exists(runtimeJsonPath));
        var runtimeText = await File.ReadAllTextAsync(runtimeJsonPath);
        var runtimeInfo = JsonSerializer.Deserialize(runtimeText, ParleyJsonContext.Default.RuntimeLockInfo);
        Assert.NotNull(runtimeInfo);
        Assert.Equal(server.Port, runtimeInfo.Port);
        Assert.Equal(server.BearerToken, runtimeInfo.Token);
    }

    [Fact]
    public async Task WebSocketEventStream_SubProtocolAuth_ReceivesHelloLiveEventsAndReplay()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Architecture\n\nThe lease expires after 30 seconds.\n");

        using ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{server.BearerToken}");

        Uri wsUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(wsUri, cts.Token);

        Assert.Equal("parley.v1", ws.SubProtocol);

        var hello = await ReceiveNextWsEnvelopeAsync(ws, cts.Token);
        Assert.Equal("hello", hello.Event);
        Assert.Equal(vault.VaultId, hello.VaultId);

        // Create thread -> expect thread.created over WS
        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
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

        var createdEvt = await ReceiveUntilEventAsync(ws, "thread.created", cts.Token);
        Assert.Equal(created.Thread.Id, createdEvt.ThreadId);
        Assert.Equal("notes.md", createdEvt.FilePath);
        Assert.True(createdEvt.Seq >= 1);

        // Add suggestion -> expect suggestion.added over WS
        _ = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/suggestions",
            new()
            {
                AuthorName = "omp",
                ReplacementText = "The lease expires after 30 seconds of monotonic silence.",
                Body = "Clarify clock source."
            },
            ParleyJsonContext.Compact.AddSuggestionRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var suggestionEvt = await ReceiveUntilEventAsync(ws, "suggestion.added", cts.Token);
        Assert.Equal(created.Thread.Id, suggestionEvt.ThreadId);
        Assert.True(suggestionEvt.Seq > createdEvt.Seq);

        // Reconnect with ?since_seq=<createdEvt.Seq> -> receives hello + replayed suggestion.added
        using ClientWebSocket replayWs = new();
        replayWs.Options.AddSubProtocol("parley.v1");
        replayWs.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri replayUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&since_seq={createdEvt.Seq}");
        await replayWs.ConnectAsync(replayUri, cts.Token);

        var replayHello = await ReceiveNextWsEnvelopeAsync(replayWs, cts.Token);
        Assert.Equal("hello", replayHello.Event);

        var replayed = await ReceiveUntilEventAsync(replayWs, "suggestion.added", cts.Token);
        Assert.Equal(suggestionEvt.Seq, replayed.Seq);
        Assert.Equal(created.Thread.Id, replayed.ThreadId);
    }

    [Fact]
    public async Task EndToEndOrcaReviewLoop_CliBatchAndThreadVerbs_PreservesZeroVaultMutationUntilAccept()
    {
        var specRelPath = "specs/distributed-lock.md";
        var specFullPath = Path.Combine(vaultRoot, "specs", "distributed-lock.md");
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
        var vault = await RegisterVaultViaRestAsync();

        // 2. Create 2 draft threads on the .md file
        var thread1 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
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

        var thread2 = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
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
        var fakeSession = ptyManager.AddRunningSession("pty_test01", vault.VaultId, vaultRoot);

        // 3. Create batch targeting the running PTY session
        var batch = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new()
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
            AppDataRoot = appDataRoot,
            WorkingDirectory = vaultRoot,
            AllowAutoSpawnDaemon = false
        };

        // 4. Run `parley batch get <batch_id>` via CliRunner
        var (batchExit, batchOut, batchErr) = await RunCliAsync(
            ["batch", "get", batch.BatchId],
            cliOptions);
        Assert.Equal(0, batchExit);
        Assert.Equal(string.Empty, batchErr);
        Assert.Contains($"BATCH {batch.BatchId}", batchOut, StringComparison.Ordinal);
        Assert.Contains(thread1.Thread.Id, batchOut, StringComparison.Ordinal);
        Assert.Contains(thread2.Thread.Id, batchOut, StringComparison.Ordinal);
        Assert.Contains("The lease expires after 30 seconds without heartbeat.", batchOut, StringComparison.Ordinal);

        // 5. Run `parley thread reply` on thread 1 & `parley thread suggest` on thread 2
        var (replyExit, _, replyErr) = await RunCliAsync(
            [
                "thread", "reply", thread1.Thread.Id,
                "--body", "30s with 10s heartbeat is standard when paired with local monotonic deadline checks.",
                "--author", "omp"
            ],
            cliOptions);
        Assert.Equal(0, replyExit);
        Assert.Equal(string.Empty, replyErr);

        const string suggestedReplacement = "Retries use full-jitter exponential backoff starting at 100ms (max 5s).";
        var (suggestExit, suggestJsonOut, suggestErr) = await RunCliAsync(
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

        var suggestedThread = JsonSerializer.Deserialize(
            suggestJsonOut,
            ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.NotNull(suggestedThread);
        Assert.NotNull(suggestedThread.Thread.Suggestion);
        Assert.Equal(SuggestionStatus.Pending, suggestedThread.Thread.Suggestion.Status);

        // 6. Verify .md file on disk is STILL completely untouched (Zero Implicit File Mutation invariant!)
        var diskBeforeAccept = await File.ReadAllTextAsync(specFullPath);
        Assert.Equal(originalMarkdown, diskBeforeAccept);

        // Default storage mode keeps sidecars confined to the vault's .parley/ folder.
        var sidecarFiles = Directory.GetFiles(vaultRoot, "*.threads.json", SearchOption.AllDirectories);
        Assert.NotEmpty(sidecarFiles);
        Assert.All(sidecarFiles, file =>
            Assert.Contains(Path.DirectorySeparatorChar + ".parley" + Path.DirectorySeparatorChar, file));

        // 7. Accept suggestion via REST -> verify .md file on disk updated cleanly
        var suggestionId = suggestedThread.Thread.Suggestion.Id;
        var acceptedThread = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{thread2.Thread.Id}/suggestions/{suggestionId}/decision",
            new()
            {
                Action = "accept",
                AlreadyAppliedInEditor = false
            },
            ParleyJsonContext.Compact.SuggestionDecisionRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.NotNull(acceptedThread.Thread.Suggestion);
        Assert.Equal(SuggestionStatus.Accepted, acceptedThread.Thread.Suggestion.Status);

        var diskAfterAccept = await File.ReadAllTextAsync(specFullPath);
        Assert.Contains(suggestedReplacement, diskAfterAccept, StringComparison.Ordinal);
        Assert.DoesNotContain("Retries use fixed 100ms intervals.", diskAfterAccept, StringComparison.Ordinal);
        Assert.Contains("The lease expires after 30 seconds without heartbeat.", diskAfterAccept, StringComparison.Ordinal);

        // 8. Guardrail: agents can never resolve user-created threads.
        var agentResolveBytes = JsonSerializer.SerializeToUtf8Bytes(
            new() { Resolved = true, AuthorRole = AuthorRole.Agent },
            ParleyJsonContext.Compact.ResolveThreadRequest);
        using HttpRequestMessage agentResolveReq = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/threads/{thread2.Thread.Id}/resolve")
        {
            Content = new ByteArrayContent(agentResolveBytes)
        };
        agentResolveReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        agentResolveReq.Headers.Authorization = new("Bearer", server.BearerToken);
        agentResolveReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var agentResolveResp = await httpClient.SendAsync(agentResolveReq);
        Assert.Equal(HttpStatusCode.BadRequest, agentResolveResp.StatusCode);

        // 9. Agents CAN resolve threads they created themselves (via the CLI verb).
        var agentThread = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = specRelPath,
                Quote = "Clients renew every 10s.",
                Body = "Question: what is the retry budget under contention?",
                AuthorRole = AuthorRole.Agent,
                AuthorName = "omp",
                PendingState = PendingState.Idle
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var (agentResolveExit, _, agentResolveErr) = await RunCliAsync(
            ["thread", "resolve", agentThread.Thread.Id, "--body", "Answered in thread."],
            cliOptions);
        Assert.Equal(0, agentResolveExit);
        Assert.Equal(string.Empty, agentResolveErr);

        // 10. Resolve user-created thread via REST (user role), then verify `parley thread list`
        var resolvedThread = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{thread2.Thread.Id}/resolve",
            new()
            {
                Resolved = true,
                AuthorRole = AuthorRole.User,
                ClosingBody = "Suggestion accepted."
            },
            ParleyJsonContext.Compact.ResolveThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.Equal(ThreadStatus.Resolved, resolvedThread.Thread.Status);

        var (listExit, listOut, listErr) = await RunCliAsync(
            ["thread", "list", "--file", specRelPath, "--status", "open"],
            cliOptions);
        Assert.Equal(0, listExit);
        Assert.Equal(string.Empty, listErr);
        Assert.Contains(thread1.Thread.Id, listOut, StringComparison.Ordinal);
        Assert.DoesNotContain(thread2.Thread.Id, listOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadAddAndTag_ViaCli_SetReplaceAndClearTags()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        CliEnvironmentOptions cliOptions = new()
        {
            AppDataRoot = appDataRoot,
            WorkingDirectory = vaultRoot,
            AllowAutoSpawnDaemon = false
        };

        var (addExit, addOut, addErr) = await RunCliAsync(
            [
                "thread", "add", "--file", "notes.md",
                "--quote", "The lease expires after 30 seconds.",
                "--body", "Tighten wording.",
                "--tags", " Bug ,needs review,bug",
                "--json"
            ],
            cliOptions);
        Assert.Equal(0, addExit);
        Assert.Equal(string.Empty, addErr);

        var created = JsonSerializer.Deserialize(addOut, ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.NotNull(created);
        Assert.Equal(new[] { "bug", "needsreview" }, created!.Thread.Tags);

        var (tagExit, tagOut, tagErr) = await RunCliAsync(
            ["thread", "tag", created.Thread.Id, "--tags", "Docs,urgent", "--json"],
            cliOptions);
        Assert.Equal(0, tagExit);
        Assert.Equal(string.Empty, tagErr);

        var tagged = JsonSerializer.Deserialize(tagOut, ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.NotNull(tagged);
        Assert.Equal(created.Thread.Id, tagged!.Thread.Id);
        Assert.Equal(new[] { "docs", "urgent" }, tagged.Thread.Tags);

        var (clearExit, clearOut, clearErr) = await RunCliAsync(
            ["thread", "tag", created.Thread.Id, "--tags", "", "--json"],
            cliOptions);
        Assert.Equal(0, clearExit);
        Assert.Equal(string.Empty, clearErr);

        var cleared = JsonSerializer.Deserialize(clearOut, ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.NotNull(cleared);
        Assert.Empty(cleared!.Thread.Tags);
    }

    [Fact]
    public async Task DeleteThread_RemovesLastThreadSidecar_EmitsEventAnd404sWhenAbsent()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        using ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri wsUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(wsUri, cts.Token);

        var hello = await ReceiveNextWsEnvelopeAsync(ws, cts.Token);
        Assert.Equal("hello", hello.Event);

        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        _ = await ReceiveUntilEventAsync(ws, "thread.created", cts.Token);

        // Deleting the only thread must remove the entire .threads.json sidecar.
        using (HttpRequestMessage delReq = new(HttpMethod.Delete, $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}"))
        {
            delReq.Headers.Authorization = new("Bearer", server.BearerToken);
            delReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var delResp = await httpClient.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

            var body = await delResp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Sidecars live in the vault's .parley/ folder by default; deleting the last thread must remove it.
        Assert.Empty(Directory.GetFiles(vaultRoot, "*.threads.json", SearchOption.AllDirectories));

        var deletedEvt = await ReceiveUntilEventAsync(ws, "thread.deleted", cts.Token);
        Assert.Equal(created.Thread.Id, deletedEvt.ThreadId);
        Assert.Equal("notes.md", deletedEvt.FilePath);

        // Deleting again -> 404 thread_not_found
        using (HttpRequestMessage del2Req = new(HttpMethod.Delete, $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}"))
        {
            del2Req.Headers.Authorization = new("Bearer", server.BearerToken);
            del2Req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var del2Resp = await httpClient.SendAsync(del2Req);
            Assert.Equal(HttpStatusCode.NotFound, del2Resp.StatusCode);

            var body2 = await del2Resp.Content.ReadAsStringAsync();
            using var doc2 = JsonDocument.Parse(body2);
            Assert.Equal("thread_not_found", doc2.RootElement.GetProperty("code").GetString());
        }

        // Same operation through the CLI verb: parley thread delete <id> --json
        var second = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Second draft."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var cliOptions = new CliEnvironmentOptions
        {
            AppDataRoot = appDataRoot,
            WorkingDirectory = vaultRoot,
            DaemonUrl = server.BaseUri.ToString(),
            DaemonToken = server.BearerToken,
            AllowAutoSpawnDaemon = false
        };

        var (delExit, delOut, delErr) = await RunCliAsync(
            ["thread", "delete", second.Thread.Id, "--json"],
            cliOptions);

        Assert.Equal(0, delExit);
        Assert.Equal(string.Empty, delErr);
        Assert.Contains("{\"ok\":true}", delOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DraftComment_PutEditsBody_DeleteRemovesDraftOrWholeDraftPendingThread()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "drafts.md");
        await File.WriteAllTextAsync(mdPath, "# Drafts\n\nFirst anchored line.\nSecond anchored line.\n");

        var a = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new() { FilePath = "drafts.md", Quote = "First anchored line.", Body = "A original." },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var b = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new() { FilePath = "drafts.md", Quote = "Second anchored line.", Body = "B original." },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var aMsgId = a.Thread.Messages[0].Id;

        // PUT the draft body -> 200 with the updated ThreadSummaryDto.
        using (HttpRequestMessage putReq = new(HttpMethod.Put, $"/v1/vaults/{vault.VaultId}/threads/{a.Thread.Id}/comments/{aMsgId}"))
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new() { Body = "A edited." },
                ParleyJsonContext.Compact.UpdateCommentRequest);

            putReq.Content = new ByteArrayContent(payload);
            putReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            putReq.Headers.Authorization = new("Bearer", server.BearerToken);
            putReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var putResp = await httpClient.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

            var putBody = await putResp.Content.ReadAsStringAsync();
            var putSummary = JsonSerializer.Deserialize(putBody, ParleyJsonContext.Default.ThreadSummaryDto);
            Assert.NotNull(putSummary);
            Assert.Equal("A edited.", putSummary!.Thread.Messages[0].Body);
        }

        // Verify the edit through the existing GET thread path.
        using (HttpRequestMessage getReq = new(HttpMethod.Get, $"/v1/vaults/{vault.VaultId}/threads/{a.Thread.Id}"))
        {
            getReq.Headers.Authorization = new("Bearer", server.BearerToken);
            getReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var getResp = await httpClient.SendAsync(getReq);
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

            var getBody = await getResp.Content.ReadAsStringAsync();
            var getSummary = JsonSerializer.Deserialize(getBody, ParleyJsonContext.Default.ThreadSummaryDto);
            Assert.NotNull(getSummary);
            Assert.Equal("A edited.", getSummary!.Thread.Messages[0].Body);
        }

        // Thread B: add a second draft, delete the first -> 204, thread keeps the survivor.
        var bSecond = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{b.Thread.Id}/comments",
            new() { Body = "B second." },
            ParleyJsonContext.Compact.AddCommentRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.Equal(2, bSecond.Thread.Messages.Count);

        using (HttpRequestMessage delReq = new(HttpMethod.Delete, $"/v1/vaults/{vault.VaultId}/threads/{b.Thread.Id}/comments/{b.Thread.Messages[0].Id}"))
        {
            delReq.Headers.Authorization = new("Bearer", server.BearerToken);
            delReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var delResp = await httpClient.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        }

        using (HttpRequestMessage getBReq = new(HttpMethod.Get, $"/v1/vaults/{vault.VaultId}/threads/{b.Thread.Id}"))
        {
            getBReq.Headers.Authorization = new("Bearer", server.BearerToken);
            getBReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var getBResp = await httpClient.SendAsync(getBReq);
            Assert.Equal(HttpStatusCode.OK, getBResp.StatusCode);

            var bBody = await getBResp.Content.ReadAsStringAsync();
            var bSummary = JsonSerializer.Deserialize(bBody, ParleyJsonContext.Default.ThreadSummaryDto);
            Assert.NotNull(bSummary);
            Assert.Single(bSummary!.Thread.Messages);
            Assert.Equal("B second.", bSummary.Thread.Messages[0].Body);
        }

        // Delete B's last draft while its pending_state is draft -> 204, then thread access is 404.
        using (HttpRequestMessage delLastReq = new(HttpMethod.Delete, $"/v1/vaults/{vault.VaultId}/threads/{b.Thread.Id}/comments/{bSecond.Thread.Messages[1].Id}"))
        {
            delLastReq.Headers.Authorization = new("Bearer", server.BearerToken);
            delLastReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var delLastResp = await httpClient.SendAsync(delLastReq);
            Assert.Equal(HttpStatusCode.NoContent, delLastResp.StatusCode);
        }

        using (HttpRequestMessage getGoneReq = new(HttpMethod.Get, $"/v1/vaults/{vault.VaultId}/threads/{b.Thread.Id}"))
        {
            getGoneReq.Headers.Authorization = new("Bearer", server.BearerToken);
            getGoneReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var getGoneResp = await httpClient.SendAsync(getGoneReq);
            Assert.Equal(HttpStatusCode.NotFound, getGoneResp.StatusCode);

            // The GET thread route reports a thread-scoped 404 with the standardized
            // "thread_not_found" code (slice 3, §9.2 item 3).
            var goneBody = await getGoneResp.Content.ReadAsStringAsync();
            using var goneDoc = JsonDocument.Parse(goneBody);
            Assert.Equal("thread_not_found", goneDoc.RootElement.GetProperty("code").GetString());
        }

        // Sidecar survives with only thread A.
        using (HttpRequestMessage getFileReq = new(HttpMethod.Get, $"/v1/vaults/{vault.VaultId}/files/drafts.md"))
        {
            getFileReq.Headers.Authorization = new("Bearer", server.BearerToken);
            getFileReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

            using var getFileResp = await httpClient.SendAsync(getFileReq);
            Assert.Equal(HttpStatusCode.OK, getFileResp.StatusCode);

            var fileBody = await getFileResp.Content.ReadAsStringAsync();
            var fileDoc = JsonSerializer.Deserialize(fileBody, ParleyJsonContext.Default.FileThreadsDocument);
            Assert.NotNull(fileDoc);
            Assert.Single(fileDoc!.Threads);
            Assert.Equal(a.Thread.Id, fileDoc.Threads[0].Id);
        }
    }

    [Fact]
    public async Task SetThreadUnread_FlipsUnreadFlagAndEmitsThreadUpdated()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        using ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri wsUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(wsUri, cts.Token);

        var hello = await ReceiveNextWsEnvelopeAsync(ws, cts.Token);
        Assert.Equal("hello", hello.Event);

        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.False(created.Thread.Unread);
        _ = await ReceiveUntilEventAsync(ws, "thread.created", cts.Token);

        var markedUnread = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/read",
            new() { Unread = true },
            ParleyJsonContext.Compact.SetThreadUnreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.True(markedUnread.Thread.Unread);

        var firstUpdate = await ReceiveUntilEventAsync(ws, "thread.updated", cts.Token);
        Assert.Equal(created.Thread.Id, firstUpdate.ThreadId);

        var markedRead = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/read",
            new() { Unread = false },
            ParleyJsonContext.Compact.SetThreadUnreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.False(markedRead.Thread.Unread);

        var secondUpdate = await ReceiveUntilEventAsync(ws, "thread.updated", cts.Token);
        Assert.Equal(created.Thread.Id, secondUpdate.ThreadId);
        Assert.True(secondUpdate.Seq > firstUpdate.Seq);
    }

    [Fact]
    public async Task ThreadTags_CreateNormalises_ReplaceViaPostTags_AndUnknownThreadReturns404()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording.",
                Tags = [" Urgent ", "URGENT", "needs review", "", "review"]
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.Equal(["urgent", "needsreview", "review"], created.Thread.Tags);

        var replaced = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/tags",
            new() { Tags = ["Follow Up", "followup", "done"] },
            ParleyJsonContext.Compact.SetThreadTagsRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.Equal(["followup", "done"], replaced.Thread.Tags);
        Assert.Equal(created.Thread.Messages, replaced.Thread.Messages);

        var unknownBytes = JsonSerializer.SerializeToUtf8Bytes(
            new SetThreadTagsRequest { Tags = ["x"] },
            ParleyJsonContext.Compact.SetThreadTagsRequest);
        using (HttpRequestMessage req = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/threads/thr_missing/tags")
        {
            Content = new ByteArrayContent(unknownBytes)
        })
        {
            req.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            req.Headers.Authorization = new("Bearer", server.BearerToken);
            req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var resp = await httpClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
    }

    [Fact]
    public async Task VaultFileWatcher_DiskEditOutsideObsidian_ReconcilesAnchorsAndEmitsEvent()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");

        const string originalContent = "# Title\nThe lease expires after 30 seconds.\nThird line.\n";
        await File.WriteAllTextAsync(mdPath, originalContent);

        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var attachedAnchor = Assert.IsType<MarkdownTextAnchor>(created.Thread.Anchor);
        Assert.Equal(2, attachedAnchor.StartLine);

        using ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri wsUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        await ws.ConnectAsync(wsUri, cts.Token);

        var hello = await ReceiveNextWsEnvelopeAsync(ws, cts.Token);
        Assert.Equal("hello", hello.Event);

        // Prepend 3 lines directly on disk (e.g. git pull) — outside Obsidian's reconcile loop.
        await File.WriteAllTextAsync(mdPath, "A\nB\nC\n" + originalContent);

        var reconciledEvt = await ReceiveUntilEventAsync(ws, "anchors.reconciled", cts.Token);
        Assert.Equal("notes.md", reconciledEvt.FilePath);

        // GET /files/... must reflect the shifted anchor (line 2 -> line 5).
        using HttpRequestMessage getReq = new(HttpMethod.Get, $"/v1/vaults/{vault.VaultId}/files/notes.md");
        getReq.Headers.Authorization = new("Bearer", server.BearerToken);
        getReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var getResp = await httpClient.SendAsync(getReq, cts.Token);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        await using var getBody = await getResp.Content.ReadAsStreamAsync(cts.Token);
        var doc = (await JsonSerializer.DeserializeAsync(
            getBody,
            ParleyJsonContext.Default.FileThreadsDocument,
            cts.Token))!;

        var stored = doc.Threads.FirstOrDefault(t => string.Equals(t.Id, created.Thread.Id, StringComparison.Ordinal));
        Assert.NotNull(stored);
        var shiftedAnchor = Assert.IsType<MarkdownTextAnchor>(stored!.Anchor);
        Assert.Equal(5, shiftedAnchor.StartLine);
    }

    [Fact]
    public async Task CreateThread_NoBodyOrBlankBody_ReturnsEmptyIdleThread_AndCommentAddsDraft()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        // Omitted body -> 2xx, zero messages, pending_state "idle", status "open".
        var empty = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.Empty(empty.Thread.Messages);
        Assert.Equal(PendingState.Idle, empty.Thread.PendingState);
        Assert.Equal(ThreadStatus.Open, empty.Thread.Status);

        // Whitespace-only body -> same empty idle thread.
        var blank = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "notes.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "   "
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.Empty(blank.Thread.Messages);
        Assert.Equal(PendingState.Idle, blank.Thread.PendingState);
        Assert.Equal(ThreadStatus.Open, blank.Thread.Status);

        // POST a comment on the empty thread -> draft message appears.
        var withDraft = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads/{empty.Thread.Id}/comments",
            new()
            {
                Body = "First composed message."
            },
            ParleyJsonContext.Compact.AddCommentRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        Assert.Single(withDraft.Thread.Messages);
        Assert.Equal("First composed message.", withDraft.Thread.Messages[0].Body);
        Assert.Equal(PendingState.Draft, withDraft.Thread.PendingState);
        Assert.Equal(DeliveryState.Draft, withDraft.Thread.Messages[0].DeliveryState);
    }

    [Fact]
    public async Task UnsendThread_Route_RevertsPendingThread_AndRejectsNonPendingAndUnknown()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "unsend.md");
        await File.WriteAllTextAsync(mdPath, "# Unsend\n\nThe lease expires after 30 seconds.\n");

        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "unsend.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        // Batch it (no target session needed) -> pending_agent with a sent message.
        _ = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new() { ThreadIds = [created.Thread.Id] },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        // POST unsend (no body) -> 200 with the thread back in draft.
        using HttpRequestMessage unsendReq = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/unsend");
        unsendReq.Headers.Authorization = new("Bearer", server.BearerToken);
        unsendReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var unsendResp = await httpClient.SendAsync(unsendReq);
        Assert.Equal(HttpStatusCode.OK, unsendResp.StatusCode);

        var unsendBody = await unsendResp.Content.ReadAsStringAsync();
        var unsent = JsonSerializer.Deserialize(unsendBody, ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.NotNull(unsent);
        Assert.Equal(PendingState.Draft, unsent!.Thread.PendingState);
        Assert.Null(unsent.Thread.ActiveBatchId);
        Assert.All(unsent.Thread.Messages, m => Assert.Equal(DeliveryState.Draft, m.DeliveryState));

        // Second unsend -> 409 not_pending (the thread is a draft now).
        using HttpRequestMessage againReq = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}/unsend");
        againReq.Headers.Authorization = new("Bearer", server.BearerToken);
        againReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var againResp = await httpClient.SendAsync(againReq);
        Assert.Equal(HttpStatusCode.Conflict, againResp.StatusCode);

        var againBody = await againResp.Content.ReadAsStringAsync();
        using var againDoc = JsonDocument.Parse(againBody);
        Assert.Equal("not_pending", againDoc.RootElement.GetProperty("code").GetString());

        // Unknown thread -> 404 thread_not_found.
        using HttpRequestMessage missingReq = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/threads/thr_missing01/unsend");
        missingReq.Headers.Authorization = new("Bearer", server.BearerToken);
        missingReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
        using var missingResp = await httpClient.SendAsync(missingReq);
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

        var missingBody = await missingResp.Content.ReadAsStringAsync();
        using var missingDoc = JsonDocument.Parse(missingBody);
        Assert.Equal("thread_not_found", missingDoc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PtySessionExit_AutoRevertsPendingThreadsOfBatchesTargetingThatSession()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "exit.md");
        await File.WriteAllTextAsync(mdPath, "# Exit\n\nThe lease expires after 30 seconds.\n");

        var created = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/threads",
            new()
            {
                FilePath = "exit.md",
                Quote = "The lease expires after 30 seconds.",
                Body = "Tighten wording."
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);

        var fakeSession = ptyManager.AddRunningSession("pty_exiting", vault.VaultId, vaultRoot);

        _ = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new()
            {
                ThreadIds = [created.Thread.Id],
                TargetPtySessionId = fakeSession.SessionId
            },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        // The session dies -> the daemon's exit hook reverts the pending thread.
        ptyManager.SimulateSessionExit("pty_exiting");

        // The hook runs fire-and-forget: poll until the revert lands.
        ThreadSummaryDto? reverted = null;
        using CancellationTokenSource pollCts = new(TimeSpan.FromSeconds(10));

        while (!pollCts.IsCancellationRequested)
        {
            using HttpRequestMessage getReq = new(HttpMethod.Get, $"/v1/vaults/{vault.VaultId}/threads/{created.Thread.Id}");
            getReq.Headers.Authorization = new("Bearer", server.BearerToken);
            getReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var getResp = await httpClient.SendAsync(getReq, pollCts.Token);
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

            var body = await getResp.Content.ReadAsStringAsync();
            var summary = JsonSerializer.Deserialize(body, ParleyJsonContext.Default.ThreadSummaryDto);
            Assert.NotNull(summary);

            if (summary!.Thread.PendingState == PendingState.Draft)
            {
                reverted = summary;
                break;
            }

            await Task.Delay(50, pollCts.Token);
        }

        Assert.NotNull(reverted);
        Assert.Null(reverted!.Thread.ActiveBatchId);
        Assert.All(reverted.Thread.Messages, m => Assert.Equal(DeliveryState.Draft, m.DeliveryState));
    }

    [Fact]
    public async Task VaultRegister_SweepsPendingThreadsWhoseTargetSessionIsNotRunning()
    {
        // Pre-seed a pending thread whose batch targeted a session from a previous
        // daemon lifetime; the fresh daemon's fake manager knows no such session.
        var seeded = await server.WorkspaceService.RegisterVaultAsync(new() { VaultPath = vaultRoot, ObsidianAppId = "app_1" });
        var mdPath = Path.Combine(vaultRoot, "orphan.md");
        await File.WriteAllTextAsync(mdPath, "# Orphan\n\nThe lease expires after 30 seconds.\n");

        var created = await server.WorkspaceService.CreateThreadAsync(seeded.VaultId, new()
        {
            FilePath = "orphan.md",
            Quote = "The lease expires after 30 seconds.",
            Body = "Tighten wording."
        });

        _ = await server.WorkspaceService.CreateBatchAsync(seeded.VaultId, new()
        {
            ThreadIds = [created.Thread.Id],
            TargetPtySessionId = "pty_ghost"
        });

        // The plugin re-registers the vault over REST; the register handler awaits
        // the orphan sweep, so the revert is visible as soon as it returns.
        var entry = await RegisterVaultViaRestAsync();
        Assert.Equal(seeded.VaultId, entry.VaultId);

        var summary = await server.WorkspaceService.GetThreadByIdAsync(seeded.VaultId, created.Thread.Id);
        Assert.NotNull(summary);
        Assert.Equal(PendingState.Draft, summary!.Thread.PendingState);
        Assert.Null(summary.Thread.ActiveBatchId);
        Assert.All(summary.Thread.Messages, m => Assert.Equal(DeliveryState.Draft, m.DeliveryState));
    }

    [Fact]
    public async Task VaultRegister_KeepsPendingThreadsWhoseTargetSessionIsStillRunning()
    {
        var seeded = await server.WorkspaceService.RegisterVaultAsync(new() { VaultPath = vaultRoot, ObsidianAppId = "app_1" });
        var mdPath = Path.Combine(vaultRoot, "live.md");
        await File.WriteAllTextAsync(mdPath, "# Live\n\nThe lease expires after 30 seconds.\n");

        var created = await server.WorkspaceService.CreateThreadAsync(seeded.VaultId, new()
        {
            FilePath = "live.md",
            Quote = "The lease expires after 30 seconds.",
            Body = "Tighten wording."
        });

        _ = await server.WorkspaceService.CreateBatchAsync(seeded.VaultId, new()
        {
            ThreadIds = [created.Thread.Id],
            TargetPtySessionId = "pty_live01"
        });

        // A running session owns the batch target: the sweep must leave it alone.
        ptyManager.AddRunningSession("pty_live01", seeded.VaultId, vaultRoot);
        _ = await RegisterVaultViaRestAsync();

        var summary = await server.WorkspaceService.GetThreadByIdAsync(seeded.VaultId, created.Thread.Id);
        Assert.NotNull(summary);
        Assert.Equal(PendingState.PendingAgent, summary!.Thread.PendingState);
        Assert.NotNull(summary.Thread.ActiveBatchId);
    }

    private Task<VaultRegistrationEntry> RegisterVaultViaRestAsync() =>
        PostAuthedAsync(
            "/v1/vaults/register",
            new() { VaultPath = vaultRoot },
            ParleyJsonContext.Compact.RegisterVaultRequest,
            ParleyJsonContext.Default.VaultRegistrationEntry);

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

    private static async Task<DomainEventEnvelope> ReceiveUntilEventAsync(
        ClientWebSocket ws,
        string expectedEventName,
        CancellationToken ct)
    {
        for (var i = 0; i < 16; i++)
        {
            var env = await ReceiveNextWsEnvelopeAsync(ws, ct);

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
        var chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                var res = await ws.ReceiveAsync(chunk.AsMemory(), ct);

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

            var env = JsonSerializer.Deserialize(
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

    [Fact]
    public async Task RequestBodyLimits_CapOrdinaryRoutes_AndRaiseBufferRoutes()
    {
        var vault = await RegisterVaultViaRestAsync();

        // A 3 MiB body far exceeds the 2 MiB server default: ordinary routes must
        // reject it with 413 (SEC-7).
        var oversizedBody = new string('x', 3 * 1024 * 1024);
        var oversizedBytes = JsonSerializer.SerializeToUtf8Bytes(
            new CreateThreadRequest { FilePath = "big.md", Quote = "q", Body = oversizedBody },
            ParleyJsonContext.Compact.CreateThreadRequest);
        using (HttpRequestMessage bigReq = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/threads")
        {
            Content = new ByteArrayContent(oversizedBytes)
        })
        {
            bigReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            bigReq.Headers.Authorization = new("Bearer", server.BearerToken);
            bigReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var bigResp = await httpClient.SendAsync(bigReq);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
            var bigBody = await bigResp.Content.ReadAsStringAsync();
            using var bigDoc = JsonDocument.Parse(bigBody);
            Assert.Equal("body_too_large", bigDoc.RootElement.GetProperty("code").GetString());
            Assert.Equal("request body too large", bigDoc.RootElement.GetProperty("error").GetString());
        }

        // The reconcile route carries full document_text and raises the ceiling to
        // 16 MiB: the same 3 MiB body is accepted (200 via the empty-doc path).
        var reconcileBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ReconcileBufferRequest { FilePath = "big.md", DocumentText = oversizedBody },
            ParleyJsonContext.Default.ReconcileBufferRequest);
        using (HttpRequestMessage reconcileReq = new(HttpMethod.Post, $"/v1/vaults/{vault.VaultId}/anchors/reconcile")
        {
            Content = new ByteArrayContent(reconcileBytes)
        })
        {
            reconcileReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            reconcileReq.Headers.Authorization = new("Bearer", server.BearerToken);
            reconcileReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var reconcileResp = await httpClient.SendAsync(reconcileReq);
            Assert.Equal(HttpStatusCode.OK, reconcileResp.StatusCode);
        }
    }

    [Fact]
    public async Task UntypedDirectoryNotFound_ReturnsSanitizedBodyWithoutPaths()
    {
        // A second server wired to the REAL PtyManager: spawning into a missing
        // working directory throws a raw DirectoryNotFoundException, which must be
        // sanitized — no absolute paths, generic message + correlation ref (SEC-7).
        var secondAppData = Path.Combine(tempRoot, "appdata2");
        Directory.CreateDirectory(secondAppData);
        ParleyServerOptions secondOptions = new(
            AppDataRoot: secondAppData,
            Port: 0,
            FixedToken: null,
            IdleTimeout: TimeSpan.FromMinutes(10));
        await using var secondServer = ParleyServerApp.Create(secondOptions);
        await secondServer.StartAsync();

        using var secondClient = new HttpClient
        {
            BaseAddress = secondServer.BaseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };

        string secondVaultId;
        var registerBytes = JsonSerializer.SerializeToUtf8Bytes(
            new RegisterVaultRequest { VaultPath = vaultRoot },
            ParleyJsonContext.Compact.RegisterVaultRequest);
        using (HttpRequestMessage registerReq = new(HttpMethod.Post, "/v1/vaults/register")
        {
            Content = new ByteArrayContent(registerBytes)
        })
        {
            registerReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            registerReq.Headers.Authorization = new("Bearer", secondServer.BearerToken);
            registerReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var registerResp = await secondClient.SendAsync(registerReq);
            Assert.Equal(HttpStatusCode.OK, registerResp.StatusCode);
            var registerBody = await registerResp.Content.ReadAsStringAsync();
            using var registerDoc = JsonDocument.Parse(registerBody);
            secondVaultId = registerDoc.RootElement.GetProperty("vault_id").GetString()!;
        }

        var missingDir = Path.Combine("missing_dir", Guid.NewGuid().ToString("N"));
        var ptyBytes = JsonSerializer.SerializeToUtf8Bytes(
            new CreatePtySessionRequest { VaultId = secondVaultId, WorkingDirectory = missingDir });
        using (HttpRequestMessage ptyReq = new(HttpMethod.Post, "/v1/pty/sessions")
        {
            Content = new ByteArrayContent(ptyBytes)
        })
        {
            ptyReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            ptyReq.Headers.Authorization = new("Bearer", secondServer.BearerToken);
            ptyReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var ptyResp = await secondClient.SendAsync(ptyReq);
            Assert.Equal(HttpStatusCode.NotFound, ptyResp.StatusCode);

            var body = await ptyResp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var error = doc.RootElement.GetProperty("error").GetString();
            var code = doc.RootElement.GetProperty("code").GetString();

            Assert.Equal("not_found", code);
            Assert.Matches("^not found \\(ref [0-9a-f]{8}\\)$", error);
            Assert.DoesNotContain(missingDir, body, StringComparison.Ordinal);
            Assert.DoesNotContain(vaultRoot, body, StringComparison.Ordinal);
            Assert.DoesNotContain("does not exist", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task VaultScopedSkills_AutoInstallStatusRemoveAndReinstall()
    {
        var skillAppData = Path.Combine(tempRoot, "appdata_skills");
        var skillVaultRoot = Path.Combine(tempRoot, "vault_skills");
        Directory.CreateDirectory(skillAppData);
        Directory.CreateDirectory(Path.Combine(skillVaultRoot, ".obsidian"));

        ParleyServerOptions skillOptions = new(
            AppDataRoot: skillAppData,
            Port: 0,
            FixedToken: null,
            IdleTimeout: TimeSpan.FromMinutes(10),
            AutoInstallSkills: true);
        await using var skillServer = ParleyServerApp.Create(skillOptions, ptyManager: new FakePtyManager());
        await skillServer.StartAsync();

        using var skillClient = new HttpClient
        {
            BaseAddress = skillServer.BaseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };

        // 1. Registering the vault auto-installs <vault>/.agents/skills/parley/SKILL.md.
        var registeredVaultId = await RegisterSkillVaultAsync();
        var expectedSkillPath = Path.Combine(skillVaultRoot, ".agents", "skills", "parley", "SKILL.md");
        Assert.True(File.Exists(expectedSkillPath));

        async Task<string> RegisterSkillVaultAsync()
        {
            var registerBytes = JsonSerializer.SerializeToUtf8Bytes(
                new RegisterVaultRequest { VaultPath = skillVaultRoot },
                ParleyJsonContext.Compact.RegisterVaultRequest);
            using HttpRequestMessage registerReq = new(HttpMethod.Post, "/v1/vaults/register")
            {
                Content = new ByteArrayContent(registerBytes)
            };
            registerReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            registerReq.Headers.Authorization = new("Bearer", skillServer.BearerToken);
            registerReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var registerResp = await skillClient.SendAsync(registerReq);
            Assert.Equal(HttpStatusCode.OK, registerResp.StatusCode);
            var registerBody = await registerResp.Content.ReadAsStringAsync();
            using var registerDoc = JsonDocument.Parse(registerBody);
            return registerDoc.RootElement.GetProperty("vault_id").GetString()!;
        }

        // 2. GET status reports 1 target installed & up-to-date.
        using (HttpRequestMessage statusReq = new(HttpMethod.Get, $"/v1/vaults/{registeredVaultId}/skills/status"))
        {
            statusReq.Headers.Authorization = new("Bearer", skillServer.BearerToken);
            statusReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var statusResp = await skillClient.SendAsync(statusReq);
            Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
            var status = JsonSerializer.Deserialize(
                await statusResp.Content.ReadAsStringAsync(),
                ParleyJsonContext.Default.SkillInstallStatusDto);
            Assert.NotNull(status);
            var target = Assert.Single(status!.Targets);
            Assert.Equal("agents", target.Agent);
            Assert.Equal(Path.GetFullPath(expectedSkillPath), target.Path);
            Assert.True(target.Installed);
            Assert.True(target.UpToDate);
        }

        // 3. DELETE removes it and reports installed: false.
        using (HttpRequestMessage deleteReq = new(HttpMethod.Delete, $"/v1/vaults/{registeredVaultId}/skills"))
        {
            deleteReq.Headers.Authorization = new("Bearer", skillServer.BearerToken);
            deleteReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var deleteResp = await skillClient.SendAsync(deleteReq);
            Assert.Equal(HttpStatusCode.OK, deleteResp.StatusCode);
            var status = JsonSerializer.Deserialize(
                await deleteResp.Content.ReadAsStringAsync(),
                ParleyJsonContext.Default.SkillInstallStatusDto);
            Assert.NotNull(status);
            var target = Assert.Single(status!.Targets);
            Assert.False(target.Installed);
            Assert.False(File.Exists(expectedSkillPath));
        }

        // 4. Registration preserves a custom skill, but explicit installation replaces it.
        const string customSkill = "# My custom Parley skill";
        Directory.CreateDirectory(Path.GetDirectoryName(expectedSkillPath)!);
        await File.WriteAllTextAsync(expectedSkillPath, customSkill);
        await RegisterSkillVaultAsync();
        Assert.Equal(customSkill, await File.ReadAllTextAsync(expectedSkillPath));
        using (HttpRequestMessage installReq = new(HttpMethod.Post, $"/v1/vaults/{registeredVaultId}/skills/install"))
        {
            installReq.Headers.Authorization = new("Bearer", skillServer.BearerToken);
            installReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var installResp = await skillClient.SendAsync(installReq);
            Assert.Equal(HttpStatusCode.OK, installResp.StatusCode);
            var status = JsonSerializer.Deserialize(
                await installResp.Content.ReadAsStringAsync(),
                ParleyJsonContext.Default.SkillInstallStatusDto);
            Assert.NotNull(status);
            var target = Assert.Single(status!.Targets);
            Assert.True(target.Installed);
            Assert.True(target.UpToDate);
            Assert.Contains($"<!-- skill-version: {status.BinaryVersion} -->", await File.ReadAllTextAsync(expectedSkillPath), StringComparison.Ordinal);
        }

        // 5. Unknown vault returns 404.
        using (HttpRequestMessage missingReq = new(HttpMethod.Get, "/v1/vaults/v_nonexistent/skills/status"))
        {
            missingReq.Headers.Authorization = new("Bearer", skillServer.BearerToken);
            missingReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var missingResp = await skillClient.SendAsync(missingReq);
            Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
        }
    }

    [Fact]
    public async Task EventsWebSocket_ClientUiQueryParam_TracksUiClientCount_KeepingTotalSemantics()
    {
        var vault = await RegisterVaultViaRestAsync();

        // Monitor-style connection (no client param): total WS count goes up, UI count stays 0.
        using ClientWebSocket monitorWs = new();
        monitorWs.Options.AddSubProtocol("parley.v1");
        monitorWs.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        Uri monitorUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");
        await monitorWs.ConnectAsync(monitorUri, cts.Token);
        var monitorHello = await ReceiveNextWsEnvelopeAsync(monitorWs, cts.Token);
        Assert.Equal("hello", monitorHello.Event);
        Assert.Equal(1, server.EventHub.ActiveWebSocketCount);
        Assert.Equal(0, server.EventHub.UiClientCount);

        // Plugin-style UI connection: UI count goes up, total counts both.
        using ClientWebSocket uiWs = new();
        uiWs.Options.AddSubProtocol("parley.v1");
        uiWs.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri uiUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&client=ui");
        await uiWs.ConnectAsync(uiUri, cts.Token);
        var uiHello = await ReceiveNextWsEnvelopeAsync(uiWs, cts.Token);
        Assert.Equal("hello", uiHello.Event);
        Assert.Equal(2, server.EventHub.ActiveWebSocketCount);
        Assert.Equal(1, server.EventHub.UiClientCount);

        // Closing the UI connection decrements the UI count; the total follows once it closes.
        await uiWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await WaitUntilAsync(() => server.EventHub.UiClientCount == 0, cts.Token);
        await WaitUntilAsync(() => server.EventHub.ActiveWebSocketCount == 1, cts.Token);

        await monitorWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await WaitUntilAsync(() => server.EventHub.ActiveWebSocketCount == 0, cts.Token);
    }

    [Fact]
    public async Task EventsWebSocket_LifecycleQueryParam_UpdatesMode_OnlyFromUiConnections()
    {
        var vault = await RegisterVaultViaRestAsync();
        Assert.Equal(Lifecycle.Persistent, server.LifecycleState.Mode);

        // A non-UI connection carrying lifecycle must not change the mode (MCP monitor shape).
        using ClientWebSocket monitorWs = new();
        monitorWs.Options.AddSubProtocol("parley.v1");
        monitorWs.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        Uri monitorUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&lifecycle=kill");
        await monitorWs.ConnectAsync(monitorUri, cts.Token);
        _ = await ReceiveNextWsEnvelopeAsync(monitorWs, cts.Token);
        Assert.Equal(Lifecycle.Persistent, server.LifecycleState.Mode);
        await monitorWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await WaitUntilAsync(() => server.EventHub.ActiveWebSocketCount == 0, cts.Token);

        // A UI connection with lifecycle=drain updates the mode.
        using ClientWebSocket uiWs = new();
        uiWs.Options.AddSubProtocol("parley.v1");
        uiWs.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri drainUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&client=ui&lifecycle=drain");
        await uiWs.ConnectAsync(drainUri, cts.Token);
        _ = await ReceiveNextWsEnvelopeAsync(uiWs, cts.Token);
        Assert.Equal(Lifecycle.Drain, server.LifecycleState.Mode);

        // Last UI connection wins.
        using ClientWebSocket uiWs2 = new();
        uiWs2.Options.AddSubProtocol("parley.v1");
        uiWs2.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri killUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&client=ui&lifecycle=kill");
        await uiWs2.ConnectAsync(killUri, cts.Token);
        _ = await ReceiveNextWsEnvelopeAsync(uiWs2, cts.Token);
        Assert.Equal(Lifecycle.Kill, server.LifecycleState.Mode);

        // An invalid lifecycle value is rejected before upgrade and leaves the mode alone.
        using ClientWebSocket badWs = new();
        badWs.Options.AddSubProtocol("parley.v1");
        badWs.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri badUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}&client=ui&lifecycle=bogus");
        await Assert.ThrowsAsync<WebSocketException>(() => badWs.ConnectAsync(badUri, cts.Token));
        Assert.Equal(Lifecycle.Kill, server.LifecycleState.Mode);
    }

    [Fact]
    public async Task KillLifecycle_StopsAfterIdleTimeout_EvenWithPendingAgentThreads()
    {
        await using ParleyServerApp killServer = CreateLifecycleTestServer(Lifecycle.Kill, TimeSpan.FromSeconds(2));
        await killServer.StartAsync();
        await CreatePendingAgentThreadOnServerAsync(killServer, "kill-pending.md");

        // The 30s caller deadline is a safety net: if the task returns well before it,
        // the idle monitor stopped the app (kill ignores pending work, fires at the 2s timeout).
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        Stopwatch sw = Stopwatch.StartNew();
        await killServer.RunUntilStoppedAsync(cts.Token);
        sw.Stop();

        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(15),
            $"Expected idle stop well before the 30s caller deadline; took {sw.Elapsed.TotalSeconds:F1}s.");
    }

    [Fact]
    public async Task DrainLifecycle_DoesNotStopWhilePendingAgentWorkExists()
    {
        await using ParleyServerApp drainServer = CreateLifecycleTestServer(Lifecycle.Drain, TimeSpan.FromSeconds(2));
        await drainServer.StartAsync();
        await CreatePendingAgentThreadOnServerAsync(drainServer, "drain-pending.md");

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        Task runTask = drainServer.RunUntilStoppedAsync(cts.Token);

        // Idle timeout is 2s, but drain must hold the daemon alive while a pending_agent
        // thread exists; the 10-minute hard cap is far beyond this window.
        var finishedEarly = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(8))) == runTask;
        Assert.False(finishedEarly, "Drain mode stopped despite pending agent work.");

        cts.Cancel();
        await runTask;
    }

    private ParleyServerApp CreateLifecycleTestServer(Lifecycle lifecycle, TimeSpan idleTimeout)
    {
        var lifecycleAppData = Path.Combine(tempRoot, $"appdata_{lifecycle.ToString().ToLowerInvariant()}");
        Directory.CreateDirectory(lifecycleAppData);
        ParleyServerOptions options = new(
            AppDataRoot: lifecycleAppData,
            Port: 0,
            FixedToken: null,
            IdleTimeout: idleTimeout,
            LifecycleMode: lifecycle);
        return ParleyServerApp.Create(options, ptyManager: new FakePtyManager());
    }

    private async Task CreatePendingAgentThreadOnServerAsync(ParleyServerApp targetServer, string fileName)
    {
        using HttpClient client = new()
        {
            BaseAddress = targetServer.BaseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };

        var registerBytes = JsonSerializer.SerializeToUtf8Bytes(
            new RegisterVaultRequest { VaultPath = vaultRoot },
            ParleyJsonContext.Compact.RegisterVaultRequest);
        string vaultId;
        using (HttpRequestMessage registerReq = new(HttpMethod.Post, "/v1/vaults/register")
        {
            Content = new ByteArrayContent(registerBytes)
        })
        {
            registerReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            registerReq.Headers.Authorization = new("Bearer", targetServer.BearerToken);
            registerReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var registerResp = await client.SendAsync(registerReq);
            var registerBody = await registerResp.Content.ReadAsStringAsync();
            Assert.True(registerResp.IsSuccessStatusCode, registerBody);
            using var registerDoc = JsonDocument.Parse(registerBody);
            vaultId = registerDoc.RootElement.GetProperty("vault_id").GetString()!;
        }

        var mdPath = Path.Combine(vaultRoot, fileName);
        await File.WriteAllTextAsync(mdPath, "# Pending\n\nWork in flight.\n");

        var threadBytes = JsonSerializer.SerializeToUtf8Bytes(
            new CreateThreadRequest
            {
                FilePath = fileName,
                Quote = "Work in flight.",
                Body = "The agent is still working on this.",
                AuthorRole = AuthorRole.User,
                AuthorName = "reviewer",
                PendingState = PendingState.PendingAgent
            },
            ParleyJsonContext.Compact.CreateThreadRequest);
        using (HttpRequestMessage threadReq = new(HttpMethod.Post, $"/v1/vaults/{vaultId}/threads")
        {
            Content = new ByteArrayContent(threadBytes)
        })
        {
            threadReq.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            threadReq.Headers.Authorization = new("Bearer", targetServer.BearerToken);
            threadReq.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");
            using var threadResp = await client.SendAsync(threadReq);
            var threadBody = await threadResp.Content.ReadAsStringAsync();
            Assert.True(threadResp.IsSuccessStatusCode, threadBody);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            while (!condition())
            {
                await Task.Delay(50, linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Assert.Fail("WaitUntilAsync timed out after 10s: the condition never became true.");
        }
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
                SessionStateChanged?.Invoke(session);

                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }

        /// <summary>Marks a session exited and raises SessionStateChanged, like a real PTY child death.</summary>
        public void SimulateSessionExit(string sessionId)
        {
            if (!sessions.TryGetValue(sessionId, out var session))
            {
                throw new InvalidOperationException($"Fake PTY session '{sessionId}' was not registered.");
            }

            session.MarkExited(0);
            SessionStateChanged?.Invoke(session);
        }

        public event Action<IPtySession>? SessionStateChanged;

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
