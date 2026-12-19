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
using Parley.Core;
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
                    "tag_thread",
                    "ask_question",
                    "request_review",
                    "wait_for_batch"
                ];

                foreach (var expected in expectedTools)
                {
                    Assert.Contains(expected, names);
                }

                Assert.Equal(11, names.Count);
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
                    ["create_thread"] = ["file_path", "body", "quote", "prefix", "suffix", "line_hint", "elements", "region", "suggested_replacement", "author_name", "tags"],
                    ["resolve_thread"] = ["thread_id", "resolved", "closing_body", "author_name"],
                    ["tag_thread"] = ["thread_id", "tags"],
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
    public async Task CreateThread_WithTags_PersistsNormalisedTags()
    {
        var vault = await RegisterVaultViaRestAsync();
        var mdPath = Path.Combine(vaultRoot, "notes.md");
        await File.WriteAllTextAsync(mdPath, "# Notes\n\nThe lease expires after 30 seconds.\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                Dictionary<string, object?> args = new()
                {
                    ["file_path"] = "notes.md",
                    ["body"] = "Tighten wording.",
                    ["quote"] = "The lease expires after 30 seconds.",
                    ["tags"] = new object?[] { " Bug ", "needs review", "bug" }
                };
                var result = await mcpClient.CallToolAsync("create_thread", args, cancellationToken: cts.Token);

                Assert.False(result.IsError == true);

                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var parsed = JsonSerializer.Deserialize(block.Text, ParleyJsonContext.Default.ThreadSummaryDto);
                Assert.NotNull(parsed);
                Assert.Equal(new[] { "bug", "needsreview" }, parsed!.Thread.Tags);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task TagThread_ReplaceSetsTagsAndReturnsUpdatedSummary()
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
                PendingState = PendingState.Draft,
                Tags = new[] { "initial" }
            },
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto);
        Assert.Equal(new[] { "initial" }, thread.Thread.Tags);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                Dictionary<string, object?> args = new()
                {
                    ["thread_id"] = thread.Thread.Id,
                    ["tags"] = new object?[] { " Docs ", "NEEDS-REVIEW", "docs" }
                };
                var result = await mcpClient.CallToolAsync("tag_thread", args, cancellationToken: cts.Token);

                Assert.False(result.IsError == true);

                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var parsed = JsonSerializer.Deserialize(block.Text, ParleyJsonContext.Default.ThreadSummaryDto);
                Assert.NotNull(parsed);
                Assert.Equal(thread.Thread.Id, parsed!.Thread.Id);
                Assert.Equal(new[] { "docs", "needs-review" }, parsed.Thread.Tags);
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

    [Fact]
    public async Task WaitForBatch_SecondCall_BlocksUntilNextDispatch()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence = "The lease expires after 30 seconds.";
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "notes.md"), "# Notes\n\n" + sentence + "\n");
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "notes2.md"), "# Notes 2\n\nRetries use fixed 100ms intervals.\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                // Dispatch the first batch BEFORE the first wait call so the tool's catch-up
                // path (not the live channel) is what delivers it.
                var thread1 = await PostAuthedAsync(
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

                var manifest1 = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/batches",
                    new() { ThreadIds = [thread1.Thread.Id], AutoSubmit = false },
                    ParleyJsonContext.Compact.CreateBatchRequest,
                    ParleyJsonContext.Default.ReviewBatchManifest);

                // Determinism (review P3): wait until the monitor's pump has processed the dispatch
                // (the LatestBatch resource reflects batch1), so the first wait_for_batch call hits
                // the catch-up path with batch1 already in the ring. A null since_seq subscription
                // gets no backlog replay, so without this the monitor must happen to connect before
                // the dispatch lands.
                await WaitUntilLatestBatchResourceAsync(mcpClient, manifest1.BatchId, cts.Token);

                Dictionary<string, object?> args = new();
                var wait1 = mcpClient.CallToolAsync("wait_for_batch", args, cancellationToken: cts.Token).AsTask();
                var arrived1 = await Task.WhenAny(wait1, Task.Delay(TimeSpan.FromSeconds(15), cts.Token));
                Assert.True(ReferenceEquals(arrived1, wait1), "wait_for_batch #1 did not observe the first batch.");

                var result1 = await wait1;
                Assert.False(result1.IsError == true);
                var block1 = Assert.IsType<TextContentBlock>(Assert.Single(result1.Content));
                var parsed1 = JsonSerializer.Deserialize(block1.Text, ParleyJsonContext.Default.ReviewBatchManifest);
                Assert.NotNull(parsed1);
                Assert.Equal(manifest1.BatchId, parsed1!.BatchId);

                // BUG-11: the second call must not re-serve the consumed batch — it must block.
                var wait2 = mcpClient.CallToolAsync("wait_for_batch", args, cancellationToken: cts.Token).AsTask();
                var premature = Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
                var outcome2 = await Task.WhenAny(wait2, premature);
                Assert.True(
                    ReferenceEquals(outcome2, premature),
                    "wait_for_batch #2 re-served the consumed batch instead of blocking.");
                Assert.False(wait2.IsCompleted, "wait_for_batch #2 completed without a new dispatch.");

                // A second dispatch must wake the blocked call and return the NEW batch.
                var thread2 = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads",
                    new()
                    {
                        FilePath = "notes2.md",
                        Quote = "Retries use fixed 100ms intervals.",
                        Body = "Draft 2.",
                        AuthorRole = AuthorRole.User,
                        AuthorName = "alice",
                        PendingState = PendingState.Draft
                    },
                    ParleyJsonContext.Compact.CreateThreadRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);

                var manifest2 = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/batches",
                    new() { ThreadIds = [thread2.Thread.Id], AutoSubmit = false },
                    ParleyJsonContext.Compact.CreateBatchRequest,
                    ParleyJsonContext.Default.ReviewBatchManifest);

                var arrived2 = await Task.WhenAny(wait2, Task.Delay(TimeSpan.FromSeconds(15), cts.Token));
                Assert.True(ReferenceEquals(arrived2, wait2), "wait_for_batch #2 did not observe the second batch.");

                var result2 = await wait2;
                Assert.False(result2.IsError == true);
                var block2 = Assert.IsType<TextContentBlock>(Assert.Single(result2.Content));
                var parsed2 = JsonSerializer.Deserialize(block2.Text, ParleyJsonContext.Default.ReviewBatchManifest);
                Assert.NotNull(parsed2);
                Assert.Equal(manifest2.BatchId, parsed2!.BatchId);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task WaitForBatch_HeadlessBatchSurvivesPtyTargetedDispatch()
    {
        var vault = await RegisterVaultViaRestAsync();
        const string sentence = "The lease expires after 30 seconds.";
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "notes.md"), "# Notes\n\n" + sentence + "\n");
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "notes2.md"), "# Notes 2\n\nRetries use fixed 100ms intervals.\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task? serverTask = null;

        try
        {
            (serverTask, var mcpClient) = await StartMcpPairAsync(cts.Token, CreateCliOptions());

            await using (mcpClient)
            {
                // Headless batch first; the monitor records it in its recent-batch ring.
                var threadHeadless = await PostAuthedAsync(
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

                var manifestHeadless = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/batches",
                    new() { ThreadIds = [threadHeadless.Thread.Id], AutoSubmit = false },
                    ParleyJsonContext.Compact.CreateBatchRequest,
                    ParleyJsonContext.Default.ReviewBatchManifest);

                await WaitUntilLatestBatchResourceAsync(mcpClient, manifestHeadless.BatchId, cts.Token);

                // PTY-targeted batch next. This overwrites LatestBatch (the single-slot MCP
                // resource) but must NOT evict the unconsumed headless batch from the monitor's
                // recent-batch ring (BUG-11 sub-case).
                var threadPty = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/threads",
                    new()
                    {
                        FilePath = "notes2.md",
                        Quote = "Retries use fixed 100ms intervals.",
                        Body = "Draft 2.",
                        AuthorRole = AuthorRole.User,
                        AuthorName = "alice",
                        PendingState = PendingState.Draft
                    },
                    ParleyJsonContext.Compact.CreateThreadRequest,
                    ParleyJsonContext.Default.ThreadSummaryDto);

                // The server validates the target session is running, so register one first.
                ptyManager.AddRunningSession("pty_headless_test", vault.VaultId, vaultRoot);

                var manifestPty = await PostAuthedAsync(
                    $"/v1/vaults/{vault.VaultId}/batches",
                    new() { ThreadIds = [threadPty.Thread.Id], AutoSubmit = false, TargetPtySessionId = "pty_headless_test" },
                    ParleyJsonContext.Compact.CreateBatchRequest,
                    ParleyJsonContext.Default.ReviewBatchManifest);

                await WaitUntilLatestBatchResourceAsync(mcpClient, manifestPty.BatchId, cts.Token);

                // headless_only=true must return the SURVIVING headless batch — not block (the
                // PTY batch is filtered out) and not re-serve anything else.
                Dictionary<string, object?> args = new() { ["headless_only"] = true };
                var waitTask = mcpClient.CallToolAsync("wait_for_batch", args, cancellationToken: cts.Token).AsTask();
                var arrived = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(10), cts.Token));
                Assert.True(ReferenceEquals(arrived, waitTask), "wait_for_batch did not return the surviving headless batch.");

                var result = await waitTask;
                Assert.False(result.IsError == true);
                var block = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
                var parsed = JsonSerializer.Deserialize(block.Text, ParleyJsonContext.Default.ReviewBatchManifest);
                Assert.NotNull(parsed);
                Assert.Equal(manifestHeadless.BatchId, parsed!.BatchId);
            }
        }
        finally
        {
            await StopMcpPairAsync(cts, serverTask);
        }
    }

    [Fact]
    public async Task Monitor_DaemonRestart_InvalidatesStaleUnconsumedBatches()
    {
        // Isolated appDataRoot so this test's daemon restart does not interact with the
        // class-level server (which holds runtime.lock in the shared appDataRoot).
        var restartAppData = Path.Combine(tempRoot, "restart-appdata");
        var restartVault = Path.Combine(tempRoot, "restart-vault");
        Directory.CreateDirectory(restartAppData);
        Directory.CreateDirectory(restartVault);
        Directory.CreateDirectory(Path.Combine(restartVault, ".obsidian"));
        await File.WriteAllTextAsync(
            Path.Combine(restartVault, "notes.md"),
            "# Notes\n\nThe lease expires after 30 seconds.\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        ParleyServerOptions MakeOptions() => new(AppDataRoot: restartAppData, Port: 0, FixedToken: null, IdleTimeout: TimeSpan.FromMinutes(10));

        ParleyServerApp server1 = ParleyServerApp.Create(MakeOptions(), ptyManager: new FakePtyManager());
        await server1.StartAsync();
        var server1Disposed = false;
        ParleyServerApp? server2 = null;

        // No DaemonUrl/DaemonToken: the client must resolve via the lockfile so that
        // RefreshEndpointAsync can re-resolve after the restart.
        CliEnvironmentOptions cliOptions = new()
        {
            AppDataRoot = restartAppData,
            WorkingDirectory = restartVault,
            AllowAutoSpawnDaemon = false
        };

        try
        {
            var vault = await PostJsonToAsync(
                server1.BaseUri, server1.BearerToken, "/v1/vaults/register",
                new() { VaultPath = restartVault },
                ParleyJsonContext.Compact.RegisterVaultRequest,
                ParleyJsonContext.Default.VaultRegistrationEntry,
                cts.Token);

            using var daemonClient = await DaemonClient.ConnectAsync(cliOptions, cts.Token);
            await using var monitor = new ParleyMcpEventMonitor(daemonClient, vault.VaultId);
            monitor.Start();
            await monitor.EnsureConnectedAsync(cts.Token);

            // Incarnation 1: dispatch a headless batch; the monitor records it (unconsumed).
            var thread1 = await PostJsonToAsync(
                server1.BaseUri, server1.BearerToken, $"/v1/vaults/{vault.VaultId}/threads",
                new()
                {
                    FilePath = "notes.md",
                    Quote = "The lease expires after 30 seconds.",
                    Body = "Draft 1.",
                    AuthorRole = AuthorRole.User,
                    AuthorName = "alice",
                    PendingState = PendingState.Draft
                },
                ParleyJsonContext.Compact.CreateThreadRequest,
                ParleyJsonContext.Default.ThreadSummaryDto,
                cts.Token);

            var batch1 = await PostJsonToAsync(
                server1.BaseUri, server1.BearerToken, $"/v1/vaults/{vault.VaultId}/batches",
                new() { ThreadIds = [thread1.Thread.Id], AutoSubmit = false },
                ParleyJsonContext.Compact.CreateBatchRequest,
                ParleyJsonContext.Default.ReviewBatchManifest,
                cts.Token);

            await WaitUntilAsync(
                _ => Task.FromResult(monitor.LatestBatch is { } latest && string.Equals(latest.BatchId, batch1.BatchId, StringComparison.Ordinal)),
                cts.Token);

            // Daemon restart: stop incarnation 1, start incarnation 2 on the same appDataRoot
            // (new port, new token, new instance_id).
            await server1.DisposeAsync();
            server1Disposed = true;

            server2 = ParleyServerApp.Create(MakeOptions(), ptyManager: new FakePtyManager());
            await server2.StartAsync();

            // Incarnation 2: dispatch another headless batch against the new daemon.
            var thread2 = await PostJsonToAsync(
                server2.BaseUri, server2.BearerToken, $"/v1/vaults/{vault.VaultId}/threads",
                new()
                {
                    FilePath = "notes.md",
                    Quote = "The lease expires after 30 seconds.",
                    Body = "Draft 2.",
                    AuthorRole = AuthorRole.User,
                    AuthorName = "alice",
                    PendingState = PendingState.Draft
                },
                ParleyJsonContext.Compact.CreateThreadRequest,
                ParleyJsonContext.Default.ThreadSummaryDto,
                cts.Token);

            var batch2 = await PostJsonToAsync(
                server2.BaseUri, server2.BearerToken, $"/v1/vaults/{vault.VaultId}/batches",
                new() { ThreadIds = [thread2.Thread.Id], AutoSubmit = false },
                ParleyJsonContext.Compact.CreateBatchRequest,
                ParleyJsonContext.Default.ReviewBatchManifest,
                cts.Token);

            // The monitor must recover (RefreshEndpointAsync → new hello with a different
            // instance_id → ring cleared) and record batch2. Waiting for this proves the
            // reconnect completed and the ring was invalidated.
            await WaitUntilAsync(
                _ => Task.FromResult(monitor.LatestBatch is { } latest && string.Equals(latest.BatchId, batch2.BatchId, StringComparison.Ordinal)),
                cts.Token,
                timeoutSeconds: 45);

            // The ring must serve batch2 — NOT the stale unconsumed batch1 from the dead
            // incarnation. (If the ring were not cleared on instance_id change, the older
            // batch1 would be returned first.)
            var consumed = monitor.TryConsumeRecentBatch(headlessOnly: true);
            Assert.NotNull(consumed);
            Assert.Equal(batch2.BatchId, consumed!.BatchId);

            // And the ring is now empty.
            Assert.Null(monitor.TryConsumeRecentBatch(headlessOnly: true));
        }
        finally
        {
            if (!server1Disposed)
            {
                await server1.DisposeAsync();
            }

            if (server2 is not null)
            {
                await server2.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task DaemonClient_DaemonRestart_SwapsEndpointAtomically_NoTornPairs_NoObjectDisposed()
    {
        // Isolated appDataRoot; the class-level server is untouched.
        var swapAppData = Path.Combine(tempRoot, "swap-appdata");
        var swapVault = Path.Combine(tempRoot, "swap-vault");
        Directory.CreateDirectory(swapAppData);
        Directory.CreateDirectory(swapVault);
        Directory.CreateDirectory(Path.Combine(swapVault, ".obsidian"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        ParleyServerOptions MakeOptions() => new(AppDataRoot: swapAppData, Port: 0, FixedToken: null, IdleTimeout: TimeSpan.FromMinutes(10));

        ParleyServerApp serverA = ParleyServerApp.Create(MakeOptions(), ptyManager: new FakePtyManager());
        await serverA.StartAsync();
        var serverADisposed = false;
        ParleyServerApp? serverB = null;

        CliEnvironmentOptions cliOptions = new()
        {
            AppDataRoot = swapAppData,
            WorkingDirectory = swapVault,
            AllowAutoSpawnDaemon = false
        };

        using var daemonClient = await DaemonClient.ConnectAsync(cliOptions, cts.Token);
        var vault = await PostJsonToAsync(
            serverA.BaseUri, serverA.BearerToken, "/v1/vaults/register",
            new() { VaultPath = swapVault },
            ParleyJsonContext.Compact.RegisterVaultRequest,
            ParleyJsonContext.Default.VaultRegistrationEntry,
            cts.Token);
        var vaultId = vault.VaultId;

        var initial = daemonClient.Snapshot;
        Assert.Equal(serverA.BaseUri.ToString().TrimEnd('/'), initial.BaseUri.ToString().TrimEnd('/'));
        Assert.Equal(serverA.BearerToken, initial.BearerToken);
        (string Uri, string Token) expectedA = (initial.BaseUri.ToString().TrimEnd('/'), initial.BearerToken);

        // Drain the event stream: this is the path that calls RefreshEndpointAsync after
        // repeated connection failures (the daemon-restart recovery path).
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var drainTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in daemonClient.StreamEventsAsync(vaultId, initialSinceSeq: null, reconnectOnDisconnect: true, cancellationToken: drainCts.Token))
                {
                    // Discard envelopes; the point is the reconnect/refresh path.
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on test teardown.
            }
        });

        // Concurrent snapshot reader + tool caller (the "in-flight tool call" of §7).
        var observedPairs = new List<(string Uri, string Token)>();
        var objectDisposedFaults = new List<Exception>();
        using var workCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (!workCts.IsCancellationRequested)
                {
                    var snap = daemonClient.Snapshot;
                    lock (observedPairs)
                    {
                        observedPairs.Add((snap.BaseUri.ToString().TrimEnd('/'), snap.BearerToken));
                    }

                    await Task.Delay(5, workCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on teardown.
            }
        });

        var requesterTask = Task.Run(async () =>
        {
            try
            {
                while (!workCts.IsCancellationRequested)
                {
                    try
                    {
                        await daemonClient.ListThreadsAsync(vaultId, null, "all", false, workCts.Token);
                    }
                    catch (ObjectDisposedException ex)
                    {
                        // The BUG-12 defect: in-flight calls aborted by disposing the shared
                        // HttpClient inside RefreshEndpointAsync. Record as a hard failure.
                        lock (objectDisposedFaults)
                        {
                            objectDisposedFaults.Add(ex);
                        }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or ParleyException or IOException)
                    {
                        // Transient network faults while the daemon is down/restarting — tolerated.
                    }

                    await Task.Delay(20, workCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on teardown.
            }
        });

        try
        {
            // Daemon restart: kill A, start B on the same appDataRoot (new port/token/instance).
            await serverA.DisposeAsync();
            serverADisposed = true;

            serverB = ParleyServerApp.Create(MakeOptions(), ptyManager: new FakePtyManager());
            await serverB.StartAsync();
            (string Uri, string Token) expectedB = (serverB.BaseUri.ToString().TrimEnd('/'), serverB.BearerToken);

            // Wait for the pump to refresh the endpoint to serverB.
            await WaitUntilAsync(
                _ => Task.FromResult(string.Equals(daemonClient.Snapshot.BaseUri.ToString().TrimEnd('/'), expectedB.Uri, StringComparison.Ordinal)),
                cts.Token,
                timeoutSeconds: 40);

            // Let the requester run against the new endpoint, then stop the workers.
            await Task.Delay(500, cts.Token);
            await workCts.CancelAsync();
            await AwaitTaskQuietly(readerTask);
            await AwaitTaskQuietly(requesterTask);

            // No ObjectDisposedException may surface from concurrent snapshot reads / calls.
            Assert.Empty(objectDisposedFaults);
            Assert.NotEmpty(observedPairs);

            // Every observed (url, token) pair must be a coherent snapshot — never torn.
            lock (observedPairs)
            {
                foreach (var (uri, token) in observedPairs)
                {
                    Assert.True(
                        (string.Equals(uri, expectedA.Uri, StringComparison.Ordinal) && string.Equals(token, expectedA.Token, StringComparison.Ordinal)) ||
                        (string.Equals(uri, expectedB.Uri, StringComparison.Ordinal) && string.Equals(token, expectedB.Token, StringComparison.Ordinal)),
                        $"Torn (url, token) pair observed: {uri}");
                }
            }

            // Final sanity: the client works against the restarted daemon.
            var threads = await daemonClient.ListThreadsAsync(vaultId, null, "all", false, cts.Token);
            Assert.NotNull(threads);
        }
        finally
        {
            await drainCts.CancelAsync();
            if (!serverADisposed)
            {
                await serverA.DisposeAsync();
            }

            if (serverB is not null)
            {
                await serverB.DisposeAsync();
            }
            await AwaitTaskQuietly(drainTask);
        }
    }

    private static async Task WaitUntilAsync(Func<CancellationToken, Task<bool>> condition, CancellationToken ct, int timeoutSeconds = 15)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (await condition(ct))
            {
                return;
            }

            await Task.Delay(100, ct);
        }

        throw new InvalidOperationException($"Condition not met within {timeoutSeconds}s.");
    }

    private static async Task WaitUntilLatestBatchResourceAsync(McpClient client, string batchId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            var read = await client.ReadResourceAsync(ParleyMcpEventMonitor.LatestBatchResourceUri, cancellationToken: ct);
            var content = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
            var payload = JsonSerializer.Deserialize(content.Text, ParleyJsonContext.Default.BatchDispatchedPayload);
            if (payload is not null && string.Equals(payload.BatchId, batchId, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(100, ct);
        }

        throw new InvalidOperationException($"LatestBatch resource never reported batch '{batchId}' within 15s.");
    }

    private static async Task AwaitTaskQuietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Worker faults are asserted via the recorded lists; teardown must not rethrow.
        }
    }

    private static async Task<TResponse> PostJsonToAsync<TRequest, TResponse>(
        Uri baseUri,
        string token,
        string path,
        TRequest payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestTypeInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct)
    {
        var utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(payload, requestTypeInfo);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(utf8Bytes)
        };
        request.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        request.Headers.Authorization = new("Bearer", token);

        using var http = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(15) };
        using var response = await http.SendAsync(request, ct);
        var rawBody = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.IsSuccessStatusCode, $"Expected 2xx for POST {path}, got {(int)response.StatusCode}: {rawBody}");

        var parsed = JsonSerializer.Deserialize(rawBody, responseTypeInfo);
        Assert.NotNull(parsed);
        return parsed;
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
