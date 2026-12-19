using System.Collections.Concurrent;
using System.Diagnostics;
using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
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
    /// <summary>
    /// Immutable daemon endpoint (HTTP client + URL + bearer token). Swapped as a single reference
    /// so concurrent readers always observe a consistent (client, url, token) triple — BUG-12.
    /// </summary>
    public sealed record EndpointSnapshot(HttpClient Client, Uri BaseUri, string BearerToken);

    // endpoint is replaced by RefreshEndpointAsync (daemon restart → new port/token, invoked from
    // StreamEventsAsync's reconnect path). It is swapped atomically (Interlocked/Volatile) and
    // consumers read exactly ONE snapshot per operation, so a refresh can never tear a (url, token)
    // pair or dispose an HttpClient still in use by an in-flight request; displaced clients are
    // retired and disposed in Dispose().
    private EndpointSnapshot endpoint;
    private readonly ConcurrentBag<HttpClient> retiredClients = new();
    private readonly string? envVaultId;
    private readonly string? envVaultRoot;
    private readonly string? envDaemonUrl;
    private readonly string? envDaemonToken;

    /// <summary>The current daemon endpoint. Read ONE snapshot per operation (BUG-12).</summary>
    public EndpointSnapshot Snapshot => Volatile.Read(ref endpoint);

    public string AppDataRoot { get; }

    public string WorkingDirectory { get; }

    private DaemonClient(
        HttpClient httpClient,
        Uri baseUri,
        string bearerToken,
        string appDataRoot,
        string workingDirectory,
        string? envVaultId,
        string? envVaultRoot,
        string? envDaemonUrl,
        string? envDaemonToken)
    {
        this.endpoint = new EndpointSnapshot(httpClient, baseUri, bearerToken);
        this.AppDataRoot = appDataRoot;
        this.WorkingDirectory = workingDirectory;
        this.envVaultId = envVaultId;
        this.envVaultRoot = envVaultRoot;
        this.envDaemonUrl = envDaemonUrl;
        this.envDaemonToken = envDaemonToken;
    }

    public static async Task<DaemonClient> ConnectAsync(CliEnvironmentOptions? options, CancellationToken cancellationToken)
    {
        var appDataRoot = ParleyPaths.ResolveAppDataRoot(options?.AppDataRoot);
        var workingDir = !string.IsNullOrWhiteSpace(options?.WorkingDirectory) ? options.WorkingDirectory : Directory.GetCurrentDirectory();

        var daemonUrl = FirstNonEmpty(options?.DaemonUrl, Environment.GetEnvironmentVariable("PARLEY_DAEMON_URL"));
        var daemonToken = FirstNonEmpty(options?.DaemonToken, Environment.GetEnvironmentVariable("PARLEY_DAEMON_TOKEN"));
        var vaultId = FirstNonEmpty(options?.VaultId, Environment.GetEnvironmentVariable("PARLEY_VAULT_ID"));
        var vaultRoot = FirstNonEmpty(options?.VaultRoot, Environment.GetEnvironmentVariable("PARLEY_VAULT_ROOT"));

        if (!string.IsNullOrWhiteSpace(daemonUrl) && !string.IsNullOrWhiteSpace(daemonToken))
        {
            var directClient = CreateAuthenticatedClient(daemonUrl, daemonToken);
            var directUri = directClient.BaseAddress!;

            return new(directClient, directUri, daemonToken, appDataRoot, workingDir, vaultId, vaultRoot, daemonUrl, daemonToken);
        }

        var runtimeLockPath = ParleyPaths.GetRuntimeLockPath(appDataRoot);
        var activeConn = await TryConnectViaLockfileAsync(runtimeLockPath, cancellationToken).ConfigureAwait(false);

        if (activeConn is { } conn)
        {
            return new(conn.Client, conn.BaseUri, conn.Token, appDataRoot, workingDir, vaultId, vaultRoot, daemonUrl, daemonToken);
        }

        var allowSpawn = options?.AllowAutoSpawnDaemon ?? true;

        if (!allowSpawn)
        {
            throw new ParleyException($"Parley daemon is not reachable (checked '{runtimeLockPath}'). Start 'parley serve' first.", "daemon_unreachable");
        }

        SpawnDetachedDaemon(appDataRoot);

        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            activeConn = await TryConnectViaLockfileAsync(runtimeLockPath, cancellationToken).ConfigureAwait(false);

            if (activeConn is { } spawnedConn)
            {
                return new(spawnedConn.Client, spawnedConn.BaseUri, spawnedConn.Token, appDataRoot, workingDir, vaultId, vaultRoot, daemonUrl, daemonToken);
            }
        }

        throw new ParleyException($"Timed out waiting for background 'parley serve' to initialize '{runtimeLockPath}'.", "daemon_start_timeout");
    }

    /// <summary>
    /// Re-resolves the daemon endpoint from the runtime lockfile. Called by the event-stream reconnect
    /// path after repeated connect failures, e.g. when the daemon was restarted with a new port/token.
    /// No-op when the caller pinned PARLEY_DAEMON_URL/PARLEY_DAEMON_TOKEN explicitly.
    /// </summary>
    private async Task RefreshEndpointAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(envDaemonUrl) || !string.IsNullOrWhiteSpace(envDaemonToken))
        {
            return; // Explicitly pinned endpoint — nothing to re-resolve.
        }

        var runtimeLockPath = ParleyPaths.GetRuntimeLockPath(AppDataRoot);
        var activeConn = await TryConnectViaLockfileAsync(runtimeLockPath, cancellationToken).ConfigureAwait(false);

        if (activeConn is not { } conn)
        {
            throw new ParleyException($"Parley daemon is not reachable (checked '{runtimeLockPath}').", "daemon_unreachable");
        }

        var displaced = Interlocked.Exchange(ref endpoint, new EndpointSnapshot(conn.Client, conn.BaseUri, conn.Token));
        retiredClients.Add(displaced.Client);
    }

    public async Task<string> ResolveVaultIdAsync(string? explicitVaultArg, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitVaultArg))
        {
            if (Directory.Exists(explicitVaultArg))
            {
                return await RegisterVaultAsync(explicitVaultArg).ConfigureAwait(false);
            }

            if (explicitVaultArg.StartsWith("v_", StringComparison.Ordinal) || explicitVaultArg.StartsWith("vlt_", StringComparison.Ordinal))
            {
                return explicitVaultArg;
            }

            var candidatePath = Path.GetFullPath(explicitVaultArg, WorkingDirectory);

            if (!Directory.Exists(candidatePath))
            {
                return explicitVaultArg;
            }

            return await RegisterVaultAsync(candidatePath).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(envVaultId))
        {
            return envVaultId;
        }

        if (!string.IsNullOrWhiteSpace(envVaultRoot) && Directory.Exists(envVaultRoot))
        {
            return await RegisterVaultAsync(envVaultRoot).ConfigureAwait(false);
        }

        var matchedFromRegistry = await TryResolveVaultIdFromRegistryAsync(WorkingDirectory, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(matchedFromRegistry))
        {
            return matchedFromRegistry;
        }

        var discoveredObsidianRoot = WalkUpForObsidianVault(WorkingDirectory);

        if (string.IsNullOrWhiteSpace(discoveredObsidianRoot))
        {
            throw new ParleyValidationException("Could not resolve target vault. Pass '--vault <id-or-path>' or set 'PARLEY_VAULT_ID'.");
        }

        return await RegisterVaultAsync(discoveredObsidianRoot).ConfigureAwait(false);

        async Task<string> RegisterVaultAsync(string vaultPath)
        {
            var vault = await PostAsync(
                "/v1/vaults/register",
                new() { VaultPath = Path.GetFullPath(vaultPath, WorkingDirectory) },
                ParleyJsonContext.Compact.RegisterVaultRequest,
                ParleyJsonContext.Default.VaultRegistrationEntry,
                cancellationToken).ConfigureAwait(false);

            return vault.VaultId;
        }
    }

    public Task<ReviewBatchManifest> GetBatchAsync(string vaultId, string batchId, int contextLines, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/batches/{Uri.EscapeDataString(batchId)}?context_lines={contextLines}";
        return GetAsync(path, ParleyJsonContext.Default.ReviewBatchManifest, cancellationToken);
    }

    public async Task DeleteThreadAsync(string vaultId, string threadId, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}";
        var snapshot = Volatile.Read(ref endpoint);
        using var response = await snapshot.Client.DeleteAsync(path, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            await ReadResponseOrThrowAsync(response, ParleyJsonContext.Default.ErrorResponse, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<ThreadSummaryDto>> ListThreadsAsync(string vaultId, string? file, string? status, bool pendingOnly, CancellationToken cancellationToken)
    {
        StringBuilder sb = new();
        sb.Append("/v1/vaults/").Append(Uri.EscapeDataString(vaultId)).Append("/threads");

        var hasQuery = false;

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

    public Task<ThreadSummaryDto> GetThreadAsync(string vaultId, string threadId, int contextLines, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}?context_lines={contextLines}";
        return GetAsync(path, ParleyJsonContext.Default.ThreadSummaryDto, cancellationToken);
    }

    public Task<ThreadSummaryDto> CreateThreadAsync(string vaultId, CreateThreadRequest request, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads";

        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.CreateThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> AddCommentAsync(string vaultId, string threadId, AddCommentRequest request, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/comments";

        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.AddCommentRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> AddSuggestionAsync(string vaultId, string threadId, AddSuggestionRequest request, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/suggestions";

        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.AddSuggestionRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> ResolveThreadAsync(string vaultId, string threadId, ResolveThreadRequest request, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/resolve";
        return PostAsync(
            path,
            request,
            ParleyJsonContext.Compact.ResolveThreadRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    public Task<ThreadSummaryDto> SetThreadTagsAsync(string vaultId, string threadId, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        var path = $"/v1/vaults/{Uri.EscapeDataString(vaultId)}/threads/{Uri.EscapeDataString(threadId)}/tags";
        return PostAsync(
            path,
            new SetThreadTagsRequest { Tags = tags },
            ParleyJsonContext.Compact.SetThreadTagsRequest,
            ParleyJsonContext.Default.ThreadSummaryDto,
            cancellationToken);
    }

    private async Task<ClientWebSocket> ConnectEventWebSocketAsync(string vaultId, long? sinceSeq, CancellationToken cancellationToken)
    {
        var snapshot = Volatile.Read(ref endpoint);
        var wsScheme = string.Equals(snapshot.BaseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        StringBuilder sb = new();
        sb.Append(wsScheme).Append("://").Append(snapshot.BaseUri.Authority)
          .Append("/v1/events?vault_id=").Append(Uri.EscapeDataString(vaultId));

        if (sinceSeq is { } seq && seq >= 0)
        {
            sb.Append("&since_seq=").Append(seq);
        }

        ClientWebSocket ws = new();
        ws.Options.UseDefaultCredentials = false;
        ws.Options.Proxy = null;
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
        ws.Options.AddSubProtocol("parley.v1");
        ws.Options.AddSubProtocol($"bearer.{snapshot.BearerToken}");

        try
        {
            await ws.ConnectAsync(new(sb.ToString()), cancellationToken).ConfigureAwait(false);

            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    private static async Task<DomainEventEnvelope?> ReceiveEventEnvelopeAsync(WebSocket ws, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        using MemoryStream ms = new();

        try
        {
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (result.Count > 0)
                {
                    ms.Write(buffer, 0, result.Count);
                }

                if (result.EndOfMessage)
                {
                    break;
                }
            }

            if (ms.Length == 0)
            {
                return null;
            }

            return JsonSerializer.Deserialize(ms.GetBuffer().AsSpan(0, (int)ms.Length), ParleyJsonContext.Default.DomainEventEnvelope);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async IAsyncEnumerable<DomainEventEnvelope> StreamEventsAsync(string vaultId, long? initialSinceSeq = null, bool reconnectOnDisconnect = true, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var lastSeq = initialSinceSeq;
        var backoffMs = 150;
        string? lastInstanceId = null;
        var consecutiveConnectFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            try
            {
                ws = await ConnectEventWebSocketAsync(vaultId, lastSeq, cancellationToken).ConfigureAwait(false);
                backoffMs = 150;
                consecutiveConnectFailures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ws?.Dispose();
                yield break;
            }
            catch
            {
                ws?.Dispose();

                if (!reconnectOnDisconnect)
                {
                    throw;
                }

                // After repeated failures, re-resolve the endpoint from the runtime lockfile —
                // the daemon may have restarted with a new port and token.
                consecutiveConnectFailures++;

                if (consecutiveConnectFailures >= 3)
                {
                    try
                    {
                        await RefreshEndpointAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Keep retrying the current endpoint.
                    }

                    consecutiveConnectFailures = 0;
                }

                await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, 2000);
                continue;
            }

            try
            {
                while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    DomainEventEnvelope? envelope;
                    try
                    {
                        envelope = await ReceiveEventEnvelopeAsync(ws, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        yield break;
                    }
                    catch (WebSocketException)
                    {
                        if (!reconnectOnDisconnect)
                        {
                            throw;
                        }

                        break;
                    }

                    if (envelope is null)
                    {
                        break;
                    }

                    // Incarnation detection: a restarted daemon has a new instance_id and its seq ring
                    // restarts at 1. On either signal, reset the cursor so the next reconnect replays
                    // from the new ring start instead of skipping ahead with a stale since_seq.
                    var incarnationChanged = false;
                    var isHello = string.Equals(envelope.Event, "hello", StringComparison.Ordinal);

                    if (isHello &&
                        envelope.Payload is { ValueKind: JsonValueKind.Object } helloPayload)
                    {
                        var instanceId = helloPayload.TryGetProperty("instance_id", out var iid) && iid.ValueKind == JsonValueKind.String
                            ? iid.GetString()
                            : null;

                        if (instanceId is not null)
                        {
                            if (lastInstanceId is not null && !string.Equals(instanceId, lastInstanceId, StringComparison.Ordinal))
                            {
                                incarnationChanged = true;
                            }

                            lastInstanceId = instanceId;
                        }
                    }

                    if (!incarnationChanged && envelope.Seq < (lastSeq ?? -1))
                    {
                        // Defensive fallback for daemons without instance_id in hello: seq only ever
                        // regresses across daemon incarnations.
                        incarnationChanged = true;
                    }

                    if (incarnationChanged)
                    {
                        lastSeq = 0;
                        break; // Reconnect with since_seq=0 to replay the new ring from the start.
                    }

                    // hello is a control frame whose Seq is the ring's CURRENT seq, not a processed
                    // ring event. Advancing lastSeq from it would make the immediately-following
                    // replay frames (seqs <= current) look like seq regressions and falsely trigger
                    // an incarnation change, so only ring events advance the resume cursor.
                    if (!isHello && envelope.Seq > (lastSeq ?? -1))
                    {
                        lastSeq = envelope.Seq;
                    }

                    yield return envelope;
                }
            }
            finally
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        using CancellationTokenSource closeCts = new(TimeSpan.FromSeconds(1));
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", closeCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort close.
                    }
                }

                ws.Dispose();
            }

            if (!reconnectOnDisconnect)
            {
                yield break;
            }

            await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
            backoffMs = Math.Min(backoffMs * 2, 2000);
        }
    }

    public void Dispose()
    {
        Volatile.Read(ref endpoint).Client.Dispose();

        foreach (var retired in retiredClients)
        {
            retired.Dispose();
        }
    }

    private async Task<TResponse> GetAsync<TResponse>(string relativeUri, JsonTypeInfo<TResponse> responseTypeInfo, CancellationToken cancellationToken)
    {
        var snapshot = Volatile.Read(ref endpoint);
        using var response = await snapshot.Client.GetAsync(relativeUri, cancellationToken).ConfigureAwait(false);

        return await ReadResponseOrThrowAsync(response, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string relativeUri, TRequest requestBody, JsonTypeInfo<TRequest> requestTypeInfo, JsonTypeInfo<TResponse> responseTypeInfo, CancellationToken cancellationToken)
    {
        var utf8Json = JsonSerializer.SerializeToUtf8Bytes(requestBody, requestTypeInfo);
        using ByteArrayContent content = new(utf8Json);
        content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };

        var snapshot = Volatile.Read(ref endpoint);
        using var response = await snapshot.Client.PostAsync(relativeUri, content, cancellationToken).ConfigureAwait(false);

        return await ReadResponseOrThrowAsync(response, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TResponse> ReadResponseOrThrowAsync<TResponse>(HttpResponseMessage response, JsonTypeInfo<TResponse> responseTypeInfo, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            var result = await JsonSerializer.DeserializeAsync(stream, responseTypeInfo, cancellationToken).ConfigureAwait(false);

            return result ?? throw new ParleyException("Daemon returned an empty JSON response.", "invalid_response");
        }

        ErrorResponse? error = null;
        try
        {
            error = await JsonSerializer.DeserializeAsync(stream, ParleyJsonContext.Default.ErrorResponse, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Fallback to HTTP status phrase if body is not ErrorResponse JSON.
        }

        var message = error?.Error ?? $"Daemon HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
        var code = error?.Code ?? "http_error";

        throw new ParleyException(message, code);
    }

    private async Task<string?> TryResolveVaultIdFromRegistryAsync(string startDir, CancellationToken cancellationToken)
    {
        var registryPath = ParleyPaths.GetVaultRegistryPath(AppDataRoot);

        if (!File.Exists(registryPath))
        {
            return null;
        }

        VaultRegistryDocument? registry;
        try
        {
            await using FileStream fs = new(registryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            registry = await JsonSerializer.DeserializeAsync(fs, ParleyJsonContext.Default.VaultRegistryDocument, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        if (registry is null || registry.Vaults.Count == 0)
        {
            return null;
        }

        var pathComp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedStart = ParleyPaths.NormalizeCanonicalDirectoryPath(startDir);
        VaultRegistrationEntry? bestMatch = null;

        foreach (var entry in registry.Vaults)
        {
            var canonical = ParleyPaths.NormalizeCanonicalDirectoryPath(entry.CanonicalPath);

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
            var obsidianDir = Path.Combine(dir.FullName, ".obsidian");

            if (Directory.Exists(obsidianDir))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static async Task<(HttpClient Client, Uri BaseUri, string Token)?> TryConnectViaLockfileAsync(string runtimeLockPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(runtimeLockPath))
        {
            return null;
        }

        RuntimeLockInfo? info;
        try
        {
            await using FileStream fs = new(runtimeLockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            info = await JsonSerializer.DeserializeAsync(fs, ParleyJsonContext.Default.RuntimeLockInfo, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        // Shared lockfile contract (mirrors the plugin's parseRuntimeLock): a malformed or
        // non-loopback lockfile is treated as ABSENT — callers spawn fresh or surface the
        // graceful daemon_unreachable error — never connected to.
        if (info is null ||
            !IsLoopbackHost(info.Host) ||
            info.Port < 1 || info.Port > 65535 ||
            string.IsNullOrWhiteSpace(info.Token) ||
            info.ProtocolVersion != 1)
        {
            return null;
        }

        HttpClient? client = null;
        var handedOffToCaller = false;
        try
        {
            client = CreateAuthenticatedClient($"http://{info.Host}:{info.Port}", info.Token);

            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromMilliseconds(800));

            using var healthResp = await client.GetAsync("/v1/health", probeCts.Token).ConfigureAwait(false);

            if (!healthResp.IsSuccessStatusCode)
            {
                return null;
            }

            // A 2xx with an unparseable or version-mismatched health body is NOT healthy.
            await using var healthStream = await healthResp.Content.ReadAsStreamAsync(probeCts.Token).ConfigureAwait(false);
            var health = await JsonSerializer.DeserializeAsync(healthStream, ParleyJsonContext.Default.HealthResponse, cancellationToken).ConfigureAwait(false);

            if (health is null || health.ProtocolVersion != 1)
            {
                return null;
            }

            handedOffToCaller = true;
            return (client, client.BaseAddress!, info.Token);
        }
        catch
        {
            // Daemon dead, stale runtime.json, or malformed health payload.
            return null;
        }
        finally
        {
            // Every non-handoff exit (exception or in-try return null) must dispose the
            // client; the spawn poll calls this every 50 ms, so leaks would accumulate fast.
            if (!handedOffToCaller)
            {
                client?.Dispose();
            }
        }
    }

    private static bool IsLoopbackHost(string? host)
        => string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
           string.Equals(host, "localhost", StringComparison.Ordinal);

    private static HttpClient CreateAuthenticatedClient(string baseUrl, string bearerToken)
    {
        SocketsHttpHandler handler = new()
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        HttpClient client = new(handler)
        {
            BaseAddress = new(baseUrl.TrimEnd('/')),
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.Authorization = new("Bearer", bearerToken);

        return client;
    }

    private static void SpawnDetachedDaemon(string appDataRoot)
    {
        var processPath = Environment.ProcessPath;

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

        var fileName = Path.GetFileNameWithoutExtension(processPath);

        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // Multi-file layouts only: a single-file bundle's apphost never reports "dotnet" as
            // ProcessPath, so this branch is unreachable there — and Assembly.Location would be an
            // IL3000 error under single-file publish anyway. BaseDirectory + assembly name is the
            // equivalent path for the framework-dependent multi-file case.
            var entryDll = Path.Combine(AppContext.BaseDirectory, typeof(DaemonClient).Assembly.GetName().Name + ".dll");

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

        // SEC-6b: tell the detached daemon to reopen /dev/null onto fds 0-2 at startup so it never
        // holds this (short-lived) process's stdio pipes.
        psi.ArgumentList.Add("--detached");

        var child = Process.Start(psi);
        child?.Dispose();
    }

    private static string? FirstNonEmpty(string? primary, string? fallback)
        => !string.IsNullOrWhiteSpace(primary)
            ? primary
            : !string.IsNullOrWhiteSpace(fallback)
                ? fallback
                : null;
}
