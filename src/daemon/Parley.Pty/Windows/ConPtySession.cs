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

    private readonly string sessionId;
    private readonly string vaultId;
    private readonly string label;
    private readonly string workingDirectory;
    private readonly Action<IPtySession> onStateChanged;
    private readonly PtyRingBuffer ringBuffer;
    private readonly Thread readerThread;
    private readonly TaskCompletionSource<int?> exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stoppingCts = new();
    private readonly CancellationToken stoppingToken;
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private readonly SemaphoreSlim injectionGate = new(1, 1);
    private readonly object lifecycleLock = new();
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

    private int columns;
    private int rows;
    private volatile bool isRunning = true;
    private int? exitCode;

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
        this.sessionId = sessionId;
        this.vaultId = vaultId;
        this.label = label;
        this.workingDirectory = workingDirectory;
        this.onStateChanged = onStateChanged;
        stoppingToken = stoppingCts.Token;
        ringBuffer = new();
        this.columns = columns;
        this.rows = rows;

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

    public string SessionId => sessionId;
    public string VaultId => vaultId;
    public string Label => label;
    public string WorkingDirectory => workingDirectory;
    public int Columns => columns;
    public int Rows => rows;
    public bool IsRunning => isRunning;
    public int? ExitCode => exitCode;
    public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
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

        var size = new ConPtyNative.Coord { x = checked((short)columns), y = checked((short)rows) };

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
                    attributeList, 0, ConPtyNative.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    hPseudoConsole, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new InvalidOperationException($"UpdateProcThreadAttribute failed (error {ConPtyNative.GetLastWin32Error()}).");
            }

            var startupInfo = stackalloc ConPtyNative.StartInfoExW[1];
            *startupInfo = default;
            (*startupInfo).startInfo.cb = (uint)sizeof(ConPtyNative.StartInfoExW);
            // Explicit null standard handles prevent redirected daemon stdio from
            // bypassing ConPTY; console attachment fills them with console handles.
            (*startupInfo).startInfo.dwFlags = ConPtyNative.STARTF_USESTDHANDLES;
            (*startupInfo).lpAttributeList = attributeList;

            var environmentBlock = EnvironmentBuilder.ToWindowsEnvironmentBlock(environment);
            var environmentPtr = Marshal.StringToHGlobalUni(environmentBlock);

            try
            {
                var processInfoBuffer = stackalloc ConPtyNative.ProcessInfo[1];

                if (!ConPtyNative.CreateProcessW(
                        null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                        ConPtyNative.EXTENDED_STARTUPINFO_PRESENT | ConPtyNative.CREATE_UNICODE_ENVIRONMENT | ConPtyNative.CREATE_SUSPENDED, environmentPtr,
                        workingDirectory, (IntPtr)startupInfo, (IntPtr)processInfoBuffer))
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
                (*limits).basicLimitInformation.limitFlags = ConPtyNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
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
                    attributeList, 0, ConPtyNative.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    hPseudoConsole, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                return;
            }

            var startupInfo = stackalloc ConPtyNative.StartInfoExW[1];
            *startupInfo = default;
            (*startupInfo).startInfo.cb = (uint)sizeof(ConPtyNative.StartInfoExW);
            (*startupInfo).startInfo.dwFlags = ConPtyNative.STARTF_USESTDHANDLES;
            (*startupInfo).lpAttributeList = attributeList;

            var processInfoBuffer = stackalloc ConPtyNative.ProcessInfo[1];
            if (!ConPtyNative.CreateProcessW(
                    null, helperCommand, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                    workingDirectory, (IntPtr)startupInfo, (IntPtr)processInfoBuffer))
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
            if (ConPtyNative.WaitForSingleObject(hProcess, ConPtyNative.INFINITE) != 0 || !ConPtyNative.GetExitCodeProcess(hProcess, out var rawCode))
            {
                throw new Win32Exception(ConPtyNative.GetLastWin32Error(), "Waiting for the ConPTY process failed.");
            }

            exitCode = unchecked((int)rawCode);
            isRunning = false;
            stoppingCts.Cancel();
            ClosePseudoConsole();
            readerThread.Join();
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

            columns = newColumns;
            rows = newRows;
        }
    }

    public void SendSignal(string signalName)
    {
        ArgumentNullException.ThrowIfNull(signalName);

        switch (signalName.ToUpperInvariant())
        {
            case "SIGINT":
                WriteInputAsync(CtrlCByte).AsTask().GetAwaiter().GetResult();

                break;
            case "SIGTERM":
            case "SIGHUP":
                _ = DisposeAsync();
                break;
            default:
                throw new ArgumentException($"Unsupported signal '{signalName}'.", nameof(signalName));
        }
    }

    public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot)
    {
        lock (lifecycleLock)
        {
            if (!outputDisposed)
            {
                return ringBuffer.SubscribeOutput(onOutput, code => onExited?.Invoke(code ?? throw new InvalidOperationException("ConPTY exited without an exit code.")), out replaySnapshot);
            }

            // A stream may already hold this session when DELETE removes it from the manager.
            replaySnapshot = [];
            onExited?.Invoke(exitCode ?? throw new InvalidOperationException("ConPTY exited without an exit code."));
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
        stoppingCts.Cancel();
        try
        {
            // ClosePseudoConsole may block until its output is drained. Run off the
            // request thread and leave the reader and pipe handles alive until EOF.
            ClosePseudoConsole();
            if (ConPtyNative.WaitForSingleObject(hProcess, 2000) == ConPtyNative.WAIT_TIMEOUT && !ConPtyNative.TerminateProcess(hProcess, 1))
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
