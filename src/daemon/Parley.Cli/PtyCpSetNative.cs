using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parley.Cli;

/// <summary>Console code page APIs used by the internal <c>pty-cpset</c> verb (Windows only).</summary>
[SupportedOSPlatform("windows")]
internal static partial class PtyCpSetNative
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetConsoleCp(uint wCodePage);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetConsoleOutputCp(IntPtr hConsoleOutput, uint wCodePage);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GetStdHandle(int nStdHandle);
}
