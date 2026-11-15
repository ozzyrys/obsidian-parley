using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Parley.Cli;
using Parley.Cli.Mcp;
using Parley.Core.Models;
using Parley.Core.Serialization;
using Parley.Pty;
using Parley.Server;
using Parley.Server.Models;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

public sealed class ParleyMcpIntegrationTests : IAsyncLifetime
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
    public async Task ListTools_ReturnsAllTenParleyTools()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                var tools = await mcpClient.ListToolsAsync(cancellationToken: cts.Token);
                HashSet<string> names = [.. tools.Select(static t => t.Name)];

                string[] expectedTools =
                [
                    "get_review_batch",
                    "list_threads",
                    "get_thread",
                    "reply_thread",
                    "suggest_edit",
                    "create_thread",
                    "resolve_thread",
                    "ask_question",
                    "request_review",
                    "wait_for_batch"
                ];

                foreach (var expected in expectedTools)
                {
                    Assert.Contains(expected, names);
                }

                Assert.Equal(10, names.Count);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task ListTools_SchemasExposePinnedSnakeCaseParameterKeys()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                var tools = await mcpClient.ListToolsAsync(cancellationToken: cts.Token);

                // The wire contract is pinned by [AIParameterName] on ParleyMcpTools — C# parameter names must
                // never leak into the schema. Any drift here breaks MCP clients, so assert exact key sets.
                Dictionary<string, string[]> expectedKeys = new()
                {
                    ["get_review_batch"] = ["batch_id", "context_lines"],
                    ["list_threads"] = ["file", "status", "pending_only"],
                    ["get_thread"] = ["thread_id", "context_lines"],
                    ["reply_thread"] = ["thread_id", "body", "author_name"],
                    ["suggest_edit"] = ["thread_id", "replacement_text", "rationale", "author_name"],
                    ["create_thread"] = ["file_path", "body", "quote", "prefix", "suffix", "line_hint", "elements", "region", "suggested_replacement", "author_name"],
                    ["resolve_thread"] = ["thread_id", "resolved", "closing_body", "author_name"],
                    ["ask_question"] = ["body", "thread_id", "file_path", "quote", "prefix", "suffix", "line_hint", "author_name"],
                    ["request_review"] = ["items", "author_name"],
                    ["wait_for_batch"] = ["headless_only", "context_lines"]
                };

                foreach (var tool in tools)
                {
                    var properties = tool.JsonSchema.GetProperty("properties");
                    HashSet<string> actualKeys = [.. properties.EnumerateObject().Select(static p => p.Name)];

                    Assert.True(
                        expectedKeys.TryGetValue(tool.Name, out var expected),
                        $"No pinned key set registered for tool '{tool.Name}' — add one before changing its parameters.");
                    Assert.Equal(new HashSet<string>(expected), actualKeys);
                }
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task GetReviewBatchTool_ReturnsManifestJson()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        var thread = await PostAuthedAsync(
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

        var manifest = await PostAuthedAsync(
            $"/v1/vaults/{vault.VaultId}/batches",
            new() { ThreadIds = [thread.Thread.Id], AutoSubmit = false },
            ParleyJsonContext.Compact.CreateBatchRequest,
            ParleyJsonContext.Default.ReviewBatchManifest);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                Dictionary<string, object?> args = new() { ["batch_id"] = manifest.BatchId };
                var result = await mcpClient.CallToolAsync("get_review_batch", args, cancellationToken: cts.Token);

                // IsError is bool? in the MCP SDK: null (not false) on success.
                Assert.False(result.IsError == true);

                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var parsed = JsonSerializer.Deserialize(block.Text, ParleyJsonContext.Default.ReviewBatchManifest);
                Assert.NotNull(parsed);
                Assert.Equal(manifest.BatchId, parsed!.BatchId);
                Assert.Single(parsed.Items);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task AskQuestion_BlocksUntilUserReplyThenReturnsAnswered()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence = "The lease expires after 30 seconds.";
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\n" + sentence + "\n");

        using ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("Origin", "app://obsidian.md");
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{server.BearerToken}");
        Uri wsUri = new($"ws://127.0.0.1:{server.Port}/v1/events?vault_id={Uri.EscapeDataString(vault.VaultId)}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ws.ConnectAsync(wsUri, cts.Token);

        var hello = await ReceiveNextWsEnvelopeAsync(ws, cts.Token);
        Assert.Equal("hello", hello.Event);

        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                Dictionary<string, object?> args = new()
                {
                    ["body"] = "Which clock source?",
                    ["file_path"] = "notes.md",
                    ["quote"] = sentence
                };

                var askTask = mcpClient.CallToolAsync("ask_question", args, cancellationToken: cts.Token).AsTask();

                var askedEvt = await ReceiveUntilEventAsync(ws, "thread.question_asked", cts.Token);
                Assert.NotNull(askedEvt.ThreadId);

                var qa = askedEvt.Payload?.Deserialize(ParleyJsonContext.Default.QuestionAskedPayload);
                Assert.NotNull(qa);
                Assert.Equal(askedEvt.ThreadId, qa!.ThreadId);
                Assert.Contains("Which clock source?", qa.Preview, StringComparison.Ordinal);

                await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads/{askedEvt.ThreadId}/comments",
                    new()
                    {
                        Body = "Use monotonic.",
                        AuthorRole = AuthorRole.User,
                        AuthorName = "alice",
                        PendingState = PendingState.Idle
                    },
                    ParleyJsonContext.Compact.AddCommentRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);

                var result = await askTask;
                // IsError is bool? in the MCP SDK: null (not false) on success.
                Assert.False(result.IsError == true);

                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var outcome = JsonSerializer.Deserialize(block.Text, ParleyMcpJsonContext.Default.AskQuestionResultDto);
                Assert.NotNull(outcome);
                Assert.Equal("answered", outcome!.Status);
                Assert.Equal("Use monotonic.", outcome.UserReply);
                Assert.Equal(askedEvt.ThreadId, outcome.ThreadId);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task RequestReview_BlocksUntilAllItemsDecided()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence1 = "The lease expires after 30 seconds.";
        const string sentence2 = "Retries use fixed 100ms intervals.";
        const string replacement1 = "The lease expires after 45 seconds.";
        const string replacement2 = "Retries use full-jitter exponential backoff.";

        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\n" + sentence1 + "\n" + sentence2 + "\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                List<RequestReviewItemInput> items =
                [
                    new() { FilePath = "notes.md", Quote = sentence1, ReplacementText = replacement1, Rationale = "tweak 1" },
                    new() { FilePath = "notes.md", Quote = sentence2, ReplacementText = replacement2, Rationale = "tweak 2" }
                ];

                Dictionary<string, object?> args = new() { ["items"] = items };
                var reviewTask = mcpClient.CallToolAsync("request_review", args, cancellationToken: cts.Token).AsTask();

                // Poll until both suggestion threads are visible via REST.
                ThreadSummaryDto? threadA = null;
                ThreadSummaryDto? threadB = null;

                for (var attempt = 0; ; attempt++)
                {
                    var threads = await GetFileThreadsAsync(vault.VaultId, "notes.md", cts.Token);
                    var withSuggestion = threads.Where(static t => t.Thread.Suggestion is not null).ToList();

                    if (withSuggestion.Count >= 2)
                    {
                        threadA = withSuggestion.First(
                            static t => string.Equals(t.Thread.Suggestion!.ReplacementText, replacement1, StringComparison.Ordinal));
                        threadB = withSuggestion.First(
                            static t => string.Equals(t.Thread.Suggestion!.ReplacementText, replacement2, StringComparison.Ordinal));
                        break;
                    }

                    Assert.True(attempt < 150, "request_review did not create both suggestion threads within 15s.");
                    await Task.Delay(100, cts.Token);
                }

                var accepted = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads/{threadA!.Thread.Id}/suggestions/{threadA.Thread.Suggestion!.Id}/decision",
                    new() { Action = "accept", AlreadyAppliedInEditor = false },
                    ParleyJsonContext.Compact.SuggestionDecisionRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);
                Assert.Equal(SuggestionStatus.Accepted, accepted.Thread.Suggestion?.Status);

                var rejected = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads/{threadB!.Thread.Id}/suggestions/{threadB.Thread.Suggestion!.Id}/decision",
                    new() { Action = "reject", AlreadyAppliedInEditor = false },
                    ParleyJsonContext.Compact.SuggestionDecisionRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);
                Assert.Equal(SuggestionStatus.Rejected, rejected.Thread.Suggestion?.Status);

                var result = await reviewTask;
                // IsError is bool? in the MCP SDK: null (not false) on success.
                Assert.False(result.IsError == true);

                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var outcome = JsonSerializer.Deserialize(block.Text, ParleyMcpJsonContext.Default.RequestReviewResultDto);
                Assert.NotNull(outcome);
                Assert.Equal(1, outcome!.Accepted);
                Assert.Equal(1, outcome.Rejected);

                var itemOutcomes = outcome.Items.Select(static i => i.Outcome).ToList();
                Assert.Single(itemOutcomes, static o => string.Equals(o, "accepted", StringComparison.Ordinal));
                Assert.Single(itemOutcomes, static o => string.Equals(o, "rejected", StringComparison.Ordinal));
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task WaitForBatch_ReturnsManifestOnHeadlessDispatch()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence = "The lease expires after 30 seconds.";
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\n" + sentence + "\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                Dictionary<string, object?> args = new();
                var waitTask = mcpClient.CallToolAsync("wait_for_batch", args, cancellationToken: cts.Token).AsTask();

                // The tool's generation-aware LatestBatch check closes the window between its
                // connection and subscription, so a single dispatch must be observed no matter
                // when it lands relative to the tool call.
                var thread = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads",
                    new()
                    {
                        FilePath = "notes.md",
                        Quote = sentence,
                        Body = "Draft 1.",
                        AuthorRole = AuthorRole.User,
                        AuthorName = "alice",
                        PendingState = PendingState.Draft
                    },
                    ParleyJsonContext.Compact.CreateThreadRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);

                var manifest = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/batches",
                    new() { ThreadIds = [thread.Thread.Id], AutoSubmit = false },
                    ParleyJsonContext.Compact.CreateBatchRequest,
                    ParleyJsonContext.Default.ReviewBatchManifest);

                var arrived = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(15), cts.Token));
                Assert.True(ReferenceEquals(arrived, waitTask), "wait_for_batch did not observe the headless batch dispatch.");

                var result = await waitTask;
                // IsError is bool? in the MCP SDK: null (not false) on success.
                Assert.False(result.IsError == true);

                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var parsed = JsonSerializer.Deserialize(block.Text, ParleyJsonContext.Default.ReviewBatchManifest);
                Assert.NotNull(parsed);
                Assert.Equal(manifest.BatchId, parsed!.BatchId);
                Assert.Null(parsed.TargetPtySessionId);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task ResourceSubscribe_PushesUpdatedNotificationAndReadReturnsLatest()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence = "The lease expires after 30 seconds.";
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\n" + sentence + "\n");

        TaskCompletionSource<ResourceUpdatedNotificationParams> updatedGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Pin to the latest protocol revision that still carries resources/subscribe (SEP-2575 in 2026-07-28
        // replaced it with subscriptions/listen, which the SDK v2.4.0 client cannot send). The server accepts
        // either; this exercises the legacy subscribe + notifications/resources/updated push path end to end.
        McpClientOptions clientOptions = new()
        {
            ProtocolVersion = "2025-11-25"
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions(), clientOptions);

            await using (mcpClient)
            {
                // Combined subscribe + notification registration in one call (protocol-adaptive).
                await using var subscription = await mcpClient.SubscribeToResourceAsync(
                    ParleyMcpEventMonitor.LatestBatchResourceUri,
                    (@params, _) =>
                    {
                        updatedGate.TrySetResult(@params);
                        return ValueTask.CompletedTask;
                    },
                    cancellationToken: cts.Token);

                var thread = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads",
                    new()
                    {
                        FilePath = "notes.md",
                        Quote = sentence,
                        Body = "Tighten wording.",
                        AuthorRole = AuthorRole.User,
                        AuthorName = "alice",
                        PendingState = PendingState.Draft
                    },
                    ParleyJsonContext.Compact.CreateThreadRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);

                var manifest = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/batches",
                    new() { ThreadIds = [thread.Thread.Id], AutoSubmit = false },
                    ParleyJsonContext.Compact.CreateBatchRequest,
                    ParleyJsonContext.Default.ReviewBatchManifest);

                var notified = await Task.WhenAny(updatedGate.Task, Task.Delay(TimeSpan.FromSeconds(10), cts.Token));
                Assert.True(
                    ReferenceEquals(notified, updatedGate.Task),
                    "Did not receive a resources/updated notification within 10s.");

                var updateParams = await updatedGate.Task;
                Assert.Equal(ParleyMcpEventMonitor.LatestBatchResourceUri, updateParams.Uri);

                var read = await mcpClient.ReadResourceAsync(ParleyMcpEventMonitor.LatestBatchResourceUri, cancellationToken: cts.Token);
                var content = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));

                var payload = JsonSerializer.Deserialize(content.Text, ParleyJsonContext.Default.BatchDispatchedPayload);
                Assert.NotNull(payload);
                Assert.Equal(manifest.BatchId, payload!.BatchId);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task AskQuestion_Cancellation_ReturnsPromptly()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence = "The lease expires after 30 seconds.";
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\n" + sentence + "\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                using var toolCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

                Dictionary<string, object?> args = new()
                {
                    ["body"] = "Still there?",
                    ["file_path"] = "notes.md",
                    ["quote"] = sentence
                };

                var sw = Stopwatch.StartNew();
                var askTask = mcpClient.CallToolAsync("ask_question", args, cancellationToken: toolCts.Token).AsTask();

                // Let the call reach the server (thread created, tool blocking) before cancelling.
                await Task.Delay(300, cts.Token);
                await toolCts.CancelAsync();

                var faulted = false;

                try
                {
                    await askTask;
                }
                catch (OperationCanceledException)
                {
                    faulted = true;
                }
                catch (McpException)
                {
                    faulted = true;
                }

                sw.Stop();
                Assert.True(faulted, "ask_question completed normally instead of faulting on cancellation.");
                Assert.True(
                    sw.Elapsed < TimeSpan.FromSeconds(5),
                    $"Cancellation took too long: {sw.Elapsed.TotalSeconds:F1}s.");
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    private CliEnvironmentOptions CreateCliOptions() => new()
    {
        AppDataRoot = appDataRoot,
        WorkingDirectory = vaultRoot,
        DaemonUrl = server.BaseUri.ToString(),
        DaemonToken = server.BearerToken,
        AllowAutoSpawnDaemon = false
    };

    /// <summary>
    /// Starts the Parley MCP server over in-memory pipes and connects an MCP client to it.
    /// The client performs the initialize handshake inside CreateAsync; the caller must dispose
    /// the returned client and then call <see cref="StopMcpPairAsync"/> in a finally block.
    /// </summary>
    private static async Task<(Task ServerTask, McpClient Client)> StartMcpPairAsync(
        CancellationToken ct,
        CliEnvironmentOptions cliOptions,
        McpClientOptions? clientOptions = null)
    {
        Pipe clientToServer = new(); // client writes -> server reads
        Pipe serverToClient = new(); // server writes -> client reads

        var serverTask = ParleyMcpServer.RunOnStreamsAsync(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            cliOptions,
            null,
            ct);

        StreamClientTransport transport = new(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream());
        var mcpClient = await McpClient.CreateAsync(transport, clientOptions, cancellationToken: ct);

        return (serverTask, mcpClient);
    }

    private static async Task StopMcpPairAsync(CancellationTokenSource cts, Task? serverTask)
    {
        await cts.CancelAsync();

        if (serverTask is null)
        {
            return;
        }

        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Expected when the test token fires or the client connection goes away.
        }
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

    private async Task<IReadOnlyList<ThreadSummaryDto>> GetFileThreadsAsync(string vaultId, string file, CancellationToken ct)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, $"/v1/vaults/{vaultId}/threads?file={Uri.EscapeDataString(file)}");
        req.Headers.Authorization = new("Bearer", server.BearerToken);
        req.Headers.TryAddWithoutValidation("Origin", "app://obsidian.md");

        using var resp = await httpClient.SendAsync(req, ct);
        Assert.True(resp.IsSuccessStatusCode, $"Expected 2xx for GET threads?file={file}, got {(int)resp.StatusCode}");

        await using var body = await resp.Content.ReadAsStreamAsync(ct);
        var threads = await JsonSerializer.DeserializeAsync(body, ParleyJsonContext.Default.IReadOnlyListThreadSummaryDto, ct);
        Assert.NotNull(threads);

        return threads;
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
