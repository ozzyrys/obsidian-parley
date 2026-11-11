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
    private readonly string _appDataRoot;
    private readonly string _lockFilePath;
    private readonly string _runtimeJsonPath;
    private FileStream? _lockStream;
    private bool _wroteRuntimeJson;
    private bool _disposed;

    public RuntimeLockManager(string appDataRoot)
    {
        _appDataRoot = ParleyPaths.ResolveAppDataRoot(appDataRoot);
        _lockFilePath = ParleyPaths.GetRuntimeMutexPath(_appDataRoot);
        _runtimeJsonPath = ParleyPaths.GetRuntimeLockPath(_appDataRoot);
    }

    public string AppDataRoot => _appDataRoot;
    public string RuntimeJsonPath => _runtimeJsonPath;
    public RuntimeLockInfo? CurrentInfo { get; private set; }

    public static string GenerateBearerToken()
    {
        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);
        return Base64UrlEncode(randomBytes);
    }

    public void AcquireLock()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lockStream is not null)
        {
            return;
        }

        Directory.CreateDirectory(_appDataRoot);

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
            _lockStream = new FileStream(_lockFilePath, options);
        }
        catch (IOException ex)
        {
            throw new ParleyConflictException(
                $"Another parley daemon instance already holds '{_lockFilePath}'.",
                "daemon_already_running",
                ex);
        }
    }

    public void WriteRuntimeInfo(RuntimeLockInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lockStream is null)
        {
            AcquireLock();
        }

        Directory.CreateDirectory(_appDataRoot);
        string tempPath = $"{_runtimeJsonPath}.tmp.{Environment.ProcessId}.{IdGenerator.NewUlid()}";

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

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(info, ParleyJsonContext.Default.RuntimeLockInfo);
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

        File.Move(tempPath, _runtimeJsonPath, overwrite: true);
        CurrentInfo = info;
        _wroteRuntimeJson = true;
    }

    public void CleanupRuntimeInfo()
    {
        if (_wroteRuntimeJson)
        {
            try
            {
                if (File.Exists(_runtimeJsonPath))
                {
                    File.Delete(_runtimeJsonPath);
                }
            }
            catch
            {
                // Best-effort cleanup on shutdown.
            }

            _wroteRuntimeJson = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CleanupRuntimeInfo();

        if (_lockStream is not null)
        {
            try
            {
                _lockStream.Dispose();
            }
            catch
            {
                // Ignore lock disposal error during process exit.
            }

            _lockStream = null;
        }
    }


    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RestrictToCurrentWindowsUser(string filePath)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? userSid = identity.User;
        if (userSid is null)
        {
            return;
        }

        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            userSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(filePath).SetAccessControl(security);
    }
    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
    {
        string base64 = Convert.ToBase64String(bytes);
        return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
