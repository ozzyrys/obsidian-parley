using System.Collections.Concurrent;
using Parley.Core.Paths;
using Parley.Core.Services;

namespace Parley.Core.Watching;

public sealed class VaultFileWatcherManager(IParleyWorkspaceService workspaceService) : IDisposable
{
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(150);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly string[] IgnoredSegments = [".git", ".obsidian", ".parley", "node_modules"];

    private readonly ConcurrentDictionary<string, FileSystemWatcher> watchersByVault = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pendingDebounces = new(StringComparer.Ordinal);
    private bool disposed;

    public void EnsureWatching(string vaultId, string canonicalVaultPath)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var existing = watchersByVault.GetValueOrDefault(vaultId);

        if (existing is not null)
        {
            if (string.Equals(existing.Path, canonicalVaultPath, PathComparison))
            {
                return;
            }

            // Vault re-registered in place under the same id with a new path: re-point.
            existing.EnableRaisingEvents = false;
            existing.Dispose();
            watchersByVault.TryRemove(vaultId, out _);
        }

        FileSystemWatcher watcher = new()
        {
            Path = canonicalVaultPath,
            Filter = "*.md",
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        watcher.Changed += HandleFileEvent;
        watcher.Created += HandleFileEvent;
        watcher.EnableRaisingEvents = true;

        if(watchersByVault.TryAdd(vaultId, watcher))
        {
            return;
        }

        // Lost the race to a concurrent registration: drop this one.
        watcher.EnableRaisingEvents = false;
        watcher.Dispose();

        return;

        void HandleFileEvent(object sender, FileSystemEventArgs e) => ScheduleReconcileAsync(vaultId, canonicalVaultPath, e.FullPath);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;

        foreach (var cts in pendingDebounces.Values)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by its own task.
            }
        }

        pendingDebounces.Clear();

        foreach (var watcher in watchersByVault.Values)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }

        watchersByVault.Clear();
    }

    private void ScheduleReconcileAsync(string vaultId, string canonicalVaultPath, string fullPath)
    {
        if (disposed || string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var relative = ToRelativePath(canonicalVaultPath, fullPath);

        if (relative is null || IsIgnored(relative))
        {
            return;
        }

        var key = vaultId + "|" + relative;
        CancellationTokenSource cts;

        lock (pendingDebounces)
        {
            if (pendingDebounces.TryGetValue(key, out var existing))
            {
                try
                {
                    existing.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Superseded twice in quick succession; harmless.
                }
            }

            cts = new();
            pendingDebounces[key] = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebounceInterval, cts.Token).ConfigureAwait(false);
                await workspaceService.ReconcileDiskFileIfTrackedAsync(vaultId, relative, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer file event.
            }
            catch (IOException)
            {
                // Transient file-sharing lock; the next event or an explicit reconcile retries.
            }
            catch (ParleyNotFoundException)
            {
                // Vault unregistered mid-flight.
            }
            finally
            {
                lock(pendingDebounces)
                {
                    pendingDebounces.TryRemove(new(key, cts));
                }

                cts.Dispose();
            }
        }, cts.Token);
    }

    private static string? ToRelativePath(string canonicalVaultPath, string fullPath)
    {
        var normalizedFull = fullPath.Replace('\\', '/');
        var prefix = canonicalVaultPath.TrimEnd('/') + "/";

        if (!normalizedFull.StartsWith(prefix, PathComparison))
        {
            return null;
        }

        try
        {
            return ParleyPaths.NormalizeVaultRelativePath(normalizedFull[prefix.Length..]);
        }
        catch (ParleyValidationException)
        {
            // Unusual filename the vault path rules reject; skip it.
            return null;
        }
    }

    private static bool IsIgnored(string normalizedRelativePath)
    {
        if (normalizedRelativePath.StartsWith(".tmp.", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var segment in normalizedRelativePath.Split('/'))
        {
            foreach (var ignored in IgnoredSegments)
            {
                if (string.Equals(segment, ignored, PathComparison))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
