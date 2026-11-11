using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Pty.Unix;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
public sealed partial class PosixPtySession : IPtySession
{
    private const int ReadBufferSize = 16 * 1024;

    private readonly string sessionId;
    private readonly string vaultId;
    private readonly string label;
    private readonly string workingDirectory;
    private readonly Action<IPtySession> onStateChanged;
    private readonly PtyRingBuffer ringBuffer;
    private readonly Thread readerThread;
    private readonly TaskCompletionSource<int?> exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stoppingCts = new();
    private readonly object lifecycleLock = new();
    private Task? disposeTask;
    private Exception? readError;

    private int masterFd = -1;
    private int childPid = -1;
    private int columns;
    private int rows;
    private volatile bool isRunning = true;
    private int? exitCode;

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
        ringBuffer = new PtyRingBuffer();
        this.columns = columns;
        this.rows = rows;

        readerThread = new Thread(ReadLoop) { IsBackground = true, Name = $"parley-pty-read-{sessionId}" };
        int slaveFd = -1;
        bool readerStarted = false;
        try
        {
            var winsize = new PosixPtyNative.Winsize { row = checked((ushort)rows), column = checked((ushort)columns) };
            if (PosixPtyNative.OpenPty(out masterFd, out slaveFd, null, IntPtr.Zero, ref winsize) != 0 || masterFd < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "openpty failed.");
            }

            int pid = PosixPtyNative.Fork();
            if (pid < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "fork failed.");
            }

            childPid = pid;

            if (pid == 0)
            {
                PosixPtyNative.Close(masterFd);
                if (PosixPtyNative.Setsid() < 0 || PosixPtyNative.Dup2(slaveFd, 0) < 0 ||
                    PosixPtyNative.Dup2(slaveFd, 1) < 0 || PosixPtyNative.Dup2(slaveFd, 2) < 0)
                {
                    PosixPtyNative.Exit(127);
                }

                if (slaveFd > 2)
                {
                    PosixPtyNative.Close(slaveFd);
                }

                foreach ((string key, string value) in environment)
                {
                    if (PosixPtyNative.Setenv(key, value, 1) != 0)
                    {
                        PosixPtyNative.Exit(127);
                    }
                }

                if (PosixPtyNative.ChDir(workingDirectory) != 0)
                {
                    PosixPtyNative.Exit(127);
                }

                PosixPtyNative.ExecVp(argv[0], argv);
                PosixPtyNative.Exit(127);
            }

            // Keeping the parent's slave descriptor open prevents the master from
            // ever reaching EOF, even after the child has exited.
            PosixPtyNative.Close(slaveFd);
            slaveFd = -1;
            readerThread.Start();
            readerStarted = true;
            var exitWatcher = new Thread(WaitExitLoop) { IsBackground = true, Name = $"parley-pty-exit-{sessionId}" };
            exitWatcher.Start();
        }
        catch
        {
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

            if (readerStarted)
            {
                readerThread.Join();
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
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            while (true)
            {
                nint bytesRead = PosixPtyNative.Read(masterFd, buffer, (nuint)ReadBufferSize);
                if (bytesRead < 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == 4) // EINTR: a signal interrupted the read, not the stream.
                    {
                        continue;
                    }

                    if (error != 5) // Linux reports PTY EOF as EIO.
                    {
                        throw new Win32Exception(error, "Reading PTY output failed.");
                    }

                    break;
                }

                if (bytesRead == 0)
                {
                    break;
                }

                ringBuffer.Write(buffer.AsMemory(0, (int)bytesRead));
            }
        }
        catch (Exception exception)
        {
            readError = exception;
            stoppingCts.Cancel();
            PosixPtyNative.Kill(-childPid, PosixPtyNative.Sigkill);
            PosixPtyNative.Kill(childPid, PosixPtyNative.Sigkill);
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
            while (result < 0 && Marshal.GetLastPInvokeError() == 4);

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
                    readerThread.Join();
                }
            }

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

    public ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        if (bytes.IsEmpty || !isRunning || stoppingCts.IsCancellationRequested)
        {
            return ValueTask.CompletedTask;
        }

        byte[] payload = bytes.ToArray();
        return new ValueTask(Task.Run(() =>
        {
            nint written = PosixPtyNative.Write(masterFd, payload, (nuint)payload.Length);
            if (written < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Writing PTY input failed.");
            }

            if (written != payload.Length)
            {
                throw new IOException("PTY input was only partially written.");
            }
        }, cancellationToken));
    }

    public ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default) =>
        BracketedPaste.InjectAsync(this, promptText, autoSubmit, cancellationToken);

    public void Resize(int newColumns, int newRows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(newColumns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(newRows, 1);

        var winsize = new PosixPtyNative.Winsize { row = checked((ushort)newRows), column = checked((ushort)newColumns) };
        if (PosixPtyNative.Ioctl(masterFd, PosixPtyNative.TioCsWinsz, ref winsize) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Resizing the PTY failed.");
        }
        columns = newColumns;
        rows = newRows;
    }

    public void SendSignal(string signalName)
    {
        ArgumentNullException.ThrowIfNull(signalName);

        int signal = signalName.ToUpperInvariant() switch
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
        return ringBuffer.SubscribeOutput(onOutput, code => onExited?.Invoke(code ?? 0), out replaySnapshot);
    }

    public ValueTask DisposeAsync()
    {
        lock (lifecycleLock)
        {
            return new ValueTask(disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        stoppingCts.Cancel();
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
            readerThread.Join();
            if (masterFd >= 0)
            {
                PosixPtyNative.Close(masterFd);
                masterFd = -1;
            }

            ringBuffer.Dispose();
            stoppingCts.Dispose();
        }
    }
}
