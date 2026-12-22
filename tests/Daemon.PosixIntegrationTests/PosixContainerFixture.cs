using System.Diagnostics;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Parley.Daemon.PosixIntegrationTests;

/// <summary>
/// Brings up one keep-alive Linux container for the whole test class: publishes the POSIX PTY
/// harness (framework-dependent linux-x64 — the image carries the .NET 11 runtime) and the parley
/// CLI (self-contained linux-x64 — the runtime image has no ASP.NET Core shared framework, which
/// Parley.Server requires), copies both into the container, and tears everything down on dispose.
/// When the Docker daemon is genuinely unreachable (not running / endpoint not resolvable),
/// <see cref="DockerAvailable"/> stays false and the tests skip rather than fail. Any other
/// probe or setup failure — the daemon answered but pull/start errored — fails the suite loudly.
/// </summary>
public sealed class PosixContainerFixture : IAsyncLifetime
{
    private const string Image = "mcr.microsoft.com/dotnet/runtime:11.0";
    private const string HarnessContainerPath = "/app/harness";
    private const string CliContainerPath = "/app/cli";

    private static readonly UnixFileModes StagedModes =
        UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute |
        UnixFileModes.GroupRead | UnixFileModes.GroupExecute |
        UnixFileModes.OtherRead | UnixFileModes.OtherExecute;

    public bool DockerAvailable { get; private set; }

    public IContainer? Container { get; private set; }

    private string? _stagingDirectory;

    public async Task InitializeAsync()
    {
        DockerAvailable = await ProbeDockerAsync();
        if (!DockerAvailable)
        {
            return;
        }

        _stagingDirectory = Path.Combine(Path.GetTempPath(), "parley-posix-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_stagingDirectory);

        var harnessDirectory = Path.Combine(_stagingDirectory, "harness");
        var cliDirectory = Path.Combine(_stagingDirectory, "cli");
        await PublishAsync("tests/PosixPtyHarness/PosixPtyHarness.csproj", harnessDirectory, selfContained: false);
        await PublishAsync("src/daemon/Parley.Cli/Parley.Cli.csproj", cliDirectory, selfContained: true);

        try
        {
            var container = new ContainerBuilder(Image)
                .WithCommand("sleep", "infinity")
                .WithAutoRemove(true)
                .Build();

            using var startCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await container.StartAsync(startCts.Token);
            Container = container;

            await container.CopyAsync(new DirectoryInfo(harnessDirectory), HarnessContainerPath, 0, 0, StagedModes, startCts.Token);
            await container.CopyAsync(new DirectoryInfo(cliDirectory), CliContainerPath, 0, 0, StagedModes, startCts.Token);

            var probe = await container.ExecAsync(
                ["sh", "-c", $"test -f {HarnessContainerPath}/PosixPtyHarness.dll && test -x {CliContainerPath}/parley && dotnet --list-runtimes"],
                startCts.Token);
            if (probe.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Container staging probe failed (exit {probe.ExitCode}): {probe.Stderr}");
            }
        }
        catch (Exception exception) when (IsDockerUnavailability(exception))
        {
            // Docker became genuinely unavailable between the probe and start — skip instead of
            // failing. Anything the daemon answered with propagates and fails the suite.
            DockerAvailable = false;
            await DisposeAsync();
        }
    }

    public async Task DisposeAsync()
    {
        if (Container is not null)
        {
            await DisposeBoundedAsync(Container);
            Container = null;
        }

        if (_stagingDirectory is not null)
        {
            try
            {
                Directory.Delete(_stagingDirectory, true);
            }
            catch (IOException)
            {
                // Best effort.
            }

            _stagingDirectory = null;
        }
    }

    /// <summary>Designed cleanup per testcontainers-dotnet discussion #410: with the default
    /// <c>WithCleanUp(true)</c>, <c>DisposeAsync</c> stops AND removes the container — no manual
    /// stop/remove needed. Bounded only so a sick Docker daemon cannot freeze the test host after
    /// the tests already passed; on timeout the container is left to the Ryuk reaper, which deletes
    /// it seconds after this process exits.</summary>
    private static async Task DisposeBoundedAsync(IContainer container)
    {
        var dispose = container.DisposeAsync().AsTask();
        var completed = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(60)));
        if (completed == dispose)
        {
            try
            {
                await dispose;
            }
            catch (Exception)
            {
                // Best effort: Ryuk reaps anything left when the process exits.
            }
        }
    }

    /// <summary>Gates the whole class: when the daemon cannot even start a trivial keep-alive
    /// container because it is unreachable, every test skips instead of failing. Only genuine
    /// unavailability maps to "unavailable" — if the daemon answered but the image pull or start
    /// failed (or the probe timed out), the exception propagates and the suite fails loudly rather
    /// than silently skipping all scenarios (review Minor 2). The budget is generous because a cold
    /// pull of the runtime image on a fresh CI machine can legitimately take minutes.</summary>
    private static async Task<bool> ProbeDockerAsync()
    {
        try
        {
            var container = new ContainerBuilder(Image)
                .WithCommand("sleep", "infinity")
                .WithAutoRemove(true)
                .Build();

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await container.StartAsync(cts.Token);
            await DisposeBoundedAsync(container);
            return true;
        }
        catch (Exception exception) when (IsDockerUnavailability(exception))
        {
            return false;
        }
    }

    /// <summary>True only when the daemon was never reachable: Testcontainers' endpoint-resolution
    /// failures plus transport-level connection errors (socket/pipe refused or never answered).
    /// Deliberately narrow — a daemon that <i>answered</i> with an error (Docker.DotNet's
    /// DockerApiException, image/pull failures, exec errors) is a genuine problem and must fail the
    /// suite, not skip it (review Minor 2).</summary>
    private static bool IsDockerUnavailability(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DockerUnavailableException or DockerConfigurationException)
            {
                return true;
            }

            // Connection-level failures: the daemon never answered (refused socket/pipe, DNS,
            // connectivity). Anything the daemon itself returned is NOT unavailability.
            if (current is SocketException or HttpRequestException)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task PublishAsync(string projectPath, string outputDirectory, bool selfContained)
    {
        var repoRoot = FindRepoRoot();
        // Environment.ProcessPath under the xUnit test host points at the test-host apphost, not
        // the SDK muxer — use DOTNET_HOST_PATH (set by the dotnet CLI) and fall back to PATH.
        var dotnetPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrEmpty(dotnetPath) ? "dotnet" : dotnetPath,
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("publish");
        psi.ArgumentList.Add(Path.GetFullPath(projectPath, repoRoot));
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add("linux-x64");
        psi.ArgumentList.Add("--self-contained");
        psi.ArgumentList.Add(selfContained ? "true" : "false");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputDirectory);
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");
        // Prevent VBCSCompiler/MSBuild build servers from inheriting redirected stdout/stderr pipes and stalling ReadToEndAsync.
        psi.ArgumentList.Add("--disable-build-servers");

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start dotnet publish for '{projectPath}'.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        using var registration = cts.Token.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // The process may have already exited.
            }
        });

        await process.WaitForExitAsync(cts.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"dotnet publish '{projectPath}' failed (exit {process.ExitCode}):\n{stdout}\n{stderr}");
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Parley.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException($"Parley.slnx not found above '{AppContext.BaseDirectory}'.");
    }
}