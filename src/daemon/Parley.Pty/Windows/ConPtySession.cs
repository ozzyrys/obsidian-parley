using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Pty.Windows;

[SupportedOSPlatform("windows")]
public sealed class ConPtySession : IPtySession
{
    private const int ReadBufferSize = 16 * 1024;
    private static readonly byte[] CtrlCByte = [0x03];

    /// <summary>Upper bound on the synchronous SIGINT (Ctrl-C injection) wait so a blocked ConPTY
    /// input pipe cannot hang the caller indefinitely (MIN-PTY-2).</summary>
    private const int SigIntWaitSeconds = 5;

    private readonly Action<IPtySession> onStateChanged;
    private readonly PtyRingBuffer ringBuffer;
    private readonly Thread readerThread;
    private readonly TaskCompletionSource<int?> exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stoppingCts = new();
    private readonly CancellationToken stoppingToken;
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private readonly SemaphoreSlim injectionGate = new(1, 1);
    private readonly Lock lifecycleLock = new();
    private Task? disposeTask;
    private Exception? readError;
    private bool outputDisposed;

    private IntPtr hPseudoConsole = IntPtr.Zero;
    private IntPtr hInputRead = IntPtr.Zero;
    private IntPtr hInputWrite = IntPtr.Zero;
    private IntPtr hOutputRead = IntPtr.Zero;
    private IntPtr hOutputWrite = IntPtr.Zero;
    private IntPtr hProcess = IntPtr.Zero;
    private IntPtr hThread = IntPtr.Zero;
    private IntPtr hJob = IntPtr.Zero;

    private volatile bool isRunning = true;

    public ConPtySession(
        string sessionId,
        string vaultId,
        string label,
        string workingDirectory,
        string commandLine,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string> environment,
        Action<IPtySession> onStateChanged)
    {
        this.SessionId = sessionId;
        this.VaultId = vaultId;
        this.Label = label;
        this.WorkingDirectory = workingDirectory;
        this.onStateChanged = onStateChanged;
        stoppingToken = stoppingCts.Token;
        ringBuffer = new();
        this.Columns = columns;
        this.Rows = rows;

        readerThread = new(ReadLoop) { IsBackground = true, Name = $"parley-pty-read-{sessionId}" };
        var readerStarted = false;
        try
        {
            Spawn(commandLine, environment);
            readerThread.Start();
            readerStarted = true;
            var exitWatcher = new Thread(WaitExitLoop) { IsBackground = true, Name = $"parley-pty-exit-{sessionId}" };
            exitWatcher.Start();
        }
        catch
        {
            ClosePseudoConsolePipeEnds();
            if (hProcess != IntPtr.Zero)
            {
                ConPtyNative.TerminateProcess(hProcess, 1);
            }

            if (hPseudoConsole != IntPtr.Zero)
            {
                if (!readerStarted)
                {
                    readerThread.Start();
                }

                ClosePseudoConsole();
                readerThread.Join();
            }

            CleanupHandles();
            ringBuffer.Dispose();
            stoppingCts.Dispose();
            throw;
        }
    }

    public string SessionId { get; }

    public string VaultId { get; }

    public string Label { get; }

    public string WorkingDirectory { get; }

    public int Columns { get; private set; }

    public int Rows { get; private set; }

    public bool IsRunning => isRunning;
    public int? ExitCode { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastOutputUtc => ringBuffer.LastOutputUtc;
    public CancellationToken Stopping => stoppingToken;

    private unsafe void Spawn(string commandLine, IReadOnlyDictionary<string, string> environment)
    {
        var security = stackalloc ConPtyNative.SecurityAttributes[1];
        *security = default;
        (*security).nLength = (uint)sizeof(ConPtyNative.SecurityAttributes);
        (*security).bInheritHandle = 1;
        if (!ConPtyNative.CreatePipe(out hInputRead, out hInputWrite, (IntPtr)security, 0) ||
            !ConPtyNative.CreatePipe(out hOutputRead, out hOutputWrite, (IntPtr)security, 0))
        {
            throw new InvalidOperationException("Failed to create ConPTY pipes.");
        }

        var size = new ConPtyNative.Coord { x = checked((short)Columns), y = checked((short)Rows) };

        var hr = ConPtyNative.CreatePseudoConsole(size, hInputRead, hOutputWrite, 0, out hPseudoConsole);
        if (hr != 0)
        {
            throw new InvalidOperationException($"CreatePseudoConsole failed (HRESULT 0x{hr:X8}).");
        }

        nuint attributeSize = 0;
        ConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, (IntPtr)(&attributeSize));
        var attributeList = Marshal.AllocHGlobal(checked((int)attributeSize));
        var attributesInitialized = false;

        try
        {
            if (!ConPtyNative.InitializeProcThreadAttributeList(attributeList, 1, 0, (IntPtr)(&attributeSize)))
            {
                throw new InvalidOperationException($"InitializeProcThreadAttributeList failed (error {ConPtyNative.GetLastWin32Error()}).");
            }

            attributesInitialized = true;

            if (!ConPtyNative.UpdateProcThreadAttribute(
                    attributeList, 0, ConPtyNative.ProcThreadAttributePseudoconsole,
                    hPseudoConsole, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new InvalidOperationException($"UpdateProcThreadAttribute failed (error {ConPtyNative.GetLastWin32Error()}).");
            }

            var startupInfo = stackalloc ConPtyNative.StartInfoExW[1];
            *startupInfo = default;
            (*startupInfo).startInfo.cb = (uint)sizeof(ConPtyNative.StartInfoExW);
            // Explicit null standard handles prevent redirected daemon stdio from
            // bypassing ConPTY; console attachment fills them with console handles.
            (*startupInfo).startInfo.dwFlags = ConPtyNative.StartfUsestdhandles;
            (*startupInfo).lpAttributeList = attributeList;

            var environmentBlock = EnvironmentBuilder.ToWindowsEnvironmentBlock(environment);
            var environmentPtr = Marshal.StringToHGlobalUni(environmentBlock);

            try
            {
                var processInfoBuffer = stackalloc ConPtyNative.ProcessInfo[1];

                if (!ConPtyNative.CreateProcessW(
                        null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                        ConPtyNative.ExtendedStartupinfoPresent | ConPtyNative.CreateUnicodeEnvironment | ConPtyNative.CreateSuspended, environmentPtr,
                        WorkingDirectory, (IntPtr)startupInfo, (IntPtr)processInfoBuffer))
                {
                    throw new InvalidOperationException($"CreateProcessW failed for '{commandLine}' (error {ConPtyNative.GetLastWin32Error()}).");
                }

                var processInfo = *processInfoBuffer;
                hProcess = processInfo.hProcess;
                hThread = processInfo.hThread;
                ClosePseudoConsolePipeEnds();

                hJob = ConPtyNative.CreateJobObjectW(IntPtr.Zero, null);

                if (hJob == IntPtr.Zero)
                {
                    throw new Win32Exception(ConPtyNative.GetLastWin32Error(), "CreateJobObjectW failed.");
                }

                var limits = stackalloc ConPtyNative.JobExtendedLimitInformation[1];
                *limits = default;
                (*limits).basicLimitInformation.limitFlags = ConPtyNative.JobObjectLimitKillOnJobClose;
                if (!ConPtyNative.SetInformationJobObject(hJob, ConPtyNative.JobObjectExtendedLimitInformation, (IntPtr)limits, (uint)sizeof(ConPtyNative.JobExtendedLimitInformation)) ||
                    !ConPtyNative.AssignProcessToJobObject(hJob, hProcess))
                {
                    throw new Win32Exception(ConPtyNative.GetLastWin32Error(), "Failed to protect the ConPTY process with its job object.");
                }

                // Force UTF-8 code pages on the pseudoconsole while the agent is still
                // suspended, so every console I/O conversion from this point on is UTF-8.
                ForceUtf8ConsoleCodePages();

                if (ConPtyNative.ResumeThread(hThread) == uint.MaxValue)
                {
                    throw new Win32Exception(ConPtyNative.GetLastWin32Error(), "ResumeThread failed.");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(environmentPtr);
            }
        }
        finally
        {
            if (attributesInitialized)
            {
                ConPtyNative.DeleteProcThreadAttributeList(attributeList);
            }

            Marshal.FreeHGlobal(attributeList);
        }
    }

    /// <summary>
    /// Force UTF-8 (code page 65001) on the pseudoconsole by spawning a silent helper
    /// (<c>parley pty-cpset</c>) attached to the same console. The default OEM/ANSI code
    /// pages corrupt non-ASCII console I/O (e.g. a UTF-8 em dash decoded as CP850 becomes
    /// mojibake for ReadConsoleW-based readers), and SetConsoleOutputCP rejects pseudoconsole
    /// handles from the parent, so the page must be set from inside the console. Code pages
    /// are per-console properties and persist for the agent that starts afterwards.
    /// Best effort: on any failure the session continues with default code page behavior.
    /// </summary>
    private unsafe void ForceUtf8ConsoleCodePages()
    {
        var helperCommand = BuildCpSetHelperCommandLine();
        if (helperCommand is null)
        {
            return;
        }

        nuint attributeSize = 0;
        ConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, (IntPtr)(&attributeSize));
        var attributeList = Marshal.AllocHGlobal(checked((int)attributeSize));
        var helperProcess = IntPtr.Zero;

        try
        {
            if (!ConPtyNative.InitializeProcThreadAttributeList(attributeList, 1, 0, (IntPtr)(&attributeSize)) ||
                !ConPtyNative.UpdateProcThreadAttribute(
                    attributeList, 0, ConPtyNative.ProcThreadAttributePseudoconsole,
                    hPseudoConsole, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                return;
            }

            var startupInfo = stackalloc ConPtyNative.StartInfoExW[1];
            *startupInfo = default;
            (*startupInfo).startInfo.cb = (uint)sizeof(ConPtyNative.StartInfoExW);
            (*startupInfo).startInfo.dwFlags = ConPtyNative.StartfUsestdhandles;
            (*startupInfo).lpAttributeList = attributeList;

            var processInfoBuffer = stackalloc ConPtyNative.ProcessInfo[1];
            if (!ConPtyNative.CreateProcessW(
                    null, helperCommand, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                    WorkingDirectory, (IntPtr)startupInfo, (IntPtr)processInfoBuffer))
            {
                return;
            }

            helperProcess = processInfoBuffer->hProcess;
            if (ConPtyNative.WaitForSingleObject(helperProcess, 3000) == 259u) // WAIT_TIMEOUT
            {
                ConPtyNative.TerminateProcess(helperProcess, 1);
            }
        }
        finally
        {
            if (helperProcess != IntPtr.Zero)
            {
                ConPtyNative.CloseHandle(helperProcess);
            }

            ConPtyNative.DeleteProcThreadAttributeList(attributeList);
            Marshal.FreeHGlobal(attributeList);
        }
    }

    /// <summary>Builds the command line of the silent code-page helper, or null when it cannot run.</summary>
    private static string? BuildCpSetHelperCommandLine()
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            return null;
        }

        // Apphost build (parley.exe): the binary itself carries the verb.
        if (Path.GetFileName(exe).Contains("parley", StringComparison.OrdinalIgnoreCase))
        {
            return $"\"{exe}\" pty-cpset";
        }

        // dotnet-hosted build (tests, `dotnet run`): invoke the CLI assembly explicitly.
        var assembly = Path.Combine(AppContext.BaseDirectory, "Parley.Cli.dll");
        if (!File.Exists(assembly))
        {
            return null;
        }

        return $"\"{exe}\" \"{assembly}\" pty-cpset";
    }

    private void ReadLoop()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            while (true)
            {
                var readOk = ConPtyNative.ReadFile(hOutputRead, buffer, ReadBufferSize, out var bytesRead, IntPtr.Zero);
                if (!readOk)
                {
                    var error = ConPtyNative.GetLastWin32Error();
                    if (error != 109) // ERROR_BROKEN_PIPE is the normal ConPTY EOF.
                    {
                        throw new Win32Exception(error, "Reading ConPTY output failed.");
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
            if (hProcess != IntPtr.Zero)
            {
                ConPtyNative.TerminateProcess(hProcess, 1);
            }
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
            if (ConPtyNative.WaitForSingleObject(hProcess, ConPtyNative.Infinite) != 0 || !ConPtyNative.GetExitCodeProcess(hProcess, out var rawCode))
            {
                throw new Win32Exception(ConPtyNative.GetLastWin32Error(), "Waiting for the ConPTY process failed.");
            }

            ExitCode = unchecked((int)rawCode);
            isRunning = false;
            stoppingCts.Cancel();
            ClosePseudoConsole();
            readerThread.Join();
            ringBuffer.NotifyExited(ExitCode);
            onStateChanged(this);
            if (readError is not null)
            {
                exitedTcs.TrySetException(readError);
            }
            else
            {
                exitedTcs.TrySetResult(ExitCode);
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
        if (bytes.IsEmpty || !isRunning || stoppingToken.IsCancellationRequested)
        {
            return;
        }

        // Queue before dispatching native work so pool scheduling cannot reorder input.
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!isRunning || stoppingToken.IsCancellationRequested || hInputWrite == IntPtr.Zero)
            {
                return;
            }

            var payload = bytes.ToArray();
            await Task.Run(() =>
            {
                if (!ConPtyNative.WriteFile(hInputWrite, payload, (uint)payload.Length, out var written, IntPtr.Zero))
                {
                    var error = ConPtyNative.GetLastWin32Error();
                    if (error is 109 or 232 && (stoppingToken.IsCancellationRequested || cancellationToken.IsCancellationRequested))
                    {
                        return;
                    }

                    throw new Win32Exception(error, "Writing ConPTY input failed.");
                }

                if (written != payload.Length)
                {
                    throw new IOException("ConPTY input was only partially written.");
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
        // Hold one gate across paste + settle + Enter so concurrent injections on this
        // session cannot interleave into a single mangled command line.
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

        lock (lifecycleLock)
        {
            if (hPseudoConsole == IntPtr.Zero)
            {
                return;
            }

            var newSize = new ConPtyNative.Coord { x = checked((short)newColumns), y = checked((short)newRows) };
            var hr = ConPtyNative.ResizePseudoConsole(hPseudoConsole, newSize);
            if (hr != 0)
            {
                throw new InvalidOperationException($"ResizePseudoConsole failed (HRESULT 0x{hr:X8}).");
            }

            Columns = newColumns;
            Rows = newRows;
        }
    }

    public void SendSignal(string signalName)
    {
        ArgumentNullException.ThrowIfNull(signalName);

        switch (signalName.ToUpperInvariant())
        {
            case "SIGINT":
                SendSigIntBounded();
                break;
            case "SIGTERM":
            case "SIGHUP":
                // NIT-PTY-5: keep dispose backgrounded (synchronously awaiting it here would deadlock
                // ClosePseudoConsole, which waits on output drains), but observe the failure instead
                // of silently swallowing it.
                _ = ObserveBackgroundDisposeAsync();
                break;
            default:
                throw new ArgumentException($"Unsupported signal '{signalName}'.", nameof(signalName));
        }
    }

    /// <summary>Delivers SIGINT as an injected Ctrl-C byte with a bounded wait (MIN-PTY-2). A blocked
    /// ConPTY input pipe — which happens when the child stops draining because a subscriber is slow —
    /// must not hang the caller (e.g. the WS control-frame dispatch) indefinitely. The wait is bounded
    /// but NOT escalated to TerminateProcess, which would kill the shell.</summary>
    private void SendSigIntBounded()
    {
        var write = WriteInputAsync(CtrlCByte).AsTask();
        try
        {
            if (!write.Wait(TimeSpan.FromSeconds(SigIntWaitSeconds)))
            {
                throw new TimeoutException("Sending SIGINT timed out: the ConPTY input pipe is blocked.");
            }
        }
        catch (AggregateException aggregate) when (aggregate.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(aggregate.InnerExceptions[0]).Throw();
        }
    }

    /// <summary>Runs a signal-initiated dispose in the background and surfaces failures to stderr
    /// instead of letting them go unobserved (NIT-PTY-5), matching the daemon's existing pattern of
    /// logging pty failures to stderr. Never throws, so the fire-and-forget task stays clean.</summary>
    private async Task ObserveBackgroundDisposeAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            try
            {
                await Console.Error.WriteLineAsync($"pty: background dispose for session '{SessionId}' failed ({exception.Message})").ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort diagnostic; a logging failure must not escape into the background task.
            }
        }
    }

    public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot)
    {
        lock (lifecycleLock)
        {
            if (!outputDisposed)
            {
                // NIT-PTY-4: standardize on `code ?? 0` for a null exit code (mirrors PosixPtySession);
                // throwing here broke late attach when WaitExitLoop faulted before setting ExitCode.
                return ringBuffer.SubscribeOutput(onOutput, code => onExited?.Invoke(code ?? 0), out replaySnapshot);
            }

            // A stream may already hold this session when DELETE removes it from the manager.
            replaySnapshot = [];
            onExited?.Invoke(ExitCode ?? 0);
            return default(CancellationTokenRegistration);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifecycleLock)
        {
            return new(disposeTask ??= Task.Run(DisposeCoreAsync));
        }
    }

    private async Task DisposeCoreAsync()
    {
        await stoppingCts.CancelAsync();
        try
        {
            // ClosePseudoConsole may block until its output is drained. Run off the
            // request thread and leave the reader and pipe handles alive until EOF.
            ClosePseudoConsole();
            if (ConPtyNative.WaitForSingleObject(hProcess, 2000) == ConPtyNative.WaitTimeout && !ConPtyNative.TerminateProcess(hProcess, 1))
            {
                throw new Win32Exception(ConPtyNative.GetLastWin32Error(), "Terminating the ConPTY process failed.");
            }

            await exitedTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            readerThread.Join();
            CleanupHandles();
            lock (lifecycleLock)
            {
                ringBuffer.Dispose();
                outputDisposed = true;
                stoppingCts.Dispose();
            }
        }
    }

    private void ClosePseudoConsole()
    {
        IntPtr handle;
        lock (lifecycleLock)
        {
            handle = hPseudoConsole;
            hPseudoConsole = IntPtr.Zero;
        }

        if (handle != IntPtr.Zero)
        {
            ConPtyNative.ClosePseudoConsole(handle);
        }
    }

    private void ClosePseudoConsolePipeEnds()
    {
        if (hInputRead != IntPtr.Zero) { ConPtyNative.CloseHandle(hInputRead); hInputRead = IntPtr.Zero; }
        if (hOutputWrite != IntPtr.Zero) { ConPtyNative.CloseHandle(hOutputWrite); hOutputWrite = IntPtr.Zero; }
    }

    private void CleanupHandles()
    {
        ClosePseudoConsolePipeEnds();
        // Only called after ClosePseudoConsole has released any blocked native input.
        inputGate.Wait();
        try
        {
            if (hInputWrite != IntPtr.Zero) { ConPtyNative.CloseHandle(hInputWrite); hInputWrite = IntPtr.Zero; }
        }
        finally
        {
            inputGate.Release();
        }
        if (hOutputRead != IntPtr.Zero) { ConPtyNative.CloseHandle(hOutputRead); hOutputRead = IntPtr.Zero; }
        if (hProcess != IntPtr.Zero) { ConPtyNative.CloseHandle(hProcess); hProcess = IntPtr.Zero; }
        if (hThread != IntPtr.Zero) { ConPtyNative.CloseHandle(hThread); hThread = IntPtr.Zero; }
        if (hJob != IntPtr.Zero) { ConPtyNative.CloseHandle(hJob); hJob = IntPtr.Zero; }
    }
}
