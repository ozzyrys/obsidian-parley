using Parley.Core.Models;

namespace Parley.Core.Skills;

public sealed class AgentSkillInstaller
{
    private static readonly (string Agent, string RelativePath)[] Targets =
    [
        ("agents", Path.Combine(".agents", "skills", "parley", "SKILL.md")),
        ("omp", Path.Combine(".omp", "agent", "skills", "parley", "SKILL.md")),
        ("claude", Path.Combine(".claude", "skills", "parley", "SKILL.md"))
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

## Workflow for Review Batches (`bat_...`)
1. Run `parley batch get <batch-id>` to read all anchored quotes, line context, conversation history, and any annotated image paths.
2. Read full vault files only when broader document or cross-file context is needed beyond the snippet returned by `batch get`.
3. For questions or discussion:
   `parley thread reply <thread-id> --stdin <<'EOF'`
4. For wording, prose, or code-block improvements on `markdown_text` threads:
   `parley thread suggest <thread-id> --body "Short rationale" --stdin <<'EOF'`
   Pass ONLY the exact replacement for the `Anchored Quote` span on stdin (not the whole file or surrounding lines).
5. Resolve ONLY threads you created yourself (e.g. a question the user has now answered): `parley thread resolve <thread-id>`. Never resolve a thread the user created — the daemon rejects it.

## Proactive Document Review
When asked to review a vault file and leave inline comments:
`parley thread add --file "<vault-relpath>" --quote "<exact-unique-substring>" --body "<comment>" [--suggest "<replacement>"]`
""";

    private readonly string binaryVersion;
    private readonly string homeDirectory;

    public AgentSkillInstaller(string binaryVersion, string? homeDirectoryOverride = null)
    {
        if (string.IsNullOrWhiteSpace(binaryVersion))
        {
            throw new ArgumentException("Binary version must not be empty.", nameof(binaryVersion));
        }

        this.binaryVersion = binaryVersion;
        this.homeDirectory = ResolveHomeDirectory(homeDirectoryOverride);
    }

    public SkillInstallStatusDto GetStatus()
    {
        var targets = new List<SkillTargetStatusDto>(Targets.Length);

        foreach ((string agent, string relativePath) in Targets)
        {
            string fullPath = Path.Combine(homeDirectory, relativePath);
            bool installed = File.Exists(fullPath);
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

            targets.Add(new SkillTargetStatusDto
            {
                Agent = agent,
                Path = fullPath,
                Installed = installed,
                InstalledVersion = installedVersion,
                UpToDate = installed && string.Equals(installedVersion, binaryVersion, StringComparison.Ordinal)
            });
        }

        return new SkillInstallStatusDto
        {
            BinaryVersion = binaryVersion,
            Targets = targets
        };
    }

    public async Task<SkillInstallStatusDto> InstallOrUpdateAsync(CancellationToken cancellationToken = default)
    {
        string content = BuildSkillMarkdown(binaryVersion);

        foreach ((_, string relativePath) in Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.Combine(homeDirectory, relativePath);

            if (File.Exists(fullPath))
            {
                try
                {
                    string? existingVersion = ParseSkillVersion(File.ReadAllText(fullPath));

                    if (string.Equals(existingVersion, binaryVersion, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                catch (IOException)
                {
                    // Unreadable: overwrite below.
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, content, cancellationToken).ConfigureAwait(false);
        }

        return GetStatus();
    }

    public Task<SkillInstallStatusDto> RemoveAllAsync(CancellationToken cancellationToken = default)
    {
        foreach ((_, string relativePath) in Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.Combine(homeDirectory, relativePath);

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            // Remove the 'parley' skill directory only when empty; never touch parent skills/ or sibling skills.
            string skillDir = Path.GetDirectoryName(fullPath)!;

            if (Directory.Exists(skillDir) && !Directory.EnumerateFileSystemEntries(skillDir).Any())
            {
                Directory.Delete(skillDir);
            }
        }

        return Task.FromResult(GetStatus());
    }

    public static string BuildSkillMarkdown(string binaryVersion) => SkillTemplate.Replace(SkillVersionPlaceholder, binaryVersion);

    private static string? ParseSkillVersion(string content)
    {
        foreach (string line in content.Split('\n'))
        {
            string trimmed = line.Trim();

            if (!trimmed.StartsWith(VersionCommentPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            int end = trimmed.IndexOf("-->", StringComparison.Ordinal);
            string version = trimmed[VersionCommentPrefix.Length..(end > 0 ? end : trimmed.Length)].Trim();

            return version.Length > 0 ? version : null;
        }

        return null;
    }

    private static string ResolveHomeDirectory(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        string? envHome = Environment.GetEnvironmentVariable("PARLEY_SKILLS_HOME");

        if (!string.IsNullOrWhiteSpace(envHome))
        {
            return Path.GetFullPath(envHome);
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }
}
