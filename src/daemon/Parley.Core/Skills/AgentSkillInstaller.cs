using Parley.Core.Models;

namespace Parley.Core.Skills;

public sealed class AgentSkillInstaller
{
    private static readonly (string Agent, string RelativePath)[] Targets =
    [
        ("agents", Path.Combine(".agents", "skills", "parley", "SKILL.md"))
    ];

    private const string VersionCommentPrefix = "<!-- skill-version: ";
    private const string SkillVersionPlaceholder = "@SKILL_VERSION@";

    private const string SkillTemplate = """
---
name: parley
description: Use when a prompt references a Vault Review Batch (`bat_...`), thread IDs (`thr_...`), or asks to review/comment on Obsidian vault notes via `parley`.
---
<!-- skill-version: @SKILL_VERSION@ -->

# Vault Comment & Review Protocol

## Core Rule
NEVER directly edit vault `.md`, `.excalidraw.md`, or image files when answering review threads unless a comment explicitly instructs you to apply changes directly on disk. Use `parley` to post replies and inline edit suggestions so the user can review diffs in Obsidian.

## Linking Files In Messages
- Vault files: reference them as `[name.md](vault:<path-relative-to-vault-root>)`, e.g. `[game-bible.md](vault:docs/design/game-bible.md)`. Parley renders these as clickable links that open the file inside Obsidian.
- External sources: standard markdown `[source](https://...)`; Parley opens those in the system browser.

## Workflow for Review Batches (`bat_...`)
1. Run `parley batch get <batch-id>` to read all anchored quotes, line context, conversation history, and any annotated image paths.
2. Read full vault files only when broader document or cross-file context is needed beyond the snippet returned by `batch get`.
3. For questions or discussion:
   `parley thread reply <thread-id> --stdin <<'EOF'`
4. For wording, prose, or code-block improvements on `markdown_text` threads:
   `parley thread suggest <thread-id> --body "Short rationale" --stdin <<'EOF'`
   Pass ONLY the exact replacement for the `Anchored Quote` span on stdin (not the whole file or surrounding lines).
5. Resolve ONLY threads you created yourself (e.g. a question the user has now answered): `parley thread resolve <thread-id>`. Never resolve a thread the user created — the daemon rejects it.

Note: user-created image threads carry an `image_region` anchor — normalized [0..1] `x`/`y`/`w`/`h` of the image's natural size, plus the image's vault path. The rect only locates the region of interest; read the whole image file for context.

## Proactive Document Review
When asked to review a vault file and leave inline comments:
`parley thread add --file "<vault-relpath>" --quote "<exact-unique-substring>" --body "<comment>" [--suggest "<replacement>"]`
""";

    private readonly string binaryVersion;
    private readonly string vaultRoot;

    public AgentSkillInstaller(string binaryVersion, string vaultRoot)
    {
        if (string.IsNullOrWhiteSpace(binaryVersion))
        {
            throw new ArgumentException("Binary version must not be empty.", nameof(binaryVersion));
        }

        if (string.IsNullOrWhiteSpace(vaultRoot))
        {
            throw new ArgumentException("Vault root must not be empty.", nameof(vaultRoot));
        }

        this.binaryVersion = binaryVersion;
        this.vaultRoot = Path.GetFullPath(vaultRoot);
    }

    public SkillInstallStatusDto GetStatus()
    {
        var targets = new List<SkillTargetStatusDto>(Targets.Length);

        foreach (var (agent, relativePath) in Targets)
        {
            var fullPath = Path.Combine(vaultRoot, relativePath);
            var installed = File.Exists(fullPath);
            string? installedVersion = null;

            if (installed)
            {
                try
                {
                    installedVersion = ParseSkillVersion(File.ReadAllText(fullPath));
                }
                catch (IOException)
                {
                    // File locked mid-read: report installed with unknown version.
                }
            }

            targets.Add(new()
            {
                Agent = agent,
                Path = fullPath,
                Installed = installed,
                InstalledVersion = installedVersion,
                UpToDate = installed && string.Equals(installedVersion, binaryVersion, StringComparison.Ordinal)
            });
        }

        return new()
        {
            BinaryVersion = binaryVersion,
            Targets = targets
        };
    }

    public async Task<SkillInstallStatusDto> InstallOrUpdateAsync(CancellationToken cancellationToken = default)
    {
        await InstallOrUpdateTargetsAsync(preserveCustom: false, cancellationToken).ConfigureAwait(false);
        return GetStatus();
    }

    public Task AutoInstallOrUpdateAsync(CancellationToken cancellationToken = default)
        => InstallOrUpdateTargetsAsync(preserveCustom: true, cancellationToken);

    private async Task InstallOrUpdateTargetsAsync(bool preserveCustom, CancellationToken cancellationToken)
    {
        string? content = null;

        foreach (var (_, relativePath) in Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(vaultRoot, relativePath);

            var exists = File.Exists(fullPath);
            if (exists)
            {
                try
                {
                    var existingVersion = ParseSkillVersion(await File.ReadAllTextAsync(fullPath, cancellationToken));

                    if ((preserveCustom && existingVersion is null) ||
                        string.Equals(existingVersion, binaryVersion, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException || (preserveCustom && ex is UnauthorizedAccessException))
                {
                    if (preserveCustom)
                    {
                        continue;
                    }
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            content ??= SkillTemplate.Replace(SkillVersionPlaceholder, binaryVersion);

            // Publish only complete files, without replacing a new custom file on first install.
            var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(temporaryPath, content, cancellationToken).ConfigureAwait(false);
                File.Move(temporaryPath, fullPath, overwrite: !preserveCustom || exists);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public Task<SkillInstallStatusDto> RemoveAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var (_, relativePath) in Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(vaultRoot, relativePath);

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            // Remove the 'parley' skill directory only when empty; never touch parent skills/ or sibling skills.
            var skillDir = Path.GetDirectoryName(fullPath)!;

            if (Directory.Exists(skillDir) && !Directory.EnumerateFileSystemEntries(skillDir).Any())
            {
                Directory.Delete(skillDir);
            }
        }

        return Task.FromResult(GetStatus());
    }

    private static string? ParseSkillVersion(string content)
    {
        foreach (var trimmed in content.Split('\n').Select(l => l.Trim()).Where(t => t.StartsWith(VersionCommentPrefix, StringComparison.Ordinal)))
        {
            var end = trimmed.IndexOf("-->", VersionCommentPrefix.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                continue;
            }

            var version = trimmed[VersionCommentPrefix.Length..end].Trim();

            return version.Length > 0 ? version : null;
        }

        return null;
    }
}
