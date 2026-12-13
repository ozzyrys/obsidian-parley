using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Parley.Core.Models;
using Parley.Core.Serialization;
using Parley.Core.Services;

namespace Parley.Server.Events;

public sealed class DomainEventHub : IDomainEventSink, IAsyncDisposable
{
    private sealed class VaultEventStream(string vaultId)
    {
        private readonly Lock gate = new();
        private readonly RingEntry[] ring = new RingEntry[RingCapacity];
        private readonly Dictionary<Guid, ChannelWriter<byte[]>> subscribers = [];
        private long seq;
        private int writeIndex;
        private int count;

        public void Publish(string eventName, string? filePath, string? threadId, string? batchId, byte[]? payload = null)
        {
            byte[] utf8Payload;
            ChannelWriter<byte[]>[] targets;

            lock (gate)
            {
                var nextSeq = ++seq;
                JsonElement? payloadElement = null;

                if (payload is not null)
                {
                    // Clone detaches the element so the parsed document is disposed
                    // immediately instead of leaking one per published event (MIN-SRV-1).
                    using var payloadDocument = JsonDocument.Parse(payload);
                    payloadElement = payloadDocument.RootElement.Clone();
                }

                DomainEventEnvelope envelope = new()
                {
                    Seq = nextSeq,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    VaultId = vaultId,
                    Event = eventName,
                    FilePath = filePath,
                    ThreadId = threadId,
                    BatchId = batchId,
                    Payload = payloadElement
                };

                utf8Payload = JsonSerializer.SerializeToUtf8Bytes(envelope, ParleyJsonContext.Compact.DomainEventEnvelope);

                ring[writeIndex] = new(nextSeq, utf8Payload);
                writeIndex = (writeIndex + 1) % RingCapacity;

                if (count < RingCapacity)
                {
                    count++;
                }

                if (subscribers.Count == 0)
                {
                    return;
                }

                targets = new ChannelWriter<byte[]>[subscribers.Count];
                subscribers.Values.CopyTo(targets, 0);
            }

            foreach(var target in targets)
            {
                target.TryWrite(utf8Payload);
            }
        }

        public (long CurrentSeq, List<byte[]> ReplayFrames) SubscribeWithReplay(Guid subscriberId, ChannelWriter<byte[]> writer, long? sinceSeq)
        {
            lock (gate)
            {
                subscribers[subscriberId] = writer;
                List<byte[]> replay = [];

                if(sinceSeq is not { } threshold || count <= 0)
                {
                    return (seq, replay);
                }

                var start = (writeIndex - count + RingCapacity) % RingCapacity;

                for (var i = 0; i < count; i++)
                {
                    var entry = ring[(start + i) % RingCapacity];

                    if (entry.Seq > threshold)
                    {
                        replay.Add(entry.Payload);
                    }
                }

                return (seq, replay);
            }
        }

        public void Unsubscribe(Guid subscriberId)
        {
            lock (gate)
            {
                subscribers.Remove(subscriberId);
            }
        }

        public void CompleteAll()
        {
            ChannelWriter<byte[]>[] writers;

            lock (gate)
            {
                writers = new ChannelWriter<byte[]>[subscribers.Count];
                subscribers.Values.CopyTo(writers, 0);
                subscribers.Clear();
            }

            foreach(var writer in writers)
            {
                writer.TryComplete();
            }
        }

        private readonly record struct RingEntry(long Seq, byte[] Payload);
    }

    private const int RingCapacity = 1024;
    private readonly ConcurrentDictionary<string, VaultEventStream> streams = new(StringComparer.Ordinal);
    private readonly string instanceId = Guid.NewGuid().ToString("N");

    private int activeWsCount;
    private int uiWsCount;
    private volatile bool disposed;

    public int ActiveWebSocketCount => Volatile.Read(ref activeWsCount);

    /// <summary>Number of open /v1/events connections tagged client=ui (Obsidian plugin).</summary>
    public int UiClientCount => Volatile.Read(ref uiWsCount);

    public void Publish(string vaultId, string eventName, string? filePath = null, string? threadId = null, string? batchId = null, byte[]? payload = null)
    {
        if (disposed || string.IsNullOrWhiteSpace(vaultId))
        {
            return;
        }

        var stream = streams.GetOrAdd(vaultId, static id => new(id));
        stream.Publish(eventName, filePath, threadId, batchId, payload);
    }

    public async Task HandleWebSocketAsync(WebSocket webSocket, string vaultId, long? sinceSeq, bool isUiClient, CancellationToken cancellationToken, Action? onUiClientRegistered = null)
    {
        Interlocked.Increment(ref activeWsCount);

        if (isUiClient)
        {
            Interlocked.Increment(ref uiWsCount);
            onUiClientRegistered?.Invoke();
        }

        var stream = streams.GetOrAdd(vaultId, static id => new(id));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(RingCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        var subscriberId = Guid.NewGuid();
        try
        {
            var (currentSeq, replayFrames) = stream.SubscribeWithReplay(subscriberId, outbound.Writer, sinceSeq);

            var helloPayloadElement = JsonSerializer.SerializeToElement(
                new HelloPayload { InstanceId = instanceId },
                ParleyJsonContext.Compact.HelloPayload);

            DomainEventEnvelope hello = new()
            {
                Seq = currentSeq,
                TimestampUtc = DateTimeOffset.UtcNow,
                VaultId = vaultId,
                Event = "hello",
                Payload = helloPayloadElement
            };
            var helloBytes = JsonSerializer.SerializeToUtf8Bytes(hello, ParleyJsonContext.Compact.DomainEventEnvelope);

            await webSocket.SendAsync(
                helloBytes,
                WebSocketMessageType.Text,
                endOfMessage: true,
                linkedCts.Token).ConfigureAwait(false);

            foreach(var frame in replayFrames)
            {
                await webSocket.SendAsync(
                    frame,
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    linkedCts.Token).ConfigureAwait(false);
            }

            var writerTask = PumpOutboundAsync(webSocket, outbound.Reader, linkedCts.Token);
            var readerTask = DrainInboundAsync(webSocket, linkedCts.Token);

            await Task.WhenAny(writerTask, readerTask).ConfigureAwait(false);
            await linkedCts.CancelAsync().ConfigureAwait(false);

            try
            {
                await Task.WhenAll(writerTask, readerTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during connection teardown.
            }
            catch (WebSocketException)
            {
                // Client disconnected abruptly.
            }

            if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await webSocket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "Closing",
                        closeCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore close handshake errors on torn-down sockets.
                }
            }
        }
        finally
        {
            stream.Unsubscribe(subscriberId);
            outbound.Writer.TryComplete();
            Interlocked.Decrement(ref activeWsCount);

            if (isUiClient)
            {
                Interlocked.Decrement(ref uiWsCount);
            }
        }
    }

    private static async Task PumpOutboundAsync(WebSocket webSocket, ChannelReader<byte[]> reader, CancellationToken cancellationToken)
    {
        await foreach (var payload in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (webSocket.State != WebSocketState.Open)
            {
                break;
            }

            await webSocket.SendAsync(
                payload,
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DrainInboundAsync(WebSocket webSocket, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (webSocket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await webSocket.ReceiveAsync(
                    buffer.AsMemory(),
                    cancellationToken).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public ValueTask DisposeAsync()
    {
        disposed = true;

        foreach (var stream in streams.Values)
        {
            stream.CompleteAll();
        }

        streams.Clear();

        return ValueTask.CompletedTask;
    }
}
