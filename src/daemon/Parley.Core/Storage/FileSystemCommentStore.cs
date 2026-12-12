using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;

namespace Parley.Core.Storage;

public interface ICommentStore
{
    Task<VaultRegistryDocument> ReadVaultRegistryAsync(CancellationToken cancellationToken = default);
    Task WriteVaultRegistryAsync(VaultRegistryDocument document, CancellationToken cancellationToken = default);
    Task<TResult> UpdateVaultRegistryAsync<TResult>(Func<VaultRegistryDocument, (VaultRegistryDocument Updated, TResult Result)> mutator, CancellationToken cancellationToken = default);
    Task<FileThreadsDocument?> ReadFileThreadsAsync(VaultRegistrationEntry vault, string normalizedRelativePath, CancellationToken cancellationToken = default);
    Task WriteFileThreadsAsync(VaultRegistrationEntry vault, string normalizedRelativePath, FileThreadsDocument document, CancellationToken cancellationToken = default);
    Task DeleteFileThreadsAsync(VaultRegistrationEntry vault, string normalizedRelativePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FileThreadsDocument>> ReadAllVaultDocumentsAsync(VaultRegistrationEntry vault, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<(string OldFilePath, string NewFilePath)>> RenamePathAsync(VaultRegistrationEntry vault, string normalizedOldPath, string normalizedNewPath, CancellationToken cancellationToken = default);
    Task WriteBatchManifestAsync(string vaultId, ReviewBatchManifest manifest, CancellationToken cancellationToken = default);
    Task<ReviewBatchManifest?> ReadBatchManifestAsync(string vaultId, string batchId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReviewBatchManifest>> ReadAllBatchManifestsAsync(string vaultId, CancellationToken cancellationToken = default);
    Task<SemaphoreSlim> AcquireFileGateAsync(VaultRegistrationEntry vault, string normalizedRelativePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SemaphoreSlim>> AcquireFileGatesAsync(VaultRegistrationEntry vault, IReadOnlyCollection<string> normalizedRelativePaths, CancellationToken cancellationToken = default);
    void CleanStaleTempFiles(TimeSpan? maxAge = null, string? extraRoot = null);
}

public sealed class FileSystemCommentStore : ICommentStore
{
    private const string SidecarSuffix = ".threads.json";
    private static readonly TimeSpan DefaultStaleTempMaxAge = TimeSpan.FromMinutes(5);
    private static readonly StringComparer PathKeyComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly string appDataRoot;
    private readonly SemaphoreSlim registryGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> fileGates = new(PathKeyComparer);

    public FileSystemCommentStore(string? appDataRoot = null, bool cleanStaleTempFilesOnInit = true)
    {
        this.appDataRoot = ParleyPaths.ResolveAppDataRoot(appDataRoot);

        if (cleanStaleTempFilesOnInit)
        {
            CleanStaleTempFiles();
        }
    }

    public async Task<VaultRegistryDocument> ReadVaultRegistryAsync(CancellationToken cancellationToken = default)
    {
        var path = ParleyPaths.GetVaultRegistryPath(appDataRoot);
        await registryGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (!File.Exists(path))
            {
                return new() { Vaults = [] };
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.VaultRegistryDocument);
            return parsed ?? new VaultRegistryDocument { Vaults = [] };
        }
        finally
        {
            registryGate.Release();
        }
    }

    public async Task WriteVaultRegistryAsync(VaultRegistryDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var path = ParleyPaths.GetVaultRegistryPath(appDataRoot);

        await registryGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await AtomicWriteJsonAsync(path, document, ParleyJsonContext.Default.VaultRegistryDocument, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            registryGate.Release();
        }
    }

    public async Task<TResult> UpdateVaultRegistryAsync<TResult>(Func<VaultRegistryDocument, (VaultRegistryDocument Updated, TResult Result)> mutator, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        var path = ParleyPaths.GetVaultRegistryPath(appDataRoot);

        await registryGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            VaultRegistryDocument current;

            if (!File.Exists(path))
            {
                current = new() { Vaults = [] };
            }
            else
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                current = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.VaultRegistryDocument)
                    ?? new VaultRegistryDocument { Vaults = [] };
            }

            var (updated, result) = mutator(current);
            await AtomicWriteJsonAsync(path, updated, ParleyJsonContext.Default.VaultRegistryDocument, cancellationToken).ConfigureAwait(false);

            return result;
        }
        finally
        {
            registryGate.Release();
        }
    }

    public async Task<SemaphoreSlim> AcquireFileGateAsync(VaultRegistrationEntry vault, string normalizedRelativePath, CancellationToken cancellationToken = default)
    {
        var sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);
        var gate = fileGates.GetOrAdd(sidecarPath, static _ => new(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        return gate;
    }

    /// <summary>
    /// Acquires the per-file gates for all given relative paths in deterministic
    /// <see cref="PathKeyComparer"/> order (the same order <see cref="RelocateSingleSidecarAsync"/>
    /// uses), so concurrent multi-file operations cannot deadlock against each other.
    /// Paths resolving to the same sidecar acquire that gate only once. On failure any
    /// already-acquired gates are released before rethrowing.
    /// </summary>
    public async Task<IReadOnlyList<SemaphoreSlim>> AcquireFileGatesAsync(VaultRegistrationEntry vault, IReadOnlyCollection<string> normalizedRelativePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedRelativePaths);

        // Dedupe by resolved sidecar path: case-variant relative paths can map to the
        // same gate key on Windows, and SemaphoreSlim(1,1) is not reentrant.
        var sidecarPaths = new Dictionary<string, byte>(PathKeyComparer);

        foreach (var relativePath in normalizedRelativePaths)
        {
            sidecarPaths[ResolveSidecarPath(vault, relativePath)] = 0;
        }

        var orderedPaths = sidecarPaths.Keys.OrderBy(static key => key, PathKeyComparer).ToList();
        var acquired = new List<SemaphoreSlim>(orderedPaths.Count);

        try
        {
            foreach (var sidecarPath in orderedPaths)
            {
                var gate = fileGates.GetOrAdd(sidecarPath, static _ => new(1, 1));
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired.Add(gate);
            }
        }
        catch
        {
            foreach (var gate in acquired)
            {
                gate.Release();
            }

            throw;
        }

        return acquired;
    }

    public async Task<FileThreadsDocument?> ReadFileThreadsAsync(VaultRegistrationEntry vault, string normalizedRelativePath, CancellationToken cancellationToken = default)
    {
        var sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);

        if (!File.Exists(sidecarPath))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(sidecarPath, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.FileThreadsDocument);
    }

    public async Task WriteFileThreadsAsync(VaultRegistrationEntry vault, string normalizedRelativePath, FileThreadsDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);
        await AtomicWriteJsonAsync(sidecarPath, document, ParleyJsonContext.Default.FileThreadsDocument, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteFileThreadsAsync(VaultRegistrationEntry vault, string normalizedRelativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);

        if (File.Exists(sidecarPath))
        {
            File.Delete(sidecarPath);
        }

        // The sidecar is gone: evict its gate so fileGates tracks only live paths.
        // All callers hold this gate while deleting (ParleyWorkspaceService's delete
        // paths), so eviction happens under a held gate: threads already queued on the
        // old gate wake to a missing sidecar and fail cleanly, and a later GetOrAdd
        // creates a fresh gate. The evicted semaphore is intentionally not disposed —
        // queued waiters may still reference it, and an unreferenced SemaphoreSlim(1,1)
        // holds no kernel handle (its AvailableWaitHandle is never touched).
        fileGates.TryRemove(sidecarPath, out _);

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<FileThreadsDocument>> ReadAllVaultDocumentsAsync(VaultRegistrationEntry vault, CancellationToken cancellationToken = default)
    {
        var rootDir = ResolveThreadsRootDirectory(vault);

        if (!Directory.Exists(rootDir))
        {
            return [];
        }

        var documents = new List<FileThreadsDocument>();

        foreach (var file in Directory.EnumerateFiles(rootDir, "*" + SidecarSuffix, SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (vault.StorageMode == StorageMode.AdjacentSidecar && IsIgnoredVaultSubpath(rootDir, file))
            {
                continue;
            }

            var gate = fileGates.GetOrAdd(Path.GetFullPath(file), static _ => new(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
                var doc = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.FileThreadsDocument);

                if (doc is not null)
                {
                    documents.Add(doc);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Corrupt (JsonException) or locked/unreadable (IOException) sidecar: skip
                // it so one bad file cannot wedge vault-wide listing and thread lookups
                // (mirrors ReadAllBatchManifestsAsync). Parley.Core has no logger; the
                // daemon's exit hook logs the failures it observes on stderr.
            }
            finally
            {
                gate.Release();
            }
        }

        documents.Sort(static (a, b) => string.CompareOrdinal(a.FilePath, b.FilePath));

        return documents;
    }

    public async Task<IReadOnlyList<(string OldFilePath, string NewFilePath)>> RenamePathAsync(VaultRegistrationEntry vault, string normalizedOldPath, string normalizedNewPath, CancellationToken cancellationToken = default)
    {
        var relocated = new List<(string OldFilePath, string NewFilePath)>();

        if (string.Equals(normalizedOldPath, normalizedNewPath, StringComparison.Ordinal))
        {
            return relocated;
        }

        // Case 1: Exact file sidecar exists
        var oldSidecar = ResolveSidecarPath(vault, normalizedOldPath);

        if (File.Exists(oldSidecar))
        {
            await RelocateSingleSidecarAsync(vault, normalizedOldPath, normalizedNewPath, cancellationToken).ConfigureAwait(false);
            relocated.Add((normalizedOldPath, normalizedNewPath));
        }

        // Case 2: Directory/prefix rename — relocate any sidecars whose FilePath starts with oldPath + "/"
        var threadsRoot = ResolveThreadsRootDirectory(vault);

        if (!Directory.Exists(threadsRoot))
        {
            return relocated;
        }

        var oldPrefix = normalizedOldPath + "/";
        var existingDocs = await ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);

        foreach (var doc in existingDocs)
        {
            if(!doc.FilePath.StartsWith(oldPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var suffix = doc.FilePath[oldPrefix.Length..];
            var mappedNew = ParleyPaths.NormalizeVaultRelativePath(string.Concat(normalizedNewPath, "/", suffix));
            await RelocateSingleSidecarAsync(vault, doc.FilePath, mappedNew, cancellationToken).ConfigureAwait(false);
            relocated.Add((doc.FilePath, mappedNew));
        }

        return relocated;
    }

    public async Task WriteBatchManifestAsync(string vaultId, ReviewBatchManifest manifest, CancellationToken cancellationToken = default)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));
        ParleyPaths.ValidateIdentifier(manifest.BatchId, nameof(manifest.BatchId));

        var batchPath = Path.Combine(ParleyPaths.GetBatchesDirectory(vaultId, appDataRoot), manifest.BatchId + ".json");
        await AtomicWriteJsonAsync(batchPath, manifest, ParleyJsonContext.Default.ReviewBatchManifest, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReviewBatchManifest?> ReadBatchManifestAsync(string vaultId, string batchId, CancellationToken cancellationToken = default)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));
        ParleyPaths.ValidateIdentifier(batchId, nameof(batchId));

        var batchPath = Path.Combine(ParleyPaths.GetBatchesDirectory(vaultId, appDataRoot), batchId + ".json");

        if (!File.Exists(batchPath))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(batchPath, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.ReviewBatchManifest);
    }

    public async Task<IReadOnlyList<ReviewBatchManifest>> ReadAllBatchManifestsAsync(string vaultId, CancellationToken cancellationToken = default)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));

        var batchesDir = ParleyPaths.GetBatchesDirectory(vaultId, appDataRoot);

        if (!Directory.Exists(batchesDir))
        {
            return [];
        }

        var manifests = new List<ReviewBatchManifest>();

        foreach (var batchPath in Directory.EnumerateFiles(batchesDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var bytes = await File.ReadAllBytesAsync(batchPath, cancellationToken).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.ReviewBatchManifest);

                if (manifest is not null)
                {
                    manifests.Add(manifest);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Corrupt or unreadable manifest: skip it so one bad file cannot wedge
                // session-exit cleanup. Parley.Core has no logger; the daemon's exit hook
                // logs the failures it observes on stderr.
            }
        }

        return manifests;
    }

    public void CleanStaleTempFiles(TimeSpan? maxAge = null, string? extraRoot = null)
    {
        var threshold = maxAge ?? DefaultStaleTempMaxAge;
        var cutoffUtc = DateTime.UtcNow - threshold;

        if (Directory.Exists(appDataRoot))
        {
            CleanTempFilesUnderDirectory(appDataRoot, cutoffUtc);
        }

        // Vault-local storage modes keep sidecars (and their temp files) inside the vault.
        // The extraRoot may be the vault root itself (AdjacentSidecar), so this walk is
        // restricted to Parley's own sidecar temp naming and skips ignored vault subpaths;
        // it must never delete user files that happen to contain ".tmp." in their name.
        if (!string.IsNullOrWhiteSpace(extraRoot) && Directory.Exists(extraRoot))
        {
            CleanParleyTempFilesUnderDirectory(extraRoot, cutoffUtc);
        }
    }

    public string ResolveThreadsRootDirectory(VaultRegistrationEntry vault)
    {
        var rawRoot = vault.StorageMode switch
        {
            StorageMode.ExternalAppData => Path.Combine(ParleyPaths.GetVaultDataDirectory(vault.VaultId, appDataRoot), "threads"),
            StorageMode.VaultHiddenFolder => Path.Combine(ParleyPaths.NormalizeCanonicalDirectoryPath(vault.CanonicalPath), ".parley", "threads"),
            StorageMode.AdjacentSidecar => ParleyPaths.NormalizeCanonicalDirectoryPath(vault.CanonicalPath),
            _ => throw new ParleyValidationException($"Unsupported storage mode '{vault.StorageMode}'.", "invalid_storage_mode")
        };

        return ParleyPaths.NormalizeCanonicalDirectoryPath(rawRoot);
    }

    public static async Task AtomicWriteBytesAsync(string targetPath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullTarget);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{fullTarget}.tmp.{Environment.ProcessId}.{IdGenerator.NewUlid()}";
        try
        {
            using (var handle = File.OpenHandle(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous))
            {
                await RandomAccess.WriteAsync(handle, content, 0, cancellationToken).ConfigureAwait(false);
                RandomAccess.FlushToDisk(handle);
            }

            File.Move(tempPath, fullTarget, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);

            throw;
        }
    }

    public static Task AtomicWriteTextAsync(string targetPath, string content, CancellationToken cancellationToken = default)
    {
        var utf8NoBom = Encoding.UTF8.GetBytes(content);

        return AtomicWriteBytesAsync(targetPath, utf8NoBom, cancellationToken);
    }

    private static Task AtomicWriteJsonAsync<T>(string targetPath, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var utf8Json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

        return AtomicWriteBytesAsync(targetPath, utf8Json, cancellationToken);
    }

    private static bool IsIgnoredVaultSubpath(string vaultRoot, string candidateFile)
    {
        var rel = Path.GetRelativePath(vaultRoot, candidateFile).Replace('\\', '/');

        return rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".obsidian/", StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanTempFilesUnderDirectory(string rootDir, DateTime cutoffUtc)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir, "*.tmp.*", SearchOption.AllDirectories))
            {
                try
                {
                    var lastWriteUtc = File.GetLastWriteTimeUtc(file);

                    if (lastWriteUtc <= cutoffUtc)
                    {
                        File.Delete(file);
                    }
                }
                catch (IOException)
                {
                    // Ignore locked active temp file
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Deletes only Parley's own sidecar temp files (<c>&lt;name&gt;.threads.json.tmp.&lt;pid&gt;.&lt;ulid&gt;</c>)
    /// under a vault-tree root, skipping ignored vault subpaths (.git, .obsidian,
    /// node_modules). Must never touch user files that merely contain ".tmp." in their
    /// name: the extraRoot may be the vault root itself (AdjacentSidecar mode).
    /// </summary>
    private static void CleanParleyTempFilesUnderDirectory(string rootDir, DateTime cutoffUtc)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (!IsIgnoredVaultDirectory(rootDir, sub))
                    {
                        stack.Push(sub);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.threads.json.tmp.*", SearchOption.TopDirectoryOnly))
                {
                    if (!IsParleySidecarTempFileName(Path.GetFileName(file)))
                    {
                        continue;
                    }

                    try
                    {
                        var lastWriteUtc = File.GetLastWriteTimeUtc(file);

                        if (lastWriteUtc <= cutoffUtc)
                        {
                            File.Delete(file);
                        }
                    }
                    catch (IOException)
                    {
                        // Ignore locked active temp file
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// True when <paramref name="fileName"/> matches the exact temp shape produced by
    /// <see cref="AtomicWriteBytesAsync"/> for a sidecar target:
    /// <c>&lt;name&gt;.threads.json.tmp.&lt;pid&gt;.&lt;26-char ULID&gt;</c>.
    /// </summary>
    private static bool IsParleySidecarTempFileName(string fileName)
    {
        const string Marker = ".threads.json.tmp.";
        const string UlidAlphabet = "0123456789abcdefghjkmnpqrstvwxyz";

        var markerIndex = fileName.LastIndexOf(Marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return false;
        }

        var tail = fileName[(markerIndex + Marker.Length)..];
        var separatorIndex = tail.IndexOf('.');
        if (separatorIndex <= 0 || separatorIndex != tail.Length - 27)
        {
            return false;
        }

        for (var i = 0; i < separatorIndex; i++)
        {
            if (!char.IsAsciiDigit(tail[i]))
            {
                return false;
            }
        }

        for (var i = separatorIndex + 1; i < tail.Length; i++)
        {
            if (UlidAlphabet.IndexOf(tail[i]) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIgnoredVaultDirectory(string vaultRoot, string candidateDir)
    {
        var rel = Path.GetRelativePath(vaultRoot, candidateDir).Replace('\\', '/');

        return rel.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || rel.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            || rel.Equals(".obsidian", StringComparison.OrdinalIgnoreCase)
            || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
            || rel.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase)
            || rel.StartsWith(".obsidian/", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private string ResolveSidecarPath(VaultRegistrationEntry vault, string rawOrNormalizedRelativePath)
    {
        var normalizedRel = ParleyPaths.NormalizeVaultRelativePath(rawOrNormalizedRelativePath);
        var sidecarRel = normalizedRel + SidecarSuffix;
        var root = ResolveThreadsRootDirectory(vault);

        return ParleyPaths.EnsureInsideRoot(root, sidecarRel);
    }

    private async Task RelocateSingleSidecarAsync(VaultRegistrationEntry vault, string oldRelPath, string newRelPath, CancellationToken cancellationToken)
    {
        var oldSidecar = ResolveSidecarPath(vault, oldRelPath);
        var newSidecar = ResolveSidecarPath(vault, newRelPath);

        // Acquire gates in deterministic path order to prevent deadlocks
        var oldFirst = PathKeyComparer.Compare(oldSidecar, newSidecar) <= 0;
        var firstKey = oldFirst ? oldSidecar : newSidecar;
        var secondKey = oldFirst ? newSidecar : oldSidecar;

        var firstGate = fileGates.GetOrAdd(firstKey, static _ => new(1, 1));
        var secondGate = string.Equals(firstKey, secondKey, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? firstGate : fileGates.GetOrAdd(secondKey, static _ => new(1, 1));

        await firstGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(firstGate, secondGate))
            {
                await secondGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (!File.Exists(oldSidecar))
                {
                    return;
                }

                var bytes = await File.ReadAllBytesAsync(oldSidecar, cancellationToken).ConfigureAwait(false);
                var doc = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.FileThreadsDocument);

                if (doc is null)
                {
                    return;
                }

                var updated = doc with
                {
                    FilePath = newRelPath,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                await AtomicWriteJsonAsync(newSidecar, updated, ParleyJsonContext.Default.FileThreadsDocument, cancellationToken).ConfigureAwait(false);

                if (!PathKeyComparer.Equals(oldSidecar, newSidecar))
                {
                    File.Delete(oldSidecar);

                    // The old sidecar is gone: evict its gate so fileGates tracks only
                    // live paths. Both gates are held here, so eviction happens under a
                    // held gate (see DeleteFileThreadsAsync for the race discussion).
                    fileGates.TryRemove(oldSidecar, out _);
                }
            }
            finally
            {
                if (!ReferenceEquals(firstGate, secondGate))
                {
                    secondGate.Release();
                }
            }
        }
        finally
        {
            firstGate.Release();
        }
    }
}
