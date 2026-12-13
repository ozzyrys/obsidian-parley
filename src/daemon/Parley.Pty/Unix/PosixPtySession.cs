using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Pty.Unix;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
public sealed partial class PosixPtySession : IPtySession
{
    private const int ReadBufferSize = 16 * 1024;

    /// <summary>poll() timeout so the reader re-checks <see cref="stopRequested"/> even if the
    /// self-pipe wake byte was lost (BUG-08).</summary>
    private const int PollTimeoutMilliseconds = 250;

    private static readonly TimeSpan TrampolineHandshakeTimeout = TimeSpan.FromSeconds(10);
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
    private Process? childProcess;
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
        try
        {
            var winsize = new PosixPtyNative.Winsize { row = checked((ushort)rows), column = checked((ushort)columns) };
            if (PosixPtyNative.OpenPty(out masterFd, out slaveFd, null, IntPtr.Zero, ref winsize) != 0 || masterFd < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "openpty failed.");
            }

            // SEC-2: mark both PTY descriptors close-on-exec so no Process.Start child can inherit them.
            PosixPtyNative.SetCloseOnExec(masterFd);
            PosixPtyNative.SetCloseOnExec(slaveFd);

            // BUG-08: non-blocking master so the poll-based reader never blocks inside read().
            PosixPtyNative.SetNonBlocking(masterFd);

            var slavePath = PosixPtyNative.GetPtsName(masterFd);

            // BUG-16: spawn ourselves via Process.Start (CoreCLR's async-signal-safe fork+exec
            // shim) rather than calling fork() directly from a multi-threaded .NET process.
            // RedirectStandardOutput serves as a readiness handshake: the trampoline replaces fd 1
            // with the PTY slave before execv(), closing the pipe write-end and signaling EOF.
            var psi = CreateTrampolineStartInfo(slavePath, workingDirectory, argv, environment);
            childProcess = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start POSIX PTY trampoline process.");
            childPid = childProcess.Id;

            WaitForTrampolineHandshake(childProcess);

            // Keeping the parent's slave descriptor open until after the child opens slavePath
            // prevents premature EOF, and closing it now ensures the master sees EOF when the
            // child exits.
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
            if (childPid > 0)
            {
                PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigkill);
                PosixPtyNative.Kill(childPid, PosixPtyNative.Sigkill);
            }

            if (childProcess is not null)
            {
                try
                {
                    childProcess.WaitForExit(1000);
                }
                catch
                {
                    // Best-effort cleanup wait.
                }

                childProcess.Dispose();
                childProcess = null;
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
    public DateTimeOffset? LastOutputUtc => ringBuffer.LastOutputUtc;
    public CancellationToken Stopping => stoppingCts.Token;

    private static ProcessStartInfo CreateTrampolineStartInfo(
        string slavePath,
        string workingDirectory,
        string[] argv,
        IReadOnlyDictionary<string, string> environment)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new InvalidOperationException("Cannot determine executable path to launch POSIX PTY trampoline.");
        }

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
        };

        var fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(entryDll) || !File.Exists(entryDll))
            {
                throw new InvalidOperationException("Cannot locate entry assembly to launch POSIX PTY trampoline.");
            }

            psi.FileName = processPath;
            psi.ArgumentList.Add(entryDll);
        }
        else
        {
            psi.FileName = processPath;
        }

        psi.ArgumentList.Add(PosixPtyTrampoline.CommandFlag);
        psi.ArgumentList.Add(slavePath);
        psi.ArgumentList.Add("--");
        foreach (var arg in argv)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment.Clear();
        foreach (var (key, value) in environment)
        {
            psi.Environment[key] = value;
        }

        return psi;
    }

    private static void WaitForTrampolineHandshake(Process process)
    {
        try
        {
            var drainTask = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            if (!drainTask.Wait(TrampolineHandshakeTimeout))
            {
                throw new TimeoutException("Timed out waiting for POSIX PTY trampoline initialization.");
            }
        }
        finally
        {
            process.StandardOutput.Dispose();
        }
    }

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
                if ((masterEvents & PosixPtyNative.PollNval) != 0)
                {
                    break; // Invalid master descriptor.
                }

                var hasInput = (masterEvents & PosixPtyNative.PollIn) != 0;
                var hasHangupOrError = (masterEvents & (PosixPtyNative.PollErr | PosixPtyNative.PollHup)) != 0;

                // BUG B: drain all readable data before breaking on POLLHUP/POLLERR so the final
                // chunk is never dropped when the slave closes with bytes still buffered.
                if (!hasInput)
                {
                    if (hasHangupOrError)
                    {
                        break;
                    }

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
                        if (hasHangupOrError)
                        {
                            break; // Hangup and the kernel line buffer is now drained.
                        }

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
            var process = childProcess ?? throw new InvalidOperationException("POSIX PTY child process was not initialized.");
            process.WaitForExit();

            exitCode = process.ExitCode;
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
            childProcess?.Dispose();
            childProcess = null;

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
}
