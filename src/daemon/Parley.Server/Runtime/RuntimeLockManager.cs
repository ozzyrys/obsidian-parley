using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Parley.Core;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;

namespace Parley.Server.Runtime;

public sealed class RuntimeLockManager : IDisposable
{
    private readonly string appDataRoot;
    private readonly string lockFilePath;
    private readonly string runtimeJsonPath;
    private FileStream? lockStream;
    private bool wroteRuntimeJson;
    private bool disposed;

    public RuntimeLockManager(string appDataRoot)
    {
        this.appDataRoot = ParleyPaths.ResolveAppDataRoot(appDataRoot);
        lockFilePath = ParleyPaths.GetRuntimeMutexPath(this.appDataRoot);
        runtimeJsonPath = ParleyPaths.GetRuntimeLockPath(this.appDataRoot);
    }

    public string AppDataRoot => appDataRoot;
    public string RuntimeJsonPath => runtimeJsonPath;
    public RuntimeLockInfo? CurrentInfo { get; private set; }

    public static string GenerateBearerToken()
    {
        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);

        return Base64UrlEncode(randomBytes);
    }

    public void AcquireLock()
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (lockStream is not null)
        {
            return;
        }

        Directory.CreateDirectory(appDataRoot);

        FileStreamOptions options = new()
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            lockStream = new(lockFilePath, options);
        }
        catch (IOException ex)
        {
            throw new ParleyConflictException(
                $"Another parley daemon instance already holds '{lockFilePath}'.",
                "daemon_already_running",
                ex);
        }
    }

    public void WriteRuntimeInfo(RuntimeLockInfo info)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (lockStream is null)
        {
            AcquireLock();
        }

        Directory.CreateDirectory(appDataRoot);
        var tempPath = $"{runtimeJsonPath}.tmp.{Environment.ProcessId}.{IdGenerator.NewUlid()}";

        FileStreamOptions writeOptions = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };

        if (!OperatingSystem.IsWindows())
        {
            writeOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var utf8 = JsonSerializer.SerializeToUtf8Bytes(info, ParleyJsonContext.Default.RuntimeLockInfo);
        using (FileStream fs = new(tempPath, writeOptions))
        {
            fs.Write(utf8);
            RandomAccess.FlushToDisk(fs.SafeFileHandle);
        }

        if (OperatingSystem.IsWindows())
        {
            RestrictToCurrentWindowsUser(tempPath);
        }
        else
        {
            File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tempPath, runtimeJsonPath, overwrite: true);
        CurrentInfo = info;
        wroteRuntimeJson = true;
    }

    public void CleanupRuntimeInfo()
    {
        if (wroteRuntimeJson)
        {
            try
            {
                if (File.Exists(runtimeJsonPath))
                {
                    File.Delete(runtimeJsonPath);
                }
            }
            catch
            {
                // Best-effort cleanup on shutdown.
            }

            wroteRuntimeJson = false;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        CleanupRuntimeInfo();

        if (lockStream is not null)
        {
            try
            {
                lockStream.Dispose();
            }
            catch
            {
                // Ignore lock disposal error during process exit.
            }

            lockStream = null;
        }
    }


    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RestrictToCurrentWindowsUser(string filePath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User;

        if (userSid is null)
        {
            return;
        }

        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(
            userSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(filePath).SetAccessControl(security);
    }
    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
    {
        var base64 = Convert.ToBase64String(bytes);

        return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
