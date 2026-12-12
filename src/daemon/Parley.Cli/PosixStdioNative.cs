using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Cli;

/// <summary>
/// POSIX stdio-detach interop used when <c>parley serve</c> runs detached (SEC-6b): reopens
/// <c>/dev/null</c> onto fds 0, 1, 2 so the auto-spawned daemon never holds the spawner's stdio
/// pipes (which would stall clients reading stdout until EOF, and EPIPE/SIGPIPE once the spawner
/// exits). Mirrors <c>Parley.Pty.Unix.PosixPtyNative</c>'s soname resolution.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("osx")]
internal static partial class PosixStdioNative
{
    static PosixStdioNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(PosixStdioNative).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            // open/dup2/close all live in libSystem on Apple platforms.
            return NativeLibrary.Load("libSystem.B.dylib");
        }

        // ELF systems: honour the requested soname first, then fall back so musl/Alpine (which ship
        // neither libc.so.6) still resolves.
        foreach (var candidate in new[] { "libc.so.6", "libc" })
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero; // Let the runtime raise DllNotFoundException.
    }

    [LibraryImport("libc.so.6", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string path, int flags);

    [LibraryImport("libc.so.6", EntryPoint = "dup2", SetLastError = true)]
    public static partial int Dup2(int oldFd, int newFd);

    [LibraryImport("libc.so.6", EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    /// <summary>Reopens <c>/dev/null</c> onto stdin/stdout/stderr (SEC-6b). Returns false only if
    /// <c>/dev/null</c> could not be opened, in which case stdio is left untouched. Best effort.</summary>
    public static bool ReopenStdioToDevNull()
    {
        // O_RDWR is 2 on both Linux and Darwin.
        var nullFd = Open("/dev/null", 2);
        if (nullFd < 0)
        {
            return false;
        }

        try
        {
            for (var fd = 0; fd <= 2; fd++)
            {
                if (fd != nullFd)
                {
                    Dup2(nullFd, fd);
                }
            }
        }
        finally
        {
            // If the inherited stdio was already closed, open() may have returned 0/1/2 — that fd is
            // now stdio, so only close the extra descriptor.
            if (nullFd > 2)
            {
                Close(nullFd);
            }
        }

        return true;
    }
}
