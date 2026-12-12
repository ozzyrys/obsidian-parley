using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Pty.Unix;

/// <summary>
/// Native interop for POSIX pseudo-terminals. A single RID-agnostic managed surface is kept
/// (the assembly compiles for any RID); the per-platform native library is chosen at runtime by
/// the <see cref="NativeLibrary.SetDllImportResolver"/> registered in the static constructor
/// (BUG-07): <c>libSystem.B.dylib</c>/<c>libutil.dylib</c> on Apple, <c>libutil.so.1</c> →
/// <c>libc.so.6</c> → <c>libc</c> on ELF systems (the fallback chain also covers musl/Alpine,
/// which ship neither <c>libutil.so.1</c> nor <c>libc.so.6</c>).
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
internal static partial class PosixPtyNative
{
    // ioctl request codes. TIOCSWINSZ *sets* the window size; the previous 0x5413 was
    // TIOCGWINSZ (get), which made every Linux resize a silent no-op (BUG-05). The macOS value
    // is _IOW('t', 103, struct winsize) = IOC_IN | (8 << 16) | ('t' << 8) | 103 (BUG-06).
    // Bit 31 is set on macOS, so the request must be an unsigned (nuint) type or it
    // sign-extends to 0xFFFFFFFF80087467 on 64-bit Darwin and the tty layer returns ENOTTY.
    public const nuint TioCsWinszLinux = (nuint)0x5414;
    public const nuint TioCsWinszOsx = (nuint)0x80087467;
    public const nuint TioCgWinszLinux = (nuint)0x5413;

    // FIOCLEX sets the close-on-exec flag. Linux 0x5451; macOS _IO('f', 1) = 0x20000000 | ('f' << 8) | 1.
    public const nuint FioclexLinux = (nuint)0x5451;
    public const nuint FioclexOsx = (nuint)0x20006601;

    // TIOCSCTTY acquires the slave PTY as the calling session's controlling terminal.
    // Linux takes int arg 0; macOS _IO('t', 97) = 0x20007461 takes no argument.
    public const nuint TioCScttyLinux = (nuint)0x540E;
    public const nuint TioCScttyOsx = (nuint)0x20007461;

    public const int Sighup = 1;
    public const int Sigint = 2;
    public const int Sigterm = 15;
    public const int Sigkill = 9;

    // O_NONBLOCK for fcntl(F_SETFL). Linux 0x800; macOS/BSD 0x4.
    public const int OnbNonblockLinux = 0x800;
    public const int OnbNonblockOsx = 0x4;

    // fcntl commands.
    public const int FGetFl = 3;
    public const int FSetFl = 4;

    // poll() event flags (identical on Linux and BSD/macOS).
    public const short PollIn = 0x001;
    public const short PollErr = 0x008;
    public const short PollHup = 0x010;
    public const short PollNval = 0x020;

    // errno values used by the read/poll loops.
    public const int ErrnoIntr = 4;
    public const int ErrnoBadf = 9;
    public const int ErrnoAgainLinux = 11;
    public const int ErrnoAgainOsx = 35;
    public const int ErrnoIo = 5; // Linux reports PTY EOF as EIO.

    [StructLayout(LayoutKind.Sequential)]
    public struct Winsize
    {
        public ushort row;
        public ushort column;
        public ushort xPixel;
        public ushort yPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    static PosixPtyNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(PosixPtyNative).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            // Apple platforms: openpty lives in libutil; every other symbol we import
            // (ioctl, fork, execve, poll, read/write, …) lives in libSystem.
            var appleLibrary = libraryName.Contains("util", StringComparison.Ordinal) ? "libutil.dylib" : "libSystem.B.dylib";
            return NativeLibrary.Load(appleLibrary);
        }

        // ELF systems: honour the requested soname first, then fall back so musl/Alpine (which ship
        // neither libutil.so.1 nor libc.so.6) still resolves. openpty is in libutil on glibc and in
        // libc on musl; every other symbol we import is in libc.
        string[] candidates = libraryName.Contains("util", StringComparison.Ordinal)
            ? ["libutil.so.1", "libc.so.6", "libc"]
            : ["libc.so.6", "libc"];

        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero; // Let the runtime raise DllNotFoundException.
    }

    [LibraryImport("libutil.so.1", EntryPoint = "openpty", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int OpenPty(out int masterFd, out int slaveFd, string? name, IntPtr termios, ref Winsize winsize);

    /// <summary>ioctl with a winsize argument. Correct on Linux and macOS x64; macOS arm64 needs <see cref="IoctlArm64"/>.</summary>
    [LibraryImport("libc.so.6", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int Ioctl(int fd, nuint request, ref Winsize winsize);

    /// <summary>
    /// ioctl for Darwin/FreeBSD on arm64. <c>ioctl(int, unsigned long, ...)</c> is C variadic and the
    /// Apple arm64 ABI passes variadic arguments on the stack, so a 3-arg import would place the
    /// winsize pointer in x2 while libSystem's <c>va_arg</c> reads the stack (EFAULT/SIGSEGV). The six
    /// placeholder arguments fill x2–x7 so the winsize pointer lands in the first stack slot
    /// (same workaround as Terminal.Gui's ioctl_arm64; see dotnet/runtime#48796).
    /// </summary>
    [LibraryImport("libc.so.6", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int IoctlArm64(int fd, nuint request, nint r3, nint r4, nint r5, nint r6, nint r7, nint r8, ref Winsize winsize);

    /// <summary>ioctl with no variadic argument (e.g. FIOCLEX). Safe on every platform: the request
    /// is the second named argument and no <c>va_arg</c> read occurs, so the arm64 stack quirk does not apply.</summary>
    [LibraryImport("libc.so.6", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int IoctlNoArg(int fd, nuint request);

    [LibraryImport("libc.so.6", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlInt(int fd, nuint request, int arg);

    [LibraryImport("libc.so.6", EntryPoint = "ptsname", SetLastError = true)]
    private static partial IntPtr PtsNameNative(int fd);

    [LibraryImport("libc.so.6", EntryPoint = "fork", SetLastError = true)]
    public static partial int Fork();

    [LibraryImport("libc.so.6", EntryPoint = "dup2", SetLastError = true)]
    public static partial int Dup2(int oldFd, int newFd);

    [LibraryImport("libc.so.6", EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport("libc.so.6", EntryPoint = "_exit")]
    public static partial void Exit(int status);

    [LibraryImport("libc.so.6", EntryPoint = "setsid")]
    public static partial int Setsid();

    /// <summary>execv with pre-marshaled unmanaged pointers.</summary>
    [LibraryImport("libc.so.6", EntryPoint = "execv", SetLastError = true)]
    public static partial int ExecV(IntPtr file, IntPtr argv);

    /// <summary>execve with pre-marshaled unmanaged pointers (SEC-5). The forked child must call only
    /// this raw-pointer form — no PATH search, no managed marshaling — so nothing allocates between
    /// fork() and exec().</summary>
    [LibraryImport("libc.so.6", EntryPoint = "execve", SetLastError = true)]
    public static partial int ExecVe(IntPtr file, IntPtr argv, IntPtr envp);

    /// <summary>chdir(const char *) for the forked child (SEC-5 raw-pointer form).</summary>
    [LibraryImport("libc.so.6", EntryPoint = "chdir", SetLastError = true)]
    public static partial int ChDirPtr(IntPtr path);

    [LibraryImport("libc.so.6", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string path, int flags);

    [LibraryImport("libc.so.6", EntryPoint = "read", SetLastError = true)]
    public static partial nint Read(int fd, byte[] buffer, nuint count);

    [LibraryImport("libc.so.6", EntryPoint = "write", SetLastError = true)]
    public static partial nint Write(int fd, byte[] buffer, nuint count);

    [LibraryImport("libc.so.6", EntryPoint = "kill", SetLastError = true)]
    public static partial int Kill(int pid, int sig);

    [LibraryImport("libc.so.6", EntryPoint = "waitpid", SetLastError = true)]
    public static partial int WaitPid(int pid, out int status, int options);

    [LibraryImport("libc.so.6", EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll([In] PollFd[] pollfds, nuint nfds, int timeoutMilliseconds);

    [LibraryImport("libc.so.6", EntryPoint = "pipe", SetLastError = true)]
    public static partial int Pipe([Out] int[] pipeFd);

    [LibraryImport("libc.so.6", EntryPoint = "fcntl", SetLastError = true)]
    public static partial int Fcntl(int fd, int command, int arg);

    /// <summary>close_range(first, last, flags) — Linux glibc 2.34+ / kernel 5.9+. Only call when
    /// <see cref="CloseRangeAvailable"/>; absent on macOS and older kernels.</summary>
    [LibraryImport("libc.so.6", EntryPoint = "close_range", SetLastError = true)]
    public static partial int CloseRange(uint first, uint last, uint flags);

    [LibraryImport("libc.so.6", EntryPoint = "getdtablesize")]
    public static partial int GetDTableSize();

    /// <summary>True when the platform exposes close_range(2) (resolved once in the parent so the
    /// forked child never has to catch a missing-entry-point exception).</summary>
    public static readonly bool CloseRangeAvailable = ResolveCloseRangeAvailability();

    private static bool ResolveCloseRangeAvailability()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        foreach (var candidate in new[] { "libc.so.6", "libc" })
        {
            if (NativeLibrary.TryLoad(candidate, out var handle) && NativeLibrary.TryGetExport(handle, "close_range", out _))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly Lock PtsNameLock = new();

    /// <summary>Returns the slave PTY device path (e.g. <c>/dev/pts/4</c> or <c>/dev/ttys004</c>)
    /// for <paramref name="masterFd"/>. Guarded by a lock because <c>ptsname</c> uses a static buffer.</summary>
    public static string GetPtsName(int masterFd)
    {
        lock (PtsNameLock)
        {
            var ptr = PtsNameNative(masterFd);
            if (ptr == IntPtr.Zero)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "ptsname failed.");
            }

            var name = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException("ptsname returned an empty slave TTY path.");
            }

            return name;
        }
    }

    /// <summary>Sets <paramref name="fd"/> as the calling session's controlling terminal (TIOCSCTTY).</summary>
    public static int SetControllingTerminal(int fd)
    {
        if (OperatingSystem.IsMacOS())
        {
            return IoctlNoArg(fd, TioCScttyOsx);
        }

        return IoctlInt(fd, TioCScttyLinux, 0);
    }

    public static nuint TioCsWinsz => OperatingSystem.IsMacOS() ? TioCsWinszOsx : TioCsWinszLinux;

    private static bool IsOsxArm64 => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>Sets the PTY window size (TIOCSWINSZ), applying the osx-arm64 variadic stack-arg
    /// padding where required (BUG-05/BUG-06).</summary>
    public static int SetWindowSize(int fd, ref Winsize winsize)
    {
        var request = TioCsWinsz;

        if (IsOsxArm64)
        {
            return IoctlArm64(fd, request, 0, 0, 0, 0, 0, 0, ref winsize);
        }

        return Ioctl(fd, request, ref winsize);
    }

    /// <summary>Marks <paramref name="fd"/> close-on-exec (FIOCLEX) so a future fork+exec child cannot
    /// inherit it (SEC-2 defense in depth; the child's fd sweep is the primary guard). Best effort.</summary>
    public static int SetCloseOnExec(int fd)
    {
        var request = OperatingSystem.IsMacOS() ? FioclexOsx : FioclexLinux;
        return IoctlNoArg(fd, request);
    }

    /// <summary>Sets O_NONBLOCK on <paramref name="fd"/> so the poll-based reader never blocks on a
    /// read (BUG-08). Skipped on osx-arm64, where fcntl's variadic third argument would be read from
    /// the stack by the register-form import; the poll + self-pipe + stop-flag reader is bounded there
    /// regardless. Best effort.</summary>
    public static void SetNonBlocking(int fd)
    {
        if (IsOsxArm64)
        {
            return;
        }

        var nonBlocking = OperatingSystem.IsMacOS() ? OnbNonblockOsx : OnbNonblockLinux;
        var flags = Fcntl(fd, FGetFl, 0);
        if (flags >= 0)
        {
            Fcntl(fd, FSetFl, flags | nonBlocking);
        }
    }

    /// <summary>Closes every inherited descriptor &gt;= 3 in the forked child before exec (SEC-2).
    /// Uses close_range(3, ~0U, 0) on Linux when available, falling back to a getdtablesize sweep;
    /// macOS always uses the sweep. Only raw syscalls — safe to call between fork() and exec().</summary>
    public static void CloseInheritedDescriptors()
    {
        if (OperatingSystem.IsLinux() && CloseRangeAvailable && CloseRange(3, uint.MaxValue, 0) == 0)
        {
            return;
        }

        var maxFd = GetDTableSize();
        for (var fd = 3; fd < maxFd; fd++)
        {
            // EBADF on already-closed descriptors is expected and harmless.
            Close(fd);
        }
    }
}