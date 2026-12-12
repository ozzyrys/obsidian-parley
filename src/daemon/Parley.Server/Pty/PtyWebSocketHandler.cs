using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Parley.Pty;
using Parley.Server.Models;

namespace Parley.Server.Pty;

/// <summary>
/// Binary WebSocket loop for /v1/pty/{sessionId}/stream. Frame opcodes: 0x00 raw PTY bytes,
/// 0x01 UTF-8 JSON control frames. Live output is paused above the 512 KiB unacknowledged
/// high-water mark and resumes once acks drop it below half. A subscriber that stops reading
/// or acking is dropped on delivery-queue overflow instead of blocking the PTY producer;
/// it reconnects with ?replay=true to recover the missed output from the ring buffer.
/// </summary>
public static class PtyWebSocketHandler
{
    private sealed class BackpressureGate : IDisposable
    {
        private readonly Lock syncLock = new();
        private readonly SemaphoreSlim semaphore = new(0, 1);
        private readonly CancellationToken stopping;
        private readonly CancellationTokenRegistration stoppingRegistration;
        private long sent;
        private long acked;
        private bool paused;
        private bool signaled;

        public BackpressureGate(CancellationToken stopping)
        {
            this.stopping = stopping;
            stoppingRegistration = stopping.Register(Signal);
        }

        public void Ack(long bytes)
        {
            lock (syncLock)
            {
                acked = Math.Max(acked, Math.Min(bytes, sent));
                if (sent - acked < ResumeWatermark)
                {
                    Signal();
                }
            }
        }

        public async ValueTask ReserveAsync(int length, CancellationToken cancellationToken)
        {
            while (true)
            {
                lock (syncLock)
                {
                    var unacked = sent - acked;
                    if (stopping.IsCancellationRequested || ((!paused || unacked < ResumeWatermark) && unacked + length <= HighWatermark))
                    {
                        paused = false;
                        sent += length;
                        return;
                    }

                    paused = true;
                }

                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (syncLock)
                {
                    signaled = false;
                }
            }
        }

        private void Signal()
        {
            lock (syncLock)
            {
                if (!signaled)
                {
                    signaled = true;
                    semaphore.Release();
                }
            }
        }

        public void Dispose()
        {
            stoppingRegistration.Dispose();
            semaphore.Dispose();
        }
    }

    public const int HighWatermark = 512 * 1024;
    private const int ResumeWatermark = HighWatermark / 2;
    private const int ReplayChunkSize = 16 * 384;
    private const int MaxInboundMessage = 1024 * 1024;

    public static async Task HandleAsync(WebSocket webSocket, IPtySession session, bool replay, CancellationToken cancellationToken, ILogger? logger = null)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A stopped process must not leave native cleanup waiting forever on a client
        // that no longer reads. Healthy clients still get all output before exited.
        await using var stoppingRegistration = session.Stopping.Register(() => linkedCts.CancelAfter(TimeSpan.FromSeconds(5)));
        using var backpressure = new BackpressureGate(session.Stopping);
        var channel = Channel.CreateBounded<OutputChunk>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = true
        });
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var overflowTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? subscription = null;
        var sendTask = Task.CompletedTask;
        var receiveTask = Task.CompletedTask;

        try
        {
            subscription = session.SubscribeOutput(chunk =>
            {
                for (var offset = 0; offset < chunk.Length; offset += ReplayChunkSize)
                {
                    var length = Math.Min(ReplayChunkSize, chunk.Length - offset);
                    var buffer = ArrayPool<byte>.Shared.Rent(length + 1);
                    buffer[0] = 0x00;
                    chunk.Span.Slice(offset, length).CopyTo(buffer.AsSpan(1));
                    if (!channel.Writer.TryWrite(new(buffer, length + 1)))
                    {
                        // Slow-client drop (BUG-10): never block the ring-buffer publisher.
                        // Overflow marks this subscriber for disconnection; the client
                        // reconnects with ?replay=true to recover missed output. A failed
                        // TryWrite on a completed channel (teardown race) is harmless here.
                        ArrayPool<byte>.Shared.Return(buffer);
                        overflowTcs.TrySetResult();
                        return;
                    }
                }
            }, code =>
            {
                exitedTcs.TrySetResult(code);
                channel.Writer.TryComplete();
            }, out var snapshot);

            // Acks must be received during replay too, otherwise a full scrollback can
            // exhaust the window before the live pump has even started.
            receiveTask = ReceiveInboundAsync(webSocket, session, backpressure.Ack, linkedCts.Token, logger);
            sendTask = PumpOutboundAsync(webSocket, session, replay ? snapshot : null, channel.Reader, exitedTcs.Task, backpressure, linkedCts.Token);
            var completed = await Task.WhenAny(sendTask, receiveTask, overflowTcs.Task).ConfigureAwait(false);

            if (completed == overflowTcs.Task)
            {
                // The per-client delivery queue overflowed: this client stopped reading
                // or acking. Cancel the pump and drop the connection so the PTY read loop
                // and co-subscribers are never blocked; the client reconnects with
                // ?replay=true to recover the missed output from the ring buffer.
                logger?.LogWarning("Dropped slow PTY subscriber: the delivery queue overflowed; the client must reconnect with ?replay=true.");
                await linkedCts.CancelAsync().ConfigureAwait(false);
                webSocket.Abort();
            }
            else
            {
                await completed.ConfigureAwait(false);

                if (completed == sendTask && !receiveTask.IsCompleted)
                {
                    try
                    {
                        await receiveTask.WaitAsync(TimeSpan.FromSeconds(2), linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // The peer did not answer our close frame within the handshake window.
                    }
                }
            }
        }
        catch (OperationCanceledException exception) when (linkedCts.IsCancellationRequested && exception.CancellationToken == linkedCts.Token)
        {
            // A deadline must not look like a successful drain: abort rather than
            // sending exited after discarding undelivered output.
            logger?.LogWarning(exception, "PTY stream aborted before the output drain completed.");
            webSocket.Abort();
        }
        catch (WebSocketException) when (webSocket.State is WebSocketState.Aborted or WebSocketState.Closed)
        {
            // The transport disappeared; the PTY remains available for reattachment.
            logger?.LogInformation("PTY stream transport closed; the session remains available for reattachment.");
        }
        finally
        {
            // Cancellation releases a producer blocked inside the subscription lock.
            // Only then is it safe to unsubscribe or return queued pooled buffers.
            await linkedCts.CancelAsync().ConfigureAwait(false);
            channel.Writer.TryComplete();
            subscription?.Dispose();
            Exception? teardownFailure = null;
            try
            {
                await Task.WhenAll(sendTask, receiveTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (linkedCts.IsCancellationRequested && exception.CancellationToken == linkedCts.Token)
            {
            }
            catch (WebSocketException) when (webSocket.State is WebSocketState.Aborted or WebSocketState.Closed)
            {
            }
            catch (ObjectDisposedException) when (webSocket.State is WebSocketState.Aborted or WebSocketState.Closed)
            {
            }
            catch (Exception exception)
            {
                // Observe the faulted task so the close handshake below still runs; the
                // exception is rethrown after cleanup instead of skipping it (BUG-09).
                teardownFailure = exception;
            }
            finally
            {
                while (channel.Reader.TryRead(out var chunk))
                {
                    ArrayPool<byte>.Shared.Return(chunk.Buffer);
                }
            }

            if (webSocket.State == WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (closeCts.IsCancellationRequested)
                {
                }
                catch (WebSocketException) when (webSocket.State is WebSocketState.Aborted or WebSocketState.Closed)
                {
                }
            }

            if (teardownFailure is not null)
            {
                ExceptionDispatchInfo.Capture(teardownFailure).Throw();
            }
        }
    }

    private static async Task PumpOutboundAsync(WebSocket webSocket, IPtySession session, byte[]? snapshot, ChannelReader<OutputChunk> reader, Task<int> exitTask, BackpressureGate backpressure, CancellationToken cancellationToken)
    {
        if (snapshot is not null)
        {
            await SendControlAsync(webSocket, new()
            {
                Type = "replay_start",
                BufferedBytes = snapshot.Length,
                Cols = session.Columns,
                Rows = session.Rows
            }, cancellationToken).ConfigureAwait(false);

            var frame = ArrayPool<byte>.Shared.Rent(ReplayChunkSize + 1);
            try
            {
                frame[0] = 0x00;
                for (var offset = 0; offset < snapshot.Length; offset += ReplayChunkSize)
                {
                    var length = Math.Min(ReplayChunkSize, snapshot.Length - offset);
                    snapshot.AsSpan(offset, length).CopyTo(frame.AsSpan(1));
                    await backpressure.ReserveAsync(length, cancellationToken).ConfigureAwait(false);
                    await webSocket.SendAsync(frame.AsMemory(0, length + 1), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }

            await SendControlAsync(webSocket, new() { Type = "replay_end" }, cancellationToken).ConfigureAwait(false);
        }

        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var chunk))
            {
                try
                {
                    await backpressure.ReserveAsync(chunk.Length - 1, cancellationToken).ConfigureAwait(false);
                    await webSocket.SendAsync(chunk.Buffer.AsMemory(0, chunk.Length), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk.Buffer);
                }
            }
        }

        var exitCode = await exitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        await SendControlAsync(webSocket, new() { Type = "exited", ExitCode = exitCode }, cancellationToken).ConfigureAwait(false);
        await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session exited", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReceiveInboundAsync(WebSocket webSocket, IPtySession session, Action<long> onAck, CancellationToken cancellationToken, ILogger? logger)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxInboundMessage);

        try
        {
            while (webSocket.State is WebSocketState.Open or WebSocketState.CloseSent && !cancellationToken.IsCancellationRequested)
            {
                var filled = 0;
                ValueWebSocketReceiveResult result;

                do
                {
                    if (filled >= MaxInboundMessage)
                    {
                        throw new WebSocketException("Inbound PTY frame exceeds maximum size.");
                    }

                    result = await webSocket.ReceiveAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    filled += result.Count;
                }
                while (!result.EndOfMessage);

                if (filled < 1)
                {
                    continue;
                }

                var frameType = buffer[0];

                if (frameType == 0x00)
                {
                    if (filled > 1)
                    {
                        await session.WriteInputAsync(buffer.AsMemory(1, filled - 1), cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (frameType == 0x01)
                {
                    try
                    {
                        DispatchControlFrame(session, buffer.AsSpan(1, filled - 1), onAck);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // A malformed control frame (bad JSON, out-of-range cols/rows,
                        // unknown signal, failed native resize) must never tear down the
                        // stream: log it, ignore the frame and keep the connection alive
                        // (BUG-09). Cancellation still propagates.
                        logger?.LogWarning(exception, "Ignoring malformed PTY control frame.");
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void DispatchControlFrame(IPtySession session, ReadOnlySpan<byte> json, Action<long> onAck)
    {
        var control = JsonSerializer.Deserialize(json, ParleyServerJsonContext.Compact.PtyControlFrame);
        if (control is null)
        {
            return;
        }

        switch (control.Type)
        {
            case "resize" when control is { Cols: { } cols, Rows: { } rows }:
                session.Resize(cols, rows);
                break;
            case "signal" when control.Signal is { } signal:
                session.SendSignal(signal);
                break;
            case "ack" when control.Bytes is { } bytes:
                onAck(bytes);
                break;
        }
    }

    private static async Task SendControlAsync(WebSocket webSocket, PtyControlFrame control, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        buffer.GetSpan(1)[0] = 0x01;
        buffer.Advance(1);
        await using var writer = new Utf8JsonWriter(buffer);
        JsonSerializer.Serialize(writer, control, ParleyServerJsonContext.Compact.PtyControlFrame);
        await writer.FlushAsync(cancellationToken);
        await webSocket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct OutputChunk(byte[] Buffer, int Length);
}
