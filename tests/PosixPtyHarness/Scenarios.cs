using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Parley.Pty;
using Parley.Pty.Unix;

namespace PosixPtyHarness;

/// <summary>
/// One method per review finding. Each method throws on the first violated expectation; Program.cs
/// turns that into a FAIL line (or PASS on a clean return). Scenario names map 1:1 to the findings
/// in docs/reviews/2026-12-11-full-code-review.md (BUG-05/06/07/08, SEC-2/5/6b, NIT-PTY-1/2).
/// </summary>
internal static class Scenarios
{
    /// <summary>BUG-07: openpty must resolve through the soname fallback chain
    /// (libutil.so.1 → libc.so.6 → libc). The runtime:11.0 image ships libutil.so.1, so this
    /// exercises the primary candidate; a broken resolver would raise DllNotFoundException here.</summary>
    public static Task OpenPtySonameProbeAsync(HarnessContext context)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("BUG-07 probe requires Linux.");
        }

        var winsize = new PosixPtyNative.Winsize { row = 24, column = 80 };
        var rc = PosixPtyNative.OpenPty(out var masterFd, out var slaveFd, null, IntPtr.Zero, ref winsize);
        Check.That(rc == 0 && masterFd >= 0 && slaveFd >= 0,
            $"openpty failed (rc={rc}, master={masterFd}, slave={slaveFd}) — the libutil.so.1 soname resolver did not load.");

        PosixPtyNative.Close(masterFd);
        PosixPtyNative.Close(slaveFd);
        return Task.CompletedTask;
    }

    /// <summary>BUG-05: Resize must apply TIOCSWINSZ so the child's tty layer sees the new
    /// dimensions. The child blocks on `read` until input arrives, which guarantees the resize
    /// lands before `stty size` runs.</summary>
    public static async Task ResizeUpdatesChildWinsizeAsync(HarnessContext context)
    {
        Console.Error.WriteLine("D: creating manager");
        await using var manager = Harness.CreateManager();
        Console.Error.WriteLine("D: creating session");
        var session = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "sh -c 'read -r line; stty size'",
            "resize-probe", 80, 24, null);
        Console.Error.WriteLine("D: session created " + session.SessionId);

        Console.Error.WriteLine("D: subscribed");
        var (exited, buffer) = Harness.Subscribe(session);

        Console.Error.WriteLine("D: resizing");
        session.Resize(120, 40);
        Console.Error.WriteLine("D: resized");
        Check.That(session.Columns == 120 && session.Rows == 40, "Session reports stale dimensions after Resize().");

        Console.Error.WriteLine("D: writing");
        await session.WriteInputAsync(System.Text.Encoding.UTF8.GetBytes("go\n"));
        Console.Error.WriteLine("D: wrote");

        Console.Error.WriteLine("D: waiting exit");
        var exitCode = await exited.WaitAsync(TimeSpan.FromSeconds(20));
        Console.Error.WriteLine("D: exit " + exitCode);
        Check.That(exitCode == 0, $"Resize probe child exited with {exitCode}.");

        var output = buffer.ToString();
        Check.That(output.Contains("40 120", StringComparison.Ordinal),
            $"Child stty size did not reflect the resize (expected '40 120'). Output: {Check.Truncate(output)}");
        Check.That(!output.Contains("24 80", StringComparison.Ordinal),
            $"Child still reports the original 24x80 winsize. Output: {Check.Truncate(output)}");

        await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>BUG-08: an out-of-group orphan (setsid'd `sleep`) keeps holding the PTY slave so
    /// the master never reaches EOF. Terminate/dispose must still be bounded (self-pipe wake +
    /// stop flag + poll timeout); before the fix the reader thread blocked forever on the master.</summary>
    public static async Task OrphanedGrandchildBoundedDisposeAsync(HarnessContext context)
    {
        await using var manager = Harness.CreateManager();
        var session = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "sh -c 'setsid sleep 300 & exit 0'",
            "orphan-probe", 80, 24, null);

        var (exited, _) = Harness.Subscribe(session);
        var exitCode = await exited.WaitAsync(TimeSpan.FromSeconds(15));
        Check.That(exitCode == 0, $"Orphan probe child exited with {exitCode}.");
        Check.That(!session.IsRunning, "Orphan probe session still reports running after child exit.");

        // The setsid'd sleep survives the process-group kill and holds the slave open. The
        // WaitAsync bound is the assertion: a hung dispose (pre-fix reader) times out here.
        await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(20));

        // The orphaned `sleep 300` is intentionally left running; the container is disposable.
    }

    /// <summary>BUG-08: concurrent WriteInputAsync/InjectPromptAsync must be serialized by the
    /// input/injection gates — every payload must arrive intact (no lost or interleaved bytes)
    /// and dispose must remain bounded.</summary>
    public static async Task ConcurrentWriteStressAsync(HarnessContext context)
    {
        await using var manager = Harness.CreateManager();
        var session = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "cat", "stress-probe", 80, 24, null);

        var (_, buffer) = Harness.Subscribe(session);

        const int writers = 6;
        const int writesPerWriter = 15;
        const int injections = 3;

        var tasks = new List<Task>(writers + injections);
        for (var writer = 0; writer < writers; writer++)
        {
            var id = writer;
            tasks.Add(Task.Run(async () =>
            {
                for (var i = 0; i < writesPerWriter; i++)
                {
                    await session.WriteInputAsync(System.Text.Encoding.UTF8.GetBytes($"stress-{id}-{i:00}\n"));
                }
            }));
        }

        for (var injection = 0; injection < injections; injection++)
        {
            var id = injection;
            tasks.Add(Task.Run(async () => await session.InjectPromptAsync($"stress-inject-{id}", autoSubmit: true)));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        // Wait for the last payload to echo, then give the remaining echoes a short drain window.
        var lastPayload = $"stress-{writers - 1}-{writesPerWriter - 1:00}";
        var drained = await Harness.WaitForConditionAsync(
            () => buffer.ToString().Contains(lastPayload, StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        Check.That(drained, $"Last stress payload '{lastPayload}' never echoed back within 10s.");
        await Task.Delay(750);

        try
        {
            var output = buffer.ToString();
            for (var writer = 0; writer < writers; writer++)
            {
                for (var i = 0; i < writesPerWriter; i++)
                {
                    var payload = $"stress-{writer}-{i:00}";
                    Check.That(output.Contains(payload, StringComparison.Ordinal),
                        $"Payload '{payload}' was lost or corrupted under concurrent writes.");
                }
            }

            for (var injection = 0; injection < injections; injection++)
            {
                var prompt = $"stress-inject-{injection}";
                Check.That(output.Contains(prompt, StringComparison.Ordinal),
                    $"Injected prompt '{prompt}' was lost under concurrent writes.");
            }
        }
        finally
        {
            await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    /// <summary>SEC-2: a forked child must not inherit descriptors ≥ 3 from the harness (which
    /// holds other sessions' master fds). The child's fd sweep (close_range/getdtablesize) must
    /// leave only 0,1,2 with fd 0 on the PTY slave, and the holder session's master must stay
    /// usable after the fork.</summary>
    public static async Task FdIsolationAfterForkAsync(HarnessContext context)
    {
        await using var manager = Harness.CreateManager();

        // Holder: keeps a master fd open in this process while the probe session forks.
        var holder = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "sh -c 'echo HOLDER-READY; cat'", "fd-holder", 80, 24, null);
        var (_, holderBuffer) = Harness.Subscribe(holder);
        var ready = await Harness.WaitForConditionAsync(
            () => holderBuffer.ToString().Contains("HOLDER-READY", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        Check.That(ready, "Holder session never became ready.");

        var probe = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "sh -c 'i=3; while [ $i -le 20 ]; do if [ -e /proc/self/fd/$i ]; then echo \"FDLEAK:$i\"; fi; i=$((i+1)); done; echo FDCHECK-DONE; readlink /proc/self/fd/0'",
            "fd-probe", 80, 24, null);
        var (probeExited, probeBuffer) = Harness.Subscribe(probe);
        var probeCode = await probeExited.WaitAsync(TimeSpan.FromSeconds(15));
        Check.That(probeCode == 0, $"FD probe child exited with {probeCode}.");

        var probeOutput = probeBuffer.ToString();
        Check.That(probeOutput.Contains("FDCHECK-DONE", StringComparison.Ordinal),
            $"FD probe did not complete. Output: {Check.Truncate(probeOutput)}");
        Check.That(!probeOutput.Contains("FDLEAK", StringComparison.Ordinal),
            $"Forked child inherited descriptors >= 3 (expected only 0,1,2). Output: {Check.Truncate(probeOutput)}");
        Check.That(probeOutput.Contains("/dev/pts/", StringComparison.Ordinal),
            $"FD 0 of the forked child is not a PTY slave. Output: {Check.Truncate(probeOutput)}");

        // The holder's master fd must still be writable/readable after the fork.
        await holder.WriteInputAsync(System.Text.Encoding.UTF8.GetBytes("ping-a\n"));
        var echoed = await Harness.WaitForConditionAsync(
            () => holderBuffer.ToString().Contains("ping-a", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        Check.That(echoed, "Holder session stopped responding after the fork probe (master fd clobbered?).");

        await manager.TerminateSessionAsync(probe.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
        await manager.TerminateSessionAsync(holder.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>SEC-5: the forked child must receive the pre-marshalled execve context — cwd,
    /// environment overrides, and the daemon variables — and a bare argv[0] must be resolved
    /// against PATH by the parent (an unresolved execve would exit 127).</summary>
    public static async Task ExecveContextAndArgvResolutionAsync(HarnessContext context)
    {
        await using var manager = Harness.CreateManager();

        var workDir = Path.Combine(context.WorkRoot, "sec5-cwd");
        Directory.CreateDirectory(workDir);

        var session = await manager.CreateSessionAsync(
            "harness-vault", workDir, workDir,
            "sh -c 'pwd; echo \"MARKER=$PARLEY_TEST_MARKER\"; echo \"SID=$PARLEY_PTY_SESSION_ID\"; echo \"URL=$PARLEY_DAEMON_URL\"'",
            "execve-context", 80, 24,
            new Dictionary<string, string> { ["PARLEY_TEST_MARKER"] = "sec5-marker-value" });

        var (exited, buffer) = Harness.Subscribe(session);
        var exitCode = await exited.WaitAsync(TimeSpan.FromSeconds(15));
        Check.That(exitCode == 0, $"execve context child exited with {exitCode}.");

        var output = buffer.ToString();
        Check.That(output.Contains(workDir, StringComparison.Ordinal),
            $"Child cwd was not the requested working directory ('{workDir}'). Output: {Check.Truncate(output)}");
        Check.That(output.Contains("MARKER=sec5-marker-value", StringComparison.Ordinal),
            $"Environment override did not reach the child. Output: {Check.Truncate(output)}");
        Check.That(output.Contains($"SID={session.SessionId}", StringComparison.Ordinal),
            $"PARLEY_PTY_SESSION_ID did not reach the child. Output: {Check.Truncate(output)}");
        Check.That(output.Contains("URL=http://127.0.0.1:9", StringComparison.Ordinal),
            $"PARLEY_DAEMON_URL did not reach the child. Output: {Check.Truncate(output)}");

        await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(15));

        // Bare argv[0]: the parent must resolve "true" via PATH before execve.
        var trueSession = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "true", "argv0-resolution", 80, 24, null);
        var (trueExited, _) = Harness.Subscribe(trueSession);
        var trueCode = await trueExited.WaitAsync(TimeSpan.FromSeconds(15));
        Check.That(trueCode == 0,
            $"Bare argv[0] 'true' did not resolve via PATH (exit {trueCode}; 127 means unresolved execve).");
        await manager.TerminateSessionAsync(trueSession.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>SEC-5: repeated session create/fork/exec/dispose cycles must not deadlock, even
    /// while another session's reader thread is actively polling (the multithreaded fork context
    /// the pre-marshalled execve path must survive).</summary>
    public static async Task SessionChurnNoDeadlockAsync(HarnessContext context)
    {
        await using var manager = Harness.CreateManager();

        var holder = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "sh -c 'echo churn-alive; sleep 300'", "churn-holder", 80, 24, null);
        var (_, holderBuffer) = Harness.Subscribe(holder);
        var ready = await Harness.WaitForConditionAsync(
            () => holderBuffer.ToString().Contains("churn-alive", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        Check.That(ready, "Churn holder never became ready.");

        const int cycles = 20;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < cycles; i++)
        {
            var session = await manager.CreateSessionAsync(
                "harness-vault", context.WorkRoot, context.WorkRoot,
                $"sh -c 'echo churn-{i}'", $"churn-{i}", 80, 24, null);
            var (exited, buffer) = Harness.Subscribe(session);
            var exitCode = await exited.WaitAsync(TimeSpan.FromSeconds(10));
            Check.That(exitCode == 0, $"Churn cycle {i} exited with {exitCode}.");
            Check.That(buffer.ToString().Contains($"churn-{i}", StringComparison.Ordinal),
                $"Churn cycle {i} lost its output.");
            await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(10));
        }

        sw.Stop();
        Check.That(sw.Elapsed < TimeSpan.FromMinutes(2),
            $"Churn loop took {sw.Elapsed} — possible deadlock in the fork/teardown path.");
        Check.That(holder.IsRunning, "Churn holder died during the churn loop.");

        await manager.TerminateSessionAsync(holder.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>SEC-6b: `parley serve --detached` must reopen /dev/null onto fds 0-2 so the daemon
    /// never holds the spawner's stdio pipes. Verifies /proc/&lt;pid&gt;/fd/{0,1,2} point at
    /// /dev/null and the daemon actually serves (health endpoint with the runtime.json token).
    /// The spawner-pipe-EOF assertion is split out (<c>assertSpawnerPipeEof: true</c> registers the
    /// separate 'SEC-6b-spawner-pipe-eof' scenario): it is a known-fail gated in the container test
    /// (the daemon's fds detach and health serves, but the spawner's pipes did not reach EOF in the
    /// 2026-12-12 container run — to be diagnosed in the §9.4 follow-up slice).</summary>
    public static async Task DetachedDaemonStdioDetachAsync(HarnessContext context, bool assertSpawnerPipeEof)
    {
        var parleyCli = context.ParleyCliPath;
        Check.That(!string.IsNullOrWhiteSpace(parleyCli) && File.Exists(parleyCli),
            "Parley CLI not provided via --parley-cli (SEC-6b needs the published linux-x64 CLI).");

        var appData = Path.Combine(context.WorkRoot, "sec6b-appdata");
        Directory.CreateDirectory(appData);

        var psi = new ProcessStartInfo(parleyCli!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--detached");
        psi.ArgumentList.Add("--idle-timeout");
        psi.ArgumentList.Add("120");
        psi.ArgumentList.Add("--app-data");
        psi.ArgumentList.Add(appData);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start 'parley serve --detached'.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            // The daemon writes runtime.json (pid/port/token) once Kestrel is bound.
            var lockPath = Path.Combine(appData, "runtime.json");
            var sw = Stopwatch.StartNew();
            JsonElement? lockInfo = null;
            while (sw.Elapsed < TimeSpan.FromSeconds(30))
            {
                if (process.HasExited)
                {
                    var stderr = stderrTask.IsCompleted ? await stderrTask : string.Empty;
                    throw new InvalidOperationException(
                        $"Daemon exited before writing runtime.json (exit {process.ExitCode}): {Check.Truncate(stderr)}");
                }

                if (File.Exists(lockPath))
                {
                    try
                    {
                        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(lockPath));
                        var root = document.RootElement;
                        if (root.TryGetProperty("pid", out var pidElement) && pidElement.TryGetInt32(out var pid) && pid > 0 &&
                            root.TryGetProperty("port", out var portElement) && portElement.TryGetInt32(out var port) && port > 0 &&
                            root.TryGetProperty("token", out var tokenElement) && tokenElement.GetString() is { Length: > 0 } token)
                        {
                            lockInfo = root.Clone();
                            break;
                        }
                    }
                    catch (JsonException)
                    {
                        // Partial write — retry on the next poll.
                    }
                }

                await Task.Delay(250);
            }

            Check.That(lockInfo is not null, "Daemon never wrote runtime.json within 30s.");
            var daemonPid = lockInfo!.Value.GetProperty("pid").GetInt32();
            var daemonPort = lockInfo.Value.GetProperty("port").GetInt32();
            var daemonToken = lockInfo.Value.GetProperty("token").GetString()!;

            // fds 0-2 must point at /dev/null, not the spawner's pipes.
            for (var fd = 0; fd <= 2; fd++)
            {
                var target = await Harness.RunProcessCaptureAsync("readlink", $"/proc/{daemonPid}/fd/{fd}");
                Check.That(target == "/dev/null",
                    $"Daemon fd {fd} points at '{target}' instead of /dev/null — inherited stdio was not detached.");
            }

            // The spawner's stdout/stderr pipes must reach EOF: detaching closed the daemon's ends.
            // Known-fail gate (2026-12-12): only the dedicated 'SEC-6b-spawner-pipe-eof' scenario
            // asserts this; the core 'SEC-6b-detached-stdio' scenario (fd detach + health) passes.
            if (assertSpawnerPipeEof)
            {
                var pipesClosed = Task.WhenAll(stdoutTask, stderrTask);
                var completed = await Task.WhenAny(pipesClosed, Task.Delay(TimeSpan.FromSeconds(15)));
                Check.That(completed == pipesClosed,
                    "Daemon still holds the spawner's stdout/stderr pipes (no EOF within 15s) — SEC-6b detach failed.");
            }

            // The daemon must actually serve: health endpoint with the runtime.json token.
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{daemonPort}/v1/health");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", daemonToken);
            using var response = await http.SendAsync(request);
            Check.That(response.StatusCode == System.Net.HttpStatusCode.OK,
                $"Daemon health endpoint returned {(int)response.StatusCode} (expected 200).");
            using var healthDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var health = healthDocument.RootElement;
            Check.That(health.GetProperty("protocol_version").GetInt32() == 1, "Health response protocol_version is not 1.");
            Check.That(health.GetProperty("pid").GetInt32() == daemonPid, "Health response pid does not match runtime.json pid.");
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[harness] Daemon cleanup failed: {exception.Message}");
            }

            try
            {
                Directory.Delete(appData, true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>NIT-PTY-1 (pure half, fork-free): the merged environment must stay case-sensitive on
    /// Unix — PATH and Path are distinct keys (Ordinal comparer). The end-to-end half (a mixed-case
    /// override reaching a forked child) is the separate 'NIT-PTY-1-env-case-e2e' scenario, gated by
    /// BUG-16 in the container test.</summary>
    public static async Task EnvCaseSensitivityAsync(HarnessContext context)
    {
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalMixedCasePath = Environment.GetEnvironmentVariable("Path");
        try
        {
            Environment.SetEnvironmentVariable("PATH", "/orig/bin");
            Environment.SetEnvironmentVariable("Path", "/Mixed/Case/Path");

            var environment = EnvironmentBuilder.Build("harness-vault", "session", "/root", "http://daemon", "token");
            Check.That(environment.ContainsKey("PATH") && environment.ContainsKey("Path"),
                "EnvironmentBuilder dropped a case-variant key.");
            Check.That(environment.GetValueOrDefault("Path") == "/Mixed/Case/Path",
                $"Path key was altered: '{environment.GetValueOrDefault("Path")}'.");
            var basePath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            Check.That(environment.GetValueOrDefault("PATH")?.StartsWith(basePath, StringComparison.Ordinal) == true,
                "PATH was not rewritten with the app base directory prefix.");
            Check.That(environment.GetValueOrDefault("PATH")?.Contains("/orig/bin", StringComparison.Ordinal) == true,
                "Original PATH entries were lost.");
            Check.That(environment.GetValueOrDefault("PATH") != environment.GetValueOrDefault("Path"),
                "PATH and Path collapsed into one key.");
            Check.That(!environment.ContainsKey("path"),
                "Dictionary folded case (expected Ordinal comparer on Unix).");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("Path", originalMixedCasePath);
        }
    }

    /// <summary>NIT-PTY-1 (end-to-end half): a mixed-case override must reach the child distinctly
    /// from PATH. Requires a forked session — gated by BUG-16 in the container test
    /// ('NIT-PTY-1-env-case-e2e').</summary>
    public static async Task EnvCaseSensitivityEndToEndAsync(HarnessContext context)
    {
        // End to end: a mixed-case override must reach the child distinctly from PATH.
        await using var manager = Harness.CreateManager();
        var session = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            "sh -c 'echo \"M=$Path\"; echo \"P=$PATH\"'", "case-probe", 80, 24,
            new Dictionary<string, string> { ["Path"] = "/marker-mixed-case-path" });

        var (exited, buffer) = Harness.Subscribe(session);
        var exitCode = await exited.WaitAsync(TimeSpan.FromSeconds(15));
        Check.That(exitCode == 0, $"Case probe exited with {exitCode}.");

        var output = buffer.ToString();
        Check.That(output.Contains("M=/marker-mixed-case-path", StringComparison.Ordinal),
            $"Mixed-case Path override did not reach the child distinctly. Output: {Check.Truncate(output)}");
        var childBasePath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        Check.That(output.Contains("P=" + childBasePath, StringComparison.Ordinal),
            $"PATH rewrite not visible to the child. Output: {Check.Truncate(output)}");

        await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>NIT-PTY-2 (pure half, fork-free): ResolveDefaultArgv must fall back to /bin/sh -l
    /// when $SHELL is unset, nonexistent, or non-executable, and must prefer an executable $SHELL.
    /// The end-to-end half (a session with a broken $SHELL override) is the separate
    /// 'NIT-PTY-2-shell-fallback-e2e' scenario, gated by BUG-16 in the container test.</summary>
    public static async Task ShellFallbackAsync(HarnessContext context)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("NIT-PTY-2 probe requires Linux.");
        }

        var noShell = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" };
        Check.That(PtyManager.ResolveDefaultArgv(null, noShell).SequenceEqual(new[] { "/bin/sh", "-l" }),
            "Unset $SHELL must fall back to /bin/sh -l.");

        var brokenShell = new Dictionary<string, string> { ["SHELL"] = "/nonexistent-shell-xyz" };
        Check.That(PtyManager.ResolveDefaultArgv(null, brokenShell).SequenceEqual(new[] { "/bin/sh", "-l" }),
            "Nonexistent $SHELL must fall back to /bin/sh -l.");

        var nonExecutable = Path.Combine(context.WorkRoot, "fake-shell-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(nonExecutable, "#!/bin/sh\nexit 1\n");
        File.SetUnixFileMode(nonExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Check.That(PtyManager.ResolveDefaultArgv(null, new Dictionary<string, string> { ["SHELL"] = nonExecutable }).SequenceEqual(new[] { "/bin/sh", "-l" }),
            "Non-executable $SHELL must fall back to /bin/sh -l.");

        Check.That(PtyManager.ResolveDefaultArgv(null, new Dictionary<string, string> { ["SHELL"] = "/bin/bash" }).SequenceEqual(new[] { "/bin/bash", "-l" }),
            "Executable $SHELL must be preferred.");

        Check.That(PtyManager.ResolveDefaultArgv("sh -c 'echo hi'", noShell).SequenceEqual(new[] { "sh", "-c", "echo hi" }),
            "Explicit command must bypass shell resolution.");

        File.Delete(nonExecutable);
    }

    /// <summary>NIT-PTY-2 (end-to-end half): a session with a broken $SHELL override must still run
    /// via the /bin/sh fallback. Requires a forked session — gated by BUG-16 in the container test
    /// ('NIT-PTY-2-shell-fallback-e2e').</summary>
    public static async Task ShellFallbackEndToEndAsync(HarnessContext context)
    {
        // End to end: a session with a broken $SHELL override must still run via the /bin/sh fallback.
        await using var manager = Harness.CreateManager();
        var session = await manager.CreateSessionAsync(
            "harness-vault", context.WorkRoot, context.WorkRoot,
            null, "fallback-probe", 80, 24,
            new Dictionary<string, string> { ["SHELL"] = "/nonexistent-shell-e2e" });

        var (_, buffer) = Harness.Subscribe(session);
        await session.WriteInputAsync(System.Text.Encoding.UTF8.GetBytes("echo nit2-e2e-marker\n"));
        var echoed = await Harness.WaitForConditionAsync(
            () => buffer.ToString().Contains("nit2-e2e-marker", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15));
        Check.That(echoed,
            $"Fallback shell session did not execute input (expected /bin/sh fallback to work). Output: {Check.Truncate(buffer.ToString())}");
        await manager.TerminateSessionAsync(session.SessionId).WaitAsync(TimeSpan.FromSeconds(15));
    }
}