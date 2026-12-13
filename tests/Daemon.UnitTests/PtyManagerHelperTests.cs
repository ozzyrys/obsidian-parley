using System.Collections.Concurrent;
using System.Reflection;
using Parley.Core;
using Parley.Pty;
using Xunit;

namespace Parley.Daemon.UnitTests;

/// <summary>
/// Focused unit tests for the Slice 4 PTY fixes that are exercisable on Windows without spawning a
/// real shell: <see cref="PtyManager.SplitCommandLine"/> (NIT-PTY-3), <see cref="PtyManager.FindExecutable"/>
/// (MIN-PTY-1) and the concurrent-session cap (§9.3-4b).
/// </summary>
public sealed class PtyManagerHelperTests
{
    // ---- NIT-PTY-3: SplitCommandLine tabs / quotes / escapes ----

    [Fact]
    public void SplitCommandLine_TabSeparated_SplitsOnTabs()
    {
        // The old splitter only treated ' ' as a separator, so "foo<TAB>bar" became one argument.
        Assert.Equal(["foo", "bar"], PtyManager.SplitCommandLine("foo\tbar"));
    }

    [Fact]
    public void SplitCommandLine_MixedSpacesAndTabs_SplitsOnBoth()
    {
        Assert.Equal(["alpha", "beta", "gamma"], PtyManager.SplitCommandLine(" alpha \t beta\tgamma "));
    }

    [Fact]
    public void SplitCommandLine_BackslashEscapeEmbedsLiteralQuote()
    {
        // Input (literal): foo \"bar\"  — the \" must embed a quote character, not toggle quote state.
        var result = PtyManager.SplitCommandLine("foo \\\"bar\\\"");
        Assert.Equal(["foo", "\"bar\""], result);
    }

    [Fact]
    public void SplitCommandLine_SingleQuotes_PreserveContentsLiterally()
    {
        Assert.Equal(["foo", "bar baz"], PtyManager.SplitCommandLine("foo 'bar baz'"));
    }

    [Fact]
    public void SplitCommandLine_BackslashInsideSingleQuotes_IsLiteral()
    {
        Assert.Equal(["foo", "bar\\baz"], PtyManager.SplitCommandLine("foo 'bar\\baz'"));
    }

    [Fact]
    public void SplitCommandLine_DoubleQuotes_PreserveContents()
    {
        Assert.Equal(["foo", "bar baz"], PtyManager.SplitCommandLine("foo \"bar baz\""));
    }

    [Fact]
    public void SplitCommandLine_EmptyOrWhitespace_ReturnsEmpty()
    {
        Assert.Empty(PtyManager.SplitCommandLine(string.Empty));
        Assert.Empty(PtyManager.SplitCommandLine("   \t  "));
    }

    // ---- MIN-PTY-1: FindExecutable must not double-combine the working directory ----

    [Fact]
    public void FindExecutable_RelativeWorkingDirectory_FindsExecutableWithoutDoubling()
    {
        // The defect: FindInDirectory combined (workingDirectory, directory, name), so a RELATIVE wd
        // produced "sub/sub/tool.cmd". With the fix it resolves "sub/tool.cmd" against the wd only.
        var tempRoot = Directory.CreateTempSubdirectory("parley_findexe_").FullName;
        var originalDirectory = Environment.CurrentDirectory;
        try
        {
            var subDirectory = Path.Combine(tempRoot, "sub");
            Directory.CreateDirectory(subDirectory);
            File.WriteAllText(Path.Combine(subDirectory, "tool.cmd"), "echo hi\r\n");

            Environment.CurrentDirectory = tempRoot;
            var result = PtyManager.FindExecutable("tool.cmd", "sub", new Dictionary<string, string>());

            Assert.Equal(Path.GetFullPath(Path.Combine(tempRoot, "sub", "tool.cmd")), result);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void FindExecutable_AbsoluteWorkingDirectory_FindsExecutable()
    {
        var toolsDirectory = Directory.CreateTempSubdirectory("parley_findexe_abs_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(toolsDirectory, "tool.cmd"), "echo hi\r\n");
            var result = PtyManager.FindExecutable("tool.cmd", toolsDirectory, new Dictionary<string, string>());
            Assert.Equal(Path.GetFullPath(Path.Combine(toolsDirectory, "tool.cmd")), result);
        }
        finally
        {
            Directory.Delete(toolsDirectory, recursive: true);
        }
    }

    [Fact]
    public void FindExecutable_FallsBackToPathEntries_UsedAsIs()
    {
        var emptyDirectory = Directory.CreateTempSubdirectory("parley_findexe_empty_").FullName;
        var pathDirectory = Directory.CreateTempSubdirectory("parley_findexe_path_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(pathDirectory, "pathtool.cmd"), "echo hi\r\n");
            var environment = new Dictionary<string, string> { ["PATH"] = pathDirectory };

            var result = PtyManager.FindExecutable("pathtool.cmd", emptyDirectory, environment);

            Assert.Equal(Path.GetFullPath(Path.Combine(pathDirectory, "pathtool.cmd")), result);
        }
        finally
        {
            Directory.Delete(emptyDirectory, recursive: true);
            Directory.Delete(pathDirectory, recursive: true);
        }
    }

    [Fact]
    public void FindExecutable_MissingExecutable_ReturnsNull()
    {
        var emptyDirectory = Directory.CreateTempSubdirectory("parley_findexe_none_").FullName;
        try
        {
            var result = PtyManager.FindExecutable("definitely-not-here.cmd", emptyDirectory, new Dictionary<string, string>());
            Assert.Null(result);
        }
        finally
        {
            Directory.Delete(emptyDirectory, recursive: true);
        }
    }

    // ---- §9.3-4b: concurrent session cap ----

    [Fact]
    public async Task CreateSessionAsync_AtSessionLimit_ThrowsConflictWithoutSpawning()
    {
        // Filling the manager's session table to the cap via reflection keeps this cheap (no 32 real
        // ConPTY processes); the cap gate runs before any spawn, so the 33rd create must conflict.
        var workingDirectory = Directory.CreateTempSubdirectory("parley_cap_").FullName;
        try
        {
            var manager = new PtyManager();
            var sessionsField = typeof(PtyManager).GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(sessionsField);
            var sessions = (ConcurrentDictionary<string, IPtySession>)sessionsField!.GetValue(manager)!;

            for (var i = 0; i < 32; i++)
            {
                sessions[$"cap-{i:D2}"] = new FakePtySession($"cap-{i:D2}");
            }

            var exception = await Assert.ThrowsAsync<ParleyConflictException>(
                () => manager.CreateSessionAsync("vault", "vault-root", workingDirectory, null, null, 80, 24, null));

            Assert.Equal("session_limit_reached", exception.Code);
            Assert.Equal(32, manager.ListSessions().Count); // the cap gate rejected the 33rd; nothing spawned
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task CreateSessionAsync_CapCountsOnlyRunningSessions()
    {
        // Review BUG C: exited-but-retained sessions (scrollback/reattach until an explicit DELETE)
        // hold no PTY resources and must not count toward the cap. The pre-fix counting
        // (sessions.Count) threw session_limit_reached here with 32 exited placeholders.
        var workingDirectory = Directory.CreateTempSubdirectory("parley_cap_").FullName;
        try
        {
            var manager = new PtyManager();
            var sessionsField = typeof(PtyManager).GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(sessionsField);
            var sessions = (ConcurrentDictionary<string, IPtySession>)sessionsField!.GetValue(manager)!;

            var fakes = new List<FakePtySession>(32);
            for (var i = 0; i < 32; i++)
            {
                var fake = new FakePtySession($"exited-{i:D2}") { IsRunning = false };
                fakes.Add(fake);
                sessions[fake.SessionId] = fake;
            }

            // The gate must pass with 32 exited sessions. Creation proceeds past the cap into the
            // spawn path, which fails only because the command cannot exist — any non-conflict
            // outcome proves the cap did not reject (pre-fix: ParleyConflictException).
            var exception = await Record.ExceptionAsync(() => manager.CreateSessionAsync(
                "vault", "vault-root", workingDirectory, "parley-no-such-command-for-cap-test", null, 80, 24, null));
            Assert.False(exception is ParleyConflictException, "Cap gate rejected despite zero running sessions.");

            // Flip every placeholder to running: the cap must trip on concurrent RUNNING sessions.
            foreach (var fake in fakes)
            {
                fake.IsRunning = true;
            }

            var conflict = await Assert.ThrowsAsync<ParleyConflictException>(
                () => manager.CreateSessionAsync("vault", "vault-root", workingDirectory, null, null, 80, 24, null));
            Assert.Equal("session_limit_reached", conflict.Code);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    /// <summary>Minimal <see cref="IPtySession"/> used only as a placeholder to fill the session
    /// table; <see cref="IsRunning"/> is settable so cap tests can model exited-but-retained sessions.</summary>
    private sealed class FakePtySession(string sessionId) : IPtySession
    {
        public string SessionId => sessionId;
        public string VaultId => "vault";
        public string Label => sessionId;
        public string WorkingDirectory => ".";
        public int Columns => 80;
        public int Rows => 24;
        public bool IsRunning { get; set; } = true;
        public int? ExitCode => null;
        public DateTimeOffset CreatedAtUtc => DateTimeOffset.UtcNow;
        public DateTimeOffset? LastOutputUtc => null;
        public CancellationToken Stopping => CancellationToken.None;

        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public void Resize(int columns, int rows)
        {
        }
        public void SendSignal(string signalName)
        {
        }
        public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot)
        {
            replaySnapshot = [];
            return new NoopDisposable();
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
