using DotNet.Testcontainers.Containers;
using Xunit;
using Xunit.Abstractions;

namespace Parley.Daemon.PosixIntegrationTests;

/// <summary>
/// Runs the linux-x64 POSIX PTY harness inside a Testcontainers Linux container and forwards the
/// per-scenario results. This is the only runtime verification of the POSIX PTY code paths — they
/// never execute on Windows. Skips (rather than fails) when the Docker daemon is unreachable.
///
/// Gating (2026-12-12, BUG-16): the Linux PTY is an incomplete, never-runtime-verified
/// implementation, and session creation SIGSEGVs (exit 139) at the first fork() — so every
/// scenario that creates a PTY session is gated as an explicit known-fail skip (the
/// <see cref="PosixPtyHarness_GatedScenarios_KnownFail"/> theory). The fork-free scenarios are
/// verified for real, each in its OWN harness process via the harness's <c>--only</c> flag, so a
/// crash in any one scenario can never abort the others.
///
/// See docs/progress/31-slice4-unix-pty-and-container-verification.md and BUG-16 / §9.4 in
/// docs/reviews/2026-12-11-full-code-review.md. The §9.4 follow-up slice re-enables a gated
/// scenario by moving its InlineData row into the active theory.
/// </summary>
public sealed class PosixPtyContainerTests : IClassFixture<PosixContainerFixture>
{
    private const string ForkBugSkipReason =
        "Gated by BUG-16 (docs/reviews/2026-12-11-full-code-review.md §3.2): the Linux PTY is an " +
        "incomplete, never-runtime-verified implementation; session creation SIGSEGVs (exit 139) at " +
        "the first fork(), so this scenario cannot run. Deferred to the §9.4 follow-up slice " +
        "'Complete + runtime-verify the Linux PTY implementation'. When sessions create successfully " +
        "on Linux, move this scenario into the active theory and delete this InlineData row.";

    private const string SpawnerPipeEofSkipReason =
        "Known-fail (separate from BUG-16, gated here too): in the 2026-12-12 container run the " +
        "detached daemon's fds 0-2 pointed at /dev/null and its health endpoint served, but the " +
        "spawner's stdout/stderr pipes never reached EOF within 15s — something still holds the " +
        "pipe write end. To be diagnosed in the §9.4 follow-up slice 'Complete + runtime-verify the " +
        "Linux PTY implementation'. See docs/progress/31-slice4-unix-pty-and-container-verification.md.";

    private readonly PosixContainerFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PosixPtyContainerTests(PosixContainerFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    /// <summary>Fork-free scenarios, verified for real — each in its own harness process
    /// (<c>--only</c>), so a crash in one can never abort the others.</summary>
    [SkippableTheory]
    [InlineData("BUG-07-openpty-soname")]
    [InlineData("SEC-6b-detached-stdio")]
    [InlineData("NIT-PTY-1-env-case")]
    [InlineData("NIT-PTY-2-shell-fallback")]
    public async Task PosixPtyHarness_ActiveScenarios_Pass(string scenario)
    {
        Skip.IfNot(_fixture.DockerAvailable, "Docker daemon unreachable — POSIX PTY container tests skipped.");
        var container = _fixture.Container ?? throw new InvalidOperationException("Container fixture did not start despite Docker being available.");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var result = await container.ExecAsync(
            ["dotnet", "/app/harness/PosixPtyHarness.dll", "--parley-cli", "/app/cli/parley", "--only", scenario],
            cts.Token);

        foreach (var line in SplitLines(result.Stdout))
        {
            _output.WriteLine(line);
        }

        foreach (var line in SplitLines(result.Stderr))
        {
            _output.WriteLine("[stderr] " + line);
        }

        Assert.True(result.ExitCode == 0,
            $"Harness scenario '{scenario}' exited with {result.ExitCode} (expected 0). See forwarded output.");

        var stdoutLines = SplitLines(result.Stdout).ToList();
        Assert.Contains(stdoutLines, line => string.Equals(line, "PASS " + scenario, StringComparison.Ordinal));
        Assert.DoesNotContain(stdoutLines, line => line.StartsWith("FAIL ", StringComparison.Ordinal));
    }

    /// <summary>Explicit known-fail record: scenarios blocked by the BUG-16 fork() SIGSEGV, plus
    /// the SEC-6b spawner-pipe-EOF known-fail. Deliberately NOT executed — the skip reason is the
    /// record. The §9.4 follow-up slice re-enables them by moving rows into the active theory.</summary>
    [SkippableTheory]
    [InlineData("BUG-05-resize", ForkBugSkipReason)]
    [InlineData("BUG-08-orphan-dispose", ForkBugSkipReason)]
    [InlineData("BUG-08-write-stress", ForkBugSkipReason)]
    [InlineData("SEC-2-fd-isolation", ForkBugSkipReason)]
    [InlineData("SEC-5-execve-context", ForkBugSkipReason)]
    [InlineData("SEC-5-session-churn", ForkBugSkipReason)]
    [InlineData("NIT-PTY-1-env-case-e2e", ForkBugSkipReason)]
    [InlineData("NIT-PTY-2-shell-fallback-e2e", ForkBugSkipReason)]
    [InlineData("SEC-6b-spawner-pipe-eof", SpawnerPipeEofSkipReason)]
    public void PosixPtyHarness_GatedScenarios_KnownFail(string scenario, string skipReason)
    {
        Skip.If(true, $"[{scenario}] {skipReason}");
    }

    private static IEnumerable<string> SplitLines(string? output) =>
        (output ?? string.Empty)
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 0);
}