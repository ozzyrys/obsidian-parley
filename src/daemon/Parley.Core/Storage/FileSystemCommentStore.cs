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
    Task<TResult> UpdateVaultRegistryAsync<TResult>(
        Func<VaultRegistryDocument, (VaultRegistryDocument Updated, TResult Result)> mutator,
        CancellationToken cancellationToken = default);
    Task<FileThreadsDocument?> ReadFileThreadsAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        CancellationToken cancellationToken = default);

    Task WriteFileThreadsAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        FileThreadsDocument document,
        CancellationToken cancellationToken = default);

    Task DeleteFileThreadsAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileThreadsDocument>> ReadAllVaultDocumentsAsync(
        VaultRegistrationEntry vault,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<(string OldFilePath, string NewFilePath)>> RenamePathAsync(
        VaultRegistrationEntry vault,
        string normalizedOldPath,
        string normalizedNewPath,
        CancellationToken cancellationToken = default);

    Task WriteBatchManifestAsync(
        string vaultId,
        ReviewBatchManifest manifest,
        CancellationToken cancellationToken = default);

    Task<ReviewBatchManifest?> ReadBatchManifestAsync(
        string vaultId,
        string batchId,
        CancellationToken cancellationToken = default);

    Task<SemaphoreSlim> AcquireFileGateAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        CancellationToken cancellationToken = default);

    void CleanStaleTempFiles(TimeSpan? maxAge = null);
}

public sealed class FileSystemCommentStore : ICommentStore
{
    private const string SidecarSuffix = ".threads.json";
    private static readonly TimeSpan DefaultStaleTempMaxAge = TimeSpan.FromMinutes(5);
    private static readonly StringComparer PathKeyComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly string appDataRoot;
    private readonly SemaphoreSlim registryGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> fileGates = new(PathKeyComparer);

    public string AppDataRoot => appDataRoot;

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
        string path = ParleyPaths.GetVaultRegistryPath(appDataRoot);
        await registryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return new VaultRegistryDocument { Vaults = [] };
            }

            byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            VaultRegistryDocument? parsed = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.VaultRegistryDocument);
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
        string path = ParleyPaths.GetVaultRegistryPath(appDataRoot);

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

    public async Task<TResult> UpdateVaultRegistryAsync<TResult>(
        Func<VaultRegistryDocument, (VaultRegistryDocument Updated, TResult Result)> mutator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        string path = ParleyPaths.GetVaultRegistryPath(appDataRoot);

        await registryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            VaultRegistryDocument current;

            if (!File.Exists(path))
            {
                current = new VaultRegistryDocument { Vaults = [] };
            }
            else
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                current = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.VaultRegistryDocument)
                    ?? new VaultRegistryDocument { Vaults = [] };
            }

            (VaultRegistryDocument updated, TResult result) = mutator(current);
            await AtomicWriteJsonAsync(path, updated, ParleyJsonContext.Default.VaultRegistryDocument, cancellationToken).ConfigureAwait(false);

            return result;
        }
        finally
        {
            registryGate.Release();
        }
    }

    public async Task<SemaphoreSlim> AcquireFileGateAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        CancellationToken cancellationToken = default)
    {
        string sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);
        SemaphoreSlim gate = fileGates.GetOrAdd(sidecarPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        return gate;
    }

    public async Task<FileThreadsDocument?> ReadFileThreadsAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        CancellationToken cancellationToken = default)
    {
        string sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);

        if (!File.Exists(sidecarPath))
        {
            return null;
        }

        byte[] bytes = await File.ReadAllBytesAsync(sidecarPath, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.FileThreadsDocument);
    }

    public async Task WriteFileThreadsAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        FileThreadsDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        string sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);
        await AtomicWriteJsonAsync(sidecarPath, document, ParleyJsonContext.Default.FileThreadsDocument, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteFileThreadsAsync(
        VaultRegistrationEntry vault,
        string normalizedRelativePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string sidecarPath = ResolveSidecarPath(vault, normalizedRelativePath);

        if (File.Exists(sidecarPath))
        {
            File.Delete(sidecarPath);
        }

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<FileThreadsDocument>> ReadAllVaultDocumentsAsync(
        VaultRegistrationEntry vault,
        CancellationToken cancellationToken = default)
    {
        string rootDir = ResolveThreadsRootDirectory(vault);

        if (!Directory.Exists(rootDir))
        {
            return [];
        }

        var documents = new List<FileThreadsDocument>();

        foreach (string file in Directory.EnumerateFiles(rootDir, "*" + SidecarSuffix, SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (vault.StorageMode == StorageMode.AdjacentSidecar && IsIgnoredVaultSubpath(rootDir, file))
            {
                continue;
            }

            SemaphoreSlim gate = fileGates.GetOrAdd(Path.GetFullPath(file), static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                byte[] bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
                FileThreadsDocument? doc = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.FileThreadsDocument);

                if (doc is not null)
                {
                    documents.Add(doc);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        documents.Sort(static (a, b) => string.CompareOrdinal(a.FilePath, b.FilePath));

        return documents;
    }

    public async Task<IReadOnlyList<(string OldFilePath, string NewFilePath)>> RenamePathAsync(
        VaultRegistrationEntry vault,
        string normalizedOldPath,
        string normalizedNewPath,
        CancellationToken cancellationToken = default)
    {
        var relocated = new List<(string OldFilePath, string NewFilePath)>();

        if (string.Equals(normalizedOldPath, normalizedNewPath, StringComparison.Ordinal))
        {
            return relocated;
        }

        // Case 1: Exact file sidecar exists
        string oldSidecar = ResolveSidecarPath(vault, normalizedOldPath);

        if (File.Exists(oldSidecar))
        {
            await RelocateSingleSidecarAsync(vault, normalizedOldPath, normalizedNewPath, cancellationToken).ConfigureAwait(false);
            relocated.Add((normalizedOldPath, normalizedNewPath));
        }

        // Case 2: Directory/prefix rename — relocate any sidecars whose FilePath starts with oldPath + "/"
        string threadsRoot = ResolveThreadsRootDirectory(vault);

        if (!Directory.Exists(threadsRoot))
        {
            return relocated;
        }

        string oldPrefix = normalizedOldPath + "/";
        IReadOnlyList<FileThreadsDocument> existingDocs = await ReadAllVaultDocumentsAsync(vault, cancellationToken).ConfigureAwait(false);

        foreach (FileThreadsDocument doc in existingDocs)
        {
            if (doc.FilePath.StartsWith(oldPrefix, StringComparison.Ordinal))
            {
                string suffix = doc.FilePath.Substring(oldPrefix.Length);
                string mappedNew = ParleyPaths.NormalizeVaultRelativePath(string.Concat(normalizedNewPath, "/", suffix));
                await RelocateSingleSidecarAsync(vault, doc.FilePath, mappedNew, cancellationToken).ConfigureAwait(false);
                relocated.Add((doc.FilePath, mappedNew));
            }
        }

        return relocated;
    }

    public async Task WriteBatchManifestAsync(
        string vaultId,
        ReviewBatchManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));
        ParleyPaths.ValidateIdentifier(manifest.BatchId, nameof(manifest.BatchId));

        string batchPath = Path.Combine(ParleyPaths.GetBatchesDirectory(vaultId, appDataRoot), manifest.BatchId + ".json");
        await AtomicWriteJsonAsync(batchPath, manifest, ParleyJsonContext.Default.ReviewBatchManifest, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReviewBatchManifest?> ReadBatchManifestAsync(
        string vaultId,
        string batchId,
        CancellationToken cancellationToken = default)
    {
        ParleyPaths.ValidateIdentifier(vaultId, nameof(vaultId));
        ParleyPaths.ValidateIdentifier(batchId, nameof(batchId));

        string batchPath = Path.Combine(ParleyPaths.GetBatchesDirectory(vaultId, appDataRoot), batchId + ".json");

        if (!File.Exists(batchPath))
        {
            return null;
        }

        byte[] bytes = await File.ReadAllBytesAsync(batchPath, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.ReviewBatchManifest);
    }

    public void CleanStaleTempFiles(TimeSpan? maxAge = null)
    {
        TimeSpan threshold = maxAge ?? DefaultStaleTempMaxAge;
        DateTime cutoffUtc = DateTime.UtcNow - threshold;

        if (!Directory.Exists(appDataRoot))
        {
            return;
        }

        CleanTempFilesUnderDirectory(appDataRoot, cutoffUtc);
    }

    public string ResolveSidecarPath(VaultRegistrationEntry vault, string rawOrNormalizedRelativePath)
    {
        string normalizedRel = ParleyPaths.NormalizeVaultRelativePath(rawOrNormalizedRelativePath);
        string sidecarRel = normalizedRel + SidecarSuffix;
        string root = ResolveThreadsRootDirectory(vault);

        return ParleyPaths.EnsureInsideRoot(root, sidecarRel);
    }

    public string ResolveThreadsRootDirectory(VaultRegistrationEntry vault)
    {
        string rawRoot = vault.StorageMode switch
        {
            StorageMode.ExternalAppData => Path.Combine(ParleyPaths.GetVaultDataDirectory(vault.VaultId, appDataRoot), "threads"),
            StorageMode.VaultHiddenFolder => Path.Combine(ParleyPaths.NormalizeCanonicalDirectoryPath(vault.CanonicalPath), ".parley", "threads"),
            StorageMode.AdjacentSidecar => ParleyPaths.NormalizeCanonicalDirectoryPath(vault.CanonicalPath),
            _ => throw new ParleyValidationException($"Unsupported storage mode '{vault.StorageMode}'.", "invalid_storage_mode")
        };

        return ParleyPaths.NormalizeCanonicalDirectoryPath(rawRoot);
    }

    public static async Task AtomicWriteBytesAsync(
        string targetPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullTarget);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{fullTarget}.tmp.{Environment.ProcessId}.{IdGenerator.NewUlid()}";
        try
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(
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

    public static Task AtomicWriteTextAsync(
        string targetPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        byte[] utf8NoBom = Encoding.UTF8.GetBytes(content);

        return AtomicWriteBytesAsync(targetPath, utf8NoBom, cancellationToken);
    }

    private static Task AtomicWriteJsonAsync<T>(
        string targetPath,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        byte[] utf8Json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

        return AtomicWriteBytesAsync(targetPath, utf8Json, cancellationToken);
    }

    private async Task RelocateSingleSidecarAsync(
        VaultRegistrationEntry vault,
        string oldRelPath,
        string newRelPath,
        CancellationToken cancellationToken)
    {
        string oldSidecar = ResolveSidecarPath(vault, oldRelPath);
        string newSidecar = ResolveSidecarPath(vault, newRelPath);

        // Acquire gates in deterministic path order to prevent deadlocks
        bool oldFirst = PathKeyComparer.Compare(oldSidecar, newSidecar) <= 0;
        string firstKey = oldFirst ? oldSidecar : newSidecar;
        string secondKey = oldFirst ? newSidecar : oldSidecar;

        SemaphoreSlim firstGate = fileGates.GetOrAdd(firstKey, static _ => new SemaphoreSlim(1, 1));
        SemaphoreSlim secondGate = string.Equals(firstKey, secondKey, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? firstGate : fileGates.GetOrAdd(secondKey, static _ => new SemaphoreSlim(1, 1));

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

                byte[] bytes = await File.ReadAllBytesAsync(oldSidecar, cancellationToken).ConfigureAwait(false);
                FileThreadsDocument? doc = JsonSerializer.Deserialize(bytes, ParleyJsonContext.Default.FileThreadsDocument);

                if (doc is null)
                {
                    return;
                }

                FileThreadsDocument updated = doc with
                {
                    FilePath = newRelPath,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                await AtomicWriteJsonAsync(newSidecar, updated, ParleyJsonContext.Default.FileThreadsDocument, cancellationToken).ConfigureAwait(false);

                if (!PathKeyComparer.Equals(oldSidecar, newSidecar))
                {
                    File.Delete(oldSidecar);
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

    private static bool IsIgnoredVaultSubpath(string vaultRoot, string candidateFile)
    {
        string rel = Path.GetRelativePath(vaultRoot, candidateFile).Replace('\\', '/');

        return rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".obsidian/", StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanTempFilesUnderDirectory(string rootDir, DateTime cutoffUtc)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(rootDir, "*.tmp.*", SearchOption.AllDirectories))
            {
                try
                {
                    DateTime lastWriteUtc = File.GetLastWriteTimeUtc(file);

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
}
