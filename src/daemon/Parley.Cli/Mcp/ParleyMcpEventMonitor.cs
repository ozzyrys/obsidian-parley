using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Parley.Core.Models;
using Parley.Core.Serialization;

namespace Parley.Cli.Mcp;

public sealed class ParleyMcpEventSubscription(ChannelReader<DomainEventEnvelope> reader, Action onDispose) : IDisposable
{
    private int disposed;

    public ChannelReader<DomainEventEnvelope> Reader => reader;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            onDispose();
        }
    }
}

public sealed class ParleyMcpEventMonitor : IAsyncDisposable
{
    public const string LatestBatchResourceUri = "parley://vault/batches/latest";

    private readonly DaemonClient client;
    private readonly string vaultId;
    private readonly CancellationTokenSource cts = new();
    private readonly TaskCompletionSource<bool> firstHelloTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<Guid, ChannelWriter<DomainEventEnvelope>> waiters = new();
    private readonly ConcurrentDictionary<string, McpServer> resourceSubscriptions = new(StringComparer.Ordinal);
    private readonly Lock latestLock = new();
    private BatchDispatchedPayload? latestBatch;
    // Guarded by latestLock. recentBatches is a small oldest-first ring of batches recorded on the
    // CURRENT daemon incarnation, consumed by wait_for_batch so a repeated call blocks for the next
    // dispatch instead of re-serving the same batch (BUG-11). latestBatch stays intact for the
    // parley://vault/batches/latest resource. currentInstanceId tracks the incarnation: a hello from
    // a different instance_id means the daemon restarted (new seq ring/batch history), so the ring is
    // cleared — while a same-daemon reconnect keeps unconsumed batches, because StreamEventsAsync
    // replays with since_seq=lastSeq and would otherwise skip them (MIN-CLI-2).
    private readonly List<BatchDispatchedPayload> recentBatches = [];
    private const int MaxRecentBatches = 16;
    private string? currentInstanceId;
    private Task? loopTask;
    private int disposed;

    public ParleyMcpEventMonitor(DaemonClient client, string vaultId)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultId);

        this.client = client;
        this.vaultId = vaultId;
    }

    public BatchDispatchedPayload? LatestBatch
    {
        get
        {
            lock (latestLock)
            {
                return latestBatch;
            }
        }
    }

    /// <summary>
    /// Returns the oldest unconsumed batch matching the headless filter and removes it from the
    /// recent-batch ring. WaitForBatchAsync uses this to close the window between
    /// EnsureConnectedAsync and SubscribeEvents (a dispatch processed by the pump before the waiter
    /// channel is registered would otherwise be lost) AND so a repeated wait_for_batch call blocks
    /// for the next dispatch instead of re-serving the same batch (BUG-11). Only batches recorded on
    /// the current daemon incarnation are present — the ring is cleared on an instance_id change.
    /// </summary>
    public BatchDispatchedPayload? TryConsumeRecentBatch(bool headlessOnly)
    {
        lock (latestLock)
        {
            for (var i = 0; i < recentBatches.Count; i++)
            {
                var candidate = recentBatches[i];

                if (headlessOnly && !string.IsNullOrWhiteSpace(candidate.TargetPtySessionId))
                {
                    continue;
                }

                recentBatches.RemoveAt(i);
                return candidate;
            }

            return null;
        }
    }

    /// <summary>
    /// Marks a batch delivered through the live subscription as consumed so a later wait_for_batch
    /// catch-up does not re-serve it (BUG-11). No-op when the batch is not in the ring (already
    /// consumed or evicted).
    /// </summary>
    public void MarkBatchConsumed(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return;
        }

        lock (latestLock)
        {
            for (var i = recentBatches.Count - 1; i >= 0; i--)
            {
                if (string.Equals(recentBatches[i].BatchId, batchId, StringComparison.Ordinal))
                {
                    recentBatches.RemoveAt(i);
                }
            }
        }
    }

    public void Start()
    {
        loopTask ??= Task.Run(() => RunLoopAsync(cts.Token));
    }

    public async Task EnsureConnectedAsync(CancellationToken ct)
    {
        Start();

        if (firstHelloTcs.Task.IsCompleted)
        {
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await firstHelloTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Fallback after 5s timeout so tools are not permanently blocked if WS handshake lags.
        }
    }

    public ParleyMcpEventSubscription SubscribeEvents()
    {
        Start();

        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<DomainEventEnvelope>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        waiters[id] = channel.Writer;

        if (Volatile.Read(ref disposed) != 0)
        {
            if (waiters.TryRemove(id, out var removed))
            {
                removed.TryComplete();
            }
        }

        return new(channel.Reader, () =>
        {
            if (waiters.TryRemove(id, out var writer))
            {
                writer.TryComplete();
            }
        });
    }

    public void SubscribeResource(string uri, McpServer server)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentNullException.ThrowIfNull(server);
        Start();
        resourceSubscriptions[uri] = server;
    }

    public void UnsubscribeResource(string uri)
    {
        if (!string.IsNullOrWhiteSpace(uri))
        {
            resourceSubscriptions.TryRemove(uri, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);

        foreach (var pair in waiters)
        {
            if (waiters.TryRemove(pair.Key, out var writer))
            {
                writer.TryComplete();
            }
        }

        resourceSubscriptions.Clear();
        firstHelloTcs.TrySetCanceled();

        if (loopTask is not null)
        {
            try
            {
                await loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        cts.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        long? resumeSeq = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await foreach (var envelope in client.StreamEventsAsync(vaultId, resumeSeq, reconnectOnDisconnect: true, ct).ConfigureAwait(false))
                    {
                        if (envelope.Seq > (resumeSeq ?? -1))
                        {
                            resumeSeq = envelope.Seq;
                        }

                        if (string.Equals(envelope.Event, "hello", StringComparison.Ordinal))
                        {
                            string? instanceId = null;

                            if (envelope.Payload is { ValueKind: JsonValueKind.Object } helloPayload)
                            {
                                instanceId = helloPayload.TryGetProperty("instance_id", out var iid) && iid.ValueKind == JsonValueKind.String
                                    ? iid.GetString()
                                    : null;
                            }

                            lock (latestLock)
                            {
                                // Incarnation tracking (MIN-CLI-2): a hello from a DIFFERENT instance_id
                                // means the daemon restarted — its seq ring and batch history are gone, so
                                // unconsumed recent batches from the previous incarnation are stale and must
                                // not be re-served. A reconnect to the SAME instance keeps them: the stream
                                // resumes with since_seq=lastSeq, which skips already-covered events, so the
                                // ring is the only place they survive.
                                if (!string.IsNullOrEmpty(instanceId) && !string.Equals(instanceId, currentInstanceId, StringComparison.Ordinal))
                                {
                                    currentInstanceId = instanceId;
                                    recentBatches.Clear();
                                }
                            }

                            firstHelloTcs.TrySetResult(true);
                            continue;
                        }

                        if (string.Equals(envelope.Event, "batch.dispatched", StringComparison.Ordinal))
                        {
                            var batchPayload = await TryResolveBatchPayloadAsync(envelope, ct).ConfigureAwait(false);

                            if (batchPayload is not null)
                            {
                                lock (latestLock)
                                {
                                    latestBatch = batchPayload;
                                    recentBatches.Add(batchPayload);

                                    while (recentBatches.Count > MaxRecentBatches)
                                    {
                                        recentBatches.RemoveAt(0);
                                    }
                                }

                                await NotifyLatestBatchSubscribersAsync(ct).ConfigureAwait(false);
                            }
                        }

                        foreach (var pair in waiters)
                        {
                            pair.Value.TryWrite(envelope);
                        }
                    }

                    break; // Stream ended cleanly (only reachable via cancellation with reconnect on).
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Transient pump fault (e.g. malformed frame): log and restart the stream from
                    // the last observed seq instead of killing the monitor.
                    await Console.Error.WriteLineAsync($"mcp: event stream fault ({ex.Message}); continuing");

                    try
                    {
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            foreach (var pair in waiters)
            {
                if (waiters.TryRemove(pair.Key, out var writer))
                {
                    writer.TryComplete();
                }
            }
        }
    }

    private async Task<BatchDispatchedPayload?> TryResolveBatchPayloadAsync(DomainEventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Payload is { ValueKind: JsonValueKind.Object } element)
        {
            try
            {
                var parsed = element.Deserialize(ParleyJsonContext.Default.BatchDispatchedPayload);

                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch
            {
                // Fall back to REST fetch below.
            }
        }

        if (string.IsNullOrWhiteSpace(envelope.BatchId))
        {
            return null;
        }

        try
        {
            var manifest = await client.GetBatchAsync(vaultId, envelope.BatchId, contextLines: 0, ct).ConfigureAwait(false);

            return new()
            {
                BatchId = manifest.BatchId,
                VaultId = manifest.VaultId,
                TargetPtySessionId = manifest.TargetPtySessionId,
                ThreadCount = manifest.Items.Count,
                ThreadIds = [.. manifest.Items.Select(static i => i.ThreadId)],
                Files = [.. manifest.Items.Select(static i => i.FilePath).Distinct(StringComparer.Ordinal)],
                CreatedAtUtc = manifest.CreatedAtUtc
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task NotifyLatestBatchSubscribersAsync(CancellationToken ct)
    {
        if (!resourceSubscriptions.TryGetValue(LatestBatchResourceUri, out var server))
        {
            return;
        }

        try
        {
            // serializerOptions: null → SDK falls back to McpJsonUtilities.DefaultOptions, which carries
            // source-generated contracts for ResourceUpdatedNotificationParams (internal JsonContext is not accessible).
            await server.SendNotificationAsync(
                NotificationMethods.ResourceUpdatedNotification,
                new ResourceUpdatedNotificationParams { Uri = LatestBatchResourceUri },
                serializerOptions: null,
                ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore notification failures if MCP client disconnected.
        }
    }
}
