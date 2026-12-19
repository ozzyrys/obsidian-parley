using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Parley.Core.Anchoring;
using Parley.Core.Diffing;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;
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
                            StorageMode = request.StorageMode ?? StorageMode.VaultHiddenFolder,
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
            store.CleanStaleTempFiles(extraRoot: store.ResolveThreadsRootDirectory(updatedEntry));
        }

        return updatedEntry;
    }

    public async Task<VaultRegistrationEntry?> GetVaultAsync(string vaultId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (string.IsNullOrWhiteSpace(vaultId))
        {
            return null;
        }

        var registry = await store.ReadVaultRegistryAsync(cancellationToken).ConfigureAwait(false);

        return registry.Vaults.FirstOrDefault(v => string.Equals(v.VaultId, vaultId, StringComparison.Ordinal));
    }

    public async Task<VaultRegistrationEntry?> FindVaultByWorkingDirectoryAsync(string workingDirectory, CancellationToken cancellationToken = default)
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
            probe = normalizedProbe[..lastSlash];

            if (probe.EndsWith(':'))
            {
                break;
            }
        }

        return null;
    }

    public async Task<FileThreadsDocument> GetFileThreadsAsync(string vaultId, string relativeFilePath, CancellationToken cancellationToken = default)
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

    public async Task<bool> ReconcileDiskFileIfTrackedAsync(string vaultId, string relativeFilePath, CancellationToken cancellationToken = default)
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

    private async Task<(FileThreadsDocument Doc, bool Reconciled)> LoadFileThreadsWithReconciliationAsync(VaultRegistrationEntry vault, string relativeFilePath, CancellationToken cancellationToken)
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

    public async Task<IReadOnlyList<ThreadSummaryDto>> ListThreadsAsync(string vaultId, string? relativeFilePath, ThreadStatus? status, bool pendingOnly, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<FileThreadsDocument> docs;

        if (!string.IsNullOrWhiteSpace(relativeFilePath))
        {
            var single = await GetFileThreadsAsync(vault.VaultId, relativeFilePath, cancellationToken).ConfigureAwait(false);
            docs = single.Threads.Count > 0 ? [single] : [];
        }
        else
        {
            docs = await store.ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);
        }

        var list = new List<ThreadSummaryDto>();

        foreach (var doc in docs)
        {
            IndexThreads(vault.VaultId, doc.FilePath, doc.Threads);

            foreach (var thread in doc.Threads)
            {
                if (status.HasValue && thread.Status != status.Value)
                {
                    continue;
                }

                if (pendingOnly && thread.PendingState != PendingState.PendingAgent)
                {
                    continue;
                }

                list.Add(new()
                {
                    FilePath = doc.FilePath,
                    Thread = thread
                });
            }
        }

        var batchTargets = await LoadBatchSessionTargetsAsync(vault.VaultId, list, cancellationToken).ConfigureAwait(false);

        if (batchTargets is not null)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Thread.ActiveBatchId is string batchId && batchTargets.TryGetValue(batchId, out var targetSessionId))
                {
                    list[i] = list[i] with { TargetPtySessionId = targetSessionId };
                }
            }
        }

        return list;
    }

    public async Task<int> CountPendingAgentThreadsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var registry = await store.ReadVaultRegistryAsync(cancellationToken).ConfigureAwait(false);

        var count = 0;

        foreach (var vault in registry.Vaults)
        {
            var docs = await store.ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);

            foreach (var doc in docs)
            {
                foreach (var thread in doc.Threads)
                {
                    if (thread.PendingState == PendingState.PendingAgent)
                    {
                        count++;
                    }
                }
            }
        }

        return count;
    }

    public async Task<ThreadSummaryDto?> GetThreadByIdAsync(string vaultId, string threadId, int? contextLines = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        var normalizedPath = await FindFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        if (normalizedPath is null)
        {
            return null;
        }

        var doc = await GetFileThreadsAsync(vault.VaultId, normalizedPath, cancellationToken).ConfigureAwait(false);
        var thread = doc.Threads.FirstOrDefault(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));

        if (thread is null)
        {
            return null;
        }

        string? surroundingContext = null;
        int? contextStartLine = null;
        int? contextEndLine = null;

        if (contextLines is > 0 && thread.Anchor is MarkdownTextAnchor mdAnchor)
        {
            var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, doc.FilePath, out _);

            if (File.Exists(diskPath))
            {
                var rawText = await File.ReadAllTextAsync(diskPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                var lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);
                (surroundingContext, contextStartLine, contextEndLine) = ExtractNumberedContextSnippet(
                    lfText,
                    mdAnchor.StartLine,
                    mdAnchor.EndLine,
                    contextLines.Value);
            }
        }

        var summary = new ThreadSummaryDto
        {
            FilePath = doc.FilePath,
            Thread = thread,
            SurroundingContext = surroundingContext,
            ContextStartLine = contextStartLine,
            ContextEndLine = contextEndLine
        };

        var batchTargets = await LoadBatchSessionTargetsAsync(vault.VaultId, [summary], cancellationToken).ConfigureAwait(false);

        if (batchTargets is not null && thread.ActiveBatchId is string batchId && batchTargets.TryGetValue(batchId, out var targetSessionId))
        {
            summary = summary with { TargetPtySessionId = targetSessionId };
        }

        return summary;
    }

    /// <summary>
    /// Builds a batchId → target PTY session id map from the vault's persisted batch manifests,
    /// so thread listings can report which session a pending thread was dispatched to. Returns
    /// null when no summary carries an active batch, letting callers skip the manifest load
    /// entirely; headless manifests (no PTY target) are omitted from the map.
    /// </summary>
    private async Task<Dictionary<string, string>?> LoadBatchSessionTargetsAsync(string vaultId, IReadOnlyList<ThreadSummaryDto> summaries, CancellationToken cancellationToken)
    {
        var anyActiveBatch = false;

        foreach (var summary in summaries)
        {
            if (summary.Thread.ActiveBatchId is not null)
            {
                anyActiveBatch = true;
                break;
            }
        }

        if (!anyActiveBatch)
        {
            return null;
        }

        var manifests = await store.ReadAllBatchManifestsAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var targets = new Dictionary<string, string>(manifests.Count, StringComparer.Ordinal);

        foreach (var manifest in manifests)
        {
            if (manifest.TargetPtySessionId is not null)
            {
                targets[manifest.BatchId] = manifest.TargetPtySessionId;
            }
        }

        return targets;
    }

    public async Task<ThreadSummaryDto> CreateThreadAsync(string vaultId, CreateThreadRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var hasInitialBody = !string.IsNullOrWhiteSpace(request.Body);

        if (!hasInitialBody && request.SuggestedReplacement is not null)
        {
            throw new ParleyValidationException(
                "Inline replacement suggestions require a non-blank initial comment body.",
                "suggestion_requires_body");
        }

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.FilePath, out var normalizedRel);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread createdThread;
        var hasSuggestion = false;
        ThreadMessage? initialMessage = null;

        try
        {
            var (diskBytes, currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);
            var lfDocText = diskBytes is not null ? MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes)) : null;

            var resolvedAnchor = ResolveInitialAnchor(request, lfDocText);

            var now = DateTimeOffset.UtcNow;
            var threadId = IdGenerator.NewThreadId();
            var messageId = IdGenerator.NewMessageId();

            var isAgent = request.AuthorRole == AuthorRole.Agent;

            // Absent/blank body -> empty thread staged Idle (the Draft state requires >=1 draft message).
            var pendingState = hasInitialBody
                ? (isAgent ? PendingState.Idle : request.PendingState)
                : PendingState.Idle;

            if (hasInitialBody)
            {
                var deliveryState = isAgent ? DeliveryState.Delivered : (pendingState == PendingState.Draft ? DeliveryState.Draft : DeliveryState.Sent);

                initialMessage = new ThreadMessage
                {
                    Id = messageId,
                    Role = request.AuthorRole,
                    AuthorName = string.IsNullOrWhiteSpace(request.AuthorName)
                        ? (isAgent ? "agent" : "user")
                        : request.AuthorName.Trim(),
                    Body = request.Body!,
                    DeliveryState = deliveryState,
                    BatchId = null,
                    CreatedAt = now
                };
            }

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

                var normalizedReplacement = MarkdownAnchorEngine.NormalizeLineEndings(request.SuggestedReplacement);
                suggestion = new()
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

            createdThread = new()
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
                Messages = hasInitialBody ? [initialMessage!] : [],
                Suggestion = suggestion,
                Tags = TagNormalizer.Normalize(request.Tags)
            };

            var existing = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            List<CommentThread> threads;

            if (existing is not null)
            {
                if (lfDocText is not null && !string.Equals(existing.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
                {
                    (existing, _) = ReconcileDocumentAnchors(existing, lfDocText, currentSha);
                }

                threads = new(existing.Threads.Count + 1);
                threads.AddRange(existing.Threads);
            }
            else
            {
                threads = new(1);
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

        if (initialMessage is not null && request.NotifyUser && request.AuthorRole == AuthorRole.Agent)
        {
            PublishQuestionAsked(vault.VaultId, normalizedRel, createdThread.Id, initialMessage.AuthorName, request.Body!);
        }

        return new()
        {
            FilePath = normalizedRel,
            Thread = createdThread
        };
    }

    public async Task<ThreadSummaryDto> AddCommentAsync(string vaultId, string threadId, AddCommentRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        if (string.IsNullOrWhiteSpace(request.Body))
        {
            throw new ParleyValidationException("Comment body must not be empty.", "empty_body");
        }

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;
        string? completedBatchId = null;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

            var now = DateTimeOffset.UtcNow;
            var isAgent = request.AuthorRole == AuthorRole.Agent;

            PendingState nextPendingState;
            DeliveryState deliveryState;
            bool unread;
            string? nextActiveBatchId;

            if (isAgent)
            {
                // Agent replies are always Delivered; trusting a client-supplied
                // PendingState here could strand a thread in Draft with zero draft
                // messages (the invariant DeleteCommentAsync guards).
                nextPendingState = PendingState.Idle;
                deliveryState = DeliveryState.Delivered;
                unread = true;
                completedBatchId = current.ActiveBatchId;
                nextActiveBatchId = null;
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

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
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

        if (request.NotifyUser && request.AuthorRole == AuthorRole.Agent)
        {
            PublishQuestionAsked(vault.VaultId, normalizedRel, threadId, updatedThread.Messages[^1].AuthorName, request.Body);
        }

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> UpdateCommentAsync(string vaultId, string threadId, string commentId, string body, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        ParleyPaths.ValidateIdentifier(commentId, nameof(commentId));

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new ParleyValidationException("Comment body must not be empty.", "empty_body");
        }

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

            var msgIdx = FindMessageIndexOrThrow(current, commentId);
            var message = current.Messages[msgIdx];

            if (message.DeliveryState != DeliveryState.Draft)
            {
                throw new ParleyConflictException(
                    $"Comment '{commentId}' is not editable: only draft messages can be updated.",
                    "comment_not_draft");
            }

            var now = DateTimeOffset.UtcNow;
            var updatedMessage = message with { Body = body };

            var messages = new List<ThreadMessage>(current.Messages.Count);

            for (var i = 0; i < current.Messages.Count; i++)
            {
                messages.Add(i == msgIdx ? updatedMessage : current.Messages[i]);
            }

            updatedThread = current with
            {
                UpdatedAt = now,
                Messages = messages
            };

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task DeleteCommentAsync(string vaultId, string threadId, string commentId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        ParleyPaths.ValidateIdentifier(commentId, nameof(commentId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        bool threadDeleted;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

            var msgIdx = FindMessageIndexOrThrow(current, commentId);
            var message = current.Messages[msgIdx];

            if (message.DeliveryState != DeliveryState.Draft)
            {
                throw new ParleyConflictException(
                    $"Comment '{commentId}' is not deletable: only draft messages can be deleted.",
                    "comment_not_draft");
            }

            // Last message of a draft-pending thread: drop the whole thread (same mechanics as DeleteThreadAsync).
            if (current.Messages.Count == 1 && current.PendingState == PendingState.Draft)
            {
                if (doc.Threads.Count == 1)
                {
                    await store.DeleteFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var remaining = new List<CommentThread>(doc.Threads.Count - 1);

                    for (var i = 0; i < doc.Threads.Count; i++)
                    {
                        if (i != idx)
                        {
                            remaining.Add(doc.Threads[i]);
                        }
                    }

                    var nextDoc = doc with { UpdatedAt = DateTimeOffset.UtcNow, Threads = remaining };
                    await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
                }

                threadIndex.TryRemove(threadId, out _);
                threadDeleted = true;
            }
            else
            {
                var messages = new List<ThreadMessage>(current.Messages.Count - 1);

                for (var i = 0; i < current.Messages.Count; i++)
                {
                    if (i != msgIdx)
                    {
                        messages.Add(current.Messages[i]);
                    }
                }

                var now = DateTimeOffset.UtcNow;

                // Deleting the last draft message leaves no drafts in the thread: revert to Idle
                // (same default as AddCommentAsync's agent-reply branch) so the invariant
                // "PendingState.Draft implies at least one draft message" holds.
                var hasRemainingDraft = messages.Any(m => m.Role == AuthorRole.User && m.DeliveryState == DeliveryState.Draft);
                var updatedThread = current with
                {
                    UpdatedAt = now,
                    Messages = messages,
                    PendingState = current.PendingState == PendingState.Draft && !hasRemainingDraft
                        ? PendingState.Idle
                        : current.PendingState
                };

                var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
                await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
                threadDeleted = false;
            }
        }
        finally
        {
            gate.Release();
        }

        if (threadDeleted)
        {
            eventSink.Publish(vault.VaultId, "thread.deleted", filePath: normalizedRel, threadId: threadId);
        }
        else
        {
            eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);
        }
    }

    public async Task<ThreadSummaryDto> AddSuggestionAsync(string vaultId, string threadId, AddSuggestionRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        ArgumentNullException.ThrowIfNull(request.ReplacementText);

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedRel, out _);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;
        string? completedBatchId = null;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            // Reconcile against current disk text before snapshotting OldText
            var (diskBytes, currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

            if (diskBytes is not null && !string.Equals(doc.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
            {
                var lfText = MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes));
                (doc, _) = ReconcileDocumentAnchors(doc, lfText, currentSha);
            }

            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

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

            var now = DateTimeOffset.UtcNow;
            string? sourceMessageId = null;
            var nextMessages = current.Messages;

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

            var normalizedReplacement = MarkdownAnchorEngine.NormalizeLineEndings(request.ReplacementText);
            var oldText = mdAnchor.CurrentText;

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

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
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

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> DecideSuggestionAsync(string vaultId, string threadId, string suggestionId, SuggestionDecisionRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));
        ParleyPaths.ValidateIdentifier(suggestionId, nameof(suggestionId));

        var action = request.Action?.Trim().ToLowerInvariant() ?? string.Empty;

        if (action is not ("accept" or "reject"))
        {
            throw new ParleyValidationException(
                $"Invalid suggestion decision action '{request.Action}'. Expected 'accept' or 'reject'.",
                "invalid_action");
        }

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedRel, out _);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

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

            var now = DateTimeOffset.UtcNow;

            if (action == "reject")
            {
                var rejected = current.Suggestion with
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

                var rejectedDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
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

                var suggestion = current.Suggestion;
                var newLfReplacement = MarkdownAnchorEngine.NormalizeLineEndings(suggestion.ReplacementText);

                var nextFileSha = doc.FileSha256;
                string? patchedLfDoc = null;
                var patchStartOffset = mdAnchor.StartOffset;
                var patchOldEndOffset = mdAnchor.EndOffset;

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
                    var rawBytes = await File.ReadAllBytesAsync(diskPath, cancellationToken).ConfigureAwait(false);
                    var rawText = Encoding.UTF8.GetString(rawBytes);
                    var usesCrLf = MarkdownAnchorEngine.UsesCrLf(rawText);
                    var lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);

                    // BUG-02: reconcile the whole doc against current disk text
                    // before patching, so sibling anchors shift from fresh offsets
                    // instead of stale stored ones. Without this, stamping the
                    // patched SHA below would suppress later reconciliation of
                    // drifted siblings.
                    var currentSha = ComputeSha256Hex(rawBytes);
                    if (!string.Equals(doc.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
                    {
                        (doc, _) = ReconcileDocumentAnchors(doc, lfText, currentSha);
                        idx = FindThreadIndexOrThrow(doc, threadId);
                        current = doc.Threads[idx];
                        mdAnchor = current.Anchor is MarkdownTextAnchor reconciledAnchor
                            ? reconciledAnchor
                            : throw new ParleyValidationException(
                                "Cannot accept suggestion on a non-markdown_text anchor.",
                                "invalid_suggestion_target");
                    }

                    // Re-run Tier 1/2 resolution against current disk text
                    var resolved = MarkdownAnchorEngine.Reconcile(mdAnchor, lfText);

                    if (resolved.Status == AnchorStatus.Orphaned
                        || resolved.StartOffset < 0
                        || resolved.EndOffset > lfText.Length)
                    {
                        throw new ParleyConflictException(
                            "Target text in vault file has changed since the suggestion was proposed and no longer matches old_text.",
                            "suggestion_conflict");
                    }

                    var currentSlice = lfText.Substring(resolved.StartOffset, resolved.EndOffset - resolved.StartOffset);
                    if (!string.Equals(currentSlice, suggestion.OldText, StringComparison.Ordinal)
                        && !MarkdownAnchorEngine.HorizontalWhitespaceEquals(currentSlice.AsSpan(), suggestion.OldText.AsSpan()))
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

                    var diskFormattedReplacement = usesCrLf ? newLfReplacement.Replace("\n", "\r\n", StringComparison.Ordinal) : newLfReplacement;

                    var rawStart = MarkdownAnchorEngine.MapLfOffsetToRawOffset(rawText, patchStartOffset);
                    var rawEnd = MarkdownAnchorEngine.MapLfOffsetToRawOffset(rawText, patchOldEndOffset);

                    var patchedRaw = string.Concat(
                        rawText.AsSpan(0, rawStart),
                        diskFormattedReplacement.AsSpan(),
                        rawText.AsSpan(rawEnd));

                    var patchedBytes = Encoding.UTF8.GetBytes(patchedRaw);
                    await FileSystemCommentStore.AtomicWriteBytesAsync(diskPath, patchedBytes, cancellationToken).ConfigureAwait(false);
                    nextFileSha = ComputeSha256Hex(patchedBytes);
                }
                else
                {
                    if (request.AppliedStartOffset is >= 0)
                    {
                        patchStartOffset = request.AppliedStartOffset.Value;
                        patchOldEndOffset = request.AppliedEndOffset is int endOff && endOff >= patchStartOffset
                            ? endOff
                            : patchStartOffset + suggestion.OldText.Length;
                    }

                    if (!string.IsNullOrEmpty(request.DocumentText))
                    {
                        patchedLfDoc = MarkdownAnchorEngine.NormalizeLineEndings(request.DocumentText);
                    }

                    var (diskBytes, diskSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

                    if (diskBytes is not null)
                    {
                        nextFileSha = diskSha;

                        if (patchedLfDoc is null)
                        {
                            var maybeSavedLf = MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes));

                            if (patchStartOffset >= 0
                                && patchStartOffset + newLfReplacement.Length <= maybeSavedLf.Length
                                && maybeSavedLf.AsSpan(patchStartOffset, newLfReplacement.Length).SequenceEqual(newLfReplacement.AsSpan()))
                            {
                                patchedLfDoc = maybeSavedLf;
                            }
                            else
                            {
                                var foundIdx = maybeSavedLf.IndexOf(newLfReplacement, StringComparison.Ordinal);

                                if (foundIdx >= 0 && maybeSavedLf.IndexOf(newLfReplacement, foundIdx + 1, StringComparison.Ordinal) < 0)
                                {
                                    patchStartOffset = foundIdx;
                                    var explicitSpanLen = request.AppliedStartOffset is int s && request.AppliedEndOffset is int e && e >= s
                                        ? e - s
                                        : suggestion.OldText.Length;
                                    patchOldEndOffset = foundIdx + explicitSpanLen;
                                    patchedLfDoc = maybeSavedLf;
                                }
                            }
                        }
                    }

                    // MIN-CORE-5: the patch region must match the suggestion's
                    // old_text length (or a verified editor-supplied span /
                    // whitespace-normalized anchor span), otherwise the sibling
                    // shift delta would be computed from a bogus span.
                    var actualSpanLen = patchOldEndOffset - patchStartOffset;
                    var hasExplicitEditorSpan = request.AppliedStartOffset is int expStart && expStart >= 0
                        && request.AppliedEndOffset is int expEnd && expEnd > expStart
                        && patchedLfDoc is not null
                        && patchStartOffset + newLfReplacement.Length <= patchedLfDoc.Length
                        && patchedLfDoc.AsSpan(patchStartOffset, newLfReplacement.Length).SequenceEqual(newLfReplacement.AsSpan());
                    var matchesWhitespaceNormalizedAnchor = actualSpanLen == mdAnchor.CurrentText.Length
                        && MarkdownAnchorEngine.HorizontalWhitespaceEquals(mdAnchor.CurrentText.AsSpan(), suggestion.OldText.AsSpan());

                    if (actualSpanLen != suggestion.OldText.Length && !hasExplicitEditorSpan && !matchesWhitespaceNormalizedAnchor)
                    {
                        throw new ParleyConflictException(
                            "The anchor's stored span no longer matches the suggestion's old_text; cannot safely shift sibling anchors.",
                            "suggestion_conflict");
                    }
                }

                // MIN-CORE-5: derive the shift delta from the ACTUAL patched region
                // so a drifted anchor cannot shift siblings by a delta that does not
                // match what was replaced.
                var lengthDelta = newLfReplacement.Length - (patchOldEndOffset - patchStartOffset);

                var newEndOffset = patchStartOffset + newLfReplacement.Length;
                var (newStartLine, newEndLine) = patchedLfDoc is not null ? MarkdownAnchorEngine.ComputeLineSpan(patchedLfDoc, patchStartOffset, newEndOffset) : (mdAnchor.StartLine, mdAnchor.StartLine + CountNewlines(newLfReplacement));

                var updatedPrefix = mdAnchor.Prefix;
                var updatedSuffix = mdAnchor.Suffix;

                if (patchedLfDoc is not null)
                {
                    var prefStart = Math.Max(0, patchStartOffset - MarkdownAnchorEngine.ContextRadiusChars);
                    var suffEnd = Math.Min(patchedLfDoc.Length, newEndOffset + MarkdownAnchorEngine.ContextRadiusChars);
                    updatedPrefix = patchedLfDoc.Substring(prefStart, patchStartOffset - prefStart);
                    updatedSuffix = patchedLfDoc.Substring(newEndOffset, suffEnd - newEndOffset);
                }

                var acceptedAnchor = mdAnchor with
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

                var acceptedSuggestion = suggestion with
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

                var lineDelta = CountNewlines(newLfReplacement) - CountNewlines(suggestion.OldText);
                var updatedThreads = new List<CommentThread>(doc.Threads.Count);

                for (var i = 0; i < doc.Threads.Count; i++)
                {
                    if (i == idx)
                    {
                        updatedThreads.Add(updatedThread);
                        continue;
                    }

                    var sibling = doc.Threads[i];

                    if (sibling.Anchor is MarkdownTextAnchor sibMd)
                    {
                        if (sibMd.StartOffset >= patchOldEndOffset)
                        {
                            var shiftedStart = sibMd.StartOffset + lengthDelta;
                            var shiftedEnd = sibMd.EndOffset + lengthDelta;

                            // The shifted slice must still match the sibling's
                            // current text; otherwise the shift landed on the wrong
                            // text (e.g. a sibling that drifted from an external
                            // edit), so re-reconcile against the patched doc instead
                            // of trusting the shift or stamping a stale SHA.
                            if (patchedLfDoc is not null && !IsShiftedSliceVerified(patchedLfDoc, shiftedStart, shiftedEnd, sibMd))
                            {
                                sibling = sibling with
                                {
                                    Anchor = MarkdownAnchorEngine.Reconcile(sibMd, patchedLfDoc)
                                };
                            }
                            else
                            {
                                var (sibStartLine, sibEndLine) = patchedLfDoc is not null ? MarkdownAnchorEngine.ComputeLineSpan(patchedLfDoc, shiftedStart, shiftedEnd) : (Math.Max(1, sibMd.StartLine + lineDelta), Math.Max(1, sibMd.EndLine + lineDelta));

                                var sibPrefix = sibMd.Prefix;
                                var sibSuffix = sibMd.Suffix;

                                if (patchedLfDoc is not null && shiftedStart >= 0 && shiftedEnd <= patchedLfDoc.Length)
                                {
                                    var pStart = Math.Max(0, shiftedStart - MarkdownAnchorEngine.ContextRadiusChars);
                                    var sEnd = Math.Min(patchedLfDoc.Length, shiftedEnd + MarkdownAnchorEngine.ContextRadiusChars);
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

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> ResolveThreadAsync(string vaultId, string threadId, ResolveThreadRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;
        string? completedBatchId = null;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

            // Guardrail: an agent may only resolve/reopen threads it created itself
            // (authorship = first message's role). User-created threads are user-only.
            if (request.AuthorRole == AuthorRole.Agent)
            {
                var createdByAgent = current.Messages.Count > 0 && current.Messages[0].Role == AuthorRole.Agent;
                if (!createdByAgent)
                {
                    throw new ParleyValidationException(
                        "Agents can only resolve or reopen threads they created themselves.",
                        "agent_resolve_forbidden");
                }
            }

            var now = DateTimeOffset.UtcNow;
            var nextMessages = current.Messages;
            var isAgent = request.AuthorRole == AuthorRole.Agent;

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

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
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

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<bool> DeleteThreadAsync(string vaultId, string threadId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await FindFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        if (normalizedRel is null)
        {
            return false;
        }

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        var deleted = false;

        try
        {
            var doc = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);

            if (doc is not null)
            {
                var idx = -1;

                for (var i = 0; i < doc.Threads.Count; i++)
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

                        for (var i = 0; i < doc.Threads.Count; i++)
                        {
                            if (i != idx)
                            {
                                remaining.Add(doc.Threads[i]);
                            }
                        }

                        var nextDoc = doc with { UpdatedAt = DateTimeOffset.UtcNow, Threads = remaining };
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

    public async Task<ThreadSummaryDto> SetThreadUnreadAsync(string vaultId, string threadId, bool unread, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];
            var now = DateTimeOffset.UtcNow;

            updatedThread = current with
            {
                Unread = unread,
                UpdatedAt = current.Unread != unread ? now : current.UpdatedAt
            };

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, updatedThread.UpdatedAt);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> SetThreadTagsAsync(string vaultId, string threadId, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];
            var now = DateTimeOffset.UtcNow;

            updatedThread = current with
            {
                Tags = TagNormalizer.Normalize(tags),
                UpdatedAt = now
            };

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<ThreadSummaryDto> ReanchorThreadAsync(string vaultId, string threadId, ReanchorThreadRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Anchor);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedRel, out _);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

            // MIN-CORE-3: route client-supplied anchors through the same validation
            // and reconciliation path CreateThreadAsync uses — unresolvable markdown
            // anchors orphan instead of being force-stamped Attached, and invalid
            // anchors are rejected.
            var (diskBytes, _) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);
            var lfDocText = diskBytes is not null
                ? MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes))
                : null;

            var nextAnchor = request.Anchor switch
            {
                MarkdownTextAnchor md => ValidateAndBindMarkdownAnchor(md, lfDocText),
                ImageRegionAnchor img => ValidateImageAnchor(img),
                ExcalidrawElementsAnchor exc => ValidateExcalidrawAnchor(exc),
                FileAnchor file => file with { Status = AnchorStatus.Attached },
                _ => request.Anchor
            };

            var updatedSuggestion = current.Suggestion;
            if (updatedSuggestion is { Status: SuggestionStatus.Pending } pending
                && nextAnchor is MarkdownTextAnchor reanchoredMd
                && reanchoredMd.Status != AnchorStatus.Orphaned)
            {
                updatedSuggestion = pending with
                {
                    OldText = reanchoredMd.CurrentText,
                    DiffSpans = WordDiffEngine.ComputeDiff(reanchoredMd.CurrentText, pending.ReplacementText)
                };
            }

            var now = DateTimeOffset.UtcNow;
            updatedThread = current with
            {
                Anchor = nextAnchor,
                Suggestion = updatedSuggestion,
                UpdatedAt = now
            };

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "anchors.reconciled", filePath: normalizedRel, threadId: threadId);

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public async Task<FileThreadsDocument> ReconcileBufferAsync(string vaultId, ReconcileBufferRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.DocumentText);

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        _ = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.FilePath, out var normalizedRel);

        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        try
        {
            var stored = await store.ReadFileThreadsAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var lfText = MarkdownAnchorEngine.NormalizeLineEndings(request.DocumentText);
            var bufferSha = ComputeSha256Hex(Encoding.UTF8.GetBytes(request.DocumentText));

            if (stored is null)
            {
                return new()
                {
                    SchemaVersion = 1,
                    FilePath = normalizedRel,
                    FileSha256 = bufferSha,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Threads = []
                };
            }

            // MIN-CORE-2: anchors were reconciled against the caller's buffer, so
            // stamp the buffer's SHA — stamping the stale disk SHA would hand the
            // plugin a self-inconsistent document.
            var (reconciled, _) = ReconcileDocumentAnchors(stored, lfText, bufferSha);

            return reconciled;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RenamePathAsync(string vaultId, RenameFileRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);
        _ = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.OldPath, out var normalizedOld);
        _ = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, request.NewPath, out var normalizedNew);

        await renameGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var relocated = await store.RenamePathAsync(vault, normalizedOld, normalizedNew, cancellationToken).ConfigureAwait(false);

            foreach (var (oldFile, newFile) in relocated)
            {
                foreach (var kvp in threadIndex)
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

    public async Task<ReviewBatchManifest> CreateBatchAsync(string vaultId, CreateBatchRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        if (request.ThreadIds is null || request.ThreadIds.Count == 0)
        {
            throw new ParleyValidationException("A review batch requires at least one thread_id.", "empty_batch");
        }

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        var distinctIds = new List<string>(request.ThreadIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawId in request.ThreadIds)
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

        foreach (var tid in distinctIds)
        {
            var filePath = await RequireFilePathForThreadAsync(vault, tid, cancellationToken).ConfigureAwait(false);
            fileOrderForThread[tid] = filePath;

            if (!threadsByFile.TryGetValue(filePath, out var list))
            {
                list = [];
                threadsByFile[filePath] = list;
            }

            list.Add(tid);
        }

        var batchId = IdGenerator.NewBatchId();
        var now = DateTimeOffset.UtcNow;
        var stagedThreads = new Dictionary<string, CommentThread>(StringComparer.Ordinal);
        var sortedFilePaths = threadsByFile.Keys.OrderBy(static p => p, StringComparer.Ordinal).ToList();
        var stagedFiles = new List<(string FilePath, FileThreadsDocument Original, FileThreadsDocument Next)>();
        var writtenSidecars = new List<string>();

        async Task RollbackSidecarsAsync()
        {
            foreach (var written in writtenSidecars)
            {
                var original = stagedFiles.Find(f => string.Equals(f.FilePath, written, StringComparison.Ordinal)).Original;

                try
                {
                    // Best effort with CancellationToken.None: the failing
                    // operation may have been cancelled, but cleanup must still
                    // run.
                    await store.WriteFileThreadsAsync(vault, written, original, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Keep rolling back the remaining sidecars.
                }
            }
        }

        List<ReviewBatchItem> items;
        ReviewBatchManifest manifest;

        // BUG-03: hold every involved file gate in one deterministic order (the
        // store dedupes and sorts by its path comparer), stage the whole batch in
        // memory, and only write sidecars once everything validated. The manifest
        // is written last and any failure rolls back the sidecars already written,
        // so no thread is left PendingAgent pointing at a batch whose manifest
        // never exists (the manifest-driven orphan sweep could never clean those).
        var gates = await store.AcquireFileGatesAsync(vault, sortedFilePaths, cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var filePath in sortedFilePaths)
            {
                var targetTids = threadsByFile[filePath];
                var targetSet = new HashSet<string>(targetTids, StringComparer.Ordinal);
                var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, filePath, out _);

                var doc = await RequireStoredDocumentAsync(vault, filePath, cancellationToken).ConfigureAwait(false);

                var (diskBytes, currentSha) = await ReadVaultFileBytesAndShaAsync(diskPath, cancellationToken).ConfigureAwait(false);

                if (diskBytes is not null && !string.Equals(doc.FileSha256, currentSha, StringComparison.OrdinalIgnoreCase))
                {
                    var lfText = MarkdownAnchorEngine.NormalizeLineEndings(Encoding.UTF8.GetString(diskBytes));
                    (doc, _) = ReconcileDocumentAnchors(doc, lfText, currentSha);
                }

                var updatedThreads = new List<CommentThread>(doc.Threads.Count);

                foreach (var thread in doc.Threads)
                {
                    if (!targetSet.Contains(thread.Id))
                    {
                        updatedThreads.Add(thread);
                        continue;
                    }

                    // Mark draft user messages as Sent and attach BatchId. For a
                    // thread already PendingAgent (re-batching), also retag the
                    // replaced batch's Sent messages so revert/unsend keeps
                    // matching them against the thread's new ActiveBatchId.
                    var isRebatch = thread.PendingState == PendingState.PendingAgent && thread.ActiveBatchId is not null;
                    var updatedMessages = new List<ThreadMessage>(thread.Messages.Count);

                    foreach (var msg in thread.Messages)
                    {
                        if (msg.Role == AuthorRole.User && msg.DeliveryState == DeliveryState.Draft)
                        {
                            updatedMessages.Add(msg with
                            {
                                DeliveryState = DeliveryState.Sent,
                                BatchId = batchId
                            });
                        }
                        else if (isRebatch
                            && msg.Role == AuthorRole.User
                            && msg.DeliveryState == DeliveryState.Sent
                            && string.Equals(msg.BatchId, thread.ActiveBatchId, StringComparison.Ordinal))
                        {
                            updatedMessages.Add(msg with { BatchId = batchId });
                        }
                        else
                        {
                            updatedMessages.Add(msg);
                        }
                    }

                    var staged = thread with
                    {
                        PendingState = PendingState.PendingAgent,
                        ActiveBatchId = batchId,
                        UpdatedAt = now,
                        Messages = updatedMessages
                    };

                    stagedThreads[thread.Id] = staged;
                    updatedThreads.Add(staged);
                }

                stagedFiles.Add((filePath, doc, doc with
                {
                    UpdatedAt = now,
                    Threads = updatedThreads
                }));
            }

            // Verify all expected threads were found before writing anything.
            foreach (var tid in distinctIds)
            {
                if (!stagedThreads.ContainsKey(tid))
                {
                    throw new ParleyNotFoundException(
                        $"Thread '{tid}' not found in '{fileOrderForThread[tid]}'.",
                        "thread_not_found");
                }
            }

            // Single commit region: sidecar writes, item build, manifest build and
            // manifest write share one rollback so no failure window (e.g. an IO or
            // cancellation fault in the item-build step) can strand threads as
            // PendingAgent pointing at a manifest that was never committed.
            try
            {
                foreach (var stagedFile in stagedFiles)
                {
                    await store.WriteFileThreadsAsync(vault, stagedFile.FilePath, stagedFile.Next, cancellationToken).ConfigureAwait(false);
                    writtenSidecars.Add(stagedFile.FilePath);
                }

                // Build ordered items with default contextLines = 8
                items = new List<ReviewBatchItem>(distinctIds.Count);

                foreach (var tid in distinctIds)
                {
                    var filePath = fileOrderForThread[tid];
                    var staged = stagedThreads[tid];
                    items.Add(await BuildBatchItemAsync(vault, filePath, staged, contextLines: 8, cancellationToken).ConfigureAwait(false));
                }

                var handoffPrompt = BuildHandoffPrompt(batchId, items);

                manifest = new ReviewBatchManifest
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
            }
            catch
            {
                // Roll the sidecars back so no thread is left pointing at a batch
                // that was never committed (the manifest is absent or incomplete).
                await RollbackSidecarsAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            foreach (var gate in gates)
            {
                gate.Release();
            }
        }

        foreach (var item in items)
        {
            eventSink.Publish(vault.VaultId, "thread.updated", filePath: item.FilePath, threadId: item.ThreadId, batchId: batchId);
        }

        var distinctFiles = items.Select(static i => i.FilePath).Distinct(StringComparer.Ordinal).ToArray();
        BatchDispatchedPayload dispatchedPayload = new()
        {
            BatchId = batchId,
            VaultId = vault.VaultId,
            TargetPtySessionId = request.TargetPtySessionId,
            ThreadCount = items.Count,
            ThreadIds = distinctIds,
            Files = distinctFiles,
            CreatedAtUtc = now
        };
        var dispatchedBytes = JsonSerializer.SerializeToUtf8Bytes(dispatchedPayload, ParleyJsonContext.Compact.BatchDispatchedPayload);

        eventSink.Publish(vault.VaultId, "batch.dispatched", batchId: batchId, payload: dispatchedBytes);
        eventSink.Publish(vault.VaultId, "batch.updated", batchId: batchId);

        return manifest;
    }

    public async Task<ReviewBatchManifest?> GetBatchAsync(string vaultId, string batchId, int contextLines = 8, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(batchId, nameof(batchId));
        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        var stored = await store.ReadBatchManifestAsync(vault.VaultId, batchId, cancellationToken).ConfigureAwait(false);

        if (stored is null)
        {
            return null;
        }

        var clampedContext = Math.Clamp(contextLines, 0, 200);
        var refreshedItems = new List<ReviewBatchItem>(stored.Items.Count);

        foreach (var item in stored.Items)
        {
            var liveThread = await GetThreadByIdAsync(vault.VaultId, item.ThreadId, contextLines: null, cancellationToken).ConfigureAwait(false);
            var thread = liveThread?.Thread ?? item.Thread;
            var currentFilePath = liveThread?.FilePath ?? item.FilePath;

            var rebuilt = await BuildBatchItemAsync(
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

    public async Task<ThreadSummaryDto> UnsendThreadAsync(string vaultId, string threadId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ParleyPaths.ValidateIdentifier(threadId, nameof(threadId));

        var vault = await RequireVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        // throwOnMismatch guarantees a non-null result: an unknown thread raises
        // thread_not_found (404) and a non-pending thread raises not_pending (409).
        var summary = await RevertPendingThreadAsync(vault, threadId, expectedBatchId: null, throwOnMismatch: true, cancellationToken).ConfigureAwait(false);
        return summary!;
    }

    public async Task<IReadOnlyList<ThreadSummaryDto>> RevertPendingThreadsForSessionAsync(string vaultId, string sessionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        // An unregistered vault has no threads to revert; the PTY-exit hook must not throw.
        var vault = await GetVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        if (vault is null)
        {
            return [];
        }

        var manifests = await store.ReadAllBatchManifestsAsync(vault.VaultId, cancellationToken).ConfigureAwait(false);
        var reverted = new List<ThreadSummaryDto>();

        foreach (var manifest in manifests)
        {
            if (!string.Equals(manifest.TargetPtySessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var item in manifest.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // Only threads still pending on THIS batch revert: replied threads
                    // (Idle) and other-batch threads keep their state. Threads that
                    // vanished or failed to read are skipped, never fatal.
                    var summary = await RevertPendingThreadAsync(vault, item.ThreadId, manifest.BatchId, throwOnMismatch: false, cancellationToken).ConfigureAwait(false);

                    if (summary is not null)
                    {
                        reverted.Add(summary);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Thread file vanished or became unreadable between enumeration and
                    // revert: skip it and keep cleaning up the rest of the batch.
                }
            }
        }

        return reverted;
    }

    public async Task<int> RevertOrphanedPendingThreadsAsync(string vaultId, IReadOnlySet<string> liveSessionIds, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(liveSessionIds);

        // An unregistered vault has no manifests to sweep; the registration route
        // calls this right after registering, so a miss here is not fatal.
        var vault = await GetVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        if (vault is null)
        {
            return 0;
        }

        var manifests = await store.ReadAllBatchManifestsAsync(vault.VaultId, cancellationToken).ConfigureAwait(false);
        var revertedCount = 0;

        foreach (var manifest in manifests)
        {
            // Headless manifests (no PTY target) are never touched, and neither are
            // batches aimed at a session this daemon still has running. Anything
            // else targets a session from a previous daemon lifetime: dead.
            if (string.IsNullOrEmpty(manifest.TargetPtySessionId)
                || liveSessionIds.Contains(manifest.TargetPtySessionId))
            {
                continue;
            }

            foreach (var item in manifest.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // Only threads still pending on THIS batch revert: replied threads
                    // (Idle) keep their state. Threads that vanished or failed to read
                    // are skipped, never fatal.
                    var summary = await RevertPendingThreadAsync(vault, item.ThreadId, manifest.BatchId, throwOnMismatch: false, cancellationToken).ConfigureAwait(false);

                    if (summary is not null)
                    {
                        revertedCount++;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Thread file vanished or became unreadable between enumeration and
                    // revert: skip it and keep cleaning up the rest of the manifest.
                }
            }
        }

        return revertedCount;
    }

    private async Task<ThreadSummaryDto?> RevertPendingThreadAsync(
        VaultRegistrationEntry vault,
        string threadId,
        string? expectedBatchId,
        bool throwOnMismatch,
        CancellationToken cancellationToken)
    {
        var normalizedRel = await RequireFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);
        var gate = await store.AcquireFileGateAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
        CommentThread updatedThread;

        try
        {
            var doc = await RequireStoredDocumentAsync(vault, normalizedRel, cancellationToken).ConfigureAwait(false);
            var idx = FindThreadIndexOrThrow(doc, threadId);
            var current = doc.Threads[idx];

            if (current.PendingState != PendingState.PendingAgent
                || (expectedBatchId is not null && !string.Equals(current.ActiveBatchId, expectedBatchId, StringComparison.Ordinal)))
            {
                if (throwOnMismatch)
                {
                    throw new ParleyConflictException(
                        $"Thread '{threadId}' is not pending an agent handoff.",
                        "not_pending");
                }

                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var messages = new List<ThreadMessage>(current.Messages.Count);
            var hasDraftMessage = false;

            foreach (var msg in current.Messages)
            {
                if (msg.Role == AuthorRole.User
                    && msg.DeliveryState == DeliveryState.Sent
                    && string.Equals(msg.BatchId, current.ActiveBatchId, StringComparison.Ordinal))
                {
                    // Flip this batch's sent user messages back to draft; everything else
                    // (agent replies, unrelated drafts) is left untouched.
                    messages.Add(msg with { DeliveryState = DeliveryState.Draft });
                    hasDraftMessage = true;
                }
                else
                {
                    if (msg.Role == AuthorRole.User && msg.DeliveryState == DeliveryState.Draft)
                    {
                        hasDraftMessage = true;
                    }

                    messages.Add(msg);
                }
            }

            // Invariant: PendingState.Draft implies at least one draft message
            // (same guard as DeleteCommentAsync).
            updatedThread = current with
            {
                PendingState = hasDraftMessage ? PendingState.Draft : PendingState.Idle,
                ActiveBatchId = null,
                UpdatedAt = now,
                Messages = messages
            };

            var nextDoc = ReplaceThreadInDocument(doc, idx, updatedThread, now);
            await store.WriteFileThreadsAsync(vault, normalizedRel, nextDoc, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        eventSink.Publish(vault.VaultId, "thread.updated", filePath: normalizedRel, threadId: threadId);

        return new()
        {
            FilePath = normalizedRel,
            Thread = updatedThread
        };
    }

    public ValueTask DisposeAsync()
    {
        disposed = true;

        return ValueTask.CompletedTask;
    }

    private static (string? Snippet, int? StartLine, int? EndLine) ExtractNumberedContextSnippet(string lfDocumentText, int anchorStartLine, int anchorEndLine, int contextLines)
    {
        if (string.IsNullOrEmpty(lfDocumentText))
        {
            return (null, null, null);
        }

        var lines = lfDocumentText.Split('\n');
        var totalLines = lines.Length;

        if (totalLines == 0)
        {
            return (null, null, null);
        }

        var targetStart = Math.Clamp(anchorStartLine, 1, totalLines);
        var targetEnd = Math.Clamp(Math.Max(anchorStartLine, anchorEndLine), targetStart, totalLines);

        var windowStart = Math.Max(1, targetStart - Math.Max(0, contextLines));
        var windowEnd = Math.Min(totalLines, targetEnd + Math.Max(0, contextLines));

        var lineNumWidth = Math.Max(4, windowEnd.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + 2);
        var sb = new StringBuilder();

        for (var lineNo = windowStart; lineNo <= windowEnd; lineNo++)
        {
            if (lineNo > windowStart)
            {
                sb.Append('\n');
            }

            var isHighlighted = lineNo >= targetStart && lineNo <= targetEnd;
            var marker = isHighlighted ? ">> " : "   ";
            var numText = lineNo.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(lineNumWidth - 2);

            sb.Append(marker);
            sb.Append(numText);
            sb.Append(" | ");
            sb.Append(lines[lineNo - 1]);
        }

        return (sb.ToString(), windowStart, windowEnd);
    }

    private static async Task<ReviewBatchItem> BuildBatchItemAsync(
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
            var diskPath = ParleyPaths.ResolveSafeVaultFilePath(vault.CanonicalPath, normalizedFilePath, out _);

            if (File.Exists(diskPath))
            {
                var rawText = await File.ReadAllTextAsync(diskPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                var lfText = MarkdownAnchorEngine.NormalizeLineEndings(rawText);
                (surroundingContext, contextStartLine, contextEndLine) = ExtractNumberedContextSnippet(
                    lfText,
                    mdAnchor.StartLine,
                    mdAnchor.EndLine,
                    contextLines);
            }
        }

        return new()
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

        foreach (var item in items)
        {
            if (!fileMap.TryGetValue(item.FilePath, out var ids))
            {
                ids = [];
                fileMap[item.FilePath] = ids;
                groupedByFile.Add((item.FilePath, ids));
            }

            ids.Add(item.ThreadId);
        }

        var itemNoun = items.Count == 1 ? "item" : "items";
        var fileNoun = groupedByFile.Count == 1 ? "file" : "files";

        var sb = new StringBuilder();
        sb.Append("[Vault Review Batch ").Append(batchId).Append(" \u2014 ").Append(items.Count).Append(' ').Append(itemNoun).Append(" across ").Append(groupedByFile.Count).Append(' ').Append(fileNoun).Append("]\nFiles:\n");

        foreach (var (filePath, threadIds) in groupedByFile)
        {
            var threadNoun = threadIds.Count == 1 ? "thread" : "threads";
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

            var resolved = MarkdownAnchorEngine.CreateFromQuote(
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

        var exact = MarkdownAnchorEngine.NormalizeLineEndings(md.Exact);
        var current = string.IsNullOrEmpty(md.CurrentText) ? exact : MarkdownAnchorEngine.NormalizeLineEndings(md.CurrentText);

        var normalized = md with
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

    private static (FileThreadsDocument Document, bool AnchorsChanged) ReconcileDocumentAnchors(FileThreadsDocument stored, string lfDocText, string? newFileSha256)
    {
        var anyAnchorChanged = false;
        var updatedThreads = new List<CommentThread>(stored.Threads.Count);

        foreach (var thread in stored.Threads)
        {
            if (thread.Anchor is MarkdownTextAnchor mdAnchor)
            {
                var reconciled = MarkdownAnchorEngine.Reconcile(mdAnchor, lfDocText);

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

        var next = stored with
        {
            FileSha256 = newFileSha256,
            UpdatedAt = anyAnchorChanged ? DateTimeOffset.UtcNow : stored.UpdatedAt,
            Threads = updatedThreads
        };

        return (next, anyAnchorChanged);
    }

    /// <summary>
    /// True when [shiftedStart, shiftedEnd) lies in bounds in <paramref name="patchedDoc"/>
    /// and still matches the anchor's current text; used to verify a post-patch sibling
    /// shift landed on the right text before trusting it.
    /// </summary>
    private static bool IsShiftedSliceVerified(string patchedDoc, int shiftedStart, int shiftedEnd, MarkdownTextAnchor anchor)
    {
        if (shiftedStart < 0 || shiftedEnd > patchedDoc.Length || shiftedEnd < shiftedStart)
        {
            return false;
        }

        var target = !string.IsNullOrEmpty(anchor.CurrentText) ? anchor.CurrentText : anchor.Exact;
        if (string.IsNullOrEmpty(target))
        {
            return false;
        }

        return patchedDoc.AsSpan(shiftedStart, shiftedEnd - shiftedStart).SequenceEqual(target.AsSpan());
    }

    private async Task<VaultRegistrationEntry> RequireVaultAsync(string vaultId, CancellationToken cancellationToken)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));
        var vault = await GetVaultAsync(vaultId, cancellationToken).ConfigureAwait(false);

        if (vault is null)
        {
            throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
        }

        return vault;
    }

    private async Task<string?> FindFilePathForThreadAsync(VaultRegistrationEntry vault, string threadId, CancellationToken cancellationToken)
    {
        if (threadIndex.TryGetValue(threadId, out var cached)
            && string.Equals(cached.VaultId, vault.VaultId, StringComparison.Ordinal))
        {
            var cachedDoc = await store.ReadFileThreadsAsync(vault, cached.NormalizedFilePath, cancellationToken).ConfigureAwait(false);

            if (cachedDoc is not null && cachedDoc.Threads.Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal)))
            {
                return cached.NormalizedFilePath;
            }
        }

        var allDocs = await store.ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);

        foreach (var doc in allDocs)
        {
            IndexThreads(vault.VaultId, doc.FilePath, doc.Threads);

            if (doc.Threads.Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal)))
            {
                return doc.FilePath;
            }
        }

        return null;
    }

    private async Task<string> RequireFilePathForThreadAsync(VaultRegistrationEntry vault, string threadId, CancellationToken cancellationToken)
    {
        var path = await FindFilePathForThreadAsync(vault, threadId, cancellationToken).ConfigureAwait(false);

        if (path is null)
        {
            throw new ParleyNotFoundException($"Thread '{threadId}' not found in vault '{vault.VaultId}'.", "thread_not_found");
        }

        return path;
    }

    private async Task<FileThreadsDocument> RequireStoredDocumentAsync(VaultRegistrationEntry vault, string normalizedRelPath, CancellationToken cancellationToken)
    {
        var doc = await store.ReadFileThreadsAsync(vault, normalizedRelPath, cancellationToken).ConfigureAwait(false);

        if (doc is null)
        {
            throw new ParleyNotFoundException($"No threads found for file '{normalizedRelPath}'.", "thread_not_found");
        }

        return doc;
    }

    private static int FindThreadIndexOrThrow(FileThreadsDocument doc, string threadId)
    {
        for (var i = 0; i < doc.Threads.Count; i++)
        {
            if (string.Equals(doc.Threads[i].Id, threadId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new ParleyNotFoundException($"Thread '{threadId}' not found in '{doc.FilePath}'.", "thread_not_found");
    }

    private static int FindMessageIndexOrThrow(CommentThread thread, string commentId)
    {
        for (var i = 0; i < thread.Messages.Count; i++)
        {
            if (string.Equals(thread.Messages[i].Id, commentId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new ParleyNotFoundException($"Comment '{commentId}' not found in thread '{thread.Id}'.", "comment_not_found");
    }

    private static FileThreadsDocument ReplaceThreadInDocument(FileThreadsDocument doc, int index, CommentThread replacement, DateTimeOffset now)
    {
        var list = new List<CommentThread>(doc.Threads.Count);

        for (var i = 0; i < doc.Threads.Count; i++)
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
        foreach (var t in threads)
        {
            threadIndex[t.Id] = (vaultId, normalizedFilePath);
        }
    }

    private static async Task<(byte[]? Bytes, string? Sha256Hex)> ReadVaultFileBytesAndShaAsync(string diskPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(diskPath))
        {
            return (null, null);
        }

        var bytes = await File.ReadAllBytesAsync(diskPath, cancellationToken).ConfigureAwait(false);

        return (bytes, ComputeSha256Hex(bytes));
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);

        return Convert.ToHexStringLower(hash);
    }

    private static int CountNewlines(string lfText)
        => lfText.Count(ch => ch == '\n');

    private void PublishQuestionAsked(string vaultId, string filePath, string threadId, string authorName, string body)
    {
        var singleLine = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var preview = singleLine.Length > 120 ? string.Concat(singleLine.AsSpan(0, 117), "...") : singleLine;
        QuestionAskedPayload payload = new()
        {
            ThreadId = threadId,
            FilePath = filePath,
            AuthorName = authorName,
            Preview = preview
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, ParleyJsonContext.Compact.QuestionAskedPayload);
        eventSink.Publish(vaultId, "thread.question_asked", filePath: filePath, threadId: threadId, payload: bytes);
    }
}
