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
    public const int RingCapacity = 1024;

    private readonly ConcurrentDictionary<string, VaultEventStream> _streams = new(StringComparer.Ordinal);
    private int _activeWsCount;
    private volatile bool _disposed;

    public int ActiveWebSocketCount => Volatile.Read(ref _activeWsCount);

    public void Publish(
        string vaultId,
        string eventName,
        string? filePath = null,
        string? threadId = null,
        string? batchId = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(vaultId))
        {
            return;
        }

        VaultEventStream stream = _streams.GetOrAdd(vaultId, static id => new VaultEventStream(id));
        stream.Publish(eventName, filePath, threadId, batchId);
    }

    public async Task HandleWebSocketAsync(
        WebSocket webSocket,
        string vaultId,
        long? sinceSeq,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeWsCount);
        VaultEventStream stream = _streams.GetOrAdd(vaultId, static id => new VaultEventStream(id));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(RingCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        Guid subscriberId = Guid.NewGuid();
        try
        {
            (long currentSeq, List<byte[]> replayFrames) = stream.SubscribeWithReplay(subscriberId, outbound.Writer, sinceSeq);

            DomainEventEnvelope hello = new()
            {
                Seq = currentSeq,
                TimestampUtc = DateTimeOffset.UtcNow,
                VaultId = vaultId,
                Event = "hello"
            };
            byte[] helloBytes = JsonSerializer.SerializeToUtf8Bytes(hello, ParleyJsonContext.Compact.DomainEventEnvelope);

            await webSocket.SendAsync(
                helloBytes,
                WebSocketMessageType.Text,
                endOfMessage: true,
                linkedCts.Token).ConfigureAwait(false);

            for (int i = 0; i < replayFrames.Count; i++)
            {
                await webSocket.SendAsync(
                    replayFrames[i],
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    linkedCts.Token).ConfigureAwait(false);
            }

            Task writerTask = PumpOutboundAsync(webSocket, outbound.Reader, linkedCts.Token);
            Task readerTask = DrainInboundAsync(webSocket, linkedCts.Token);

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
            Interlocked.Decrement(ref _activeWsCount);
        }
    }

    private static async Task PumpOutboundAsync(
        WebSocket webSocket,
        ChannelReader<byte[]> reader,
        CancellationToken cancellationToken)
    {
        await foreach (byte[] payload in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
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

    private static async Task DrainInboundAsync(
        WebSocket webSocket,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (webSocket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                ValueWebSocketReceiveResult result = await webSocket.ReceiveAsync(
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
        _disposed = true;
        foreach (VaultEventStream stream in _streams.Values)
        {
            stream.CompleteAll();
        }

        _streams.Clear();
        return ValueTask.CompletedTask;
    }

    private sealed class VaultEventStream(string vaultId)
    {
        private readonly Lock _gate = new();
        private readonly RingEntry[] _ring = new RingEntry[RingCapacity];
        private readonly Dictionary<Guid, ChannelWriter<byte[]>> _subscribers = [];
        private long _seq;
        private int _writeIndex;
        private int _count;

        public void Publish(string eventName, string? filePath, string? threadId, string? batchId)
        {
            byte[] utf8Payload;
            ChannelWriter<byte[]>[] targets;

            lock (_gate)
            {
                long nextSeq = ++_seq;
                DomainEventEnvelope envelope = new()
                {
                    Seq = nextSeq,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    VaultId = vaultId,
                    Event = eventName,
                    FilePath = filePath,
                    ThreadId = threadId,
                    BatchId = batchId
                };

                utf8Payload = JsonSerializer.SerializeToUtf8Bytes(
                    envelope,
                    ParleyJsonContext.Compact.DomainEventEnvelope);

                _ring[_writeIndex] = new RingEntry(nextSeq, utf8Payload);
                _writeIndex = (_writeIndex + 1) % RingCapacity;
                if (_count < RingCapacity)
                {
                    _count++;
                }

                if (_subscribers.Count == 0)
                {
                    return;
                }

                targets = new ChannelWriter<byte[]>[_subscribers.Count];
                _subscribers.Values.CopyTo(targets, 0);
            }

            for (int i = 0; i < targets.Length; i++)
            {
                targets[i].TryWrite(utf8Payload);
            }
        }

        public (long CurrentSeq, List<byte[]> ReplayFrames) SubscribeWithReplay(
            Guid subscriberId,
            ChannelWriter<byte[]> writer,
            long? sinceSeq)
        {
            lock (_gate)
            {
                _subscribers[subscriberId] = writer;
                List<byte[]> replay = [];

                if (sinceSeq is { } threshold && _count > 0)
                {
                    int start = (_writeIndex - _count + RingCapacity) % RingCapacity;
                    for (int i = 0; i < _count; i++)
                    {
                        RingEntry entry = _ring[(start + i) % RingCapacity];
                        if (entry.Seq > threshold)
                        {
                            replay.Add(entry.Payload);
                        }
                    }
                }

                return (_seq, replay);
            }
        }

        public void Unsubscribe(Guid subscriberId)
        {
            lock (_gate)
            {
                _subscribers.Remove(subscriberId);
            }
        }

        public void CompleteAll()
        {
            ChannelWriter<byte[]>[] writers;
            lock (_gate)
            {
                writers = new ChannelWriter<byte[]>[_subscribers.Count];
                _subscribers.Values.CopyTo(writers, 0);
                _subscribers.Clear();
            }

            for (int i = 0; i < writers.Length; i++)
            {
                writers[i].TryComplete();
            }
        }

        private readonly record struct RingEntry(long Seq, byte[] Payload);
    }
}
