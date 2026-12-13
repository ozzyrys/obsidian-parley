using Parley.Pty;
using Xunit;

namespace Parley.Daemon.UnitTests;

/// <summary>
/// PARLEY_APPDATA_DIR injection for vault-scoped daemon state
/// (<vault>/.parley/daemon): agent PTYs must resolve the same root the
/// plugin passed to <c>parley serve --app-data</c>.
/// </summary>
public sealed class EnvironmentBuilderTests
{
    [Fact]
    public void Build_WithAppDataRoot_InjectsParleyAppDataDir()
    {
        var env = EnvironmentBuilder.Build(
            "v_1",
            "s_1",
            "/vault",
            "http://127.0.0.1:1",
            "tok",
            "/vault/.parley/daemon");

        Assert.Equal("/vault/.parley/daemon", env["PARLEY_APPDATA_DIR"]);
    }

    [Fact]
    public void Build_WithoutAppDataRoot_LeavesInheritedValueUntouched()
    {
        var env = EnvironmentBuilder.Build("v_1", "s_1", "/vault", "http://127.0.0.1:1", "tok");
        var inherited = Environment.GetEnvironmentVariable("PARLEY_APPDATA_DIR");

        // No override ⇒ the variable must not be invented; if the user's shell
        // already exported one, it passes through untouched.
        Assert.Equal(inherited, env.GetValueOrDefault("PARLEY_APPDATA_DIR"));
    }
}