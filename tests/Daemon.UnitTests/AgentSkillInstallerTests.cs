using Parley.Core.Skills;
using Xunit;

namespace Parley.Daemon.UnitTests;

public sealed class AgentSkillInstallerTests : IDisposable
{
    private readonly string tempVault = Path.Combine(Path.GetTempPath(), "parley-skills-" + Guid.NewGuid().ToString("N"));

    public AgentSkillInstallerTests()
    {
        Directory.CreateDirectory(tempVault);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempVault))
        {
            try
            {
                Directory.Delete(tempVault, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup on Windows.
            }
        }
    }

    private AgentSkillInstaller NewInstaller(string version) => new(version, tempVault);

    private static string VaultSkillPath(string vaultRoot) => Path.Combine(vaultRoot, ".agents", "skills", "parley", "SKILL.md");

    [Fact]
    public void Constructor_EmptyVaultRoot_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AgentSkillInstaller("1.0.0", "   "));
    }

    [Fact]
    public void GetStatus_FreshVault_ReportsTargetMissing()
    {
        var status = NewInstaller("1.0.0").GetStatus();

        Assert.Equal("1.0.0", status.BinaryVersion);
        var target = Assert.Single(status.Targets);
        Assert.Equal("agents", target.Agent);
        Assert.Equal(VaultSkillPath(tempVault), target.Path);
        Assert.False(target.Installed);
        Assert.Null(target.InstalledVersion);
        Assert.False(target.UpToDate);
    }

    [Fact]
    public async Task Install_FreshVault_WritesVaultSkillWithVersionStamp()
    {
        var status = await NewInstaller("1.2.3").InstallOrUpdateAsync();

        var target = Assert.Single(status.Targets);
        Assert.True(target.Installed);
        Assert.True(target.UpToDate);
        Assert.Equal("1.2.3", target.InstalledVersion);
        Assert.True(File.Exists(target.Path));

        var content = await File.ReadAllTextAsync(VaultSkillPath(tempVault));
        Assert.StartsWith("---\nname: parley\n", content, StringComparison.Ordinal);
        Assert.Contains("<!-- skill-version: 1.2.3 -->", content, StringComparison.Ordinal);
        Assert.Contains("parley batch get <batch-id>", content, StringComparison.Ordinal);
        Assert.Contains("image_region", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_SameVersion_IsIdempotent_NoRewrite()
    {
        var installer = NewInstaller("1.0.0");
        await installer.InstallOrUpdateAsync();

        var path = VaultSkillPath(tempVault);
        await File.AppendAllTextAsync(path, "\n<!-- local-note: do not clobber -->\n");

        var status = await installer.InstallOrUpdateAsync();

        Assert.True(status.Targets.All(t => t.UpToDate));
        var content = await File.ReadAllTextAsync(path);
        Assert.Contains("<!-- local-note: do not clobber -->", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_NewerVersion_OverwritesTarget()
    {
        await NewInstaller("1.0.0").InstallOrUpdateAsync();

        var status = await NewInstaller("2.0.0").InstallOrUpdateAsync();

        var target = Assert.Single(status.Targets);
        Assert.Equal("2.0.0", target.InstalledVersion);
        Assert.True(target.UpToDate);

        var content = await File.ReadAllTextAsync(target.Path);
        Assert.Contains("<!-- skill-version: 2.0.0 -->", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<!-- skill-version: 1.0.0 -->", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoInstall_NewerVersion_UpdatesStampedSkill()
    {
        await NewInstaller("1.0.0").InstallOrUpdateAsync();
        var path = VaultSkillPath(tempVault);

        await NewInstaller("2.0.0").AutoInstallOrUpdateAsync();

        var content = await File.ReadAllTextAsync(path);
        Assert.Contains("<!-- skill-version: 2.0.0 -->", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<!-- skill-version: 1.0.0 -->", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoInstall_LockedCustomSkill_SkipsWrite()
    {
        var path = VaultSkillPath(tempVault);
        const string customSkill = "# My custom Parley skill";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, customSkill);

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await NewInstaller("1.0.0").AutoInstallOrUpdateAsync();
        }

        Assert.Equal(customSkill, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Remove_DeletesFilesAndEmptyParleyDir_PreservesSiblings()
    {
        await NewInstaller("1.0.0").InstallOrUpdateAsync();

        var siblingDir = Path.Combine(tempVault, ".agents", "skills", "other-skill");
        Directory.CreateDirectory(siblingDir);
        await File.WriteAllTextAsync(Path.Combine(siblingDir, "SKILL.md"), "sibling skill");

        var status = await NewInstaller("1.0.0").RemoveAllAsync();

        var target = Assert.Single(status.Targets);
        Assert.False(target.Installed);
        Assert.False(File.Exists(target.Path));
        Assert.False(Directory.Exists(Path.GetDirectoryName(target.Path)!));

        Assert.True(File.Exists(Path.Combine(siblingDir, "SKILL.md")));
        Assert.True(Directory.Exists(Path.Combine(tempVault, ".agents", "skills")));
    }

    [Fact]
    public async Task Remove_EmptyVault_IsNoOp()
    {
        var status = await NewInstaller("1.0.0").RemoveAllAsync();

        Assert.True(status.Targets.All(t => !t.Installed));
    }
}
