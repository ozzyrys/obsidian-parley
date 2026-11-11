using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Parley.Core;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;

namespace Parley.Cli;

public sealed record CliEnvironmentOptions
{
    public string? DaemonUrl { get; init; }
    public string? DaemonToken { get; init; }
    public string? VaultId { get; init; }
    public string? VaultRoot { get; init; }
    public string? AppDataRoot { get; init; }
    public string? WorkingDirectory { get; init; }
    public TextReader? Stdin { get; init; }
    public bool AllowAutoSpawnDaemon { get; init; } = true;
}

public sealed class DaemonClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _appDataRoot;
    private readonly string _workingDirectory;
    private readonly string? _envVaultId;
    private readonly string? _envVaultRoot;

    private DaemonClient(
        HttpClient httpClient,
        string appDataRoot,
        string workingDirectory,
        string? envVaultId,
        string? envVaultRoot)
    {
        _httpClient = httpClient;
        _appDataRoot = appDataRoot;
        _workingDirectory = workingDirectory;
        _envVaultId = envVaultId;
        _envVaultRoot = envVaultRoot;
    }

    public static async Task<DaemonClient> ConnectAsync(
        CliEnvironmentOptions? options,
        CancellationToken cancellationToken)
    {
        string appDataRoot = ParleyPaths.ResolveAppDataRoot(options?.AppDataRoot);
        string workingDir = !string.IsNullOrWhiteSpace(options?.WorkingDirectory)
            ? options.WorkingDirectory
            : Directory.GetCurrentDirectory();

        string? daemonUrl = FirstNonEmpty(options?.DaemonUrl, Environment.GetEnvironmentVariable("PARLEY_DAEMON_URL"));
        string? daemonToken = FirstNonEmpty(options?.DaemonToken, Environment.GetEnvironmentVariable("PARLEY_DAEMON_TOKEN"));
        string? vaultId = FirstNonEmpty(options?.VaultId, Environment.GetEnvironmentVariable("PARLEY_VAULT_ID"));
        string? vaultRoot = FirstNonEmpty(options?.VaultRoot, Environment.GetEnvironmentVariable("PARLEY_VAULT_ROOT"));

        if (!string.IsNullOrWhiteSpace(daemonUrl) && !string.IsNullOrWhiteSpace(daemonToken))
        {
            HttpClient directClient = CreateAuthenticatedClient(daemonUrl, daemonToken);
            return new DaemonClient(directClient, appDataRoot, workingDir, vaultId, vaultRoot);
        }

        string runtimeLockPath = ParleyPaths.GetRuntimeLockPath(appDataRoot);
        HttpClient? activeClient = await TryConnectViaLockfileAsync(runtimeLockPath, cancellationToken).ConfigureAwait(false);
        if (activeClient is not null)
        {
            return new DaemonClient(activeClient, appDataRoot, workingDir, vaultId, vaultRoot);
        }

        bool allowSpawn = options?.AllowAutoSpawnDaemon ?? true;
        if (!allowSpawn)
        {
            throw new ParleyException(
                $"Parley daemon is not reachable (checked '{runtimeLockPath}'). Start 'parley serve' first.",
                "daemon_unreachable");
        }

        SpawnDetachedDaemon(appDataRoot);

        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            activeClient = await TryConnectViaLockfileAsync(runtimeLockPath, cancellationToken).ConfigureAwait(false);
            if (activeClient is not null)
            {
                return new DaemonClient(activeClient, appDataRoot, workingDir, vaultId, vaultRoot);
            }
        }

        throw new ParleyException(
            $"Timed out waiting for background 'parley serve' to initialize '{runtimeLockPath}'.",
            "daemon_start_timeout");
    }

    public async Task<string> ResolveVaultIdAsync(
        string? explicitVaultArg,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitVaultArg))
        {
            if (Directory.Exists(explicitVaultArg))
            {
                VaultRegistrationEntry registered = await RegisterVaultAsync(explicitVaultArg, cancellationToken)
                    .ConfigureAwait(false);
                return registered.VaultId;
            }

            if (explicitVaultArg.StartsWith("v_", StringComparison.Ordinal) ||
                explicitVaultArg.StartsWith("vlt_", StringComparison.Ordinal))
            {
                return explicitVaultArg;
            }

            string candidatePath = Path.GetFullPath(explicitVaultArg, _workingDirectory);
            if (Directory.Exists(candidatePath))
            {
                VaultRegistrationEntry registered = await RegisterVaultAsync(candidatePath, cancellationToken)
                    .ConfigureAwait(false);
                return registered.VaultId;
            }

            return explicitVaultArg;
        }

        if (!string.IsNullOrWhiteSpace(_envVaultId))
        {
            return _envVaultId;
        }

        if (!string.IsNullOrWhiteSpace(_envVaultRoot) && Directory.Exists(_envVaultRoot))
        {
            VaultRegistrationEntry registered = await RegisterVaultAsync(_envVaultRoot, cancellationToken)
                .ConfigureAwait(false);
            return registered.VaultId;
        }

        string? matchedFromRegistry = await TryResolveVaultIdFromRegistryAsync(_workingDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(matchedFromRegistry))
        {
            return matchedFromRegistry;
        }

        string? discoveredObsidianRoot = WalkUpForObsidianVault(_workingDirectory);
        if (!string.IsNullOrWhiteSpace(discoveredObsidianRoot))
        {
            VaultRegistrationEntry registered = await RegisterVaultAsync(discoveredObsidianRoot, cancellationToken)
                .ConfigureAwait(false);
            return registered.VaultId;
        }

        throw new ParleyValidationException(
            "Could not resolve target vault. Pass '--vault <id-or-path>' or set 'PARLEY_VAULT_ID'.");
    }

    public Task<VaultRegistrationEntry> RegisterVaultAsync(
        string vaultPath,
        CancellationToken cancellationToken)
    {
        RegisterVaultRequest request = new()
        {
            VaultPath = Path.GetFullPath(vaultPath, _workingDirectory)
        };

        return PostAsync(
            "/v1/vaults/register",
            request,
            ParleyJsonContext.Compact.RegisterVaultRequest,
            ParleyJsonContext.Default.VaultRegistrationEntry,
            cancellationToken);
    }

    public Task<ReviewBatchManifest> GetBatchAsync(
        string vaultId,
        string batchId,
        int contextLines,
        CancellationToken cancellationToken)
    {
        string path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/batches/{Uri.EscapeDataString(batchId)}?context_lines={contextLines}";
        return GetAsync(path, ParleyJsonContext.Default.ReviewBatchManifest, cancellationToken);
    }

    public Task<IReadOnlyList<ThreadSummaryDto>> ListThreadsAsync(
        string vaultId,
        string? file,
        string? status,
        bool pendingOnly,
        CancellationToken cancellationToken)
    {
        StringBuilder sb = new();
        sb.Append("/v1/vaults/").Append(Uri.EscapeDataString(vaultId)).Append("/threads");

        bool hasQuery = false;
        if (!string.IsNullOrWhiteSpace(file))
        {
            sb.Append(hasQuery ? '&' : '?').Append("file=").Append(Uri.EscapeDataString(file));
            hasQuery = true;
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            sb.Append(hasQuery ? '&' : '?').Append("status=").Append(Uri.EscapeDataString(status));
            hasQuery = true;
        }

        if (pendingOnly)
        {
            sb.Append(hasQuery ? '&' : '?').Append("pending=true");
        }

        return GetAsync(sb.ToString(), ParleyJsonContext.Default.IReadOnlyListThreadSummaryDto, cancellationToken);
    }

    public Task<ThreadSummaryDto> GetThreadAsync(
        string vaultId,
        string threadId,
        int contextLines,
        CancellationToken cancellationToken)
    {
        string path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}?context_lines={contextLines}";
        return GetAsync(path, ParleyJsonContext.Default.ThreadSummaryDto, cancellationToken);
    }

    public Task<ThreadSummaryDto> CreateThreadAsync(
        string vaultId,
        CreateThreadRequest request,
        CancellationToken cancellationToken)
    {
        string path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads";
        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> AddCommentAsync(
        string vaultId,
        string threadId,
        AddCommentRequest request,
        CancellationToken cancellationToken)
    {
        string path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/comments";
        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.AddCommentRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> AddSuggestionAsync(
        string vaultId,
        string threadId,
        AddSuggestionRequest request,
        CancellationToken cancellationToken)
    {
        string path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/suggestions";
        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.AddSuggestionRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> ResolveThreadAsync(
        string vaultId,
        string threadId,
        ResolveThreadRequest request,
        CancellationToken cancellationToken)
    {
        string path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/resolve";
        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.ResolveThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private async Task<TResponse> GetAsync<TResponse>(
        string relativeUri,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _httpClient
            .GetAsync(relativeUri, cancellationToken)
            .ConfigureAwait(false);

        return await ReadResponseOrThrowAsync(response, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string relativeUri,
        TRequest requestBody,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        byte[] utf8Json = JsonSerializer.SerializeToUtf8Bytes(requestBody, requestTypeInfo);
        using ByteArrayContent content = new(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        using HttpResponseMessage response = await _httpClient
            .PostAsync(relativeUri, content, cancellationToken)
            .ConfigureAwait(false);

        return await ReadResponseOrThrowAsync(response, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TResponse> ReadResponseOrThrowAsync<TResponse>(
        HttpResponseMessage response,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            TResponse? result = await JsonSerializer
                .DeserializeAsync(stream, responseTypeInfo, cancellationToken)
                .ConfigureAwait(false);

            if (result is null)
            {
                throw new ParleyException("Daemon returned an empty JSON response.", "invalid_response");
            }

            return result;
        }

        ErrorResponse? error = null;
        try
        {
            error = await JsonSerializer
                .DeserializeAsync(stream, ParleyJsonContext.Default.ErrorResponse, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Fallback to HTTP status phrase if body is not ErrorResponse JSON.
        }

        string message = error?.Error ?? $"Daemon HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
        string code = error?.Code ?? "http_error";
        throw new ParleyException(message, code);
    }

    private async Task<string?> TryResolveVaultIdFromRegistryAsync(
        string startDir,
        CancellationToken cancellationToken)
    {
        string registryPath = ParleyPaths.GetVaultRegistryPath(_appDataRoot);
        if (!File.Exists(registryPath))
        {
            return null;
        }

        VaultRegistryDocument? registry;
        try
        {
            await using FileStream fs = new(registryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            registry = await JsonSerializer
                .DeserializeAsync(fs, ParleyJsonContext.Default.VaultRegistryDocument, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        if (registry is null || registry.Vaults.Count == 0)
        {
            return null;
        }

        StringComparison pathComp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string normalizedStart = ParleyPaths.NormalizeCanonicalDirectoryPath(startDir);
        VaultRegistrationEntry? bestMatch = null;

        foreach (VaultRegistrationEntry entry in registry.Vaults)
        {
            string canonical = ParleyPaths.NormalizeCanonicalDirectoryPath(entry.CanonicalPath);
            if (string.Equals(normalizedStart, canonical, pathComp) ||
                normalizedStart.StartsWith(canonical + "/", pathComp))
            {
                if (bestMatch is null || canonical.Length > bestMatch.CanonicalPath.Length)
                {
                    bestMatch = entry;
                }
            }
        }

        return bestMatch?.VaultId;
    }

    private static string? WalkUpForObsidianVault(string startDirectory)
    {
        DirectoryInfo? dir = new(Path.GetFullPath(startDirectory));
        while (dir is not null)
        {
            string obsidianDir = Path.Combine(dir.FullName, ".obsidian");
            if (Directory.Exists(obsidianDir))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static async Task<HttpClient?> TryConnectViaLockfileAsync(
        string runtimeLockPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(runtimeLockPath))
        {
            return null;
        }

        RuntimeLockInfo? info;
        try
        {
            await using FileStream fs = new(runtimeLockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            info = await JsonSerializer
                .DeserializeAsync(fs, ParleyJsonContext.Default.RuntimeLockInfo, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        if (info is null || info.Port <= 0 || string.IsNullOrWhiteSpace(info.Token))
        {
            return null;
        }

        string baseUrl = $"http://{info.Host}:{info.Port}";
        HttpClient client = CreateAuthenticatedClient(baseUrl, info.Token);
        try
        {
            using CancellationTokenSource probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromMilliseconds(800));

            using HttpResponseMessage healthResp = await client
                .GetAsync("/v1/health", probeCts.Token)
                .ConfigureAwait(false);

            if (healthResp.IsSuccessStatusCode)
            {
                return client;
            }
        }
        catch
        {
            // Daemon dead or stale runtime.json.
        }

        client.Dispose();
        return null;
    }

    private static HttpClient CreateAuthenticatedClient(string baseUrl, string bearerToken)
    {
        SocketsHttpHandler handler = new()
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        HttpClient client = new(handler)
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/')),
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return client;
    }

    private static void SpawnDetachedDaemon(string appDataRoot)
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new ParleyException("Cannot determine executable path to auto-spawn 'parley serve'.", "spawn_failed");
        }

        ProcessStartInfo psi = new()
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        string fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string? entryDll = typeof(DaemonClient).Assembly.Location;
            if (string.IsNullOrWhiteSpace(entryDll) || !File.Exists(entryDll))
            {
                throw new ParleyException("Cannot locate parley CLI assembly to spawn 'parley serve'.", "spawn_failed");
            }

            psi.FileName = processPath;
            psi.ArgumentList.Add(entryDll);
        }
        else
        {
            psi.FileName = processPath;
        }

        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--app-data");
        psi.ArgumentList.Add(appDataRoot);

        Process? child = Process.Start(psi);
        child?.Dispose();
    }

    private static string? FirstNonEmpty(string? primary, string? fallback) =>
        !string.IsNullOrWhiteSpace(primary) ? primary :
        !string.IsNullOrWhiteSpace(fallback) ? fallback :
        null;
}
