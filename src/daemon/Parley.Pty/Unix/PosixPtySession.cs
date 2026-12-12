using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Parley.Pty.Unix;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
public sealed partial class PosixPtySession : IPtySession
{
    private const int ReadBufferSize = 16 * 1024;

    /// <summary>poll() timeout so the reader re-checks <see cref="stopRequested"/> even if the
    /// self-pipe wake byte was lost (BUG-08).</summary>
    private const int PollTimeoutMilliseconds = 250;

    private static readonly byte[] WakeByte = [1];

    private readonly string sessionId;
    private readonly string vaultId;
    private readonly string label;
    private readonly string workingDirectory;
    private readonly Action<IPtySession> onStateChanged;
    private readonly PtyRingBuffer ringBuffer;
    private readonly Thread readerThread;
    private readonly TaskCompletionSource<int?> exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stoppingCts = new();
    private readonly Lock lifecycleLock = new();

    // BUG-08: serialize concurrent writes/injections so interleaved partial writes cannot corrupt the
    // command line (mirrors ConPtySession's inputGate/injectionGate).
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private readonly SemaphoreSlim injectionGate = new(1, 1);

    // Self-pipe used to wake the poll-based reader for a bounded dispose (BUG-08). Both fds stay -1
    // when pipe creation failed; the stop flag + poll timeout still bound the reader then.
    private int cancelReadFd = -1;
    private int cancelWriteFd = -1;
    private volatile bool stopRequested;

    private Task? disposeTask;
    private Exception? readError;

    private int masterFd = -1;
    private int childPid = -1;
    private int columns;
    private int rows;
    private volatile bool isRunning = true;
    private int? exitCode;
    private bool outputDisposed;

    public PosixPtySession(
        string sessionId,
        string vaultId,
        string label,
        string workingDirectory,
        string[] argv,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string> environment,
        Action<IPtySession> onStateChanged)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("POSIX PTY sessions are only available on Unix.");
        }

        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Length == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            throw new ArgumentException("A PTY command is required.", nameof(argv));
        }

        this.sessionId = sessionId;
        this.vaultId = vaultId;
        this.label = label;
        this.workingDirectory = workingDirectory;
        this.onStateChanged = onStateChanged;
        ringBuffer = new();
        this.columns = columns;
        this.rows = rows;

        readerThread = new(ReadLoop) { IsBackground = true, Name = $"parley-pty-read-{sessionId}" };
        var slaveFd = -1;
        var readerStarted = false;
        var marshaled = new List<IntPtr>();
        try
        {
            var winsize = new PosixPtyNative.Winsize { row = checked((ushort)rows), column = checked((ushort)columns) };
            if (PosixPtyNative.OpenPty(out masterFd, out slaveFd, null, IntPtr.Zero, ref winsize) != 0 || masterFd < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "openpty failed.");
            }

            // SEC-2: mark the master close-on-exec so a future fork+exec child cannot inherit it
            // (defense in depth; the child's fd sweep below is the primary guard).
            PosixPtyNative.SetCloseOnExec(masterFd);

            // BUG-08: non-blocking master so the poll-based reader never blocks inside read().
            PosixPtyNative.SetNonBlocking(masterFd);

            // SEC-5: resolve argv[0] against PATH and pre-marshal executable/cwd/argv/envp into
            // unmanaged memory BEFORE the fork, so the forked child performs no managed work
            // (no setenv, no dictionary enumeration, no marshalling allocations) between fork()
            // and execve().
            var resolvedArgv = ResolveArgv(argv, environment);
            var executablePtr = MarshalUtf8NullTerminated(resolvedArgv[0]);
            marshaled.Add(executablePtr);
            var workingDirectoryPtr = MarshalUtf8NullTerminated(workingDirectory);
            marshaled.Add(workingDirectoryPtr);
            var argvMarshalled = MarshalStringArray(resolvedArgv);
            marshaled.AddRange(argvMarshalled.StringPointers);
            var envpMarshalled = MarshalStringArray(BuildEnvp(environment));
            marshaled.AddRange(envpMarshalled.StringPointers);

            var pid = PosixPtyNative.Fork();
            if (pid < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "fork failed.");
            }

            childPid = pid;

            if (pid == 0)
            {
                // Forked child: from here on, ONLY raw-pointer syscalls — no managed allocations,
                // no GC coordination with threads that no longer exist (SEC-5).
                PosixPtyNative.Close(masterFd);
                if (PosixPtyNative.Setsid() < 0)
                {
                    PosixPtyNative.Exit(127);
                }

                if (PosixPtyNative.Dup2(slaveFd, 0) < 0 ||
                    PosixPtyNative.Dup2(slaveFd, 1) < 0 ||
                    PosixPtyNative.Dup2(slaveFd, 2) < 0)
                {
                    PosixPtyNative.Exit(127);
                }

                PosixPtyNative.Close(slaveFd);

                // SEC-2: the child must not inherit any descriptor beyond the PTY slave's 0/1/2 —
                // in particular it cannot see other sessions' master fds.
                if (PosixPtyNative.CloseRangeAvailable)
                {
                    PosixPtyNative.CloseRange(3, uint.MaxValue, 0);
                }
                else
                {
                    int dtableSize = PosixPtyNative.GetDTableSize();
                    for (int fd = 3; fd < dtableSize; fd++)
                    {
                        PosixPtyNative.Close(fd);
                    }
                }

                if (PosixPtyNative.ChDirPtr(workingDirectoryPtr) != 0)
                {
                    PosixPtyNative.Exit(127);
                }

                PosixPtyNative.ExecVe(executablePtr, argvMarshalled.ArrayPointer, envpMarshalled.ArrayPointer);
                PosixPtyNative.Exit(127);
            }

            // Parent: the child has its own COW copy of the marshalled buffers, so the parent's
            // allocations can be released immediately.
            FreeMarshaled(marshaled);
            marshaled.Clear();

            // Keeping the parent's slave descriptor open prevents the master from
            // ever reaching EOF, even after the child has exited.
            PosixPtyNative.Close(slaveFd);
            slaveFd = -1;

            // BUG-08: self-pipe for a bounded reader wake-up (created in the parent only).
            CreateSelfPipe();

            readerThread.Start();
            readerStarted = true;
            var exitWatcher = new Thread(WaitExitLoop) { IsBackground = true, Name = $"parley-pty-exit-{sessionId}" };
            exitWatcher.Start();
        }
        catch
        {
            FreeMarshaled(marshaled);

            if (childPid == 0)
            {
                // Never unwind back into the daemon in the forked child if managed
                // argument/environment preparation fails before exec.
                PosixPtyNative.Exit(127);
            }

            if (childPid > 0)
            {
                PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigkill);
                PosixPtyNative.Kill(childPid, PosixPtyNative.Sigkill);
                PosixPtyNative.WaitPid(childPid, out _, 0);
            }

            if (slaveFd >= 0)
            {
                PosixPtyNative.Close(slaveFd);
            }

            if (masterFd >= 0)
            {
                PosixPtyNative.Close(masterFd);
                masterFd = -1;
            }

            CloseSelfPipe();

            if (readerStarted)
            {
                ForceReaderExit();
                readerThread.Join(TimeSpan.FromSeconds(5));
            }

            ringBuffer.Dispose();
            stoppingCts.Dispose();
            throw;
        }
    }

    public string SessionId => sessionId;
    public string VaultId => vaultId;
    public string Label => label;
    public string WorkingDirectory => workingDirectory;
    public int Columns => columns;
    public int Rows => rows;
    public bool IsRunning => isRunning;
    public int? ExitCode => exitCode;
    public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
    public CancellationToken Stopping => stoppingCts.Token;

    private void ReadLoop()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);

        // BUG-08: poll the master fd AND the self-pipe cancellation fd so dispose/exit can always
        // wake the reader, even when no PTY output is arriving and a process outside the child's
        // group still holds the slave (which would otherwise keep the master from EOF). When the
        // self-pipe is unavailable, only the master is polled so the 250 ms timeout — not an
        // immediate POLLNVAL on an invalid fd — bounds each wake-up.
        var pollfds = cancelReadFd >= 0
            ? new[]
            {
                new PosixPtyNative.PollFd { fd = masterFd, events = PosixPtyNative.PollIn },
                new PosixPtyNative.PollFd { fd = cancelReadFd, events = PosixPtyNative.PollIn }
            }
            : new[] { new PosixPtyNative.PollFd { fd = masterFd, events = PosixPtyNative.PollIn } };

        try
        {
            while (true)
            {
                if (stopRequested)
                {
                    break;
                }

                pollfds[0].revents = 0;
                if (pollfds.Length > 1)
                {
                    pollfds[1].revents = 0;
                }

                var ready = PosixPtyNative.Poll(pollfds, (nuint)pollfds.Length, PollTimeoutMilliseconds);
                if (ready < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == PosixPtyNative.ErrnoIntr)
                    {
                        continue; // EINTR: a signal interrupted poll, not the stream.
                    }

                    break; // The master fd became invalid (closed) or a real error occurred.
                }

                if (pollfds.Length > 1 && (pollfds[1].revents & PosixPtyNative.PollIn) != 0)
                {
                    break; // Self-pipe wake: dispose/exit is forcing termination.
                }

                if (ready == 0)
                {
                    continue; // Timeout: re-check stopRequested on the next iteration.
                }

                var masterEvents = pollfds[0].revents;
                if ((masterEvents & (PosixPtyNative.PollErr | PosixPtyNative.PollHup | PosixPtyNative.PollNval)) != 0)
                {
                    break; // Master hangup/error: treat as EOF.
                }

                if ((masterEvents & PosixPtyNative.PollIn) == 0)
                {
                    continue;
                }

                var bytesRead = PosixPtyNative.Read(masterFd, buffer, (nuint)ReadBufferSize);
                if (bytesRead < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == PosixPtyNative.ErrnoIntr)
                    {
                        continue; // EINTR: a signal interrupted the read, not the stream.
                    }

                    if (error == PosixPtyNative.ErrnoAgainLinux || error == PosixPtyNative.ErrnoAgainOsx)
                    {
                        continue; // O_NONBLOCK: no data right now.
                    }

                    if (error == PosixPtyNative.ErrnoIo)
                    {
                        break; // Linux reports PTY EOF as EIO.
                    }

                    throw new Win32Exception(error, "Reading PTY output failed.");
                }

                if (bytesRead == 0)
                {
                    break; // EOF (macOS).
                }

                ringBuffer.Write(buffer.AsMemory(0, (int)bytesRead));
            }
        }
        catch (Exception exception)
        {
            readError = exception;
            stoppingCts.Cancel();
            ForceKillChild();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void WaitExitLoop()
    {
        try
        {
            int result;
            int status;
            do
            {
                result = PosixPtyNative.WaitPid(childPid, out status, 0);
            }
            while (result < 0 && Marshal.GetLastPInvokeError() == PosixPtyNative.ErrnoIntr);

            if (result != childPid)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Waiting for the PTY process failed.");
            }

            exitCode = (status & 0x7F) != 0 ? 128 + (status & 0x7F) : (status >> 8) & 0xFF;
            isRunning = false;
            stoppingCts.Cancel();
            PosixPtyNative.Kill(-childPid, PosixPtyNative.Sighup);
            if (!readerThread.Join(TimeSpan.FromSeconds(2)))
            {
                PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigterm);
                if (!readerThread.Join(TimeSpan.FromSeconds(2)))
                {
                    PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigkill);
                }
            }

            // BUG-08 backstop: an out-of-group slave holder can keep the master from reaching EOF;
            // the self-pipe wake makes the reader's exit bounded regardless.
            ForceReaderExit();
            readerThread.Join(TimeSpan.FromSeconds(5));

            ringBuffer.NotifyExited(exitCode);
            onStateChanged(this);
            if (readError is not null)
            {
                exitedTcs.TrySetException(readError);
            }
            else
            {
                exitedTcs.TrySetResult(exitCode);
            }
        }
        catch (Exception exception)
        {
            isRunning = false;
            stoppingCts.Cancel();
            exitedTcs.TrySetException(exception);
        }
    }

    public async ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        if (bytes.IsEmpty || !isRunning || stoppingCts.IsCancellationRequested)
        {
            return;
        }

        // BUG-08: serialize writes so concurrent input cannot have its bytes reordered on the
        // thread pool (mirrors ConPtySession).
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!isRunning || stoppingCts.IsCancellationRequested || masterFd < 0)
            {
                return;
            }

            var payload = bytes.ToArray();
            await Task.Run(() =>
            {
                var written = PosixPtyNative.Write(masterFd, payload, (nuint)payload.Length);
                if (written < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if ((error == PosixPtyNative.ErrnoBadf || error == PosixPtyNative.ErrnoIo) &&
                        (stoppingCts.IsCancellationRequested || cancellationToken.IsCancellationRequested))
                    {
                        return; // The master/slave went away during shutdown.
                    }

                    throw new Win32Exception(error, "Writing PTY input failed.");
                }

                if (written != payload.Length)
                {
                    throw new IOException("PTY input was only partially written.");
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            inputGate.Release();
        }
    }

    public async ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default)
    {
        // BUG-08: hold one gate across the whole paste + settle + Enter sequence so concurrent
        // injections cannot interleave into a single mangled command line (mirrors ConPtySession).
        await injectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await BracketedPaste.InjectAsync(this, promptText, autoSubmit, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            injectionGate.Release();
        }
    }

    public void Resize(int newColumns, int newRows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(newColumns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(newRows, 1);

        var winsize = new PosixPtyNative.Winsize { row = checked((ushort)newRows), column = checked((ushort)newColumns) };

        // BUG-05/BUG-06: SetWindowSize picks the correct TIOCSWINSZ request per platform and applies
        // the osx-arm64 variadic stack-arg padding where required.
        if (PosixPtyNative.SetWindowSize(masterFd, ref winsize) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Resizing the PTY failed.");
        }

        columns = newColumns;
        rows = newRows;
    }

    public void SendSignal(string signalName)
    {
        ArgumentNullException.ThrowIfNull(signalName);

        var signal = signalName.ToUpperInvariant() switch
        {
            "SIGINT" => 2,
            "SIGTERM" => PosixPtyNative.Sigterm,
            "SIGHUP" => PosixPtyNative.Sighup,
            _ => throw new ArgumentException($"Unsupported signal '{signalName}'.", nameof(signalName))
        };

        if (isRunning && childPid > 0)
        {
            PosixPtyNative.Kill(-childPid, signal);
        }
    }

    public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot)
    {
        lock (lifecycleLock)
        {
            if (!outputDisposed)
            {
                // NIT-PTY-4: standardize null-exit-code handling (code ?? 0) across both backends.
                return ringBuffer.SubscribeOutput(onOutput, code => onExited?.Invoke(code ?? 0), out replaySnapshot);
            }

            // MIN-PTY-3: a stream may already hold this session when DELETE removes it from the
            // manager, so the ring buffer is already disposed. Deliver an empty replay buffer and the
            // terminal exit code instead of throwing into the WS handler (mirrors ConPtySession).
            replaySnapshot = [];
            onExited?.Invoke(exitCode ?? 0);
            return default(CancellationTokenRegistration);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifecycleLock)
        {
            return new(disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await stoppingCts.CancelAsync();
        try
        {
            if (isRunning)
            {
                PosixPtyNative.Kill(-childPid, PosixPtyNative.Sighup);
                try
                {
                    await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigterm);
                    try
                    {
                        await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigkill);
                    }
                }
            }

            await exitedTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            // BUG-08: force the reader to exit (self-pipe + stop flag) so the join is bounded even
            // when a process outside the child's group still holds the slave and the master never
            // reaches EOF.
            ForceReaderExit();
            readerThread.Join(TimeSpan.FromSeconds(5));
            if (masterFd >= 0)
            {
                PosixPtyNative.Close(masterFd);
                masterFd = -1;
            }

            CloseSelfPipe();

            lock (lifecycleLock)
            {
                ringBuffer.Dispose();
                outputDisposed = true;
                stoppingCts.Dispose();
            }
        }
    }

    private void ForceKillChild()
    {
        if (childPid > 0)
        {
            PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigkill);
            PosixPtyNative.Kill(childPid, PosixPtyNative.Sigkill);
        }
    }

    /// <summary>Creates the self-pipe used to wake the poll-based reader for a bounded dispose
    /// (BUG-08). Best effort: on failure the stop flag + poll timeout still bound the reader.</summary>
    private void CreateSelfPipe()
    {
        var pipe = new int[2];
        if (PosixPtyNative.Pipe(pipe) == 0)
        {
            cancelReadFd = pipe[0];
            cancelWriteFd = pipe[1];

            // Keep the wake pipe out of any future fork+exec child (SEC-2 defense in depth).
            PosixPtyNative.SetCloseOnExec(cancelReadFd);
            PosixPtyNative.SetCloseOnExec(cancelWriteFd);
        }
    }

    private void CloseSelfPipe()
    {
        if (cancelReadFd >= 0)
        {
            PosixPtyNative.Close(cancelReadFd);
            cancelReadFd = -1;
        }

        if (cancelWriteFd >= 0)
        {
            PosixPtyNative.Close(cancelWriteFd);
            cancelWriteFd = -1;
        }
    }

    /// <summary>Sets <see cref="stopRequested"/> and wakes the reader via the self-pipe so its
    /// poll/read loop exits promptly (BUG-08).</summary>
    private void ForceReaderExit()
    {
        stopRequested = true;
        if (cancelWriteFd >= 0)
        {
            // Best effort; the reader also re-checks stopRequested on each poll timeout.
            PosixPtyNative.Write(cancelWriteFd, WakeByte, 1);
        }
    }

    /// <summary>Resolves a bare <c>argv[0]</c> against <c>PATH</c> so the forked child can call
    /// <c>execve</c> directly (no PATH search, no allocation in the child). Paths containing a
    /// separator or rooted names are returned unchanged.</summary>
    private static string[] ResolveArgv(string[] argv, IReadOnlyDictionary<string, string> environment)
    {
        var program = argv[0];
        if (program.Contains('/') || Path.IsPathRooted(program))
        {
            return argv;
        }

        if (environment.TryGetValue("PATH", out var path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(directory, program);
                if (File.Exists(candidate))
                {
                    var resolved = (string[])argv.Clone();
                    resolved[0] = candidate;
                    return resolved;
                }
            }
        }

        // Not found: leave argv[0] as-is; execve fails with ENOENT and the child exits 127.
        return argv;
    }

    private static string[] BuildEnvp(IReadOnlyDictionary<string, string> environment)
    {
        var envp = new string[environment.Count];
        var index = 0;
        foreach (var (key, value) in environment)
        {
            envp[index++] = key + "=" + value;
        }

        return envp;
    }

    private static IntPtr MarshalUtf8NullTerminated(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var pointer = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        Marshal.WriteByte(pointer, bytes.Length, 0);
        return pointer;
    }

    private static (IntPtr ArrayPointer, List<IntPtr> StringPointers) MarshalStringArray(string[] values)
    {
        var stringPointers = new List<IntPtr>(values.Length);
        foreach (var value in values)
        {
            stringPointers.Add(MarshalUtf8NullTerminated(value));
        }

        var arrayPointer = Marshal.AllocHGlobal((values.Length + 1) * IntPtr.Size);
        for (var i = 0; i < values.Length; i++)
        {
            Marshal.WriteIntPtr(arrayPointer + (i * IntPtr.Size), stringPointers[i]);
        }

        Marshal.WriteIntPtr(arrayPointer + (values.Length * IntPtr.Size), IntPtr.Zero);
        return (arrayPointer, stringPointers);
    }

    private static void FreeMarshaled(List<IntPtr> pointers)
    {
        foreach (var pointer in pointers)
        {
            if (pointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
    }
}
