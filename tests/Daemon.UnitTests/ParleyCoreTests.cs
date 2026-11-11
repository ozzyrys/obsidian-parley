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

        string normalized = ParleyPaths.NormalizeVaultRelativePath("specs\\re\u0301sume\u0301.md", vaultDir);
        Assert.Equal("specs/r\u00e9sum\u00e9.md", normalized);
        Assert.StartsWith("v_", ParleyPaths.ComputeVaultId(vaultDir), StringComparison.Ordinal);
        Assert.Equal(26, IdGenerator.NewUlid().Length);

        string outsideDir = Path.Combine(tempRoot, "outside");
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
                    FallbackBounds = new BoundingBox { X = 10, Y = 20, W = 100, H = 50 },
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

        string json = JsonSerializer.Serialize(doc, ParleyJsonContext.Default.FileThreadsDocument);
        FileThreadsDocument? restored = JsonSerializer.Deserialize(json, ParleyJsonContext.Default.FileThreadsDocument);
        Assert.NotNull(restored);
        Assert.IsType<MarkdownTextAnchor>(restored.Threads[0].Anchor);
        Assert.IsType<ExcalidrawElementsAnchor>(restored.Threads[1].Anchor);
        Assert.IsType<ImageRegionAnchor>(restored.Threads[2].Anchor);
        Assert.IsType<FileAnchor>(restored.Threads[3].Anchor);
    }

    [Fact]
    public void MarkdownAnchorEngine_ThreeTierCascadeAndWordDiff()
    {
        string doc = "## Alpha\n- Retry: 3\n\n## Beta\n- Retry: 3\nCircuit breaker.\n\n## Gamma\nThe lease expires after 30 seconds without client heartbeat.";
        MarkdownTextAnchor beta = MarkdownAnchorEngine.CreateFromQuote(doc, "- Retry: 3", prefix: "## Beta\n", suffix: "\nCircuit", lineHint: 5);
        MarkdownTextAnchor lease = MarkdownAnchorEngine.CreateFromQuote(doc, "The lease expires after 30 seconds without client heartbeat.");

        // Tier 1: Exact offset slice
        MarkdownTextAnchor tier1 = MarkdownAnchorEngine.Reconcile(beta, doc + "\nFooter");
        Assert.Equal(AnchorStatus.Attached, tier1.Status);
        Assert.Equal(beta.StartOffset, tier1.StartOffset);

        // Tier 2: Shifted lines + duplicate quote disambiguation via prefix/suffix
        string shifted = "# Header\nLine 2\n" + doc;
        MarkdownTextAnchor tier2 = MarkdownAnchorEngine.Reconcile(beta, shifted);
        Assert.Equal(AnchorStatus.Attached, tier2.Status);
        Assert.Equal(7, tier2.StartLine);
        Assert.Contains("Beta", tier2.Prefix, StringComparison.Ordinal);

        // Tier 3: Mutated wording -> Drifted with updated CurrentText and preserved Exact
        string mutated = doc.Replace("30 seconds", "45 seconds", StringComparison.Ordinal);
        MarkdownTextAnchor tier3 = MarkdownAnchorEngine.Reconcile(lease, mutated);
        Assert.Equal(AnchorStatus.Drifted, tier3.Status);
        Assert.Equal("The lease expires after 30 seconds without client heartbeat.", tier3.Exact);
        Assert.Equal("The lease expires after 45 seconds without client heartbeat.", tier3.CurrentText);

        // Orphaned when deleted
        MarkdownTextAnchor orphaned = MarkdownAnchorEngine.Reconcile(lease, "## Alpha\nCompletely replaced document.");
        Assert.Equal(AnchorStatus.Orphaned, orphaned.Status);
        Assert.Equal(lease.StartLine, orphaned.StartLine);

        // DiffPlex word diff coalescing
        IReadOnlyList<DiffSpan> spans = WordDiffEngine.ComputeDiff("after 30 seconds", "after 25 monotonic seconds");
        Assert.Contains(spans, s => s.Kind == DiffSpanKind.Delete && s.Text == "30");
        Assert.Contains(spans, s => s.Kind == DiffSpanKind.Insert && s.Text == "25 monotonic");
    }

    [Fact]
    public async Task WorkspaceService_EnforcesZeroVaultMutation_PatchesOnAccept_ShiftsAnchors_AndConflictsOnDrift()
    {
        string specPath = Path.Combine(vaultDir, "spec.md");
        string rawCrLf = "# Spec\r\n\r\nThe lease expires after 30 seconds.\r\n\r\nTail anchor sentence.\r\n";
        byte[] originalBytes = Encoding.UTF8.GetBytes(rawCrLf);
        await File.WriteAllBytesAsync(specPath, originalBytes);

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        VaultRegistrationEntry vault = await svc.RegisterVaultAsync(new RegisterVaultRequest { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // Empty read creates zero files on disk
        Assert.Empty((await svc.GetFileThreadsAsync(vault.VaultId, "spec.md")).Threads);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(specPath));

        ThreadSummaryDto t1 = await svc.CreateThreadAsync(vault.VaultId, new CreateThreadRequest
        {
            FilePath = "spec.md",
            Quote = "The lease expires after 30 seconds.",
            Body = "Tighten lease wording?"
        });
        ThreadSummaryDto t2 = await svc.CreateThreadAsync(vault.VaultId, new CreateThreadRequest
        {
            FilePath = "spec.md",
            Quote = "Tail anchor sentence.",
            Body = "Check tail."
        });

        ReviewBatchManifest batch = await svc.CreateBatchAsync(vault.VaultId, new CreateBatchRequest { ThreadIds = [t1.Thread.Id] });
        Assert.Contains($"parley batch get {batch.BatchId}", batch.HandoffPrompt, StringComparison.Ordinal);

        await svc.AddCommentAsync(vault.VaultId, t1.Thread.Id, new AddCommentRequest { AuthorRole = AuthorRole.Agent, AuthorName = "omp", Body = "Ack" });
        ThreadSummaryDto sugReject = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new AddSuggestionRequest { ReplacementText = "Draft 1" });
        await svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, sugReject.Thread.Suggestion!.Id, new SuggestionDecisionRequest { Action = "reject" });

        // Vault file is still byte-for-byte untouched across create, batch, reply, suggest, and reject!
        Assert.Single(Directory.GetFiles(vaultDir, "*", SearchOption.AllDirectories));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(specPath));

        var t2Before = Assert.IsType<MarkdownTextAnchor>((await svc.GetThreadByIdAsync(vault.VaultId, t2.Thread.Id))!.Thread.Anchor);
        string replacement = "The lease expires locally after 25s.\nClients MUST self-demote.";
        ThreadSummaryDto sugAccept = await svc.AddSuggestionAsync(vault.VaultId, t1.Thread.Id, new AddSuggestionRequest { ReplacementText = replacement });
        await svc.DecideSuggestionAsync(vault.VaultId, t1.Thread.Id, sugAccept.Thread.Suggestion!.Id, new SuggestionDecisionRequest { Action = "accept" });

        // CRLF preserved and downstream anchor shifted
        string patchedDisk = await File.ReadAllTextAsync(specPath, Encoding.UTF8);
        Assert.Contains("The lease expires locally after 25s.\r\nClients MUST self-demote.", patchedDisk, StringComparison.Ordinal);
        var t2After = Assert.IsType<MarkdownTextAnchor>((await svc.GetThreadByIdAsync(vault.VaultId, t2.Thread.Id))!.Thread.Anchor);
        Assert.Equal(t2Before.StartOffset + (replacement.Length - "The lease expires after 30 seconds.".Length), t2After.StartOffset);
        Assert.Equal(t2Before.StartLine + 1, t2After.StartLine);

        // External edit invalidating old_text throws ParleyConflictException (409)
        ThreadSummaryDto conflictSug = await svc.AddSuggestionAsync(vault.VaultId, t2.Thread.Id, new AddSuggestionRequest { ReplacementText = "New tail." });
        await File.WriteAllTextAsync(specPath, patchedDisk.Replace("Tail anchor sentence.", "Externally rewritten tail.", StringComparison.Ordinal), Encoding.UTF8);
        await Assert.ThrowsAsync<ParleyConflictException>(() => svc.DecideSuggestionAsync(
            vault.VaultId, t2.Thread.Id, conflictSug.Thread.Suggestion!.Id, new SuggestionDecisionRequest { Action = "accept" }));
    }

    [Fact]
    public async Task ResolveThread_AgentAuthorshipGuard_AllowsOwnRejectsUserCreated()
    {
        string notePath = Path.Combine(vaultDir, "resolve-guard.md");
        await File.WriteAllTextAsync(notePath, "# Note\n\nAnchored sentence here.\n");

        await using var svc = new ParleyWorkspaceService(new ParleyStorageOptions { AppDataRoot = appDataDir });
        VaultRegistrationEntry vault = await svc.RegisterVaultAsync(new RegisterVaultRequest { VaultPath = vaultDir, ObsidianAppId = "app_1" });

        // User-created thread: agent resolve is rejected, user resolve succeeds.
        ThreadSummaryDto userThread = await svc.CreateThreadAsync(vault.VaultId, new CreateThreadRequest
        {
            FilePath = "resolve-guard.md",
            Quote = "Anchored sentence here.",
            Body = "User question."
        });

        await Assert.ThrowsAsync<ParleyValidationException>(() => svc.ResolveThreadAsync(
            vault.VaultId, userThread.Thread.Id, new ResolveThreadRequest { Resolved = true, AuthorRole = AuthorRole.Agent }));

        ThreadSummaryDto userResolved = await svc.ResolveThreadAsync(vault.VaultId, userThread.Thread.Id, new ResolveThreadRequest { Resolved = true });
        Assert.Equal(ThreadStatus.Resolved, userResolved.Thread.Status);

        // Agent-created thread: agent resolve and reopen succeed.
        ThreadSummaryDto agentThread = await svc.CreateThreadAsync(vault.VaultId, new CreateThreadRequest
        {
            FilePath = "resolve-guard.md",
            Quote = "Anchored sentence here.",
            Body = "Agent question.",
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp"
        });

        ThreadSummaryDto agentResolved = await svc.ResolveThreadAsync(vault.VaultId, agentThread.Thread.Id, new ResolveThreadRequest
        {
            Resolved = true,
            AuthorRole = AuthorRole.Agent,
            AuthorName = "omp",
            ClosingBody = "Answered."
        });
        Assert.Equal(ThreadStatus.Resolved, agentResolved.Thread.Status);

        ThreadSummaryDto reopened = await svc.ResolveThreadAsync(vault.VaultId, agentThread.Thread.Id, new ResolveThreadRequest { Resolved = false, AuthorRole = AuthorRole.Agent });
        Assert.Equal(ThreadStatus.Open, reopened.Thread.Status);
    }

    private static CommentThread MakeThread(string id, DateTimeOffset ts, ThreadAnchor anchor) => new()
    {
        Id = id,
        Status = ThreadStatus.Open,
        PendingState = PendingState.Draft,
        CreatedAt = ts,
        UpdatedAt = ts,
        Anchor = anchor,
        Messages = [new ThreadMessage { Id = "msg_" + id, Role = AuthorRole.User, AuthorName = "u", Body = "b", DeliveryState = DeliveryState.Draft, CreatedAt = ts }]
    };
}
