using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Pty.Unix;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
internal static partial class PosixPtyNative
{
    public const int TioCsWinszLinux = 0x5413;
    public const int TioCsWinszOsx = 0x2008776E;
    public const int Sighup = 1;
    public const int Sigterm = 15;
    public const int Sigkill = 9;

    [StructLayout(LayoutKind.Sequential)]
    public struct Winsize
    {
        public ushort row;
        public ushort column;
        public ushort xPixel;
        public ushort yPixel;
    }

    [LibraryImport("libutil.so.1", EntryPoint = "openpty", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int OpenPty(out int masterFd, out int slaveFd, string? name, IntPtr termios, ref Winsize winsize);

    [LibraryImport("libc.so.6", EntryPoint = "ioctl", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Ioctl(int fd, int request, ref Winsize winsize);

    [LibraryImport("libc.so.6", EntryPoint = "fork", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Fork();

    [LibraryImport("libc.so.6", EntryPoint = "dup2", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Dup2(int oldFd, int newFd);

    [LibraryImport("libc.so.6", EntryPoint = "close", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Close(int fd);

    [LibraryImport("libc.so.6", EntryPoint = "execvp", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ExecVp(string file, string[] argv);

    [LibraryImport("libc.so.6", EntryPoint = "_exit", StringMarshalling = StringMarshalling.Utf8)]
    public static partial void Exit(int status);

    [LibraryImport("libc.so.6", EntryPoint = "setsid", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Setsid();

    [LibraryImport("libc.so.6", EntryPoint = "read", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Read(int fd, byte[] buffer, nuint count);

    [LibraryImport("libc.so.6", EntryPoint = "write", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Write(int fd, byte[] buffer, nuint count);

    [LibraryImport("libc.so.6", EntryPoint = "kill", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Kill(int pid, int sig);

    [LibraryImport("libc.so.6", EntryPoint = "waitpid", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int WaitPid(int pid, out int status, int options);

    [LibraryImport("libc.so.6", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Setenv(string name, string value, int overwrite);

    [LibraryImport("libc.so.6", EntryPoint = "chdir", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ChDir(string path);

    public static int TioCsWinsz => OperatingSystem.IsMacOS() ? TioCsWinszOsx : TioCsWinszLinux;
}
