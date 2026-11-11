using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Parley.Core.Anchoring;
using Parley.Core.Diffing;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Storage;

namespace Parley.Core.Services;

public sealed record ParleyStorageOptions
{
    public string? AppDataRoot { get; init; }
}

public sealed class ParleyWorkspaceService(ParleyStorageOptions? options = null, IDomainEventSink? eventSink = null) : IParleyWorkspaceService
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly FileSystemCommentStore store = new(options?.AppDataRoot);
    private readonly IDomainEventSink eventSink = eventSink ?? NullDomainEventSink.Instance;
    private readonly ConcurrentDictionary<string, (string VaultId, string NormalizedFilePath)> threadIndex = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim renameGate = new(1, 1);
    private bool disposed;

    public string AppDataRoot => store.AppDataRoot;
    public ICommentStore Store => store;

    public ParleyWorkspaceService(string appDataRoot, IDomainEventSink? eventSink = null) : this(new ParleyStorageOptions { AppDataRoot = appDataRoot }, eventSink)
    {
    }

    public async Task<VaultRegistrationEntry> RegisterVaultAsync(RegisterVaultRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var canonicalPath = ParleyPaths.NormalizeCanonicalDirectoryPath(request.VaultPath);

        if (!Directory.Exists(canonicalPath))
        {
            throw new ParleyNotFoundException($"Vault directory does not exist: '{canonicalPath}'.", "vault_not_found");
        }

        var obsidianAppId = string.IsNullOrWhiteSpace(request.ObsidianAppId) ? null : request.ObsidianAppId.Trim();

        var now = DateTimeOffset.UtcNow;
        var updatedEntry = await store.UpdateVaultRegistryAsync(
            registry =>
            {
                var entries = new List<VaultRegistrationEntry>(registry.Vaults);

                var existingIndex = -1;

                if (obsidianAppId is not null)
                {
                    existingIndex = entries.FindIndex(v => string.Equals(v.ObsidianAppId, obsidianAppId, StringComparison.Ordinal));
                }

                if (existingIndex < 0)
                {
                    existingIndex = entries.FindIndex(v => string.Equals(v.CanonicalPath, canonicalPath, PathComparison));
                }

                VaultRegistrationEntry entry;

                if (existingIndex >= 0)
                {
                    var prev = entries[existingIndex];
                    entry = prev with
                    {
                        CanonicalPath = canonicalPath,
                        ObsidianAppId = obsidianAppId ?? prev.ObsidianAppId,
                        StorageMode = request.StorageMode ?? prev.StorageMode,
                        UpdatedAtUtc = now
                    };
                    entries[existingIndex] = entry;

                    for (var i = entries.Count - 1; i >= 0; i--)
                    {
                        if (i != existingIndex && string.Equals(entries[i].CanonicalPath, canonicalPath, PathComparison))
                        {
                            entries.RemoveAt(i);
                        }
                    }
                }
                else
                {
                    var vaultId = ParleyPaths.ComputeVaultId(canonicalPath);
                    var byId = entries.FindIndex(v => string.Equals(v.VaultId, vaultId, StringComparison.Ordinal));

                    if (byId >= 0)
                    {
                        var prev = entries[byId];
                        entry = prev with
                        {
                            CanonicalPath = canonicalPath,
                            ObsidianAppId = obsidianAppId ?? prev.ObsidianAppId,
                            StorageMode = request.StorageMode ?? prev.StorageMode,
                            UpdatedAtUtc = now
                        };
                        entries[byId] = entry;
                    }
                    else
                    {
                        entry = new()
                        {
                            VaultId = vaultId,
                            CanonicalPath = canonicalPath,
                            ObsidianAppId = obsidianAppId,
                            StorageMode = request.StorageMode ?? StorageMode.ExternalAppData,
                            UpdatedAtUtc = now
                        };
                        entries.Add(entry);
                    }
                }

                return (new VaultRegistryDocument { Vaults = entries }, entry);
            },
            cancellationToken).ConfigureAwait(false);

        if (updatedEntry.StorageMode is StorageMode.VaultHiddenFolder or StorageMode.AdjacentSidecar)
        {
            store.CleanStaleTempFiles();
        }

        return updatedEntry;
    }

    public async Task<VaultRegistrationEntry?> GetVaultAsync(
        string vaultId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (string.IsNullOrWhiteSpace(vaultId))
        {
            return null;
        }

        var registry = await store.ReadVaultRegistryAsync(cancellationToken).ConfigureAwait(false);

        return registry.Vaults.FirstOrDefault(v => string.Equals(v.VaultId, vaultId, StringComparison.Ordinal));
    }

    public async Task<VaultRegistrationEntry?> FindVaultByWorkingDirectoryAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        var current = ParleyPaths.NormalizeCanonicalDirectoryPath(workingDirectory);
        var registry = await store.ReadVaultRegistryAsync(cancellationToken).ConfigureAwait(false);

        if (registry.Vaults.Count == 0)
        {
            return null;
        }

        // Walk parent directories from workingDirectory upward (or match longest prefix)
        var probe = current;

        while (!string.IsNullOrEmpty(probe))
        {
            var normalizedProbe = probe.TrimEnd('/');
            var match = registry.Vaults.FirstOrDefault(
                v => string.Equals(v.CanonicalPath.TrimEnd('/'), normalizedProbe, PathComparison));

            if (match is not null)
            {
                return match;
            }

            var lastSlash = normalizedProbe.LastIndexOf('/');

            if (lastSlash <= 0)
            {
                break;
            }

            // On Windows, "C:/foo" -> lastSlash = 2 -> "C:"; stop after checking root
            probe = normalizedProbe.Substring(0, lastSlash);

            if (probe.EndsWith(':'))
            {
                break;
            }
        }

        return null;
    }

    public async Task<FileThreadsDocument> GetFileThreadsAsync(
        string vaultId,
        string relativeFilePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var (result, reconciled) = await LoadFileThreadsWithReconciliationAsync(vault, relativeFilePath, cancellationToken).ConfigureAwait(false);

        if (reconciled)
        {
            eventSink.Publish(vault.VaultId, "anchors.reconciled", filePath: result.FilePath);
        }

        return result;
    }

    public async Task<bool> ReconcileDiskFileIfTrackedAsync(
        string vaultId,
        string relativeFilePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var (_, reconciled) = await LoadFileThreadsWithReconciliationAsync(vault, relativeFilePath, cancellationToken).ConfigureAwait(false);

        if (reconciled)
        {
            eventSink.Publish(vault.VaultId, "anchors.reconciled", filePath: relativeFilePath);
        }

        return reconciled;
    }

    private async Task<(FileThreadsDocument Doc, bool Reconciled)> LoadFileThreadsWithReconciliationAsync(
        VaultRegistrationEntry vault,
        string relativeFilePath,
        CancellationToken cancellationToken)
    {
        var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, relativeFilePath, out var normalizedRel);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        var reconciled = false;
        FileThreadsDocument result;

        try
        {
            var stored = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            var (diskBytes, currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

            if (stored is null)
            {
                // Return empty document without creating empty sidecar on disk!
                return (new()
                {
                    SchemaVersion = 1,
                    FilePath = normalizedRel,
                    FileSha256 = currentSha,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Threads = []
                }, false);
            }

            IndexThreads(vault.VaultId, normalizedRel, stored.Threads);

            if (diskBytes is not null && !string.Equals(stored.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
            {
                var rawText = Encoding.UTF8.GetString(diskBytes);
                var lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);
                var (updatedDoc, anchorsChanged) = ReconcileDocumentAnchors(stored, lfText, currentSha);
                result = updatedDoc;
                reconciled = anchorsChanged;

                await store.WriteFileThreadsAsync(vault, normalizedRel, result, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = stored;
            }
        }
        finally
        {
            gate.Release();
        }

        return (result, reconciled);
    }

    public async Task<IReadOnlyList<ThreadSummaryDto>> ListThreadsAsync(
        string vaultId,
        string? relativeFilePath,
        ThreadStatus? status,
        bool pendingOnly,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<FileThreadsDocument> docs;

        if (!string.IsNullOrWhiteSpace(relativeFilePath))
        {
            FileThreadsDocument single = await GetFileThreadsAsync(vault.VaultId, relativeFilePath, cancellationToken).ConfigureAwait(false);
            docs = single.Threads.Count > 0 ? [single] : [];
        }
        else
        {
            docs = await store.ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);
        }

        var list = new List<ThreadSummaryDto>();

        foreach (FileThreadsDocument doc in docs)
        {
            IndexThreads(vault.VaultId, doc.FilePath, doc.Threads);

            foreach (CommentThread thread in doc.Threads)
            {
                if (status.HasValue && thread.Status != status.Value)
                {
                    continue;
                }

                if (pendingOnly && thread.PendingState != PendingState.PendingAgent)
                {
                    continue;
                }

                list.Add(new ThreadSummaryDto
                {
                    FilePath = doc.FilePath,
                    Thread = thread
                });
            }
        }

        return list;
    }

    public async Task<ThreadSummaryDto?> GetThreadByIdAsync(
        string vaultId,
        string threadId,
        int? contextLines = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        string? normalizedPath = await FindFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        if (normalizedPath is null)
        {
            return null;
        }

        FileThreadsDocument doc = await GetFileThreadsAsync(vault.VaultId, normalizedPath, cancellationToken).ConfigureAwait(false);
        CommentThread? thread = doc.Threads.FirstOrDefault(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));

        if (thread is null)
        {
            return null;
        }

        string? surroundingContext = null;
        int? contextStartLine = null;
        int? contextEndLine = null;

        if (contextLines is > 0 && thread.Anchor is MarkdownTextAnchor mdAnchor)
        {
            string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, doc.FilePath, out _);

            if (File.Exists(diskPath))
            {
                string rawText = await File.ReadAllTextAsync(diskPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                string lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);
                (surroundingContext, contextStartLine, contextEndLine) = ExtractNumberedContextSnippet(
                    lfText,
                    mdAnchor.StartLine,
                    mdAnchor.EndLine,
                    contextLines.Value);
            }
        }

        return new ThreadSummaryDto
        {
            FilePath = doc.FilePath,
            Thread = thread,
            SurroundingContext = surroundingContext,
            ContextStartLine = contextStartLine,
            ContextEndLine = contextEndLine
        };
    }

    public async Task<ThreadSummaryDto> CreateThreadAsync(
        string vaultId,
        CreateThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Body))
        {
            throw new ParleyValidationException("Thread comment body must not be empty.", "empty_body");
        }

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.FilePath, out string normalizedRel);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread createdThread;
        bool hasSuggestion = false;

        try
        {
            (byte[]? diskBytes, string? currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);
            string? lfDocText = diskBytes is not null ? MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes)) : null;

            ThreadAnchor resolvedAnchor = ResolveInitialAnchor(request, lfDocText);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            string threadId = IdGenerator.NewThreadId();
            string messageId = IdGenerator.NewMessageId();

            bool isAgent = request.AuthorRole == AuthorRole.Agent;
            PendingState pendingState = isAgent ? PendingState.Idle : request.PendingState;
            DeliveryState deliveryState = isAgent ? DeliveryState.Delivered : (pendingState == PendingState.Draft ? DeliveryState.Draft : DeliveryState.Sent);

            var initialMessage = new ThreadMessage
            {
                Id = messageId,
                Role = request.AuthorRole,
                AuthorName = string.IsNullOrWhiteSpace(request.AuthorName)
                    ? (isAgent ? "agent" : "user")
                    : request.AuthorName.Trim(),
                Body = request.Body,
                DeliveryState = deliveryState,
                BatchId = null,
                CreatedAt = now
            };

            ThreadSuggestion? suggestion = null;

            if (request.SuggestedReplacement is not null)
            {
                if (resolvedAnchor is not MarkdownTextAnchor mdAnchor)
                {
                    throw new ParleyValidationException(
                        "Inline replacement suggestions require a markdown_text anchor.",
                        "invalid_suggestion_target");
                }

                if (mdAnchor.Status == AnchorStatus.Orphaned)
                {
                    throw new ParleyConflictException(
                        "Cannot attach a suggestion to an orphaned anchor.",
                        "anchor_orphaned");
                }

                string normalizedReplacement = MarkdownAnchorEngine.NormalizeLineEndings(request.SuggestedReplacement);
                suggestion = new ThreadSuggestion
                {
                    Id = IdGenerator.NewSuggestionId(),
                    SourceMessageId = messageId,
                    OldText = mdAnchor.CurrentText,
                    ReplacementText = normalizedReplacement,
                    Status = SuggestionStatus.Pending,
                    DiffSpans = WordDiffEngine.ComputeDiff(mdAnchor.CurrentText, normalizedReplacement),
                    CreatedAt = now,
                    ResolvedAt = null
                };
                hasSuggestion = true;
            }

            createdThread = new CommentThread
            {
                Id = threadId,
                Status = ThreadStatus.Open,
                PendingState = pendingState,
                ActiveBatchId = null,
                Unread = isAgent || hasSuggestion,
                CreatedAt = now,
                UpdatedAt = now,
                ResolvedAt = null,
                Anchor = resolvedAnchor,
                Messages = [initialMessage],
                Suggestion = suggestion
            };

            FileThreadsDocument? existing = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            List<CommentThread> threads;

            if (existing is not null)
            {
                if (lfDocText is not null && !string.Equals(existing.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
                {
                    (existing, _) = ReconcileDocumentAnchors(existing, lfDocText, currentSha);
                }

                threads = new List<CommentThread>(existing.Threads.Count + 1);
                threads.AddRange(existing.Threads);
            }
            else
            {
                threads = new List<CommentThread>(1);
            }

            threads.Add(createdThread);

            var updatedDoc = new FileThreadsDocument
            {
                SchemaVersion = 1,
                FilePath = normalizedRel,
                FileSha256 = currentSha ?? existing?.FileSha256,
                UpdatedAt = now,
                Threads = threads
            };

            await store.WriteFileThreadsAsync(vault, normalizedRel, updatedDoc, cancellationToken).ConfigureAwait(false);
            threadIndex[threadId] = (vault.VaultId, normalizedRel);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.created", filePath: normalizedRel, threadId: createdThread.Id);

        if (hasSuggestion)
        {
            eventSink.Publish(vault.VaultId, "suggestion.added", filePath: normalizedRel, threadId: createdThread.Id);
        }

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = createdThread
        };
    }

    public async Task<ThreadSummaryDto> AddCommentAsync(
        string vaultId,
        string threadId,
        AddCommentRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        if (string.IsNullOrWhiteSpace(request.Body))
        {
            throw new ParleyValidationException("Comment body must not be empty.", "empty_body");
        }

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;
        string? completedBatchId = null;

        try
        {
            FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            int idx = FindThreadIndexOrThrow(doc, threadId);
            CommentThread current = doc.Threads[idx];

            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool isAgent = request.AuthorRole == AuthorRole.Agent;

            PendingState nextPendingState;
            DeliveryState deliveryState;
            bool unread;
            string? nextActiveBatchId;

            if (isAgent)
            {
                nextPendingState = request.PendingState ?? PendingState.Idle;
                deliveryState = DeliveryState.Delivered;
                unread = true;
                completedBatchId = current.ActiveBatchId;
                nextActiveBatchId = nextPendingState == PendingState.Idle ? null : current.ActiveBatchId;
            }
            else
            {
                nextPendingState = request.PendingState ?? PendingState.Draft;
                deliveryState = nextPendingState == PendingState.Draft ? DeliveryState.Draft : DeliveryState.Sent;
                unread = false;
                nextActiveBatchId = current.ActiveBatchId;
            }

            var message = new ThreadMessage
            {
                Id = IdGenerator.NewMessageId(),
                Role = request.AuthorRole,
                AuthorName = string.IsNullOrWhiteSpace(request.AuthorName)
                    ? (isAgent ? "agent" : "user")
                    : request.AuthorName.Trim(),
                Body = request.Body,
                DeliveryState = deliveryState,
                BatchId = current.ActiveBatchId,
                CreatedAt = now
            };

            var messages = new List<ThreadMessage>(current.Messages.Count + 1);
            messages.AddRange(current.Messages);
            messages.Add(message);

            updatedThread = current with
            {
                PendingState = nextPendingState,
                ActiveBatchId = nextActiveBatchId,
                Unread = unread,
                UpdatedAt = now,
                Messages = messages
            };

            FileThreadsDocument nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        if (completedBatchId is not null)
        {
            eventSink.Publish(vault.VaultId, "batch.updated", filePath: normalizedRel, threadId: threadId, batchId: completedBatchId);
        }

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> AddSuggestionAsync(
        string vaultId,
        string threadId,
        AddSuggestionRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        ArgumentNullException.ThrowIfNull(request.ReplacementText);

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedRel, out _);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;
        string? completedBatchId = null;

        try
        {
            FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            // Reconcile against current disk text before snapshotting OldText
            (byte[]? diskBytes, string? currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

            if (diskBytes is not null && !string.Equals(doc.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
            {
                string lfText = MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes));
                (doc, _) = ReconcileDocumentAnchors(doc, lfText, currentSha);
            }

            int idx = FindThreadIndexOrThrow(doc, threadId);
            CommentThread current = doc.Threads[idx];

            if (current.Anchor is not MarkdownTextAnchor mdAnchor)
            {
                throw new ParleyValidationException(
                    "Suggestions are only supported on markdown_text threads.",
                    "invalid_suggestion_target");
            }

            if (mdAnchor.Status == AnchorStatus.Orphaned)
            {
                throw new ParleyConflictException(
                    "Cannot attach a suggestion to an orphaned anchor.",
                    "anchor_orphaned");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            string? sourceMessageId = null;
            IReadOnlyList<ThreadMessage> nextMessages = current.Messages;

            if (!string.IsNullOrWhiteSpace(request.Body))
            {
                sourceMessageId = IdGenerator.NewMessageId();
                var rationaleMessage = new ThreadMessage
                {
                    Id = sourceMessageId,
                    Role = AuthorRole.Agent,
                    AuthorName = string.IsNullOrWhiteSpace(request.AuthorName) ? "agent" : request.AuthorName.Trim(),
                    Body = request.Body,
                    DeliveryState = DeliveryState.Delivered,
                    BatchId = current.ActiveBatchId,
                    CreatedAt = now
                };

                var msgList = new List<ThreadMessage>(current.Messages.Count + 1);
                msgList.AddRange(current.Messages);
                msgList.Add(rationaleMessage);
                nextMessages = msgList;
            }
            else if (current.Messages.Count > 0 && current.Messages[^1].Role == AuthorRole.Agent)
            {
                sourceMessageId = current.Messages[^1].Id;
            }

            string normalizedReplacement = MarkdownAnchorEngine.NormalizeLineEndings(request.ReplacementText);
            string oldText = mdAnchor.CurrentText;

            var suggestion = new ThreadSuggestion
            {
                Id = IdGenerator.NewSuggestionId(),
                SourceMessageId = sourceMessageId,
                OldText = oldText,
                ReplacementText = normalizedReplacement,
                Status = SuggestionStatus.Pending,
                DiffSpans = WordDiffEngine.ComputeDiff(oldText, normalizedReplacement),
                CreatedAt = now,
                ResolvedAt = null
            };

            completedBatchId = current.ActiveBatchId;
            updatedThread = current with
            {
                PendingState = PendingState.Idle,
                ActiveBatchId = null,
                Unread = true,
                UpdatedAt = now,
                Messages = nextMessages,
                Suggestion = suggestion // Supersedes any prior pending suggestion
            };

            FileThreadsDocument nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "suggestion.added", filePath: normalizedRel, threadId: threadId);

        if (completedBatchId is not null)
        {
            eventSink.Publish(vault.VaultId, "batch.updated", filePath: normalizedRel, threadId: threadId, batchId: completedBatchId);
        }

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> DecideSuggestionAsync(
        string vaultId,
        string threadId,
        string suggestionId,
        SuggestionDecisionRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        ParleyPaths.ValidateIdentifier(suggestionId, nameof(suggestionId));

        string action = request.Action?.Trim().ToLowerInvariant() ?? string.Empty;

        if (action is not ("accept" or "reject"))
        {
            throw new ParleyValidationException(
                $"Invalid suggestion decision action '{request.Action}'. Expected 'accept' or 'reject'.",
                "invalid_action");
        }

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedRel, out _);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            int idx = FindThreadIndexOrThrow(doc, threadId);
            CommentThread current = doc.Threads[idx];

            if (current.Suggestion is null || !string.Equals(current.Suggestion.Id, suggestionId, StringComparison.Ordinal))
            {
                throw new ParleyNotFoundException(
                    $"Suggestion '{suggestionId}' not found on thread '{threadId}'.",
                    "suggestion_not_found");
            }

            if (current.Suggestion.Status != SuggestionStatus.Pending)
            {
                throw new ParleyConflictException(
                    $"Suggestion '{suggestionId}' has already been {current.Suggestion.Status.ToString().ToLowerInvariant()}.",
                    "suggestion_already_decided");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;

            if (action == "reject")
            {
                ThreadSuggestion rejected = current.Suggestion with
                {
                    Status = SuggestionStatus.Rejected,
                    ResolvedAt = now
                };

                updatedThread = current with
                {
                    Unread = false,
                    UpdatedAt = now,
                    Suggestion = rejected
                };

                FileThreadsDocument rejectedDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
                await store.WriteFileThreadsAsync(vault, normalizedRel, rejectedDoc, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // action == "accept"
                if (current.Anchor is not MarkdownTextAnchor mdAnchor)
                {
                    throw new ParleyValidationException(
                        "Cannot accept suggestion on a non-markdown_text anchor.",
                        "invalid_suggestion_target");
                }

                ThreadSuggestion suggestion = current.Suggestion;
                string newLfReplacement = MarkdownAnchorEngine.NormalizeLineEndings(suggestion.ReplacementText);
                int lengthDelta = newLfReplacement.Length - suggestion.OldText.Length;

                string? nextFileSha = doc.FileSha256;
                string? patchedLfDoc = null;
                int patchStartOffset = mdAnchor.StartOffset;
                int patchOldEndOffset = mdAnchor.EndOffset;

                if (!request.AlreadyAppliedInEditor)
                {
                    if (!File.Exists(diskPath))
                    {
                        throw new ParleyNotFoundException(
                            $"Vault file '{normalizedRel}' does not exist on disk.",
                            "vault_file_not_found");
                    }
                    var targetInfo = new FileInfo(diskPath);

                    if (targetInfo.LinkTarget is not null)
                    {
                        throw new ParleyConflictException(
                            $"Refusing to overwrite symlinked vault file '{normalizedRel}' atomically; accept via open editor instead.",
                            "symlink_target_not_supported");
                    }
                    byte[] rawBytes = await File.ReadAllBytesAsync(diskPath, cancellationToken).ConfigureAwait(false);
                    string rawText = Encoding.UTF8.GetString(rawBytes);
                    bool usesCrLf = MarkdownAnchorEngine.UsesCrLf(rawText);
                    string lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);

                    // Re-run Tier 1/2 resolution against current disk text
                    MarkdownTextAnchor resolved = MarkdownAnchorEngine.Reconcile(mdAnchor, lfText);

                    if (resolved.Status == AnchorStatus.Orphaned
                        || resolved.StartOffset < 0
                        || resolved.EndOffset > lfText.Length
                        || !string.Equals(
                            lfText.Substring(resolved.StartOffset, resolved.EndOffset - resolved.StartOffset),
                            suggestion.OldText,
                            StringComparison.Ordinal))
                    {
                        throw new ParleyConflictException(
                            "Target text in vault file has changed since the suggestion was proposed and no longer matches old_text.",
                            "suggestion_conflict");
                    }

                    patchStartOffset = resolved.StartOffset;
                    patchOldEndOffset = resolved.EndOffset;

                    patchedLfDoc = string.Concat(
                        lfText.AsSpan(0, patchStartOffset),
                        newLfReplacement.AsSpan(),
                        lfText.AsSpan(patchOldEndOffset));

                    string diskFormattedReplacement = usesCrLf ? newLfReplacement.Replace("\n", "\r\n", StringComparison.Ordinal) : newLfReplacement;

                    int rawStart = MarkdownAnchorEngine.MapLfOffsetToRawOffset(rawText, patchStartOffset);
                    int rawEnd = MarkdownAnchorEngine.MapLfOffsetToRawOffset(rawText, patchOldEndOffset);

                    string patchedRaw = string.Concat(
                        rawText.AsSpan(0, rawStart),
                        diskFormattedReplacement.AsSpan(),
                        rawText.AsSpan(rawEnd));

                    byte[] patchedBytes = Encoding.UTF8.GetBytes(patchedRaw);
                    await FileSystemCommentStore.AtomicWriteBytesAsync(diskPath, patchedBytes, cancellationToken).ConfigureAwait(false);
                    nextFileSha = ComputeSha256Hex(patchedBytes);
                }
                else
                {
                    if (request.AppliedStartOffset is >= 0)
                    {
                        patchStartOffset = request.AppliedStartOffset.Value;
                        patchOldEndOffset = patchStartOffset + suggestion.OldText.Length;
                    }

                    if (!string.IsNullOrEmpty(request.DocumentText))
                    {
                        patchedLfDoc = MarkdownAnchorEngine.NormalizeLineEndings(request.DocumentText);
                    }

                    (byte[]? diskBytes, string? diskSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

                    if (diskBytes is not null)
                    {
                        nextFileSha = diskSha;

                        if (patchedLfDoc is null)
                        {
                            string maybeSavedLf = MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes));

                            if (patchStartOffset >= 0
                                && patchStartOffset + newLfReplacement.Length <= maybeSavedLf.Length
                                && maybeSavedLf.AsSpan(patchStartOffset, newLfReplacement.Length).SequenceEqual(newLfReplacement.AsSpan()))
                            {
                                patchedLfDoc = maybeSavedLf;
                            }
                            else
                            {
                                int foundIdx = maybeSavedLf.IndexOf(newLfReplacement, StringComparison.Ordinal);

                                if (foundIdx >= 0 && maybeSavedLf.IndexOf(newLfReplacement, foundIdx + 1, StringComparison.Ordinal) < 0)
                                {
                                    patchStartOffset = foundIdx;
                                    patchOldEndOffset = foundIdx + suggestion.OldText.Length;
                                    patchedLfDoc = maybeSavedLf;
                                }
                            }
                        }
                    }
                }

                int newEndOffset = patchStartOffset + newLfReplacement.Length;
                (int newStartLine, int newEndLine) = patchedLfDoc is not null ? MarkdownAnchorEngine.ComputeLineSpan(patchedLfDoc, patchStartOffset, newEndOffset) : (mdAnchor.StartLine, mdAnchor.StartLine + CountNewlines(newLfReplacement));

                string updatedPrefix = mdAnchor.Prefix;
                string updatedSuffix = mdAnchor.Suffix;

                if (patchedLfDoc is not null)
                {
                    int prefStart = Math.Max(0, patchStartOffset - MarkdownAnchorEngine.ContextRadiusChars);
                    int suffEnd = Math.Min(patchedLfDoc.Length, newEndOffset + MarkdownAnchorEngine.ContextRadiusChars);
                    updatedPrefix = patchedLfDoc.Substring(prefStart, patchStartOffset - prefStart);
                    updatedSuffix = patchedLfDoc.Substring(newEndOffset, suffEnd - newEndOffset);
                }

                MarkdownTextAnchor acceptedAnchor = mdAnchor with
                {
                    Status = AnchorStatus.Attached,
                    Exact = newLfReplacement,
                    CurrentText = newLfReplacement,
                    Prefix = updatedPrefix,
                    Suffix = updatedSuffix,
                    StartOffset = patchStartOffset,
                    EndOffset = newEndOffset,
                    StartLine = newStartLine,
                    EndLine = newEndLine
                };

                ThreadSuggestion acceptedSuggestion = suggestion with
                {
                    Status = SuggestionStatus.Accepted,
                    ResolvedAt = now
                };

                updatedThread = current with
                {
                    Unread = false,
                    UpdatedAt = now,
                    Anchor = acceptedAnchor,
                    Suggestion = acceptedSuggestion
                };

                int lineDelta = CountNewlines(newLfReplacement) - CountNewlines(suggestion.OldText);
                var updatedThreads = new List<CommentThread>(doc.Threads.Count);

                for (int i = 0; i < doc.Threads.Count; i++)
                {
                    if (i == idx)
                    {
                        updatedThreads.Add(updatedThread);
                        continue;
                    }

                    CommentThread sibling = doc.Threads[i];

                    if (sibling.Anchor is MarkdownTextAnchor sibMd)
                    {
                        if (sibMd.StartOffset >= patchOldEndOffset)
                        {
                            int shiftedStart = sibMd.StartOffset + lengthDelta;
                            int shiftedEnd = sibMd.EndOffset + lengthDelta;
                            (int sibStartLine, int sibEndLine) = patchedLfDoc is not null ? MarkdownAnchorEngine.ComputeLineSpan(patchedLfDoc, shiftedStart, shiftedEnd) : (Math.Max(1, sibMd.StartLine + lineDelta), Math.Max(1, sibMd.EndLine + lineDelta));

                            string sibPrefix = sibMd.Prefix;
                            string sibSuffix = sibMd.Suffix;

                            if (patchedLfDoc is not null && shiftedStart >= 0 && shiftedEnd <= patchedLfDoc.Length)
                            {
                                int pStart = Math.Max(0, shiftedStart - MarkdownAnchorEngine.ContextRadiusChars);
                                int sEnd = Math.Min(patchedLfDoc.Length, shiftedEnd + MarkdownAnchorEngine.ContextRadiusChars);
                                sibPrefix = patchedLfDoc.Substring(pStart, shiftedStart - pStart);
                                sibSuffix = patchedLfDoc.Substring(shiftedEnd, sEnd - shiftedEnd);
                            }

                            sibling = sibling with
                            {
                                Anchor = sibMd with
                                {
                                    StartOffset = shiftedStart,
                                    EndOffset = shiftedEnd,
                                    StartLine = sibStartLine,
                                    EndLine = sibEndLine,
                                    Prefix = sibPrefix,
                                    Suffix = sibSuffix
                                }
                            };
                        }
                        else if (sibMd.EndOffset > patchStartOffset && patchedLfDoc is not null)
                        {
                            sibling = sibling with
                            {
                                Anchor = MarkdownAnchorEngine.Reconcile(sibMd, patchedLfDoc)
                            };
                        }
                    }

                    updatedThreads.Add(sibling);
                }

                var nextDoc = doc with
                {
                    FileSha256 = nextFileSha,
                    UpdatedAt = now,
                    Threads = updatedThreads
                };

                await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "suggestion.decided", filePath: normalizedRel, threadId: threadId);

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> ResolveThreadAsync(
        string vaultId,
        string threadId,
        ResolveThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;
        string? completedBatchId = null;

        try
        {
            FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            int idx = FindThreadIndexOrThrow(doc, threadId);
            CommentThread current = doc.Threads[idx];

            // Guardrail: an agent may only resolve/reopen threads it created itself
            // (authorship = first message's role). User-created threads are user-only.
            if (request.AuthorRole == AuthorRole.Agent)
            {
                bool createdByAgent = current.Messages.Count > 0 && current.Messages[0].Role == AuthorRole.Agent;
                if (!createdByAgent)
                {
                    throw new ParleyValidationException(
                        "Agents can only resolve or reopen threads they created themselves.",
                        "agent_resolve_forbidden");
                }
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            IReadOnlyList<ThreadMessage> nextMessages = current.Messages;
            bool isAgent = request.AuthorRole == AuthorRole.Agent;

            if (!string.IsNullOrWhiteSpace(request.ClosingBody))
            {
                var closingMsg = new ThreadMessage
                {
                    Id = IdGenerator.NewMessageId(),
                    Role = request.AuthorRole,
                    AuthorName = !string.IsNullOrWhiteSpace(request.AuthorName)
                        ? request.AuthorName.Trim()
                        : (isAgent ? "agent" : "user"),
                    Body = request.ClosingBody,
                    DeliveryState = isAgent ? DeliveryState.Delivered : DeliveryState.Sent,
                    BatchId = current.ActiveBatchId,
                    CreatedAt = now
                };

                var list = new List<ThreadMessage>(current.Messages.Count + 1);
                list.AddRange(current.Messages);
                list.Add(closingMsg);
                nextMessages = list;
            }

            completedBatchId = request.Resolved ? current.ActiveBatchId : null;

            updatedThread = current with
            {
                Status = request.Resolved ? ThreadStatus.Resolved : ThreadStatus.Open,
                PendingState = request.Resolved ? PendingState.Idle : current.PendingState,
                ActiveBatchId = request.Resolved ? null : current.ActiveBatchId,
                Unread = isAgent ? true : false,
                UpdatedAt = now,
                ResolvedAt = request.Resolved ? now : null,
                Messages = nextMessages
            };

            FileThreadsDocument nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        if (completedBatchId is not null)
        {
            eventSink.Publish(vault.VaultId, "batch.updated", filePath: normalizedRel, threadId: threadId, batchId: completedBatchId);
        }

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<bool> DeleteThreadAsync(
        string vaultId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string? normalizedRel = await FindFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        if (normalizedRel is null)
        {
            return false;
        }

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        bool deleted = false;

        try
        {
            FileThreadsDocument? doc = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            if (doc is not null)
            {
                int idx = -1;

                for (int i = 0; i < doc.Threads.Count; i++)
                {
                    if (string.Equals(doc.Threads[i].Id, threadId, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }

                if (idx >= 0)
                {
                    if (doc.Threads.Count == 1)
                    {
                        await store.DeleteFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var remaining = new List<CommentThread>(doc.Threads.Count - 1);

                        for (int i = 0; i < doc.Threads.Count; i++)
                        {
                            if (i != idx)
                            {
                                remaining.Add(doc.Threads[i]);
                            }
                        }

                        FileThreadsDocument nextDoc = doc with { UpdatedAt = DateTimeOffset.UtcNow, Threads = remaining };
                        await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
                    }

                    threadIndex.TryRemove(threadId, out _);
                    deleted = true;
                }
            }
        }
        finally
        {
            gate.Release();
        }

        if (deleted)
        {
            eventSink.Publish(vault.VaultId, "thread.deleted", filePath: normalizedRel, threadId: threadId);
        }

        return deleted;
    }

    public async Task<ThreadSummaryDto> SetThreadUnreadAsync(
        string vaultId,
        string threadId,
        bool unread,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            int idx = FindThreadIndexOrThrow(doc, threadId);
            CommentThread current = doc.Threads[idx];
            DateTimeOffset now = DateTimeOffset.UtcNow;

            updatedThread = current with
            {
                Unread = unread,
                UpdatedAt = current.Unread != unread ? now : current.UpdatedAt
            };

            FileThreadsDocument nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, updatedThread.UpdatedAt);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> ReanchorThreadAsync(
        string vaultId,
        string threadId,
        ReanchorThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Anchor);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        string normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedRel, out _);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            int idx = FindThreadIndexOrThrow(doc, threadId);
            CommentThread current = doc.Threads[idx];

            ThreadAnchor nextAnchor = request.Anchor with { Status = AnchorStatus.Attached };
            if (nextAnchor is MarkdownTextAnchor mdAnchor && File.Exists(diskPath))
            {
                string lfDoc = MarkdownAnchorEngine.NormalizeLineEndings(
                    await File.ReadAllTextAsync(diskPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));

                if (mdAnchor.StartOffset >= 0
                    && mdAnchor.EndOffset > mdAnchor.StartOffset
                    && mdAnchor.EndOffset <= lfDoc.Length)
                {
                    nextAnchor = MarkdownAnchorEngine.CreateFromOffsets(lfDoc, mdAnchor.StartOffset, mdAnchor.EndOffset);
                }
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            updatedThread = current with
            {
                Anchor = nextAnchor,
                UpdatedAt = now
            };

            FileThreadsDocument nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "anchors.reconciled", filePath: normalizedRel, threadId: threadId);

        return new ThreadSummaryDto
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<FileThreadsDocument> ReconcileBufferAsync(
        string vaultId,
        ReconcileBufferRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.DocumentText);

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        _ = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.FilePath, out string normalizedRel);

        SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        try
        {
            FileThreadsDocument? stored = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            string lfText = MarkdownAnchorEngine.NormalizeLineEndings(request.DocumentText);
            string bufferSha = ComputeSha256Hex(Encoding.UTF8.GetBytes(request.DocumentText));

            if (stored is null)
            {
                return new FileThreadsDocument
                {
                    SchemaVersion = 1,
                    FilePath = normalizedRel,
                    FileSha256 = bufferSha,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Threads = []
                };
            }

            (FileThreadsDocument reconciled, _) = ReconcileDocumentAnchors(stored, lfText, stored.FileSha256);

            return reconciled;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RenamePathAsync(
        string vaultId,
        RenameFileRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        _ = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.OldPath, out string normalizedOld);
        _ = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.NewPath, out string normalizedNew);

        await renameGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<(string OldFilePath, string NewFilePath)> relocated = await store.RenamePathAsync(vault, normalizedOld, normalizedNew, cancellationToken).ConfigureAwait(false);

            foreach ((string oldFile, string newFile) in relocated)
            {
                foreach (KeyValuePair<string, (string VaultId, string NormalizedFilePath)> kvp in threadIndex)
                {
                    if (string.Equals(kvp.Value.VaultId, vault.VaultId, StringComparison.Ordinal)
                        && string.Equals(kvp.Value.NormalizedFilePath, oldFile, StringComparison.Ordinal))
                    {
                        threadIndex[kvp.Key] = (vault.VaultId, newFile);
                    }
                }

                eventSink.Publish(vault.VaultId, "file.renamed", filePath: newFile);
            }
        }
        finally
        {
            renameGate.Release();
        }
    }

    public async Task<ReviewBatchManifest> CreateBatchAsync(
        string vaultId,
        CreateBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        if (request.ThreadIds is null || request.ThreadIds.Count == 0)
        {
            throw new ParleyValidationException("A review batch requires at least one thread_id.", "empty_batch");
        }

        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        var distinctIds = new List<string>(request.ThreadIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (string rawId in request.ThreadIds)
        {
            ParleyPaths.ValidateIdentifier(rawId, nameof(request.ThreadIds));

            if (seen.Add(rawId))
            {
                distinctIds.Add(rawId);
            }
        }

        // Map each requested thread ID to its normalized file path
        var threadsByFile = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fileOrderForThread = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (string tid in distinctIds)
        {
            string filePath = await RequireFilePathForThreadAsync(vault, tid, cancellationToken).ConfigureAwait(false);
            fileOrderForThread[tid] = filePath;

            if (!threadsByFile.TryGetValue(filePath, out List<string>? list))
            {
                list = [];
                threadsByFile[filePath] = list;
            }

            list.Add(tid);
        }

        string batchId = IdGenerator.NewBatchId();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var stagedThreads = new Dictionary<string, CommentThread>(StringComparer.Ordinal);

        foreach (string filePath in threadsByFile.Keys.OrderBy(static p => p, StringComparer.Ordinal))
        {
            List<string> targetTids = threadsByFile[filePath];
            var targetSet = new HashSet<string>(targetTids, StringComparer.Ordinal);
            string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, filePath, out _);

            SemaphoreSlim gate = await store.AcquireFileGateAsync(vault, filePath, cancellationToken).ConfigureAwait(false);
            try
            {
                FileThreadsDocument doc = await RequireStoredDocumentAsync(vault, filePath, cancellationToken).ConfigureAwait(false);

                (byte[]? diskBytes, string? currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

                if (diskBytes is not null && !string.Equals(doc.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
                {
                    string lfText = MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes));
                    (doc, _) = ReconcileDocumentAnchors(doc, lfText, currentSha);
                }

                var updatedThreads = new List<CommentThread>(doc.Threads.Count);

                foreach (CommentThread thread in doc.Threads)
                {
                    if (!targetSet.Contains(thread.Id))
                    {
                        updatedThreads.Add(thread);
                        continue;
                    }

                    // Mark draft user messages as Sent and attach BatchId
                    var updatedMessages = new List<ThreadMessage>(thread.Messages.Count);

                    foreach (ThreadMessage msg in thread.Messages)
                    {
                        if (msg.Role == AuthorRole.User && msg.DeliveryState == DeliveryState.Draft)
                        {
                            updatedMessages.Add(msg with
                            {
                                DeliveryState = DeliveryState.Sent,
                                BatchId = batchId
                            });
                        }
                        else
                        {
                            updatedMessages.Add(msg);
                        }
                    }

                    CommentThread staged = thread with
                    {
                        PendingState = PendingState.PendingAgent,
                        ActiveBatchId = batchId,
                        UpdatedAt = now,
                        Messages = updatedMessages
                    };

                    stagedThreads[thread.Id] = staged;
                    updatedThreads.Add(staged);
                }

                // Verify all expected threads were found in the document
                foreach (string tid in targetTids)
                {
                    if (!stagedThreads.ContainsKey(tid))
                    {
                        throw new ParleyNotFoundException($"Thread '{tid}' not found in '{filePath}'.", "thread_not_found");
                    }
                }

                FileThreadsDocument nextDoc = doc with
                {
                    UpdatedAt = now,
                    Threads = updatedThreads
                };

                await store.WriteFileThreadsAsync(vault, filePath, nextDoc, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        // Build ordered items with default contextLines = 8
        var items = new List<ReviewBatchItem>(distinctIds.Count);

        foreach (string tid in distinctIds)
        {
            string filePath = fileOrderForThread[tid];
            CommentThread staged = stagedThreads[tid];
            items.Add(await BuildBatchItemAsync(vault, filePath, staged, contextLines: 8, cancellationToken).ConfigureAwait(false));
        }

        string handoffPrompt = BuildHandoffPrompt(batchId, items);

        var manifest = new ReviewBatchManifest
        {
            BatchId = batchId,
            VaultId = vault.VaultId,
            VaultRoot = vault.CanonicalPath,
            TargetPtySessionId = request.TargetPtySessionId,
            HandoffPrompt = handoffPrompt,
            CreatedAtUtc = now,
            Items = items
        };

        await store.WriteBatchManifestAsync(vault.VaultId, manifest, cancellationToken).ConfigureAwait(false);

        foreach (ReviewBatchItem item in items)
        {
            eventSink.Publish(vault.VaultId, "thread.updated", filePath: item.FilePath, threadId: item.ThreadId, batchId: batchId);
        }

        eventSink.Publish(vault.VaultId, "batch.updated", batchId: batchId);

        return manifest;
    }

    public async Task<ReviewBatchManifest?> GetBatchAsync(
        string vaultId,
        string batchId,
        int contextLines = 8,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(batchId, nameof(batchId));
        VaultRegistrationEntry vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        ReviewBatchManifest? stored = await store.ReadBatchManifestAsync(vault.VaultId, batchId, cancellationToken).ConfigureAwait(false);

        if (stored is null)
        {
            return null;
        }

        int clampedContext = Math.Clamp(contextLines, 0, 200);
        var refreshedItems = new List<ReviewBatchItem>(stored.Items.Count);

        foreach (ReviewBatchItem item in stored.Items)
        {
            ThreadSummaryDto? liveThread = await GetThreadByIdAsync(vault.VaultId, item.ThreadId, contextLines: null, cancellationToken).ConfigureAwait(false);
            CommentThread thread = liveThread?.Thread ?? item.Thread;
            string currentFilePath = liveThread?.FilePath ?? item.FilePath;

            ReviewBatchItem rebuilt = await BuildBatchItemAsync(
                vault,
                currentFilePath,
                thread,
                clampedContext,
                cancellationToken,
                item.AnnotatedImagePath,
                item.CroppedImagePath).ConfigureAwait(false);
            refreshedItems.Add(rebuilt);
        }

        return stored with
        {
            VaultRoot = vault.CanonicalPath,
            Items = refreshedItems
        };
    }

    public ValueTask DisposeAsync()
    {
        disposed = true;

        return ValueTask.CompletedTask;
    }

    public static (string? Snippet, int? StartLine, int? EndLine) ExtractNumberedContextSnippet(
        string lfDocumentText,
        int anchorStartLine,
        int anchorEndLine,
        int contextLines)
    {
        if (string.IsNullOrEmpty(lfDocumentText))
        {
            return (null, null, null);
        }

        string[] lines = lfDocumentText.Split('\n');
        int totalLines = lines.Length;

        if (totalLines == 0)
        {
            return (null, null, null);
        }

        int targetStart = Math.Clamp(anchorStartLine, 1, totalLines);
        int targetEnd = Math.Clamp(Math.Max(anchorStartLine, anchorEndLine), targetStart, totalLines);

        int windowStart = Math.Max(1, targetStart - Math.Max(0, contextLines));
        int windowEnd = Math.Min(totalLines, targetEnd + Math.Max(0, contextLines));

        int lineNumWidth = Math.Max(4, windowEnd.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + 2);
        var sb = new StringBuilder();

        for (int lineNo = windowStart; lineNo <= windowEnd; lineNo++)
        {
            if (lineNo > windowStart)
            {
                sb.Append('\n');
            }

            bool isHighlighted = lineNo >= targetStart && lineNo <= targetEnd;
            string marker = isHighlighted ? ">> " : "   ";
            string numText = lineNo.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(lineNumWidth - 2);

            sb.Append(marker);
            sb.Append(numText);
            sb.Append(" | ");
            sb.Append(lines[lineNo - 1]);
        }

        return (sb.ToString(), windowStart, windowEnd);
    }

    private async Task<ReviewBatchItem> BuildBatchItemAsync(
        VaultRegistrationEntry vault,
        string normalizedFilePath,
        CommentThread thread,
        int contextLines,
        CancellationToken cancellationToken,
        string? annotatedImagePath = null,
        string? croppedImagePath = null)
    {
        string? surroundingContext = null;
        int? contextStartLine = null;
        int? contextEndLine = null;

        if (thread.Anchor is MarkdownTextAnchor mdAnchor)
        {
            string diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedFilePath, out _);

            if (File.Exists(diskPath))
            {
                string rawText = await File.ReadAllTextAsync(diskPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                string lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);
                (surroundingContext, contextStartLine, contextEndLine) = ExtractNumberedContextSnippet(
                    lfText,
                    mdAnchor.StartLine,
                    mdAnchor.EndLine,
                    contextLines);
            }
        }

        return new ReviewBatchItem
        {
            ThreadId = thread.Id,
            FilePath = normalizedFilePath,
            Thread = thread,
            SurroundingContext = surroundingContext,
            ContextStartLine = contextStartLine,
            ContextEndLine = contextEndLine,
            AnnotatedImagePath = annotatedImagePath,
            CroppedImagePath = croppedImagePath
        };
    }

    private static string BuildHandoffPrompt(string batchId, IReadOnlyList<ReviewBatchItem> items)
    {
        var groupedByFile = new List<(string FilePath, List<string> ThreadIds)>();
        var fileMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (ReviewBatchItem item in items)
        {
            if (!fileMap.TryGetValue(item.FilePath, out List<string>? ids))
            {
                ids = [];
                fileMap[item.FilePath] = ids;
                groupedByFile.Add((item.FilePath, ids));
            }

            ids.Add(item.ThreadId);
        }

        string itemNoun = items.Count == 1 ? "item" : "items";
        string fileNoun = groupedByFile.Count == 1 ? "file" : "files";

        var sb = new StringBuilder();
        sb.Append("[Vault Review Batch ").Append(batchId).Append(" \u2014 ").Append(items.Count).Append(' ').Append(itemNoun).Append(" across ").Append(groupedByFile.Count).Append(' ').Append(fileNoun).Append("]\nFiles:\n");

        foreach ((string filePath, List<string> threadIds) in groupedByFile)
        {
            string threadNoun = threadIds.Count == 1 ? "thread" : "threads";
            sb.Append("- ").Append(filePath).Append(" (").Append(threadIds.Count).Append(' ').Append(threadNoun).Append(": ").Append(string.Join(", ", threadIds)).Append(")\n");
        }

        sb.Append("\nRun `parley batch get ")
          .Append(batchId).Append("` to inspect all anchored quotes, line context, and conversation history.\n").Append("Respond in place using `parley thread reply` or `parley thread suggest`. You may resolve a thread only if YOU created it (e.g. a question the user has now answered) — never resolve threads the user created. Do NOT edit vault files directly unless explicitly asked in a comment.");

        return sb.ToString();
    }

    private static ThreadAnchor ResolveInitialAnchor(CreateThreadRequest request, string? lfDocText)
    {
        if (request.Anchor is not null)
        {
            return request.Anchor switch
            {
                MarkdownTextAnchor md => ValidateAndBindMarkdownAnchor(md, lfDocText),
                ImageRegionAnchor img => ValidateImageAnchor(img),
                ExcalidrawElementsAnchor exc => ValidateExcalidrawAnchor(exc),
                FileAnchor file => file with { Status = AnchorStatus.Attached },
                _ => request.Anchor
            };
        }

        if (!string.IsNullOrEmpty(request.Quote))
        {
            if (lfDocText is null)
            {
                throw new ParleyNotFoundException(
                    $"Vault file '{request.FilePath}' does not exist on disk to anchor quote.",
                    "vault_file_not_found");
            }

            MarkdownTextAnchor resolved = MarkdownAnchorEngine.CreateFromQuote(
                lfDocText,
                request.Quote,
                request.Prefix,
                request.Suffix,
                request.LineHint);

            if (resolved.Status == AnchorStatus.Orphaned)
            {
                throw new ParleyValidationException(
                    $"Quote could not be located in '{request.FilePath}'.",
                    "quote_not_found");
            }

            return resolved;
        }

        return new FileAnchor { Status = AnchorStatus.Attached };
    }

    private static MarkdownTextAnchor ValidateAndBindMarkdownAnchor(MarkdownTextAnchor md, string? lfDocText)
    {
        if (string.IsNullOrEmpty(md.Exact) && string.IsNullOrEmpty(md.CurrentText))
        {
            throw new ParleyValidationException("MarkdownTextAnchor requires a non-empty exact quote.", "invalid_anchor");
        }

        if (md.StartOffset < 0 || md.EndOffset < md.StartOffset)
        {
            throw new ParleyValidationException("MarkdownTextAnchor offsets must be non-negative with end_offset >= start_offset.", "invalid_anchor");
        }

        string exact = MarkdownAnchorEngine.NormalizeLineEndings(md.Exact);
        string current = string.IsNullOrEmpty(md.CurrentText) ? exact : MarkdownAnchorEngine.NormalizeLineEndings(md.CurrentText);

        MarkdownTextAnchor normalized = md with
        {
            Exact = exact,
            CurrentText = current,
            Prefix = MarkdownAnchorEngine.NormalizeLineEndings(md.Prefix ?? string.Empty),
            Suffix = MarkdownAnchorEngine.NormalizeLineEndings(md.Suffix ?? string.Empty),
            StartLine = Math.Max(1, md.StartLine),
            EndLine = Math.Max(1, md.EndLine)
        };

        return lfDocText is not null ? MarkdownAnchorEngine.Reconcile(normalized, lfDocText) : normalized;
    }

    private static ImageRegionAnchor ValidateImageAnchor(ImageRegionAnchor img)
    {
        if (double.IsNaN(img.X) || double.IsNaN(img.Y) || double.IsNaN(img.W) || double.IsNaN(img.H)
            || img.X < 0.0 || img.X > 1.0
            || img.Y < 0.0 || img.Y > 1.0
            || img.W < 0.0 || img.W > 1.0
            || img.H < 0.0 || img.H > 1.0)
        {
            throw new ParleyValidationException(
                "ImageRegionAnchor coordinates (x, y, w, h) must be normalized within [0.0, 1.0].",
                "invalid_anchor");
        }

        return img with { Status = AnchorStatus.Attached };
    }

    private static ExcalidrawElementsAnchor ValidateExcalidrawAnchor(ExcalidrawElementsAnchor exc)
    {
        if (exc.ElementIds is null || exc.ElementIds.Count == 0)
        {
            throw new ParleyValidationException(
                "ExcalidrawElementsAnchor requires at least one element_id.",
                "invalid_anchor");
        }

        return exc;
    }

    private static (FileThreadsDocument Document, bool AnchorsChanged) ReconcileDocumentAnchors(
        FileThreadsDocument stored,
        string lfDocText,
        string? newFileSha256)
    {
        bool anyAnchorChanged = false;
        var updatedThreads = new List<CommentThread>(stored.Threads.Count);

        foreach (CommentThread thread in stored.Threads)
        {
            if (thread.Anchor is MarkdownTextAnchor mdAnchor)
            {
                MarkdownTextAnchor reconciled = MarkdownAnchorEngine.Reconcile(mdAnchor, lfDocText);

                if (reconciled != mdAnchor)
                {
                    anyAnchorChanged = true;
                    updatedThreads.Add(thread with { Anchor = reconciled });
                }
                else
                {
                    updatedThreads.Add(thread);
                }
            }
            else
            {
                updatedThreads.Add(thread);
            }
        }

        FileThreadsDocument next = stored with
        {
            FileSha256 = newFileSha256,
            UpdatedAt = anyAnchorChanged ? DateTimeOffset.UtcNow : stored.UpdatedAt,
            Threads = updatedThreads
        };

        return (next, anyAnchorChanged);
    }

    private async Task<VaultRegistrationEntry> RequireVaultAsync(string vaultId, CancellationToken cancellationToken)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));
        VaultRegistrationEntry? vault = await GetVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        if (vault is null)
        {
            throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
        }

        return vault;
    }

    private async Task<string?> FindFilePathForThreadAsync(
        VaultRegistrationEntry vault,
        string threadId,
        CancellationToken cancellationToken)
    {
        if (threadIndex.TryGetValue(threadId, out (string VaultId, string NormalizedFilePath) cached)
            && string.Equals(cached.VaultId, vault.VaultId, StringComparison.Ordinal))
        {
            FileThreadsDocument? cachedDoc = await store.ReadFileThreadsAsync(vault, cached.NormalizedFilePath, cancellationToken).ConfigureAwait(false);

            if (cachedDoc is not null && cachedDoc.Threads.Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal)))
            {
                return cached.NormalizedFilePath;
            }
        }

        IReadOnlyList<FileThreadsDocument> allDocs = await store.ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);

        foreach (FileThreadsDocument doc in allDocs)
        {
            IndexThreads(vault.VaultId, doc.FilePath, doc.Threads);

            if (doc.Threads.Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal)))
            {
                return doc.FilePath;
            }
        }

        return null;
    }

    private async Task<string> RequireFilePathForThreadAsync(
        VaultRegistrationEntry vault,
        string threadId,
        CancellationToken cancellationToken)
    {
        string? path = await FindFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        if (path is null)
        {
            throw new ParleyNotFoundException($"Thread '{threadId}' not found in vault '{vault.VaultId}'.", "thread_not_found");
        }

        return path;
    }

    private async Task<FileThreadsDocument> RequireStoredDocumentAsync(
        VaultRegistrationEntry vault,
        string normalizedRelPath,
        CancellationToken cancellationToken)
    {
        FileThreadsDocument? doc = await store.ReadFileThreadsAsync(vault, normalizedRelPath, cancellationToken).ConfigureAwait(false);

        if (doc is null)
        {
            throw new ParleyNotFoundException($"No threads found for file '{normalizedRelPath}'.", "thread_not_found");
        }

        return doc;
    }

    private static int FindThreadIndexOrThrow(FileThreadsDocument doc, string threadId)
    {
        for (int i = 0; i < doc.Threads.Count; i++)
        {
            if (string.Equals(doc.Threads[i].Id, threadId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new ParleyNotFoundException($"Thread '{threadId}' not found in '{doc.FilePath}'.", "thread_not_found");
    }

    private static FileThreadsDocument ReplaceThreadInDocument(
        FileThreadsDocument doc,
        int index,
        CommentThread replacement,
        DateTimeOffset now)
    {
        var list = new List<CommentThread>(doc.Threads.Count);

        for (int i = 0; i < doc.Threads.Count; i++)
        {
            list.Add(i == index ? replacement : doc.Threads[i]);
        }

        return doc with
        {
            UpdatedAt = now,
            Threads = list
        };
    }

    private void IndexThreads(string vaultId, string normalizedFilePath, IReadOnlyList<CommentThread> threads)
    {
        foreach (CommentThread t in threads)
        {
            threadIndex[t.Id] = (vaultId, normalizedFilePath);
        }
    }

    private static async Task<(byte[]? Bytes, string? Sha256Hex)> ReadVaultFileBytesAndShaAsync(
        string diskPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(diskPath))
        {
            return (null, null);
        }

        byte[] bytes = await File.ReadAllBytesAsync(diskPath, cancellationToken).ConfigureAwait(false);

        return (bytes, ComputeSha256Hex(bytes));
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);

        return Convert.ToHexStringLower(hash);
    }

    private static int CountNewlines(string lfText)
    {
        int count = 0;

        foreach (char ch in lfText)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }
}
