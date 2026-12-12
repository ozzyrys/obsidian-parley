using Parley.Core;
using Parley.Core.Models;
using Parley.Server.Runtime;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

/// <summary>
/// Slice 3 (§SEC-4): runtime.lock must provide mutual exclusion even for concurrent daemons
/// inside one process (FileShare.None maps to an exclusive flock on Unix), and
/// CleanupRuntimeInfo must never delete a runtime.json owned by a surviving instance.
/// </summary>
public sealed class ParleyRuntimeLockManagerTests : IDisposable
{
    private readonly string tempRoot;

    public ParleyRuntimeLockManagerTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"parley_lock_it_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup on Windows.
        }
    }

    [Fact]
    public void AcquireLock_HeldExclusively_FailsWithDaemonAlreadyRunning()
    {
        var appDataRoot = Path.Combine(tempRoot, "held");
        Directory.CreateDirectory(appDataRoot);
        var lockPath = Path.Combine(appDataRoot, "runtime.lock");

        // Hold the lock file exclusively, exactly like a second live daemon would.
        using var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        using var manager = new RuntimeLockManager(appDataRoot);
        var conflict = Assert.Throws<ParleyConflictException>(() => manager.AcquireLock());
        Assert.Equal("daemon_already_running", conflict.Code);
    }

    [Fact]
    public void CleanupRuntimeInfo_ForeignRuntimeJson_IsNotDeleted()
    {
        var appDataRoot = Path.Combine(tempRoot, "foreign");
        Directory.CreateDirectory(appDataRoot);
        var runtimeJsonPath = Path.Combine(appDataRoot, "runtime.json");
        var foreignPid = Environment.ProcessId + 1;

        using var manager = new RuntimeLockManager(appDataRoot);
        manager.WriteRuntimeInfo(BuildInfo(Environment.ProcessId, "own-token"));

        // A second daemon replaces the lockfile with its own identity.
        File.WriteAllText(runtimeJsonPath,
            $$"""{"protocol_version":1,"binary_version":"0.0.0-test","pid":{{foreignPid}},"host":"127.0.0.1","port":4310,"token":"foreign-token","started_at_utc":"2026-12-12T00:00:00Z"}""");

        manager.CleanupRuntimeInfo();
        Assert.True(File.Exists(runtimeJsonPath), "Cleanup must not delete a surviving instance's runtime.json.");

        manager.Dispose();
        Assert.True(File.Exists(runtimeJsonPath), "Dispose must not delete a surviving instance's runtime.json.");
    }

    [Fact]
    public void CleanupRuntimeInfo_OwnRuntimeJson_IsDeleted()
    {
        var appDataRoot = Path.Combine(tempRoot, "own");
        Directory.CreateDirectory(appDataRoot);
        var runtimeJsonPath = Path.Combine(appDataRoot, "runtime.json");

        using var manager = new RuntimeLockManager(appDataRoot);
        manager.WriteRuntimeInfo(BuildInfo(Environment.ProcessId, "own-token"));
        Assert.True(File.Exists(runtimeJsonPath));

        manager.CleanupRuntimeInfo();
        Assert.False(File.Exists(runtimeJsonPath));
    }

    private static RuntimeLockInfo BuildInfo(int pid, string token) => new()
    {
        ProtocolVersion = 1,
        BinaryVersion = "0.0.0-test",
        Pid = pid,
        Host = "127.0.0.1",
        Port = 4310,
        Token = token,
        StartedAtUtc = DateTimeOffset.UnixEpoch
    };
}
