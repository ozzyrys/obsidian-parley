using System.Text;
using System.Text.Json;
using Parley.Core;
using Parley.Core.Anchoring;
using Parley.Core.Diffing;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;
using Parley.Core.Services;
using Xunit;

namespace Parley.Daemon.UnitTests;

public sealed class ParleyCoreTests : IDisposable
{
    private readonly string tempRoot;
    private readonly string appDataDir;
    private readonly string vaultDir;

    public ParleyCoreTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "parley-unit-" + Guid.NewGuid().ToString("N"));
        appDataDir = Path.Combine(tempRoot, "appdata");
        vaultDir = Path.Combine(tempRoot, "vault");
        Directory.CreateDirectory(appDataDir);
        Directory.CreateDirectory(vaultDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../secret.md")]
    [InlineData("notes/../../outside.md")]
    [InlineData("/absolute/path.md")]
    [InlineData("\\unc\\share\\file.md")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("notes/file.md:Zone.Identifier")]
    [InlineData("notes/bad\0char.md")]
    public void PathSafety_RejectsTraversalRootedAndAdsPaths_AndNormalizesNfc(string invalidPath)
    {
        Assert.Throws<ParleyValidationException>(() => ParleyPaths.NormalizeVaultRelativePath(invalidPath, vaultDir));

        var normalized = ParleyPaths.NormalizeVaultRelativePath("specs\\re\u0301sume\u0301.md", vaultDir);
        Assert.Equal("specs/r\u00e9sum\u00e9.md", normalized);
        Assert.StartsWith("v_", ParleyPaths.ComputeVaultId(vaultDir), StringComparison.Ordinal);
        Assert.Equal(26, IdGenerator.NewUlid().Length);

        var outsideDir = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "secret.md"), "secret");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(vaultDir, "escape"), outsideDir);
            Assert.Throws<ParleyValidationException>(() => ParleyPaths.ResolveSafeVaultFilePath(vaultDir, "escape/secret.md", out _));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Skip symlink check when Windows Developer Mode / SeCreateSymbolicLinkPrivilege is unavailable
        }
    }

    [Fact]
    public void PolymorphicSerialization_RoundTripsAllFourAnchorKindsWithoutReflection()
    {
        var ts = new DateTimeOffset(2026, 11, 11, 14, 22, 10, TimeSpan.Zero);
        var doc = new FileThreadsDocument
        {
            SchemaVersion = 1,
            FilePath = "specs/lock.md",
            FileSha256 = "abc123",
            UpdatedAt = ts,
            Threads =
            [
                MakeThread("thr_1", ts, new MarkdownTextAnchor
                {
                    Status = AnchorStatus.Attached,
                    Exact = "30s lease",
                    CurrentText = "30s lease",
                    Prefix = "A ",
                    Suffix = " B",
                    StartLine = 2,
                    EndLine = 2,
                    StartOffset = 10,
                    EndOffset = 19
                }),
                MakeThread("thr_2", ts, new ExcalidrawElementsAnchor
                {
                    Status = AnchorStatus.Drifted,
                    ElementIds = ["el_1", "el_2"],
                    FallbackBounds = new() { X = 10, Y = 20, W = 100, H = 50 },
                    TextPreview = "Gateway"
                }),
                MakeThread("thr_3", ts, new ImageRegionAnchor
                {
                    Status = AnchorStatus.Attached,
                    X = 0.25,
                    Y = 0.5,
                    W = 0.1,
                    H = 0.2
                }),
                MakeThread("thr_4", ts, new FileAnchor { Status = AnchorStatus.Attached })
            ]
        };

        var json = JsonSerializer.Serialize(doc, ParleyJsonContext.Default.FileThreadsDocument);
        var restored = JsonSerializer.Deserialize(json, ParleyJsonContext.Default.FileThreadsDocument);
        Assert.NotNull(restored);
        Assert.IsType<MarkdownTextAnchor>(restored.Threads[0].Anchor);
        Assert.IsType<ExcalidrawElementsAnchor>(restored.Threads[1].Anchor);
        Assert.IsType<ImageRegionAnchor>(restored.Threads[2].Anchor);
        Assert.IsType<FileAnchor>(restored.Threads[3].Anchor);
    }

    [Fact]
    public void MarkdownAnchorEngine_ThreeTierCascadeAndWordDiff()
    {
        var doc = "## Alpha\n- Retry: 3\n\n## Beta\n- Retry: 3\nCircuit breaker.\n\n## Gamma\nThe lease expires after 30 seconds without client heartbeat.";
        var beta = MarkdownAnchorEngine.CreateFromQuote(doc, "- Retry: 3", prefix: "## Beta\n", suffix: "\nCircuit", lineHint: 5);
        var lease = MarkdownAnchorEngine.CreateFromQuote(doc, "The lease expires after 30 seconds without client heartbeat.");

        // Tier 1: Exact offset slice
        var tier1 = MarkdownAnchorEngine.Reconcile(beta, doc + "\nFooter");
        Assert.Equal(AnchorStatus.Attached, tier1.Status);
        Assert.Equal(beta.StartOffset, tier1.StartOffset);

        // Tier 2: Shifted lines + duplicate quote disambiguation via prefix/suffix
        var shifted = "# Header\nLine 2\n" + doc;
        var tier2 = MarkdownAnchorEngine.Reconcile(beta, shifted);
        Assert.Equal(AnchorStatus.Attached, tier2.Status);
        Assert.Equal(7, tier2.StartLine);
        Assert.Contains("Beta", tier2.Prefix, StringComparison.Ordinal);

        // Tier 3: Mutated wording -> Drifted with updated CurrentText and preserved Exact
        var mutated = doc.Replace("30 seconds", "45 seconds", StringComparison.Ordinal);
        var tier3 = MarkdownAnchorEngine.Reconcile(lease, mutated);
        Assert.Equal(AnchorStatus.Drifted, tier3.Status);
        Assert.Equal("The lease expires after 30 seconds without client heartbeat.", tier3.Exact);
        Assert.Equal("The lease expires after 45 seconds without client heartbeat.", tier3.CurrentText);

        // Orphaned when deleted
        var orphaned = MarkdownAnchorEngine.Reconcile(lease, "## Alpha\nCompletely replaced document.");
        Assert.Equal(AnchorStatus.Orphaned, orphaned.Status);
        Assert.Equal(lease.StartLine, orphaned.StartLine);

        // DiffPlex word diff coalescing
        var spans = WordDiffEngine.ComputeDiff("after 30 seconds", "after 25 monotonic seconds");
        Assert.Contains(spans, s => s.Kind == DiffSpanKind.Delete && s.Text == "30");
        Assert.Contains(spans, s => s.Kind == DiffSpanKind.Insert && s.Text == "25 monotonic");
    }

    [Fact]
    public async Task WorkspaceService_EnforcesZeroVaultMutation_PatchesOnAccept_ShiftsAnchors_AndConflictsOnDrift()
    {
        var specPath = Path.Combine(vaultDir, "spec.md");
        var rawCrLf = "# Spec\r\n\r\nThe lease expires after 30 seconds.\r\n\r\nTail anchor sentence.\r\n";
        var originalBytes = Encoding.UTF8.GetBytes(rawCrLf);
        await File.WriteAllBytesAsync(specPath, originalBytes);

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Empty read creates zero files on disk
        Assert.Empty((await svc.GetFileThreadsAsync(vault.VaultId, "spec.md")).Threads);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(specPath));

        var t1 = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "spec.md",
            Quote = "The lease expires after 30 seconds.",
            Body = "Tighten lease wording?"
        });
        var t2 = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "spec.md",
            Quote = "Tail anchor sentence.",
            Body = "Check tail."
        });

        var batch = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [t1.Thread.Id] });
        Assert.Contains($"parley batch get {batch.BatchId}", batch.HandoffPrompt, StringComparison.Ordinal);

        await svc.AddCommentAsync(vault.VaultId, t1.Thread.Id, new() { AuthorRole = AuthorRole.Agent, AuthorName = "omp", Body = "Ack" });
        var sugReject = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new() { ReplacementText = "Draft 1" });
        await svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, sugReject.Thread.Suggestion!.Id, new() { Action = "reject" });

        // Vault file is still byte-for-byte untouched across create, batch, reply, suggest, and reject!
        // Default storage mode confines sidecars to the vault's .parley/ folder.
        var vaultFiles = Directory.GetFiles(vaultDir, "*", SearchOption.AllDirectories);
        Assert.Equal(2, vaultFiles.Length);
        Assert.Contains(specPath, vaultFiles);
        Assert.Contains(Path.Combine(vaultDir, ".parley", "threads", "spec.md.threads.json"), vaultFiles);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(specPath));

        var t2Before = Assert.IsType<MarkdownTextAnchor>((await svc.GetThreadByIdAsync(vault.VaultId, t2.Thread.Id))!.Thread.Anchor);
        var replacement = "The lease expires locally after 25s.\nClients MUST self-demote.";
        var sugAccept = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new() { ReplacementText = replacement });
        await svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, sugAccept.Thread.Suggestion!.Id, new() { Action = "accept" });

        // CRLF preserved and downstream anchor shifted
        var patchedDisk = await File.ReadAllTextAsync(specPath, Encoding.UTF8);
        Assert.Contains("The lease expires locally after 25s.\r\nClients MUST self-demote.", patchedDisk, StringComparison.Ordinal);
        var t2After = Assert.IsType<MarkdownTextAnchor>((await svc.GetThreadByIdAsync(vault.VaultId, t2.Thread.Id))!.Thread.Anchor);
        Assert.Equal(t2Before.StartOffset + (replacement.Length - "The lease expires after 30 seconds.".Length), t2After.StartOffset);
        Assert.Equal(t2Before.StartLine + 1, t2After.StartLine);

        // External edit invalidating old_text throws ParleyConflictException (409)
        var conflictSug = await svc.AddSuggestionAsync(vault.VaultId, t2.Thread.Id, new() { ReplacementText = "New tail." });
        await File.WriteAllTextAsync(specPath, patchedDisk.Replace("Tail anchor sentence.", "Externally rewritten tail.", StringComparison.Ordinal), Encoding.UTF8);
        await Assert.ThrowsAsync<ParleyConflictException>(() => svc.DecideSuggestionAsync(
            vault.VaultId, t2.Thread.Id, conflictSug.Thread.Suggestion!.Id, new() { Action = "accept" }));
    }

    [Fact]
    public async Task ResolveThread_AgentAuthorshipGuard_AllowsOwnRejectsUserCreated()
    {
        var notePath = Path.Combine(vaultDir, "resolve-guard.md");
        await File.WriteAllTextAsync(notePath, "# Note\n\nAnchored sentence here.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // User-created thread: agent resolve is rejected, user resolve succeeds.
        var userThread = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "resolve-guard.md",
            Quote = "Anchored sentence here.",
            Body = "User question."
        });

        await Assert.ThrowsAsync<ParleyValidationException>(() => svc.ResolveThreadAsync(
            vault.VaultId, userThread.Thread.Id, new() { Resolved = true, AuthorRole = AuthorRole.Agent }));

        var userResolved = await svc.ResolveThreadAsync(vault.VaultId, userThread.Thread.Id, new() { Resolved = true });
        Assert.Equal(ThreadStatus.Resolved, userResolved.Thread.Status);

        // Agent-created thread: agent resolve and reopen succeed.
        var agentThread = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "resolve-guard.md",
            Quote = "Anchored sentence here.",
            Body = "Agent question.",
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp"
        });

        var agentResolved = await svc.ResolveThreadAsync(vault.VaultId, agentThread.Thread.Id, new()
        {
            Resolved = true,
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp",
            ClosingBody = "Answered."
        });
        Assert.Equal(ThreadStatus.Resolved, agentResolved.Thread.Status);

        var reopened = await svc.ResolveThreadAsync(vault.VaultId, agentThread.Thread.Id, new() { Resolved = false, AuthorRole = AuthorRole.Agent });
        Assert.Equal(ThreadStatus.Open, reopened.Thread.Status);
    }

    [Fact]
    public async Task UpdateComment_DraftOnly_ReplacesBodyPersistsAndConflictsOnNonDraft()
    {
        var notePath = Path.Combine(vaultDir, "draft-edit.md");
        await File.WriteAllTextAsync(notePath, "# Draft\n\nFirst anchored line.\nSecond anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Default user thread: pending_state draft, message DeliveryState.Draft.
        var t = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "draft-edit.md",
            Quote = "First anchored line.",
            Body = "Original draft body."
        });
        Assert.Equal(PendingState.Draft, t.Thread.PendingState);
        var draftMsg = t.Thread.Messages[0];
        Assert.Equal(DeliveryState.Draft, draftMsg.DeliveryState);

        // Update the draft: body replaced in the returned summary and on disk.
        var updated = await svc.UpdateCommentAsync(vault.VaultId, t.Thread.Id, draftMsg.Id, "Edited draft body.");
        Assert.Equal("Edited draft body.", updated.Thread.Messages[0].Body);
        Assert.Equal(DeliveryState.Draft, updated.Thread.Messages[0].DeliveryState);

        var persisted = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Equal("Edited draft body.", persisted.Thread.Messages[0].Body);

        // Unknown comment id -> 404-style ParleyNotFoundException.
        await Assert.ThrowsAsync<ParleyNotFoundException>(() =>
            svc.UpdateCommentAsync(vault.VaultId, t.Thread.Id, "msg_missing", "x"));

        // Batch flips the user draft to Sent -> update conflicts (409).
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [t.Thread.Id] });
        await Assert.ThrowsAsync<ParleyConflictException>(() =>
            svc.UpdateCommentAsync(vault.VaultId, t.Thread.Id, draftMsg.Id, "Nope."));

        // Agent replies are Delivered -> update conflicts too.
        var agentReply = await svc.AddCommentAsync(vault.VaultId, t.Thread.Id, new()
        {
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp",
            Body = "Ack"
        });
        Assert.Equal(DeliveryState.Delivered, agentReply.Thread.Messages[^1].DeliveryState);
        await Assert.ThrowsAsync<ParleyConflictException>(() =>
            svc.UpdateCommentAsync(vault.VaultId, t.Thread.Id, agentReply.Thread.Messages[^1].Id, "Nope."));
    }

    [Fact]
    public async Task DeleteComment_DraftOnly_RemovesMessageOrWholeDraftPendingThread()
    {
        var notePath = Path.Combine(vaultDir, "draft-delete.md");
        await File.WriteAllTextAsync(notePath, "# Draft\n\nFirst anchored line.\nSecond anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Thread A: two draft messages -> deleting one keeps the thread.
        var a = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "draft-delete.md",
            Quote = "First anchored line.",
            Body = "A first."
        });
        var aSecond = await svc.AddCommentAsync(vault.VaultId, a.Thread.Id, new() { Body = "A second." });
        Assert.Equal(2, aSecond.Thread.Messages.Count);

        await svc.DeleteCommentAsync(vault.VaultId, a.Thread.Id, a.Thread.Messages[0].Id);
        var aAfter = (await svc.GetThreadByIdAsync(vault.VaultId, a.Thread.Id))!;
        Assert.Single(aAfter.Thread.Messages);
        Assert.Equal("A second.", aAfter.Thread.Messages[0].Body);

        // Unknown comment id -> 404-style ParleyNotFoundException.
        await Assert.ThrowsAsync<ParleyNotFoundException>(() =>
            svc.DeleteCommentAsync(vault.VaultId, a.Thread.Id, "msg_missing"));

        // Batch flips the remaining draft to Sent -> delete conflicts (409).
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [a.Thread.Id] });
        await Assert.ThrowsAsync<ParleyConflictException>(() =>
            svc.DeleteCommentAsync(vault.VaultId, a.Thread.Id, aAfter.Thread.Messages[0].Id));

        // Thread B: last draft of a draft-pending thread -> whole thread removed.
        var b = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "draft-delete.md",
            Quote = "Second anchored line.",
            Body = "B only."
        });
        Assert.Equal(PendingState.Draft, b.Thread.PendingState);

        await svc.DeleteCommentAsync(vault.VaultId, b.Thread.Id, b.Thread.Messages[0].Id);
        Assert.Null(await svc.GetThreadByIdAsync(vault.VaultId, b.Thread.Id));

        // Sidecar survives (thread A remains) and holds only A.
        var doc = await svc.GetFileThreadsAsync(vault.VaultId, "draft-delete.md");
        Assert.Single(doc.Threads);
        Assert.Equal(a.Thread.Id, doc.Threads[0].Id);
        Assert.True(File.Exists(Path.Combine(vaultDir, ".parley", "threads", "draft-delete.md.threads.json")));
    }

    [Fact]
    public async Task DeleteComment_LastDraftAfterBatch_ResetsPendingStateToIdle()
    {
        var notePath = Path.Combine(vaultDir, "draft-delete-idle.md");
        await File.WriteAllTextAsync(notePath, "# Draft\n\nFirst anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Draft -> batch (Sent + PendingAgent) -> new draft reply (PendingState back to Draft).
        var t = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "draft-delete-idle.md",
            Quote = "First anchored line.",
            Body = "Original."
        });
        Assert.Equal(PendingState.Draft, t.Thread.PendingState);

        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [t.Thread.Id] });
        var staged = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Equal(PendingState.PendingAgent, staged.Thread.PendingState);
        Assert.All(staged.Thread.Messages, m => Assert.Equal(DeliveryState.Sent, m.DeliveryState));

        var reply = await svc.AddCommentAsync(vault.VaultId, t.Thread.Id, new() { Body = "Follow-up draft." });
        Assert.Equal(PendingState.Draft, reply.Thread.PendingState);
        var draftReplyId = reply.Thread.Messages[^1].Id;

        // Deleting the only remaining draft must not strand PendingState at Draft.
        await svc.DeleteCommentAsync(vault.VaultId, t.Thread.Id, draftReplyId);

        var after = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Single(after.Thread.Messages);
        Assert.Equal("Original.", after.Thread.Messages[0].Body);
        Assert.Equal(DeliveryState.Sent, after.Thread.Messages[0].DeliveryState);
        Assert.Equal(PendingState.Idle, after.Thread.PendingState);
    }

    [Fact]
    public async Task CreateThread_OmittedOrBlankBody_CreatesEmptyIdleThread_AndFirstDraftCommentTransitionsToDraft()
    {
        var notePath = Path.Combine(vaultDir, "empty-thread.md");
        await File.WriteAllTextAsync(notePath, "# Note\n\nAnchored sentence here.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Omitted body -> thread with zero messages, Idle pending state, Open status.
        var empty = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "empty-thread.md",
            Quote = "Anchored sentence here."
        });
        Assert.Empty(empty.Thread.Messages);
        Assert.Equal(PendingState.Idle, empty.Thread.PendingState);
        Assert.Equal(ThreadStatus.Open, empty.Thread.Status);

        // Whitespace-only body behaves identically to an omitted one.
        var blank = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "empty-thread.md",
            Quote = "Anchored sentence here.",
            Body = "   "
        });
        Assert.Empty(blank.Thread.Messages);
        Assert.Equal(PendingState.Idle, blank.Thread.PendingState);
        Assert.Equal(ThreadStatus.Open, blank.Thread.Status);

        // First composed draft comment moves the thread Idle -> Draft (plugin compose flow).
        var withDraft = await svc.AddCommentAsync(vault.VaultId, empty.Thread.Id, new() { Body = "First composed message." });
        Assert.Single(withDraft.Thread.Messages);
        Assert.Equal("First composed message.", withDraft.Thread.Messages[0].Body);
        Assert.Equal(PendingState.Draft, withDraft.Thread.PendingState);
        Assert.Equal(DeliveryState.Draft, withDraft.Thread.Messages[0].DeliveryState);

        // Regression pin: a non-blank body still seeds the draft message.
        var seeded = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "empty-thread.md",
            Quote = "Anchored sentence here.",
            Body = "Seeded question."
        });
        Assert.Single(seeded.Thread.Messages);
        Assert.Equal("Seeded question.", seeded.Thread.Messages[0].Body);
        Assert.Equal(PendingState.Draft, seeded.Thread.PendingState);
        Assert.Equal(DeliveryState.Draft, seeded.Thread.Messages[0].DeliveryState);
    }

    [Fact]
    public async Task UnsendThread_PendingAgent_RevertsBatchMessagesToDraft_AndPublishesThreadUpdated()
    {
        var notePath = Path.Combine(vaultDir, "unsend.md");
        await File.WriteAllTextAsync(notePath, "# Unsend\n\nFirst anchored line.\n");

        var sink = new RecordingEventSink();
        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir }, sink);
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "unsend.md",
            Quote = "First anchored line.",
            Body = "Pending question."
        });

        var batch = await svc.CreateBatchAsync(vault.VaultId, new()
        {
            ThreadIds = [t.Thread.Id],
            TargetPtySessionId = "pty_dead01"
        });

        var staged = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Equal(PendingState.PendingAgent, staged.Thread.PendingState);
        Assert.Equal(batch.BatchId, staged.Thread.ActiveBatchId);
        Assert.All(staged.Thread.Messages, m => Assert.Equal(DeliveryState.Sent, m.DeliveryState));

        sink.Events.Clear();
        var unsent = await svc.UnsendThreadAsync(vault.VaultId, t.Thread.Id);

        Assert.Equal(PendingState.Draft, unsent.Thread.PendingState);
        Assert.Null(unsent.Thread.ActiveBatchId);
        Assert.Single(unsent.Thread.Messages);
        Assert.Equal(DeliveryState.Draft, unsent.Thread.Messages[0].DeliveryState);
        Assert.Equal("Pending question.", unsent.Thread.Messages[0].Body);

        var persisted = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Equal(PendingState.Draft, persisted.Thread.PendingState);
        Assert.Null(persisted.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Draft, persisted.Thread.Messages[0].DeliveryState);

        var updatedEvt = Assert.Single(sink.Events, e => e.EventName == "thread.updated");
        Assert.Equal("unsend.md", updatedEvt.FilePath);
        Assert.Equal(t.Thread.Id, updatedEvt.ThreadId);
    }

    [Fact]
    public async Task UnsendThread_NotPendingAgent_ConflictsWithNotPendingCode()
    {
        var notePath = Path.Combine(vaultDir, "unsend-conflict.md");
        await File.WriteAllTextAsync(notePath, "# Conflict\n\nFirst anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Draft thread (never batched) -> 409 not_pending.
        var draft = await svc.CreateThreadAsync(vault.VaultId, new()
        {
            FilePath = "unsend-conflict.md",
            Quote = "First anchored line.",
            Body = "Draft body."
        });

        var conflict = await Assert.ThrowsAsync<ParleyConflictException>(() =>
            svc.UnsendThreadAsync(vault.VaultId, draft.Thread.Id));
        Assert.Equal("not_pending", conflict.Code);

        // Idle thread (agent already replied) -> 409 not_pending as well.
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [draft.Thread.Id] });
        await svc.AddCommentAsync(vault.VaultId, draft.Thread.Id, new()
        {
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp",
            Body = "Ack"
        });

        var idleConflict = await Assert.ThrowsAsync<ParleyConflictException>(() =>
            svc.UnsendThreadAsync(vault.VaultId, draft.Thread.Id));
        Assert.Equal("not_pending", idleConflict.Code);
    }

    [Fact]
    public async Task UnsendThread_UnknownThread_ThrowsThreadNotFound()
    {
        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var notFound = await Assert.ThrowsAsync<ParleyNotFoundException>(() =>
            svc.UnsendThreadAsync(vault.VaultId, "thr_missing01"));
        Assert.Equal("thread_not_found", notFound.Code);
    }

    [Fact]
    public async Task RevertPendingThreadsForSession_OnlyRevertsPendingThreadsOfThatSessionsBatches()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "revert-a.md"), "# A\n\nFirst anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "revert-b.md"), "# B\n\nSecond anchored line.\n");

        var sink = new RecordingEventSink();
        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir }, sink);
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var a = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "revert-a.md", Quote = "First anchored line.", Body = "A pending." });
        var b = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "revert-b.md", Quote = "Second anchored line.", Body = "B pending." });
        var c = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "revert-a.md", Quote = "First anchored line.", Body = "C other batch." });

        // Batch 1 targets the session that is about to die: A + B pending on it.
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [a.Thread.Id, b.Thread.Id], TargetPtySessionId = "pty_dying" });

        // Batch 2 targets a different (still alive) session: C stays pending.
        var batch2 = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [c.Thread.Id], TargetPtySessionId = "pty_alive" });

        // B gets an agent reply before the session dies -> Idle, must NOT revert.
        await svc.AddCommentAsync(vault.VaultId, b.Thread.Id, new() { AuthorRole = AuthorRole.Agent, AuthorName = "omp", Body = "Answered." });

        // A corrupt manifest in the batches dir must not wedge the revert.
        var batchesDir = ParleyPaths.GetBatchesDirectory(vault.VaultId, appDataDir);
        Directory.CreateDirectory(batchesDir);
        await File.WriteAllTextAsync(Path.Combine(batchesDir, "bat_corrupt.json"), "{ not json");

        sink.Events.Clear();
        var reverted = await svc.RevertPendingThreadsForSessionAsync(vault.VaultId, "pty_dying");

        // Only A reverted: B was replied (Idle), C belongs to another session's batch.
        var summary = Assert.Single(reverted);
        Assert.Equal(a.Thread.Id, summary.Thread.Id);
        Assert.Equal(PendingState.Draft, summary.Thread.PendingState);
        Assert.Null(summary.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Draft, summary.Thread.Messages[0].DeliveryState);

        var aAfter = (await svc.GetThreadByIdAsync(vault.VaultId, a.Thread.Id))!;
        Assert.Equal(PendingState.Draft, aAfter.Thread.PendingState);
        Assert.Null(aAfter.Thread.ActiveBatchId);

        var bAfter = (await svc.GetThreadByIdAsync(vault.VaultId, b.Thread.Id))!;
        Assert.Equal(PendingState.Idle, bAfter.Thread.PendingState);
        Assert.Null(bAfter.Thread.ActiveBatchId);

        var cAfter = (await svc.GetThreadByIdAsync(vault.VaultId, c.Thread.Id))!;
        Assert.Equal(PendingState.PendingAgent, cAfter.Thread.PendingState);
        Assert.Equal(batch2.BatchId, cAfter.Thread.ActiveBatchId);

        var updatedEvents = sink.Events.Where(e => e.EventName == "thread.updated").ToList();
        Assert.Contains(updatedEvents, e => e.ThreadId == a.Thread.Id);
        Assert.DoesNotContain(updatedEvents, e => e.ThreadId == b.Thread.Id);
        Assert.DoesNotContain(updatedEvents, e => e.ThreadId == c.Thread.Id);
    }

    [Fact]
    public async Task RevertOrphanedPendingThreads_OnlyRevertsManifestsWithDeadTargets_AndReturnsCount()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "orphan-a.md"), "# A\n\nFirst anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "orphan-b.md"), "# B\n\nSecond anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "orphan-c.md"), "# C\n\nThird anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "orphan-d.md"), "# D\n\nFourth anchored line.\n");

        var sink = new RecordingEventSink();
        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir }, sink);
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var a = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "orphan-a.md", Quote = "First anchored line.", Body = "A pending on a dead target." });
        var b = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "orphan-b.md", Quote = "Second anchored line.", Body = "B pending on a live target." });
        var c = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "orphan-c.md", Quote = "Third anchored line.", Body = "C headless." });
        var d = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "orphan-d.md", Quote = "Fourth anchored line.", Body = "D replied before the target died." });

        // A: dead target (not in the live set) -> must revert.
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [a.Thread.Id], TargetPtySessionId = "pty_dead01" });
        // B: live target -> must stay pending.
        var liveBatch = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [b.Thread.Id], TargetPtySessionId = "pty_live01" });
        // C: headless (no PTY target) -> must stay pending, never touched.
        var headlessBatch = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [c.Thread.Id] });
        // D: dead target but the agent already replied -> Idle, not reverted, not counted.
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [d.Thread.Id], TargetPtySessionId = "pty_dead02" });
        await svc.AddCommentAsync(vault.VaultId, d.Thread.Id, new() { AuthorRole = AuthorRole.Agent, AuthorName = "omp", Body = "Answered." });

        // A corrupt manifest in the batches dir must not wedge the sweep.
        var batchesDir = ParleyPaths.GetBatchesDirectory(vault.VaultId, appDataDir);
        Directory.CreateDirectory(batchesDir);
        await File.WriteAllTextAsync(Path.Combine(batchesDir, "bat_corrupt.json"), "{ not json");

        sink.Events.Clear();
        var liveSessionIds = new HashSet<string>(StringComparer.Ordinal) { "pty_live01" };
        var revertedCount = await svc.RevertOrphanedPendingThreadsAsync(vault.VaultId, liveSessionIds);

        // Only A reverted.
        Assert.Equal(1, revertedCount);

        var aAfter = (await svc.GetThreadByIdAsync(vault.VaultId, a.Thread.Id))!;
        Assert.Equal(PendingState.Draft, aAfter.Thread.PendingState);
        Assert.Null(aAfter.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Draft, aAfter.Thread.Messages[0].DeliveryState);

        var bAfter = (await svc.GetThreadByIdAsync(vault.VaultId, b.Thread.Id))!;
        Assert.Equal(PendingState.PendingAgent, bAfter.Thread.PendingState);
        Assert.Equal(liveBatch.BatchId, bAfter.Thread.ActiveBatchId);

        var cAfter = (await svc.GetThreadByIdAsync(vault.VaultId, c.Thread.Id))!;
        Assert.Equal(PendingState.PendingAgent, cAfter.Thread.PendingState);
        Assert.Equal(headlessBatch.BatchId, cAfter.Thread.ActiveBatchId);

        var dAfter = (await svc.GetThreadByIdAsync(vault.VaultId, d.Thread.Id))!;
        Assert.Equal(PendingState.Idle, dAfter.Thread.PendingState);
        Assert.Null(dAfter.Thread.ActiveBatchId);

        var updatedEvents = sink.Events.Where(e => e.EventName == "thread.updated").ToList();
        Assert.Contains(updatedEvents, e => e.ThreadId == a.Thread.Id);
        Assert.DoesNotContain(updatedEvents, e => e.ThreadId == b.Thread.Id);
        Assert.DoesNotContain(updatedEvents, e => e.ThreadId == c.Thread.Id);
        Assert.DoesNotContain(updatedEvents, e => e.ThreadId == d.Thread.Id);
    }

    [Fact]
    public async Task ListThreads_AndGetThreadById_ResolveTargetPtySessionId_FromActiveBatchManifests()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "join-a.md"), "# A\n\nFirst anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "join-b.md"), "# B\n\nSecond anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var a = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "join-a.md", Quote = "First anchored line.", Body = "A pending on pty." });
        var b = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "join-b.md", Quote = "Second anchored line.", Body = "B headless batch." });
        var c = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "join-a.md", Quote = "First anchored line.", Body = "C never batched." });

        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [a.Thread.Id], TargetPtySessionId = "pty_alpha" });
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [b.Thread.Id] });

        var listed = await svc.ListThreadsAsync(vault.VaultId, null, null, false);
        Assert.Equal("pty_alpha", Assert.Single(listed, s => s.Thread.Id == a.Thread.Id).TargetPtySessionId);
        Assert.Null(Assert.Single(listed, s => s.Thread.Id == b.Thread.Id).TargetPtySessionId);
        Assert.Null(Assert.Single(listed, s => s.Thread.Id == c.Thread.Id).TargetPtySessionId);

        var aSingle = (await svc.GetThreadByIdAsync(vault.VaultId, a.Thread.Id))!;
        Assert.Equal("pty_alpha", aSingle.TargetPtySessionId);
        var bSingle = (await svc.GetThreadByIdAsync(vault.VaultId, b.Thread.Id))!;
        Assert.Null(bSingle.TargetPtySessionId);
        var cSingle = (await svc.GetThreadByIdAsync(vault.VaultId, c.Thread.Id))!;
        Assert.Null(cSingle.TargetPtySessionId);
    }

    // ---- Slice 2 (2026-12-11 review) regression tests ----

    [Fact]
    public async Task RegisterVault_AdjacentSidecar_TempCleanup_KeepsUserFiles_AndRemovesOnlyStaleParleyTemps()
    {
        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1", StorageMode = StorageMode.AdjacentSidecar });

        // User files whose names contain ".tmp." must never be deleted by the
        // vault-tree temp sweep (BUG-01: the sweep used to nuke every *.tmp.*).
        var userRootTmp = Path.Combine(vaultDir, "draft.tmp.md");
        var userCsvTmp = Path.Combine(vaultDir, "export.tmp.csv");
        var subDir = Path.Combine(vaultDir, "notes");
        Directory.CreateDirectory(subDir);
        var userSubTmp = Path.Combine(subDir, "draft.tmp.md");
        await File.WriteAllTextAsync(userRootTmp, "user draft");
        await File.WriteAllTextAsync(userCsvTmp, "a,b,c");
        await File.WriteAllTextAsync(userSubTmp, "user draft 2");

        // Ignored subpaths must not be traversed (nor deleted from).
        var gitDir = Path.Combine(vaultDir, ".git");
        var obsidianDir = Path.Combine(vaultDir, ".obsidian");
        var nodeModulesDir = Path.Combine(vaultDir, "node_modules", "pkg");
        Directory.CreateDirectory(gitDir);
        Directory.CreateDirectory(obsidianDir);
        Directory.CreateDirectory(nodeModulesDir);
        var gitTmp = Path.Combine(gitDir, "HEAD.tmp.123");
        var obsidianTmp = Path.Combine(obsidianDir, "workspace.tmp.json");
        var nodeModulesTmp = Path.Combine(nodeModulesDir, "index.tmp.js");
        await File.WriteAllTextAsync(gitTmp, "git");
        await File.WriteAllTextAsync(obsidianTmp, "obsidian");
        await File.WriteAllTextAsync(nodeModulesTmp, "modules");

        // A stale Parley-shaped temp inside an ignored subpath survives too: the
        // walk prunes .git/.obsidian/node_modules entirely, so it never deletes
        // from them even when the name matches the Parley temp pattern (review
        // Finding 2: pin the pruning, not just the glob).
        var gitParleyTemp = Path.Combine(gitDir, "note.md.threads.json.tmp.99997." + IdGenerator.NewUlid());
        await File.WriteAllTextAsync(gitParleyTemp, "{}");
        File.SetLastWriteTimeUtc(gitParleyTemp, DateTime.UtcNow.AddMinutes(-10));

        // A stale Parley sidecar temp (mtime older than the 5-minute cutoff) IS cleaned.
        var staleTemp = Path.Combine(vaultDir, "note.md.threads.json.tmp.99999." + IdGenerator.NewUlid());
        await File.WriteAllTextAsync(staleTemp, "{}");
        File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddMinutes(-10));

        // A fresh Parley temp (inside the cutoff) survives.
        var freshTemp = Path.Combine(vaultDir, "note2.md.threads.json.tmp.99998." + IdGenerator.NewUlid());
        await File.WriteAllTextAsync(freshTemp, "{}");

        // A stale file with the right shape but a non-Parley pid/ulid tail survives
        // (the matcher is exact, not a loose *.tmp.* glob).
        var lookalikeTemp = Path.Combine(vaultDir, "notes.threads.json.tmp.notapid.notaulid");
        await File.WriteAllTextAsync(lookalikeTemp, "x");
        File.SetLastWriteTimeUtc(lookalikeTemp, DateTime.UtcNow.AddMinutes(-10));

        // Re-registration triggers the vault-tree temp sweep with the vault root
        // as extraRoot (AdjacentSidecar mode).
        var vault2 = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1", StorageMode = StorageMode.AdjacentSidecar });
        Assert.Equal(vault.VaultId, vault2.VaultId);

        Assert.True(File.Exists(userRootTmp));
        Assert.True(File.Exists(userCsvTmp));
        Assert.True(File.Exists(userSubTmp));
        Assert.True(File.Exists(gitTmp));
        Assert.True(File.Exists(obsidianTmp));
        Assert.True(File.Exists(nodeModulesTmp));
        Assert.True(File.Exists(gitParleyTemp));
        Assert.True(File.Exists(lookalikeTemp));
        Assert.True(File.Exists(freshTemp));
        Assert.False(File.Exists(staleTemp));
    }

    [Fact]
    public async Task ListThreads_CorruptSidecarAmongHealthy_Ones_StillReturnsHealthyDocuments()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "good-a.md"), "# A\n\nFirst anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "good-b.md"), "# B\n\nSecond anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "good-c.md"), "# C\n\nThird anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var a = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "good-a.md", Quote = "First anchored line.", Body = "A body." });
        var b = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "good-b.md", Quote = "Second anchored line.", Body = "B body." });
        var c = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "good-c.md", Quote = "Third anchored line.", Body = "C body." });

        // Corrupt one sidecar (VaultHiddenFolder layout: .parley/threads/<rel>.threads.json).
        var corruptSidecar = Path.Combine(vaultDir, ".parley", "threads", "good-b.md.threads.json");
        await File.WriteAllTextAsync(corruptSidecar, "{ not json at all");

        // MIN-CORE-1: vault-wide listing must skip the corrupt file instead of
        // wedging the whole vault.
        var listed = await svc.ListThreadsAsync(vault.VaultId, null, null, false);
        Assert.Contains(listed, t => t.Thread.Id == a.Thread.Id);
        Assert.Contains(listed, t => t.Thread.Id == c.Thread.Id);
        Assert.DoesNotContain(listed, t => t.Thread.Id == b.Thread.Id);

        // Healthy thread lookups keep working.
        var found = await svc.GetThreadByIdAsync(vault.VaultId, a.Thread.Id);
        Assert.NotNull(found);
        Assert.Equal("A body.", found!.Thread.Messages[0].Body);
    }

    [Fact]
    public async Task DecideSuggestion_AcceptClosedFile_ReconcilesDriftedSibling_Anchors()
    {
        // T1 "AAA"@[0,3), T2 "BBB"@[10,13).
        var notePath = Path.Combine(vaultDir, "sibling-closed.md");
        await File.WriteAllTextAsync(notePath, "AAA.......BBB");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t1 = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "sibling-closed.md", Quote = "AAA", Body = "T1 body." });
        var t2 = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "sibling-closed.md", Quote = "BBB", Body = "T2 body." });

        var anchor1 = (MarkdownTextAnchor)t1.Thread.Anchor;
        Assert.Equal(0, anchor1.StartOffset);
        Assert.Equal(3, anchor1.EndOffset);
        var anchor2 = (MarkdownTextAnchor)t2.Thread.Anchor;
        Assert.Equal(10, anchor2.StartOffset);
        Assert.Equal(13, anchor2.EndOffset);

        _ = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new() { ReplacementText = "CC" });
        var suggestionId = (await svc.GetThreadByIdAsync(vault.VaultId, t1.Thread.Id))!.Thread.Suggestion!.Id;

        // External edit: insert 5 chars at offset 5. T1's anchor still matches;
        // T2's stored [10,13) is now stale ("BBB" sits at [15,18)).
        await File.WriteAllTextAsync(notePath, "AAA..XXXXX.....BBB");

        // BUG-02: accept via the closed-file path. The decided anchor matches, so
        // no 409 — but the sibling must be reconciled from fresh offsets, not
        // blindly shifted from the stale stored ones.
        _ = await svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, suggestionId, new() { Action = "accept" });

        Assert.Equal("CC..XXXXX.....BBB", await File.ReadAllTextAsync(notePath));

        var t1After = (await svc.GetThreadByIdAsync(vault.VaultId, t1.Thread.Id))!;
        var anchor1After = (MarkdownTextAnchor)t1After.Thread.Anchor;
        Assert.Equal("CC", anchor1After.CurrentText);
        Assert.Equal(0, anchor1After.StartOffset);
        Assert.Equal(2, anchor1After.EndOffset);
        Assert.Equal(SuggestionStatus.Accepted, t1After.Thread.Suggestion!.Status);

        var t2After = (await svc.GetThreadByIdAsync(vault.VaultId, t2.Thread.Id))!;
        var anchor2After = (MarkdownTextAnchor)t2After.Thread.Anchor;
        Assert.Equal(AnchorStatus.Attached, anchor2After.Status);
        Assert.Equal(14, anchor2After.StartOffset);
        Assert.Equal(17, anchor2After.EndOffset);
        Assert.Equal("BBB", anchor2After.CurrentText);

        // The stamped SHA must match the patched disk file, so later reconciliation
        // is neither spuriously suppressed nor spuriously fired.
        var sidecarPath = Path.Combine(vaultDir, ".parley", "threads", "sibling-closed.md.threads.json");
        var storedDoc = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(sidecarPath), ParleyJsonContext.Default.FileThreadsDocument)!;
        var diskSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(notePath)));
        Assert.Equal(diskSha, storedDoc.FileSha256);
    }

    [Fact]
    public async Task DecideSuggestion_AlreadyApplied_ReconcilesDriftedSibling_Anchors()
    {
        var notePath = Path.Combine(vaultDir, "sibling-applied.md");
        await File.WriteAllTextAsync(notePath, "AAA.......BBB");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t1 = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "sibling-applied.md", Quote = "AAA", Body = "T1 body." });
        var t2 = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "sibling-applied.md", Quote = "BBB", Body = "T2 body." });

        _ = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new() { ReplacementText = "CC" });
        var suggestionId = (await svc.GetThreadByIdAsync(vault.VaultId, t1.Thread.Id))!.Thread.Suggestion!.Id;

        // The editor already applied "AAA" -> "CC" on top of an externally edited
        // buffer ("AAA..XXXXX.....BBB"); T2's stored anchor [10,13) is stale.
        var decided = await svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, suggestionId, new()
        {
            Action = "accept",
            AlreadyAppliedInEditor = true,
            AppliedStartOffset = 0,
            DocumentText = "CC..XXXXX.....BBB"
        });
        Assert.NotNull(decided);

        // Disk is untouched (the editor owns the save).
        Assert.Equal("AAA.......BBB", await File.ReadAllTextAsync(notePath));

        // BUG-02: the naive shift would land T2 at [9,12) ("..."), which no longer
        // matches its text; the shifted-slice check must re-reconcile it to [14,17).
        var t2After = (await svc.GetThreadByIdAsync(vault.VaultId, t2.Thread.Id))!;
        var anchor2After = (MarkdownTextAnchor)t2After.Thread.Anchor;
        Assert.Equal(AnchorStatus.Attached, anchor2After.Status);
        Assert.Equal(14, anchor2After.StartOffset);
        Assert.Equal(17, anchor2After.EndOffset);
        Assert.Equal("BBB", anchor2After.CurrentText);
    }

    [Fact]
    public async Task DecideSuggestion_AlreadyApplied_DriftedAnchorSpan_ConflictsInsteadOfShiftingSiblings()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "span-mismatch.md"), "AAA.......BBB");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t1 = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "span-mismatch.md", Quote = "AAA", Body = "T1 body." });
        _ = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "span-mismatch.md", Quote = "BBB", Body = "T2 body." });

        _ = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new() { ReplacementText = "CC" });
        var suggestionId = (await svc.GetThreadByIdAsync(vault.VaultId, t1.Thread.Id))!.Thread.Suggestion!.Id;

        // Tamper the stored anchor so its span no longer matches old_text (simulates
        // a drift that changed the anchor's text length).
        var sidecarPath = Path.Combine(vaultDir, ".parley", "threads", "span-mismatch.md.threads.json");
        var doc = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(sidecarPath), ParleyJsonContext.Default.FileThreadsDocument)!;
        var threads = doc.Threads.ToList();
        var t1Idx = threads.FindIndex(t => t.Id == t1.Thread.Id);
        threads[t1Idx] = threads[t1Idx] with { Anchor = (MarkdownTextAnchor)threads[t1Idx].Anchor with { EndOffset = 5 } };
        await File.WriteAllBytesAsync(sidecarPath, JsonSerializer.SerializeToUtf8Bytes(doc with { Threads = threads }, ParleyJsonContext.Default.FileThreadsDocument));

        // MIN-CORE-5: without AppliedStartOffset/DocumentText the patch region falls
        // back to the stored anchor's span [0,5), which does not match old_text "AAA"
        // (3 chars) — the accept must conflict instead of shifting siblings by a
        // bogus delta.
        var conflict = await Assert.ThrowsAsync<ParleyConflictException>(() =>
            svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, suggestionId, new() { Action = "accept", AlreadyAppliedInEditor = true }));
        Assert.Equal("suggestion_conflict", conflict.Code);
    }

    [Fact]
    public async Task ReconcileBuffer_StampsBufferSha_AndReconcilesAgainstBuffer()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "buffer-sha.md"), "# Note\n\nAnchored sentence here.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "buffer-sha.md", Quote = "Anchored sentence here.", Body = "Body." });
        var originalAnchor = (MarkdownTextAnchor)t.Thread.Anchor;

        // The caller's buffer has 7 chars prepended. MIN-CORE-2: anchors reconcile
        // against the buffer and the stamped SHA must be the buffer's, not the
        // stale disk SHA.
        var bufferText = "PREFIX\n# Note\n\nAnchored sentence here.\n";
        var result = await svc.ReconcileBufferAsync(vault.VaultId, new() { FilePath = "buffer-sha.md", DocumentText = bufferText });

        var expectedSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(bufferText)));
        Assert.Equal(expectedSha, result.FileSha256);

        var resultAnchor = (MarkdownTextAnchor)result.Threads.Single(th => th.Id == t.Thread.Id).Anchor;
        Assert.Equal(AnchorStatus.Attached, resultAnchor.Status);
        Assert.Equal(originalAnchor.StartOffset + 7, resultAnchor.StartOffset);
        Assert.Equal(originalAnchor.EndOffset + 7, resultAnchor.EndOffset);
    }

    [Fact]
    public async Task ReanchorThread_ClientAnchor_GoesThroughValidationAndReconciliation()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "reanchor.md"), "# Note\n\nHello world.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "reanchor.md", Quote = "Hello world.", Body = "Body." });

        // MIN-CORE-3: an unresolvable client anchor (text not in the doc, even
        // though the client claims Attached) must orphan, not be force-stamped.
        var bogus = new MarkdownTextAnchor
        {
            Status = AnchorStatus.Attached,
            Exact = "zzzz not in document",
            CurrentText = "zzzz not in document",
            Prefix = "",
            Suffix = "",
            StartLine = 1,
            EndLine = 1,
            StartOffset = 0,
            EndOffset = 20
        };
        var reanchored = await svc.ReanchorThreadAsync(vault.VaultId, t.Thread.Id, new() { Anchor = bogus });
        Assert.Equal(AnchorStatus.Orphaned, ((MarkdownTextAnchor)reanchored.Thread.Anchor).Status);

        var persisted = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Equal(AnchorStatus.Orphaned, ((MarkdownTextAnchor)persisted.Thread.Anchor).Status);

        // Empty exact+current is rejected.
        var empty = bogus with { Exact = "", CurrentText = "" };
        await Assert.ThrowsAsync<ParleyValidationException>(() =>
            svc.ReanchorThreadAsync(vault.VaultId, t.Thread.Id, new() { Anchor = empty }));

        // Negative offsets are rejected.
        var negative = bogus with { StartOffset = -1 };
        await Assert.ThrowsAsync<ParleyValidationException>(() =>
            svc.ReanchorThreadAsync(vault.VaultId, t.Thread.Id, new() { Anchor = negative }));

        // A valid client anchor is rebound to the actual doc offsets ("Hello world."
        // sits at [8,20) in "# Note\n\nHello world.\n").
        var valid = new MarkdownTextAnchor
        {
            Status = AnchorStatus.Attached,
            Exact = "Hello world.",
            CurrentText = "Hello world.",
            Prefix = "",
            Suffix = "",
            StartLine = 1,
            EndLine = 1,
            StartOffset = 999,
            EndOffset = 1011
        };
        var rebound = await svc.ReanchorThreadAsync(vault.VaultId, t.Thread.Id, new() { Anchor = valid });
        var reboundAnchor = (MarkdownTextAnchor)rebound.Thread.Anchor;
        Assert.Equal(AnchorStatus.Attached, reboundAnchor.Status);
        Assert.Equal(8, reboundAnchor.StartOffset);
        Assert.Equal(20, reboundAnchor.EndOffset);
    }

    [Fact]
    public async Task AddComment_AgentReply_IgnoresClientSuppliedPendingState()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "agent-pending.md"), "# Note\n\nAnchored sentence.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var t = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "agent-pending.md", Quote = "Anchored sentence.", Body = "Draft body." });
        _ = await svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [t.Thread.Id] });

        // MIN-CORE-4: a buggy/malicious client claims Draft pending state on the
        // agent's reply; the thread must not strand in Draft with zero drafts.
        var replied = await svc.AddCommentAsync(vault.VaultId, t.Thread.Id, new()
        {
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp",
            Body = "Agent answer.",
            PendingState = PendingState.Draft
        });

        Assert.Equal(PendingState.Idle, replied.Thread.PendingState);
        Assert.Null(replied.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Delivered, replied.Thread.Messages[^1].DeliveryState);

        var persisted = (await svc.GetThreadByIdAsync(vault.VaultId, t.Thread.Id))!;
        Assert.Equal(PendingState.Idle, persisted.Thread.PendingState);

        // The user branch is unchanged: it still honours the client's pending state.
        var userReply = await svc.AddCommentAsync(vault.VaultId, t.Thread.Id, new() { Body = "User follow-up.", PendingState = PendingState.Draft });
        Assert.Equal(PendingState.Draft, userReply.Thread.PendingState);
    }

    [Fact]
    public async Task CreateBatch_StagingFailure_LeavesNoThreadPendingAgent()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "batch-a.md"), "# A\n\nFirst anchored line.\n");
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "batch-b.md"), "# B\n\nSecond anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var a = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "batch-a.md", Quote = "First anchored line.", Body = "A body." });
        var b = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "batch-b.md", Quote = "Second anchored line.", Body = "B body." });

        // Remove thread b from its sidecar (simulates a concurrent deletion between
        // id mapping and staging).
        var sidecarPath = Path.Combine(vaultDir, ".parley", "threads", "batch-b.md.threads.json");
        var doc = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(sidecarPath), ParleyJsonContext.Default.FileThreadsDocument)!;
        var threads = doc.Threads.Where(t => t.Id != b.Thread.Id).ToList();
        await File.WriteAllBytesAsync(sidecarPath, JsonSerializer.SerializeToUtf8Bytes(doc with { Threads = threads }, ParleyJsonContext.Default.FileThreadsDocument));

        // BUG-03: staging must fail before any sidecar write.
        var notFound = await Assert.ThrowsAsync<ParleyNotFoundException>(() =>
            svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [a.Thread.Id, b.Thread.Id] }));
        Assert.Equal("thread_not_found", notFound.Code);

        // No thread may be left PendingAgent without a manifest: a's sidecar is untouched.
        var aAfter = (await svc.GetThreadByIdAsync(vault.VaultId, a.Thread.Id))!;
        Assert.Equal(PendingState.Draft, aAfter.Thread.PendingState);
        Assert.Null(aAfter.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Draft, aAfter.Thread.Messages[0].DeliveryState);
    }

    [Fact]
    public async Task CreateBatch_ManifestFailure_RollsBackStagedSidecars()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "batch-c.md"), "# C\n\nThird anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var c = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "batch-c.md", Quote = "Third anchored line.", Body = "C body." });

        // Make the batches directory a plain file so the manifest write fails
        // deterministically after the sidecars were staged.
        var batchesDir = ParleyPaths.GetBatchesDirectory(vault.VaultId, appDataDir);
        if (Directory.Exists(batchesDir))
        {
            Directory.Delete(batchesDir, recursive: true);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(batchesDir)!);
        await File.WriteAllTextAsync(batchesDir, "not a directory");

        // BUG-03: the failure must propagate and the staged sidecars must roll back.
        _ = await Assert.ThrowsAnyAsync<Exception>(() =>
            svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [c.Thread.Id] }));

        // No thread left PendingAgent pointing at a batch whose manifest never
        // exists (the manifest-driven orphan sweep could never clean those).
        var cAfter = (await svc.GetThreadByIdAsync(vault.VaultId, c.Thread.Id))!;
        Assert.Equal(PendingState.Draft, cAfter.Thread.PendingState);
        Assert.Null(cAfter.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Draft, cAfter.Thread.Messages[0].DeliveryState);
    }

    [Fact]
    public async Task CreateBatch_ItemBuildFailure_RollsBackStagedSidecars()
    {
        await File.WriteAllTextAsync(Path.Combine(vaultDir, "batch-d.md"), "# D\n\nFourth anchored line.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var d = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "batch-d.md", Quote = "Fourth anchored line.", Body = "D body." });

        // Lock the vault file exclusively so BuildBatchItemAsync's vault read fails
        // AFTER the sidecars were already staged as PendingAgent (slice-2 review
        // Finding 1: the item-build step used to sit outside the rollback region).
        using (new FileStream(Path.Combine(vaultDir, "batch-d.md"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _ = await Assert.ThrowsAsync<IOException>(() =>
                svc.CreateBatchAsync(vault.VaultId, new() { ThreadIds = [d.Thread.Id] }));
        }

        // No thread left PendingAgent pointing at a batch whose manifest never
        // exists (the manifest-driven orphan sweep could never clean those).
        var dAfter = (await svc.GetThreadByIdAsync(vault.VaultId, d.Thread.Id))!;
        Assert.Equal(PendingState.Draft, dAfter.Thread.PendingState);
        Assert.Null(dAfter.Thread.ActiveBatchId);
        Assert.Equal(DeliveryState.Draft, dAfter.Thread.Messages[0].DeliveryState);
    }

    [Fact]
    public void MarkdownAnchorEngine_CreateFromQuote_MatchesPaddedMarkdownTableRowAsAttached()
    {
        var paddedDoc =
            "| path | group | kind | depth | gaps |\n" +
            "| ---- | ----- | ---- | ----- | ---- |\n" +
            "| 01-conceptual-design/world-physics-magnetic-tech.md    | 01 conceptual | doc  | 4     | —    |\n";
        var compactQuote = "| 01-conceptual-design/world-physics-magnetic-tech.md | 01 conceptual | doc | 4 | — |";

        var anchor = MarkdownAnchorEngine.CreateFromQuote(paddedDoc, compactQuote);

        Assert.Equal(AnchorStatus.Attached, anchor.Status);
        Assert.Equal(3, anchor.StartLine);
        Assert.Equal(3, anchor.EndLine);
        Assert.Equal(
            "| 01-conceptual-design/world-physics-magnetic-tech.md    | 01 conceptual | doc  | 4     | —    |",
            anchor.CurrentText);
        Assert.Equal(anchor.CurrentText, paddedDoc.Substring(anchor.StartOffset, anchor.EndOffset - anchor.StartOffset));
    }

    [Fact]
    public void MarkdownAnchorEngine_Reconcile_TablePaddingChange_StaysAttachedAndHealsDrifted()
    {
        var initialDoc = "| a | b | c |\n| 1 | 2 | 3 |\n";
        var anchor = MarkdownAnchorEngine.CreateFromQuote(initialDoc, "| 1 | 2 | 3 |");
        Assert.Equal(AnchorStatus.Attached, anchor.Status);

        var paddedDoc = "| a     | b     | c     |\n| 1     | 2     | 3     |\n";
        var reconciled = MarkdownAnchorEngine.Reconcile(anchor, paddedDoc);

        Assert.Equal(AnchorStatus.Attached, reconciled.Status);
        Assert.Equal("| 1     | 2     | 3     |", reconciled.CurrentText);
        Assert.Equal(paddedDoc.IndexOf("| 1     | 2     | 3     |", StringComparison.Ordinal), reconciled.StartOffset);

        // Pre-existing drifted anchor whose only difference from Exact is table padding also heals back to Attached.
        var driftedAnchor = anchor with { Status = AnchorStatus.Drifted, CurrentText = "| 1  | 2  | 3  |" };
        var healed = MarkdownAnchorEngine.Reconcile(driftedAnchor, paddedDoc);
        Assert.Equal(AnchorStatus.Attached, healed.Status);
        Assert.Equal("| 1     | 2     | 3     |", healed.CurrentText);
    }

    [Fact]
    public void MarkdownAnchorEngine_HorizontalWhitespace_DoesNotMergeWordsOrNewlines()
    {
        Assert.True(MarkdownAnchorEngine.HorizontalWhitespaceEquals("a  \t b".AsSpan(), "a b".AsSpan()));
        Assert.False(MarkdownAnchorEngine.HorizontalWhitespaceEquals("a b".AsSpan(), "ab".AsSpan()));
        Assert.False(MarkdownAnchorEngine.HorizontalWhitespaceEquals("a\nb".AsSpan(), "a b".AsSpan()));
        Assert.False(MarkdownAnchorEngine.HorizontalWhitespaceEquals("   ".AsSpan(), " ".AsSpan()));
        Assert.Empty(MarkdownAnchorEngine.FindAllHorizontalWhitespaceOccurrences("a   b", "   "));
    }

    [Fact]
    public async Task ReanchorThread_WithPendingSuggestion_UpdatesOldTextAndDiffSpans()
    {
        var notePath = Path.Combine(vaultDir, "reanchor-sug.md");
        await File.WriteAllTextAsync(notePath, "| a | b |\n| 1 | 2 |\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var created = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "reanchor-sug.md", Quote = "| 1 | 2 |", Body = "Update row." });
        _ = await svc.AddSuggestionAsync(vault.VaultId, created.Thread.Id, new()
        {
            ReplacementText = "| 1 | 2 |\n| 3 | 4 |"
        });

        var updatedTable = "| a     | b     |\n| 1     | 2     |\n";
        await File.WriteAllTextAsync(notePath, updatedTable);

        var target = "| 1     | 2     |";
        var start = updatedTable.IndexOf(target, StringComparison.Ordinal);
        var reanchored = await svc.ReanchorThreadAsync(vault.VaultId, created.Thread.Id, new()
        {
            Anchor = new MarkdownTextAnchor
            {
                Status = AnchorStatus.Attached,
                Exact = target,
                CurrentText = target,
                Prefix = "| a     | b     |\n",
                Suffix = "\n",
                StartLine = 2,
                EndLine = 2,
                StartOffset = start,
                EndOffset = start + target.Length
            }
        });

        Assert.NotNull(reanchored.Thread.Suggestion);
        Assert.Equal(target, reanchored.Thread.Suggestion!.OldText);
        Assert.Equal(AnchorStatus.Attached, reanchored.Thread.Anchor.Status);

        var accepted = await svc.DecideSuggestionAsync(
            vault.VaultId,
            created.Thread.Id,
            reanchored.Thread.Suggestion.Id,
            new() { Action = "accept", AlreadyAppliedInEditor = false });

        Assert.Equal(SuggestionStatus.Accepted, accepted.Thread.Suggestion!.Status);
        Assert.Contains("| 3 | 4 |", await File.ReadAllTextAsync(notePath));
    }

    [Fact]
    public async Task DecideSuggestion_ClosedAndOpenFile_AcceptsHorizontalWhitespaceTablePaddingDrift()
    {
        // 1. Closed-file path: suggestion recorded on compact row, file on disk has padded row + sibling below.
        var closedPath = Path.Combine(vaultDir, "table-closed.md");
        var initialCompact = "| 1 | 2 |\nTAIL";
        await File.WriteAllTextAsync(closedPath, initialCompact);

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        var vault = await svc.RegisterVaultAsync(new() { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        var tRow = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "table-closed.md", Quote = "| 1 | 2 |", Body = "Add row." });
        var tTail = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "table-closed.md", Quote = "TAIL", Body = "Tail." });
        var sug = await svc.AddSuggestionAsync(vault.VaultId, tRow.Thread.Id, new()
        {
            ReplacementText = "| 1 | 2 |\n| 3 | 4 |"
        });

        var paddedDisk = "| 1     | 2     |\nTAIL";
        await File.WriteAllTextAsync(closedPath, paddedDisk);

        var closedAccepted = await svc.DecideSuggestionAsync(
            vault.VaultId,
            tRow.Thread.Id,
            sug.Thread.Suggestion!.Id,
            new() { Action = "accept", AlreadyAppliedInEditor = false });

        Assert.Equal(SuggestionStatus.Accepted, closedAccepted.Thread.Suggestion!.Status);
        var closedAfter = await File.ReadAllTextAsync(closedPath);
        Assert.Equal("| 1 | 2 |\n| 3 | 4 |\nTAIL", closedAfter);

        var tailAfterClosed = (await svc.GetThreadByIdAsync(vault.VaultId, tTail.Thread.Id))!;
        var tailAnchorClosed = (MarkdownTextAnchor)tailAfterClosed.Thread.Anchor;
        Assert.Equal("TAIL", closedAfter.Substring(tailAnchorClosed.StartOffset, tailAnchorClosed.EndOffset - tailAnchorClosed.StartOffset));

        // 2. Open-file path: AppliedStartOffset + AppliedEndOffset reflect actual padded slice replaced in CM6.
        var openPath = Path.Combine(vaultDir, "table-open.md");
        await File.WriteAllTextAsync(openPath, initialCompact);
        var oRow = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "table-open.md", Quote = "| 1 | 2 |", Body = "Add row." });
        var oTail = await svc.CreateThreadAsync(vault.VaultId, new() { FilePath = "table-open.md", Quote = "TAIL", Body = "Tail." });
        var oSug = await svc.AddSuggestionAsync(vault.VaultId, oRow.Thread.Id, new()
        {
            ReplacementText = "| 1 | 2 |\n| 3 | 4 |"
        });

        // Simulate editor buffer having padded row "| 1     | 2     |" (len 17) replaced with "| 1 | 2 |\n| 3 | 4 |" (len 19).
        var appliedDoc = "| 1 | 2 |\n| 3 | 4 |\nTAIL";
        var openAccepted = await svc.DecideSuggestionAsync(
            vault.VaultId,
            oRow.Thread.Id,
            oSug.Thread.Suggestion!.Id,
            new()
            {
                Action = "accept",
                AlreadyAppliedInEditor = true,
                AppliedStartOffset = 0,
                AppliedEndOffset = 17,
                DocumentText = appliedDoc
            });

        Assert.Equal(SuggestionStatus.Accepted, openAccepted.Thread.Suggestion!.Status);
        var oTailAfter = (await svc.GetThreadByIdAsync(vault.VaultId, oTail.Thread.Id))!;
        var oTailAnchor = (MarkdownTextAnchor)oTailAfter.Thread.Anchor;
        Assert.Equal(appliedDoc.IndexOf("TAIL", StringComparison.Ordinal), oTailAnchor.StartOffset);
        Assert.Equal("TAIL", appliedDoc.Substring(oTailAnchor.StartOffset, oTailAnchor.EndOffset - oTailAnchor.StartOffset));
    }

    [Theory]
    [InlineData(new[] { "\uFEFFbug" }, new[] { "bug" })]
    [InlineData(new[] { "Urgent", "URGENT", " urgent " }, new[] { "urgent" })]
    [InlineData(new[] { "a b", "a\tb", "a\nb", "ab" }, new[] { "ab" })]
    [InlineData(new[] { "", "   ", "\t", "keep" }, new[] { "keep" })]
    [InlineData(new[] { "one", "two", "ONE", "three", "two" }, new[] { "one", "two", "three" })]
    public void TagNormalizer_LowercasesStripsAllWhitespaceDedupesFirstOccurrenceAndDropsEmpties(string[] input, string[] expected)
        => Assert.Equal(expected, TagNormalizer.Normalize(input));

    [Fact]
    public void TagNormalizer_CapsAt16TagsAnd32CharsDroppingOverLimitSilently()
    {
        var many = Enumerable.Range(0, 20).Select(i => $"tag{i}").ToArray();
        var result = TagNormalizer.Normalize(many);
        Assert.Equal(16, result.Count);
        Assert.Equal("tag0", result[0]);
        Assert.Equal("tag15", result[^1]);

        var longTag = new string('x', 33);
        Assert.Equal(["ok", new string('y', 32)], TagNormalizer.Normalize([longTag, "ok", new string('y', 32)]));
        Assert.Empty(TagNormalizer.Normalize([longTag]));
        Assert.Empty(TagNormalizer.Normalize(null));
        Assert.Empty(TagNormalizer.Normalize([]));
    }

    [Fact]
    public void CommentThread_OldSidecarWithoutTagsKey_DeserializesToEmptyTags()
    {
        const string oldJson = """
            {"id":"thr_1","status":"open","pending_state":"idle","active_batch_id":null,"unread":false,
             "created_at":"2026-01-01T00:00:00+00:00","updated_at":"2026-01-01T00:00:00+00:00","resolved_at":null,
            "anchor":{"kind":"file","status":"attached"},"messages":[],"suggestion":null}
            """;
        var thread = JsonSerializer.Deserialize(oldJson, ParleyJsonContext.Default.CommentThread);
        Assert.NotNull(thread);
        Assert.Empty(thread!.Tags);
    }

    private static CommentThread MakeThread(string id, DateTimeOffset ts, ThreadAnchor anchor) => new()
    {
        Id = id,
        Status = ThreadStatus.Open,
        PendingState = PendingState.Draft,
        CreatedAt = ts,
        UpdatedAt = ts,
        Anchor = anchor,
        Messages = [new() { Id = "msg_" + id, Role = AuthorRole.User, AuthorName = "u", Body = "b", DeliveryState = DeliveryState.Draft, CreatedAt = ts }]
    };

    private sealed class RecordingEventSink : IDomainEventSink
    {
        public List<(string EventName, string? FilePath, string? ThreadId)> Events { get; } = [];

        public void Publish(string vaultId, string eventName, string? filePath = null, string? threadId = null, string? batchId = null, byte[]? payload = null)
            => Events.Add((eventName, filePath, threadId));
    }
}
