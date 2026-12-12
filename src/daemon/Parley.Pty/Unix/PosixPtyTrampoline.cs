using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Parley.Pty.Unix;

/// <summary>
/// Pure-C# self-exec trampoline for POSIX PTY child processes.
/// Avoids calling <c>fork()</c> from a multi-threaded .NET process (BUG-16): the parent spawns
/// itself via <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/>
/// (which uses CoreCLR's async-signal-safe native fork/exec shim), and this trampoline immediately
/// creates a new session, attaches the PTY slave as the controlling terminal, replaces stdio,
/// closes inherited descriptors &gt;= 3, and <c>execv</c>s the target program in place.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
public static class PosixPtyTrampoline
{
    public const string CommandFlag = "__pty-exec";

    // O_RDWR is 2 on both Linux and Darwin.
    private const int Ordwr = 2;

    public static void RunIfRequested(string[] args)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return;
        }

        if (args.Length < 4 ||
            !string.Equals(args[0], CommandFlag, StringComparison.Ordinal) ||
            !string.Equals(args[2], "--", StringComparison.Ordinal))
        {
            return;
        }

        ExecuteAndNeverReturn(args[1], args[3..]);
    }

    private static void ExecuteAndNeverReturn(string slavePath, string[] argv)
    {
        if (string.IsNullOrWhiteSpace(slavePath) || argv.Length == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            PosixPtyNative.Exit(127);
        }

        if (PosixPtyNative.Setsid() < 0)
        {
            PosixPtyNative.Exit(127);
        }

        var ttyFd = PosixPtyNative.Open(slavePath, Ordwr);
        if (ttyFd < 0)
        {
            PosixPtyNative.Exit(127);
        }

        // Acquire the slave as the session's controlling terminal (best effort; open() without
        // O_NOCTTY also acquires it on Linux when the process is a session leader without a ctty).
        _ = PosixPtyNative.SetControllingTerminal(ttyFd);

        if (PosixPtyNative.Dup2(ttyFd, 0) < 0 ||
            PosixPtyNative.Dup2(ttyFd, 1) < 0 ||
            PosixPtyNative.Dup2(ttyFd, 2) < 0)
        {
            PosixPtyNative.Exit(127);
        }

        // Minor 3: only close ttyFd if it isn't one of stdio 0/1/2.
        if (ttyFd > 2)
        {
            PosixPtyNative.Close(ttyFd);
        }

        // SEC-2: strip all descriptors >= 3 (including any inherited parent fds and the stdout
        // handshake pipe write-end if duplicated) before exec.
        PosixPtyNative.CloseInheritedDescriptors();

        var resolvedArgv = ResolveArgv(argv);
        var executablePtr = IntPtr.Zero;
        var argvArrayPtr = IntPtr.Zero;
        var stringPointers = new List<IntPtr>(resolvedArgv.Length);

        try
        {
            executablePtr = MarshalUtf8NullTerminated(resolvedArgv[0]);
            foreach (var arg in resolvedArgv)
            {
                stringPointers.Add(MarshalUtf8NullTerminated(arg));
            }

            argvArrayPtr = Marshal.AllocHGlobal((resolvedArgv.Length + 1) * IntPtr.Size);
            for (var i = 0; i < stringPointers.Count; i++)
            {
                Marshal.WriteIntPtr(argvArrayPtr + (i * IntPtr.Size), stringPointers[i]);
            }
            Marshal.WriteIntPtr(argvArrayPtr + (stringPointers.Count * IntPtr.Size), IntPtr.Zero);

            PosixPtyNative.ExecV(executablePtr, argvArrayPtr);
        }
        finally
        {
            // BUG A: free all unmanaged allocations on execv failure before exiting.
            if (argvArrayPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(argvArrayPtr);
            }
            foreach (var ptr in stringPointers)
            {
                if (ptr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
            if (executablePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(executablePtr);
            }

            PosixPtyNative.Exit(127);
        }
    }

    private static string[] ResolveArgv(string[] argv)
    {
        var program = argv[0];
        if (program.Contains('/') || Path.IsPathRooted(program))
        {
            return argv;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return argv;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, program);
            if (File.Exists(candidate) && IsUnixExecutable(candidate))
            {
                var resolved = (string[])argv.Clone();
                resolved[0] = candidate;
                return resolved;
            }
        }

        return argv;
    }

    private static bool IsUnixExecutable(string path)
    {
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private static IntPtr MarshalUtf8NullTerminated(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var pointer = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        Marshal.WriteByte(pointer, bytes.Length, 0);
        return pointer;
    }
}
