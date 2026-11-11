using Parley.Core.Models;
using Parley.Core.Skills;
using Xunit;

namespace Parley.Daemon.UnitTests;

public sealed class AgentSkillInstallerTests : IDisposable
{
    private readonly string tempHome = Path.Combine(Path.GetTempPath(), "parley-skills-" + Guid.NewGuid().ToString("N"));

    public AgentSkillInstallerTests()
    {
        Directory.CreateDirectory(tempHome);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PARLEY_SKILLS_HOME", null);

        if (Directory.Exists(tempHome))
        {
            try
            {
                Directory.Delete(tempHome, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup on Windows.
            }
        }
    }

    private AgentSkillInstaller NewInstaller(string version) => new(version, tempHome);

    private static string AgentsTargetPath(string home) => Path.Combine(home, ".agents", "skills", "parley", "SKILL.md");

    [Fact]
    public void GetStatus_FreshHome_ReportsAllTargetsMissing()
    {
        SkillInstallStatusDto status = NewInstaller("1.0.0").GetStatus();

        Assert.Equal("1.0.0", status.BinaryVersion);
        Assert.Equal(3, status.Targets.Count);

        foreach (SkillTargetStatusDto target in status.Targets)
        {
            Assert.False(target.Installed);
            Assert.Null(target.InstalledVersion);
            Assert.False(target.UpToDate);
        }

        Assert.Contains(status.Targets, t => t.Agent == "agents" && t.Path == AgentsTargetPath(tempHome));
        Assert.Contains(status.Targets, t => t.Agent == "omp" && t.Path == Path.Combine(tempHome, ".omp", "agent", "skills", "parley", "SKILL.md"));
        Assert.Contains(status.Targets, t => t.Agent == "claude" && t.Path == Path.Combine(tempHome, ".claude", "skills", "parley", "SKILL.md"));
    }

    [Fact]
    public async Task Install_FreshHome_WritesAllThreeTargetsWithVersionStamp()
    {
        SkillInstallStatusDto status = await NewInstaller("1.2.3").InstallOrUpdateAsync();

        Assert.Equal(3, status.Targets.Count);

        foreach (SkillTargetStatusDto target in status.Targets)
        {
            Assert.True(target.Installed);
            Assert.True(target.UpToDate);
            Assert.Equal("1.2.3", target.InstalledVersion);
            Assert.True(File.Exists(target.Path));
        }

        string content = File.ReadAllText(AgentsTargetPath(tempHome));
        Assert.StartsWith("---\nname: parley\n", content, StringComparison.Ordinal);
        Assert.Contains("<!-- skill-version: 1.2.3 -->", content, StringComparison.Ordinal);
        Assert.Contains("parley batch get <batch-id>", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_SameVersion_IsIdempotent_NoRewrite()
    {
        AgentSkillInstaller installer = NewInstaller("1.0.0");
        await installer.InstallOrUpdateAsync();

        string path = AgentsTargetPath(tempHome);
        File.AppendAllText(path, "\n<!-- local-note: do not clobber -->\n");

        SkillInstallStatusDto status = await installer.InstallOrUpdateAsync();

        Assert.True(status.Targets.All(t => t.UpToDate));
        string content = File.ReadAllText(path);
        Assert.Contains("<!-- local-note: do not clobber -->", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_NewerVersion_OverwritesAllTargets()
    {
        await NewInstaller("1.0.0").InstallOrUpdateAsync();

        SkillInstallStatusDto status = await NewInstaller("2.0.0").InstallOrUpdateAsync();

        foreach (SkillTargetStatusDto target in status.Targets)
        {
            Assert.Equal("2.0.0", target.InstalledVersion);
            Assert.True(target.UpToDate);

            string content = File.ReadAllText(target.Path);
            Assert.Contains("<!-- skill-version: 2.0.0 -->", content, StringComparison.Ordinal);
            Assert.DoesNotContain("<!-- skill-version: 1.0.0 -->", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Remove_DeletesFilesAndEmptyParleyDirs_PreservesSiblings()
    {
        await NewInstaller("1.0.0").InstallOrUpdateAsync();

        string siblingDir = Path.Combine(tempHome, ".agents", "skills", "other-skill");
        Directory.CreateDirectory(siblingDir);
        File.WriteAllText(Path.Combine(siblingDir, "SKILL.md"), "sibling skill");

        SkillInstallStatusDto status = await NewInstaller("1.0.0").RemoveAllAsync();

        foreach (SkillTargetStatusDto target in status.Targets)
        {
            Assert.False(target.Installed);
            Assert.False(File.Exists(target.Path));
            Assert.False(Directory.Exists(Path.GetDirectoryName(target.Path)!));
        }

        Assert.True(File.Exists(Path.Combine(siblingDir, "SKILL.md")));
        Assert.True(Directory.Exists(Path.Combine(tempHome, ".agents", "skills")));
    }

    [Fact]
    public async Task Remove_EmptyHome_IsNoOp()
    {
        SkillInstallStatusDto status = await NewInstaller("1.0.0").RemoveAllAsync();

        Assert.True(status.Targets.All(t => !t.Installed));
    }

    [Fact]
    public async Task HomeResolution_PrefersEnvironmentVariableOverUserProfile()
    {
        string envHome = Path.Combine(tempHome, "env-home");
        Directory.CreateDirectory(envHome);

        Environment.SetEnvironmentVariable("PARLEY_SKILLS_HOME", envHome);
        try
        {
            AgentSkillInstaller installer = new("9.9.9");
            SkillInstallStatusDto status = await installer.InstallOrUpdateAsync();

            Assert.True(status.Targets.All(t => t.Path.StartsWith(envHome, StringComparison.Ordinal)));
            Assert.True(File.Exists(Path.Combine(envHome, ".agents", "skills", "parley", "SKILL.md")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PARLEY_SKILLS_HOME", null);
        }
    }
}
