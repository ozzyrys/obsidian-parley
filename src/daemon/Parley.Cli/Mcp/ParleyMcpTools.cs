using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Parley.Core;
using Parley.Core.Models;
using Parley.Core.Serialization;

namespace Parley.Cli.Mcp;

public sealed record ParleyMcpSessionContext(
    DaemonClient Client,
    string VaultId,
    ParleyMcpEventMonitor Monitor);

[McpServerToolType]
public sealed class ParleyMcpTools(ParleyMcpSessionContext session)
{
    private sealed class TrackedReviewItem(string threadId, string filePath, string suggestionId, HashSet<string> baselineMessageIds)
    {
        public string ThreadId { get; } = threadId;
        public string FilePath { get; set; } = filePath;
        public string SuggestionId { get; } = suggestionId;
        public HashSet<string> BaselineMessageIds { get; } = baselineMessageIds;
        public RequestReviewItemOutcomeDto? Outcome { get; set; }
    }

    private DaemonClient Client => session.Client;
    private string VaultId => session.VaultId;
    private ParleyMcpEventMonitor Monitor => session.Monitor;

    [McpServerTool(Name = "get_review_batch", ReadOnly = true)]
    [Description("Read all anchored quotes, numbered surrounding line context, conversation history, and any annotated image paths for a dispatched review batch.")]
    public async Task<string> GetReviewBatchAsync(
        [AIParameterName("batch_id"), Description("Batch identifier (e.g. bat_...).")] string batchId,
        [AIParameterName("context_lines"), Description("Surrounding lines of markdown context before and after each anchor (0..200).")] int contextLines = 8,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(batchId))
        {
            throw new McpException("[validation_error] Parameter 'batch_id' is required.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            var clamped = Math.Clamp(contextLines, 0, 200);
            var manifest = await Client.GetBatchAsync(VaultId, batchId, clamped, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(manifest, ParleyJsonContext.Default.ReviewBatchManifest);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "list_threads", ReadOnly = true)]
    [Description("List comment threads in the vault, optionally filtered by vault-relative file path, status (open, resolved, all), or pending agent replies.")]
    public async Task<string> ListThreadsAsync(
        [AIParameterName("file"), Description("Optional vault-relative file path filter.")] string? file = null,
        [AIParameterName("status"), Description("Optional status filter: open, resolved, or all.")] string? status = null,
        [AIParameterName("pending_only"), Description("When true, return only threads awaiting an agent reply.")] bool pendingOnly = false,
        CancellationToken ct = default)
    {
        return await InvokeDaemonAsync(async () =>
        {
            var threads = await Client.ListThreadsAsync(VaultId, file, status, pendingOnly, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(threads, ParleyJsonContext.Default.IReadOnlyListThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "get_thread", ReadOnly = true)]
    [Description("Fetch a single comment thread by ID along with its anchor, conversation messages, suggestion diff, and surrounding line context.")]
    public async Task<string> GetThreadAsync(
        [AIParameterName("thread_id"), Description("Thread identifier (e.g. thr_...).")] string threadId,
        [AIParameterName("context_lines"), Description("Surrounding lines of markdown context before and after the anchor (0..200).")] int contextLines = 12,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new McpException("[validation_error] Parameter 'thread_id' is required.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            var clamped = Math.Clamp(contextLines, 0, 200);
            var thread = await Client.GetThreadAsync(VaultId, threadId, clamped, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(thread, ParleyJsonContext.Default.ThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "reply_thread")]
    [Description("Post an agent reply comment to an existing vault comment thread without modifying the underlying vault file.")]
    public async Task<string> ReplyThreadAsync(
        [AIParameterName("thread_id"), Description("Thread identifier (e.g. thr_...).")] string threadId,
        [AIParameterName("body"), Description("Markdown reply body.")] string body,
        [AIParameterName("author_name"), Description("Agent display name.")] string authorName = "agent",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new McpException("[validation_error] Parameter 'thread_id' is required.");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new McpException("[validation_error] Parameter 'body' must not be empty.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            AddCommentRequest request = new()
            {
                AuthorRole = AuthorRole.Agent,
                AuthorName = string.IsNullOrWhiteSpace(authorName) ? "agent" : authorName,
                Body = body,
                PendingState = PendingState.Idle
            };

            var updated = await Client.AddCommentAsync(VaultId, threadId, request, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "suggest_edit")]
    [Description("Attach an inline replacement suggestion to an existing markdown_text comment thread so the user can review and accept/reject the diff in Obsidian.")]
    public async Task<string> SuggestEditAsync(
        [AIParameterName("thread_id"), Description("Thread identifier (e.g. thr_...).")] string threadId,
        [AIParameterName("replacement_text"), Description("Exact replacement text for the thread's anchored quote span only.")] string replacementText,
        [AIParameterName("rationale"), Description("Optional short rationale message explaining the proposed edit.")] string? rationale = null,
        [AIParameterName("author_name"), Description("Agent display name.")] string authorName = "agent",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new McpException("[validation_error] Parameter 'thread_id' is required.");
        }

        if (replacementText is null)
        {
            throw new McpException("[validation_error] Parameter 'replacement_text' is required.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            AddSuggestionRequest request = new()
            {
                AuthorName = string.IsNullOrWhiteSpace(authorName) ? "agent" : authorName,
                ReplacementText = replacementText,
                Body = rationale
            };

            var updated = await Client.AddSuggestionAsync(VaultId, threadId, request, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "create_thread")]
    [Description("Create a new agent-authored comment thread anchored to a markdown quote, Excalidraw element IDs, image region, or whole file, optionally including an inline edit suggestion.")]
    public async Task<string> CreateThreadAsync(
        [AIParameterName("file_path"), Description("Vault-relative file path.")] string filePath,
        [AIParameterName("body"), Description("Initial comment body.")] string body,
        [AIParameterName("quote"), Description("Exact substring in the markdown file to anchor to.")] string? quote = null,
        [AIParameterName("prefix"), Description("Optional text immediately preceding quote to disambiguate duplicates.")] string? prefix = null,
        [AIParameterName("suffix"), Description("Optional text immediately following quote to disambiguate duplicates.")] string? suffix = null,
        [AIParameterName("line_hint"), Description("Optional 1-based line number hint.")] int? lineHint = null,
        [AIParameterName("elements"), Description("Comma-separated Excalidraw element IDs when anchoring to an .excalidraw.md diagram.")] string? elements = null,
        [AIParameterName("region"), Description("Normalized 'x,y,w,h' coordinates when anchoring to an image region.")] string? region = null,
        [AIParameterName("suggested_replacement"), Description("Optional inline replacement text when anchoring to a markdown quote.")] string? suggestedReplacement = null,
        [AIParameterName("author_name"), Description("Agent display name.")] string authorName = "agent",
        [AIParameterName("tags"), Description("Optional tags to attach to the thread; normalised by the daemon.")] IReadOnlyList<string>? tags = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new McpException("[validation_error] Parameter 'file_path' is required.");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new McpException("[validation_error] Parameter 'body' must not be empty.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            var explicitAnchor = ParseExplicitAnchor(elements, region);

            CreateThreadRequest request = new()
            {
                FilePath = filePath,
                Anchor = explicitAnchor,
                Quote = quote,
                Prefix = prefix,
                Suffix = suffix,
                LineHint = lineHint,
                AuthorRole = AuthorRole.Agent,
                AuthorName = string.IsNullOrWhiteSpace(authorName) ? "agent" : authorName,
                Body = body,
                PendingState = PendingState.Idle,
                SuggestedReplacement = suggestedReplacement,
                Tags = tags ?? Array.Empty<string>()
            };

            var created = await Client.CreateThreadAsync(VaultId, request, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(created, ParleyJsonContext.Default.ThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "resolve_thread")]
    [Description("Resolve or reopen an agent-created comment thread. The daemon rejects resolving threads that were originally created by the user.")]
    public async Task<string> ResolveThreadAsync(
        [AIParameterName("thread_id"), Description("Thread identifier (e.g. thr_...).")] string threadId,
        [AIParameterName("resolved"), Description("True to resolve the thread, false to reopen it.")] bool resolved = true,
        [AIParameterName("closing_body"), Description("Optional closing note appended to the thread.")] string? closingBody = null,
        [AIParameterName("author_name"), Description("Agent display name.")] string authorName = "agent",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new McpException("[validation_error] Parameter 'thread_id' is required.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            ResolveThreadRequest request = new()
            {
                Resolved = resolved,
                AuthorRole = AuthorRole.Agent,
                AuthorName = string.IsNullOrWhiteSpace(authorName) ? "agent" : authorName,
                ClosingBody = closingBody
            };

            var updated = await Client.ResolveThreadAsync(VaultId, threadId, request, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "tag_thread")]
    [Description("Replace the tag set of an existing comment thread. Pass an empty array to clear all tags; the daemon normalises the tags.")]
    public async Task<string> TagThreadAsync(
        [AIParameterName("thread_id"), Description("Thread identifier (e.g. thr_...).")] string threadId,
        [AIParameterName("tags"), Description("New tag set, replacing any existing tags.")] IReadOnlyList<string> tags,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new McpException("[validation_error] Parameter 'thread_id' is required.");
        }

        if (tags is null)
        {
            throw new McpException("[validation_error] Parameter 'tags' is required.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            var updated = await Client.SetThreadTagsAsync(VaultId, threadId, tags, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "ask_question")]
    [Description("Post an agent question on an existing thread or a new anchored passage, notify the user in Obsidian with a clickable toast, and block until the user replies in-thread (or resolves/deletes the thread).")]
    public async Task<string> AskQuestionAsync(
        [AIParameterName("body"), Description("Question text to ask the user.")] string body,
        [AIParameterName("thread_id"), Description("Existing thread ID to append the question to. Provide either thread_id or file_path.")] string? threadId = null,
        [AIParameterName("file_path"), Description("Vault-relative file path when creating a new question thread.")] string? filePath = null,
        [AIParameterName("quote"), Description("Optional exact markdown substring to anchor a new question thread to.")] string? quote = null,
        [AIParameterName("prefix"), Description("Optional text preceding quote to disambiguate duplicates.")] string? prefix = null,
        [AIParameterName("suffix"), Description("Optional text following quote to disambiguate duplicates.")] string? suffix = null,
        [AIParameterName("line_hint"), Description("Optional 1-based line number hint.")] int? lineHint = null,
        [AIParameterName("author_name"), Description("Agent display name.")] string authorName = "agent",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new McpException("[validation_error] Parameter 'body' must not be empty.");
        }

        var hasThreadId = !string.IsNullOrWhiteSpace(threadId);
        var hasFilePath = !string.IsNullOrWhiteSpace(filePath);

        if (!hasThreadId && !hasFilePath)
        {
            throw new McpException("[validation_error] Must provide either 'thread_id' or 'file_path' for 'ask_question'.");
        }

        return await InvokeDaemonAsync(async () =>
        {
            await Monitor.EnsureConnectedAsync(ct).ConfigureAwait(false);
            using var sub = Monitor.SubscribeEvents();

            var resolvedAuthor = string.IsNullOrWhiteSpace(authorName) ? "agent" : authorName;
            ThreadSummaryDto posted;

            if (hasThreadId)
            {
                posted = await Client.AddCommentAsync(
                    VaultId,
                    threadId!,
                    new()
                    {
                        AuthorRole = AuthorRole.Agent,
                        AuthorName = resolvedAuthor,
                        Body = body,
                        PendingState = PendingState.Idle,
                        NotifyUser = true
                    },
                    ct).ConfigureAwait(false);
            }
            else
            {
                posted = await Client.CreateThreadAsync(
                    VaultId,
                    new()
                    {
                        FilePath = filePath!,
                        Quote = quote,
                        Prefix = prefix,
                        Suffix = suffix,
                        LineHint = lineHint,
                        AuthorRole = AuthorRole.Agent,
                        AuthorName = resolvedAuthor,
                        Body = body,
                        PendingState = PendingState.Idle,
                        NotifyUser = true
                    },
                    ct).ConfigureAwait(false);
            }

            var targetThreadId = posted.Thread.Id;
            HashSet<string> questionMsgIds = [.. posted.Thread.Messages.Select(static m => m.Id)];

            var immediateOutcome = await TryInspectQuestionOutcomeAsync(targetThreadId, questionMsgIds, ct).ConfigureAwait(false);

            if (immediateOutcome is not null)
            {
                return JsonSerializer.Serialize(immediateOutcome, ParleyMcpJsonContext.Default.AskQuestionResultDto);
            }

            await foreach (var envelope in sub.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!string.Equals(envelope.ThreadId, targetThreadId, StringComparison.Ordinal) &&
                    !string.Equals(envelope.Event, "file.renamed", StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(envelope.Event, "thread.deleted", StringComparison.Ordinal))
                {
                    AskQuestionResultDto deletedResult = new()
                    {
                        Status = "thread_deleted",
                        ThreadId = targetThreadId,
                        UserReply = null
                    };

                    return JsonSerializer.Serialize(deletedResult, ParleyMcpJsonContext.Default.AskQuestionResultDto);
                }

                var outcome = await TryInspectQuestionOutcomeAsync(targetThreadId, questionMsgIds, ct).ConfigureAwait(false);

                if (outcome is not null)
                {
                    return JsonSerializer.Serialize(outcome, ParleyMcpJsonContext.Default.AskQuestionResultDto);
                }
            }

            throw new OperationCanceledException(ct);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "request_review")]
    [Description("Submit one or more inline edit suggestions and block until the user clicks Accept or Reject (or replies with counter-feedback) on every item in Obsidian.")]
    public async Task<string> RequestReviewAsync(
        [AIParameterName("items"), Description("Non-empty list of inline suggestion items to submit for review.")] IReadOnlyList<RequestReviewItemInput> items,
        [AIParameterName("author_name"), Description("Agent display name.")] string authorName = "agent",
        CancellationToken ct = default)
    {
        if (items is null || items.Count == 0)
        {
            throw new McpException("[validation_error] Parameter 'items' must contain at least one suggestion item.");
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i] ?? throw new McpException($"[validation_error] Item at index {i} must not be null.");

            if (item.ReplacementText is null)
            {
                throw new McpException($"[validation_error] Item at index {i} is missing 'replacement_text'.");
            }

            var hasThread = !string.IsNullOrWhiteSpace(item.ThreadId);
            var hasFileAndQuote = !string.IsNullOrWhiteSpace(item.FilePath) && !string.IsNullOrWhiteSpace(item.Quote);

            if (!hasThread && !hasFileAndQuote)
            {
                throw new McpException($"[validation_error] Item at index {i} must specify either 'thread_id' or both 'file_path' and 'quote'.");
            }
        }

        return await InvokeDaemonAsync(async () =>
        {
            await Monitor.EnsureConnectedAsync(ct).ConfigureAwait(false);
            using var sub = Monitor.SubscribeEvents();

            var resolvedAuthor = string.IsNullOrWhiteSpace(authorName) ? "agent" : authorName;
            List<TrackedReviewItem> tracked = new(items.Count);

            foreach (var item in items)
            {
                ThreadSummaryDto submitted;

                if (!string.IsNullOrWhiteSpace(item.ThreadId))
                {
                    submitted = await Client.AddSuggestionAsync(
                        VaultId,
                        item.ThreadId,
                        new()
                        {
                            AuthorName = resolvedAuthor,
                            ReplacementText = item.ReplacementText!,
                            Body = item.Rationale
                        },
                        ct).ConfigureAwait(false);
                }
                else
                {
                    var body = string.IsNullOrWhiteSpace(item.Rationale) ? "Proposed edit" : item.Rationale;
                    submitted = await Client.CreateThreadAsync(
                        VaultId,
                        new()
                        {
                            FilePath = item.FilePath!,
                            Quote = item.Quote,
                            Prefix = item.Prefix,
                            Suffix = item.Suffix,
                            LineHint = item.LineHint,
                            AuthorRole = AuthorRole.Agent,
                            AuthorName = resolvedAuthor,
                            Body = body,
                            PendingState = PendingState.Idle,
                            SuggestedReplacement = item.ReplacementText
                        },
                        ct).ConfigureAwait(false);
                }

                var suggestionId = submitted.Thread.Suggestion?.Id
                    ?? throw new ParleyException($"Daemon did not attach a suggestion on thread '{submitted.Thread.Id}'.", "missing_suggestion");

                HashSet<string> baselineMessages = [.. submitted.Thread.Messages.Select(static m => m.Id)];
                tracked.Add(new(submitted.Thread.Id, submitted.FilePath, suggestionId, baselineMessages));
            }

            // Immediate check in case any item settled before entering the event loop.
            foreach (var entry in tracked)
            {
                if (entry.Outcome is null)
                {
                    await RefreshTrackedItemAsync(entry, ct).ConfigureAwait(false);
                }
            }

            if (!tracked.All(static t => t.Outcome is not null))
            {
                await foreach (var envelope in sub.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (string.Equals(envelope.Event, "thread.deleted", StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(envelope.ThreadId))
                    {
                        foreach (var entry in tracked)
                        {
                            if (entry.Outcome is null && string.Equals(entry.ThreadId, envelope.ThreadId, StringComparison.Ordinal))
                            {
                                entry.Outcome = new()
                                {
                                    ThreadId = entry.ThreadId,
                                    FilePath = entry.FilePath,
                                    SuggestionId = entry.SuggestionId,
                                    Outcome = "deleted",
                                    UserFeedback = []
                                };
                            }
                        }
                    }
                    else if (envelope.Event is "suggestion.decided" or "thread.updated" or "file.renamed")
                    {
                        foreach (var entry in tracked)
                        {
                            if (entry.Outcome is not null)
                            {
                                continue;
                            }

                            if (!string.Equals(envelope.Event, "file.renamed", StringComparison.Ordinal) &&
                                !string.IsNullOrWhiteSpace(envelope.ThreadId) &&
                                !string.Equals(entry.ThreadId, envelope.ThreadId, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            await RefreshTrackedItemAsync(entry, ct).ConfigureAwait(false);
                        }
                    }

                    if (tracked.All(static t => t.Outcome is not null))
                    {
                        break;
                    }
                }
            }

            if (!tracked.All(static t => t.Outcome is not null))
            {
                throw new OperationCanceledException(ct);
            }

            var outcomes = tracked.Select(static t => t.Outcome!).ToArray();
            var acceptedCount = outcomes.Count(static o => string.Equals(o.Outcome, "accepted", StringComparison.Ordinal));
            var rejectedCount = outcomes.Count(static o => string.Equals(o.Outcome, "rejected", StringComparison.Ordinal));
            var counterCount = outcomes.Count(static o => string.Equals(o.Outcome, "counter_feedback", StringComparison.Ordinal));
            var allFeedback = outcomes.SelectMany(static o => o.UserFeedback).ToArray();

            RequestReviewResultDto result = new()
            {
                Accepted = acceptedCount,
                Rejected = rejectedCount,
                CounterFeedbackCount = counterCount,
                UserFeedback = allFeedback,
                Items = outcomes
            };

            return JsonSerializer.Serialize(result, ParleyMcpJsonContext.Default.RequestReviewResultDto);
        }).ConfigureAwait(false);
    }

    [McpServerTool(Name = "wait_for_batch", ReadOnly = true)]
    [Description("Block on the live vault event stream until the next review batch is dispatched by the user in Obsidian, then return the full batch manifest. Each dispatched batch is returned to at most one waiter; subsequent calls block until the next dispatch.")]
    public async Task<string> WaitForBatchAsync(
        [AIParameterName("headless_only"), Description("When true, ignore batches targeted at a specific terminal PTY session and only return headless batches.")] bool headlessOnly = true,
        [AIParameterName("context_lines"), Description("Surrounding lines of markdown context before and after each anchor (0..200).")] int contextLines = 8,
        CancellationToken ct = default)
    {
        return await InvokeDaemonAsync(async () =>
        {
            var clamped = Math.Clamp(contextLines, 0, 200);
            await Monitor.EnsureConnectedAsync(ct).ConfigureAwait(false);
            using var sub = Monitor.SubscribeEvents();

            // Close the window between EnsureConnectedAsync and SubscribeEvents: a dispatch processed
            // by the pump in that gap never reaches our channel, but it is recorded in the monitor's
            // recent-batch ring. Consuming it here also ensures a REPEATED wait_for_batch call blocks
            // for the next dispatch instead of re-serving the same batch (BUG-11). Unlike the live path
            // (which marks a batch consumed only after a successful fetch), this remove-on-read drops
            // the ring entry even if the fetch fails; the threads stay PendingAgent and a later
            // wait_for_batch or dispatch recovers them.
            if (Monitor.TryConsumeRecentBatch(headlessOnly) is { } recent)
            {
                var earlyManifest = await Client.GetBatchAsync(VaultId, recent.BatchId, clamped, ct).ConfigureAwait(false);
                return JsonSerializer.Serialize(earlyManifest, ParleyJsonContext.Default.ReviewBatchManifest);
            }

            await foreach (var envelope in sub.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!string.Equals(envelope.Event, "batch.dispatched", StringComparison.Ordinal))
                {
                    continue;
                }

                BatchDispatchedPayload? payload = null;

                if (envelope.Payload is { ValueKind: JsonValueKind.Object } elem)
                {
                    payload = elem.Deserialize(ParleyJsonContext.Default.BatchDispatchedPayload);
                }

                if (payload is not null)
                {
                    if (headlessOnly && !string.IsNullOrWhiteSpace(payload.TargetPtySessionId))
                    {
                        continue;
                    }

                    var manifest = await Client.GetBatchAsync(VaultId, payload.BatchId, clamped, ct).ConfigureAwait(false);
                    Monitor.MarkBatchConsumed(payload.BatchId);
                    return JsonSerializer.Serialize(manifest, ParleyJsonContext.Default.ReviewBatchManifest);
                }

                if (!string.IsNullOrWhiteSpace(envelope.BatchId))
                {
                    var manifest = await Client.GetBatchAsync(VaultId, envelope.BatchId, clamped, ct).ConfigureAwait(false);

                    if (headlessOnly && !string.IsNullOrWhiteSpace(manifest.TargetPtySessionId))
                    {
                        continue;
                    }
                    Monitor.MarkBatchConsumed(envelope.BatchId);

                    return JsonSerializer.Serialize(manifest, ParleyJsonContext.Default.ReviewBatchManifest);
                }
            }

            throw new OperationCanceledException(ct);
        }).ConfigureAwait(false);
    }

    private async Task<AskQuestionResultDto?> TryInspectQuestionOutcomeAsync(
        string targetThreadId,
        HashSet<string> baselineMessageIds,
        CancellationToken ct)
    {
        ThreadSummaryDto current;
        try
        {
            current = await Client.GetThreadAsync(VaultId, targetThreadId, contextLines: 8, ct).ConfigureAwait(false);
        }
        catch (ParleyException pex) when (IsThreadNotFound(pex))
        {
            return new()
            {
                Status = "thread_deleted",
                ThreadId = targetThreadId,
                UserReply = null
            };
        }

        ThreadMessage? latestUserReply = null;

        foreach (var msg in current.Thread.Messages)
        {
            if (msg.Role == AuthorRole.User && !baselineMessageIds.Contains(msg.Id))
            {
                latestUserReply = msg;
            }
        }

        if (latestUserReply is not null)
        {
            var serializedThread = JsonSerializer.SerializeToElement(current.Thread, ParleyJsonContext.Default.CommentThread);
            JsonElement? serializedReply = null;

            if (serializedThread.TryGetProperty("messages", out var messagesElem) && messagesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var msgElem in messagesElem.EnumerateArray())
                {
                    if (msgElem.TryGetProperty("id", out var idElem) &&
                        string.Equals(idElem.GetString(), latestUserReply.Id, StringComparison.Ordinal))
                    {
                        serializedReply = msgElem.Clone();
                        break;
                    }
                }
            }

            return new()
            {
                Status = "answered",
                ThreadId = targetThreadId,
                FilePath = current.FilePath,
                UserReply = latestUserReply.Body,
                ReplyMessage = serializedReply,
                Thread = serializedThread
            };
        }

        if (current.Thread.Status == ThreadStatus.Resolved)
        {
            return new()
            {
                Status = "resolved_without_reply",
                ThreadId = targetThreadId,
                FilePath = current.FilePath,
                UserReply = null,
                Thread = JsonSerializer.SerializeToElement(current.Thread, ParleyJsonContext.Default.CommentThread)
            };
        }
        return null;
    }

    private async Task RefreshTrackedItemAsync(TrackedReviewItem entry, CancellationToken ct)
    {
        ThreadSummaryDto current;
        try
        {
            current = await Client.GetThreadAsync(VaultId, entry.ThreadId, contextLines: 0, ct).ConfigureAwait(false);
        }
        catch (ParleyException pex) when (IsThreadNotFound(pex))
        {
            entry.Outcome = new()
            {
                ThreadId = entry.ThreadId,
                FilePath = entry.FilePath,
                SuggestionId = entry.SuggestionId,
                Outcome = "deleted",
                UserFeedback = []
            };
            return;
        }

        entry.FilePath = current.FilePath;

        var newUserMessages = current.Thread.Messages
            .Where(m => m.Role == AuthorRole.User && !entry.BaselineMessageIds.Contains(m.Id))
            .Select(static m => m.Body)
            .ToArray();

        if (current.Thread.Suggestion is { } sug && string.Equals(sug.Id, entry.SuggestionId, StringComparison.Ordinal))
        {
            if (sug.Status == SuggestionStatus.Accepted)
            {
                entry.Outcome = new()
                {
                    ThreadId = entry.ThreadId,
                    FilePath = current.FilePath,
                    SuggestionId = entry.SuggestionId,
                    Outcome = "accepted",
                    UserFeedback = newUserMessages
                };
                return;
            }

            if (sug.Status == SuggestionStatus.Rejected)
            {
                entry.Outcome = new()
                {
                    ThreadId = entry.ThreadId,
                    FilePath = current.FilePath,
                    SuggestionId = entry.SuggestionId,
                    Outcome = "rejected",
                    UserFeedback = newUserMessages
                };
                return;
            }
        }

        if (newUserMessages.Length > 0)
        {
            entry.Outcome = new()
            {
                ThreadId = entry.ThreadId,
                FilePath = current.FilePath,
                SuggestionId = entry.SuggestionId,
                Outcome = "counter_feedback",
                UserFeedback = newUserMessages
            };
            return;
        }

        if (current.Thread.Status == ThreadStatus.Resolved)
        {
            entry.Outcome = new()
            {
                ThreadId = entry.ThreadId,
                FilePath = current.FilePath,
                SuggestionId = entry.SuggestionId,
                Outcome = "resolved",
                UserFeedback = []
            };
        }
    }

    private static ThreadAnchor? ParseExplicitAnchor(string? elementsRaw, string? regionRaw)
    {
        if (!string.IsNullOrWhiteSpace(elementsRaw) && !string.IsNullOrWhiteSpace(regionRaw))
        {
            throw new ParleyValidationException("Parameters 'elements' and 'region' are mutually exclusive; specify at most one anchor source.");
        }

        if (!string.IsNullOrWhiteSpace(elementsRaw))
        {
            var ids = elementsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (ids.Length == 0)
            {
                throw new ParleyValidationException("Parameter 'elements' requires at least one element ID.");
            }

            return new ExcalidrawElementsAnchor
            {
                Status = AnchorStatus.Attached,
                ElementIds = ids,
                FallbackBounds = new() { X = 0, Y = 0, W = 0, H = 0 }
            };
        }

        if (!string.IsNullOrWhiteSpace(regionRaw))
        {
            var parts = regionRaw.Split(',', StringSplitOptions.TrimEntries);

            if (parts.Length != 4 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            {
                throw new ParleyValidationException("Parameter 'region' expects normalized 'x,y,w,h' coordinates.");
            }

            return new ImageRegionAnchor
            {
                Status = AnchorStatus.Attached,
                X = x,
                Y = y,
                W = w,
                H = h
            };
        }

        return null;
    }

    /// <summary>
    /// Thread-scoped 404 standardization (§9.3-4d): the daemon returns 'thread_not_found' for
    /// thread-scoped lookups; 'not_found' is still accepted because older daemons (and some
    /// vault/file-scoped paths) may surface it for the same condition. Keeping both accepted here
    /// is deliberate — do not regress it to a single code.
    /// </summary>
    private static bool IsThreadNotFound(ParleyException pex)
        => string.Equals(pex.Code, "thread_not_found", StringComparison.Ordinal) ||
           string.Equals(pex.Code, "not_found", StringComparison.Ordinal);

    private static async Task<string> InvokeDaemonAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ParleyException pex)
        {
            throw new McpException($"[{pex.Code}] {pex.Message}", pex);
        }
    }
}
