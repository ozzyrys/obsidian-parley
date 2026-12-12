namespace PosixPtyHarness;

/// <summary>
/// Linux container harness that exercises the POSIX PTY code paths (PosixPtySession/PosixPtyNative/
/// PtyManager/EnvironmentBuilder) at runtime — code that never executes on Windows. Each scenario
/// prints a single "PASS &lt;name&gt;" or "FAIL &lt;name&gt;: &lt;reason&gt;" line and flushes immediately so
/// partial results survive a later hang or crash. Exits 0 only when every selected scenario passed.
/// Consumed by Daemon.PosixIntegrationTests (Testcontainers); run with <c>--parley-cli &lt;path&gt;</c>
/// pointing at the published linux-x64 parley CLI for the SEC-6b scenarios.
/// <c>--only &lt;scenario&gt;</c> runs exactly one named scenario (exit 2 on an unknown name): the
/// container test uses it for per-scenario process isolation, because session creation SIGSEGVs at
/// fork() (BUG-16) and a crash in one scenario must never abort another. Fork-dependent scenarios
/// are gated as known-fail skips in the xUnit test until the §9.4 follow-up slice completes the
/// Linux PTY implementation.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Parley.Pty.Unix.PosixPtyTrampoline.RunIfRequested(args);
        }

        string? parleyCli = null;
        string? only = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--parley-cli" && i + 1 < args.Length)
            {
                parleyCli = args[i + 1];
                i++;
            }
            else if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = args[i + 1];
                i++;
            }
        }

        var workRoot = Path.Combine(Path.GetTempPath(), "parley-harness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);

        try
        {
            return await RunAllAsync(new HarnessContext(workRoot, parleyCli), only);
        }
        finally
        {
            try
            {
                Directory.Delete(workRoot, true);
            }
            catch (IOException)
            {
                // Best effort: an orphaned child may still hold files inside the tree.
            }
        }
    }

    private static async Task<int> RunAllAsync(HarnessContext context, string? only)
    {
        var scenarios = new (string Name, int TimeoutSeconds, Func<Task> Run)[]
        {
            ("BUG-07-openpty-soname", 30, () => Scenarios.OpenPtySonameProbeAsync(context)),
            ("SEC-6b-detached-stdio", 120, () => Scenarios.DetachedDaemonStdioDetachAsync(context, assertSpawnerPipeEof: false)),
            ("SEC-6b-spawner-pipe-eof", 120, () => Scenarios.DetachedDaemonStdioDetachAsync(context, assertSpawnerPipeEof: true)),
            ("NIT-PTY-1-env-case", 60, () => Scenarios.EnvCaseSensitivityAsync(context)),
            ("NIT-PTY-1-env-case-e2e", 90, () => Scenarios.EnvCaseSensitivityEndToEndAsync(context)),
            ("NIT-PTY-2-shell-fallback", 60, () => Scenarios.ShellFallbackAsync(context)),
            ("NIT-PTY-2-shell-fallback-e2e", 90, () => Scenarios.ShellFallbackEndToEndAsync(context)),
            ("BUG-05-resize", 60, () => Scenarios.ResizeUpdatesChildWinsizeAsync(context)),
            ("BUG-08-orphan-dispose", 60, () => Scenarios.OrphanedGrandchildBoundedDisposeAsync(context)),
            ("BUG-08-write-stress", 90, () => Scenarios.ConcurrentWriteStressAsync(context)),
            ("SEC-2-fd-isolation", 60, () => Scenarios.FdIsolationAfterForkAsync(context)),
            ("SEC-5-execve-context", 60, () => Scenarios.ExecveContextAndArgvResolutionAsync(context)),
            ("SEC-5-session-churn", 120, () => Scenarios.SessionChurnNoDeadlockAsync(context)),
        };

        if (only is not null)
        {
            var selected = scenarios.Where(scenario => string.Equals(scenario.Name, only, StringComparison.Ordinal)).ToArray();
            if (selected.Length == 0)
            {
                Console.Error.WriteLine($"ERROR: unknown scenario '{only}'. Known scenarios: {string.Join(", ", scenarios.Select(scenario => scenario.Name))}");
                return 2;
            }

            scenarios = selected;
        }

        var passed = 0;
        var failed = 0;
        foreach (var (name, timeoutSeconds, run) in scenarios)
        {
            try
            {
                Console.Error.WriteLine($"RUN {name}");
                var scenarioTask = run();
                var completed = await Task.WhenAny(scenarioTask, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
                if (completed != scenarioTask)
                {
                    Console.Out.WriteLine($"FAIL {name}: timed out after {timeoutSeconds}s");
                    failed++;
                }
                else
                {
                    await scenarioTask;
                    Console.Out.WriteLine($"PASS {name}");
                    passed++;
                }
            }
            catch (Exception exception)
            {
                Console.Out.WriteLine($"FAIL {name}: {exception.GetType().Name}: {exception.Message}");
                failed++;
            }

            Console.Out.Flush();
        }

        Console.Out.WriteLine($"SUMMARY passed={passed} failed={failed}");
        Console.Out.Flush();
        return failed == 0 ? 0 : 1;
    }
}