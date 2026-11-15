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
}
