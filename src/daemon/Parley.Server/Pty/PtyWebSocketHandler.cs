using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Parley.Pty;
using Parley.Server.Models;

namespace Parley.Server.Pty;

/// <summary>
/// Binary WebSocket loop for /v1/pty/{sessionId}/stream. Frame opcodes: 0x00 raw PTY bytes,
/// 0x01 UTF-8 JSON control frames. Live output is paused above the 512 KiB unacknowledged
/// high-water mark and resumes once acks drop it below half.
/// </summary>
public static class PtyWebSocketHandler
{
    public const int HighWatermark = 512 * 1024;
    private const int ResumeWatermark = HighWatermark / 2;
    private const int ReplayChunkSize = 16 * 384;
    private const int MaxInboundMessage = 1024 * 1024;

    public static async Task HandleAsync(WebSocket webSocket, IPtySession session, bool replay, CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A stopped process must not leave native cleanup waiting forever on a client
        // that no longer reads. Healthy clients still get all output before exited.
        using CancellationTokenRegistration stoppingRegistration = session.Stopping.Register(() => linkedCts.CancelAfter(TimeSpan.FromSeconds(5)));
        using var backpressure = new BackpressureGate(session.Stopping);
        var channel = Channel.CreateBounded<OutputChunk>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = true
        });
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? subscription = null;
        Task sendTask = Task.CompletedTask;
        Task receiveTask = Task.CompletedTask;

        try
        {
            subscription = session.SubscribeOutput(chunk =>
            {
                for (int offset = 0; offset < chunk.Length; offset += ReplayChunkSize)
                {
                    int length = Math.Min(ReplayChunkSize, chunk.Length - offset);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(length + 1);
                    bool queued = false;
                    try
                    {
                        buffer[0] = 0x00;
                        chunk.Span.Slice(offset, length).CopyTo(buffer.AsSpan(1));
                        channel.Writer.WriteAsync(new OutputChunk(buffer, length + 1), linkedCts.Token).AsTask().GetAwaiter().GetResult();
                        queued = true;
                    }
                    catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (ChannelClosedException) when (linkedCts.IsCancellationRequested)
                    {
                        return;
                    }
                    finally
                    {
                        if (!queued)
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
            }, code =>
            {
                exitedTcs.TrySetResult(code);
                channel.Writer.TryComplete();
            }, out byte[] snapshot);

            // Acks must be received during replay too, otherwise a full scrollback can
            // exhaust the window before the live pump has even started.
            receiveTask = ReceiveInboundAsync(webSocket, session, backpressure.Ack, linkedCts.Token);
            sendTask = PumpOutboundAsync(webSocket, session, replay ? snapshot : null, channel.Reader, exitedTcs.Task, backpressure, linkedCts.Token);
            Task completed = await Task.WhenAny(sendTask, receiveTask).ConfigureAwait(false);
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
        catch (OperationCanceledException exception) when (linkedCts.IsCancellationRequested && exception.CancellationToken == linkedCts.Token)
        {
            // A deadline must not look like a successful drain: abort rather than
            // sending exited after discarding undelivered output.
            webSocket.Abort();
        }
        catch (WebSocketException) when (webSocket.State is WebSocketState.Aborted or WebSocketState.Closed)
        {
            // The transport disappeared; the PTY remains available for reattachment.
        }
        finally
        {
            // Cancellation releases a producer blocked inside the subscription lock.
            // Only then is it safe to unsubscribe or return queued pooled buffers.
            await linkedCts.CancelAsync().ConfigureAwait(false);
            channel.Writer.TryComplete();
            subscription?.Dispose();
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
            finally
            {
                while (channel.Reader.TryRead(out OutputChunk chunk))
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
        }
    }

    private static async Task PumpOutboundAsync(
        WebSocket webSocket,
        IPtySession session,
        byte[]? snapshot,
        ChannelReader<OutputChunk> reader,
        Task<int> exitTask,
        BackpressureGate backpressure,
        CancellationToken cancellationToken)
    {
        if (snapshot is not null)
        {
            await SendControlAsync(webSocket, new PtyControlFrame
            {
                Type = "replay_start",
                BufferedBytes = snapshot.Length,
                Cols = session.Columns,
                Rows = session.Rows
            }, cancellationToken).ConfigureAwait(false);

            byte[] frame = ArrayPool<byte>.Shared.Rent(ReplayChunkSize + 1);
            try
            {
                frame[0] = 0x00;
                for (int offset = 0; offset < snapshot.Length; offset += ReplayChunkSize)
                {
                    int length = Math.Min(ReplayChunkSize, snapshot.Length - offset);
                    snapshot.AsSpan(offset, length).CopyTo(frame.AsSpan(1));
                    await backpressure.ReserveAsync(length, cancellationToken).ConfigureAwait(false);
                    await webSocket.SendAsync(frame.AsMemory(0, length + 1), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }

            await SendControlAsync(webSocket, new PtyControlFrame { Type = "replay_end" }, cancellationToken).ConfigureAwait(false);
        }

        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out OutputChunk chunk))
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

        int exitCode = await exitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        await SendControlAsync(webSocket, new PtyControlFrame { Type = "exited", ExitCode = exitCode }, cancellationToken).ConfigureAwait(false);
        await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session exited", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReceiveInboundAsync(
        WebSocket webSocket,
        IPtySession session,
        Action<long> onAck,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxInboundMessage);

        try
        {
            while ((webSocket.State is WebSocketState.Open or WebSocketState.CloseSent) && !cancellationToken.IsCancellationRequested)
            {
                int filled = 0;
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

                byte frameType = buffer[0];

                if (frameType == 0x00)
                {
                    if (filled > 1)
                    {
                        await session.WriteInputAsync(buffer.AsMemory(1, filled - 1), cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (frameType == 0x01)
                {
                    DispatchControlFrame(session, buffer.AsSpan(1, filled - 1), onAck);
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
        PtyControlFrame? control = JsonSerializer.Deserialize(json, ParleyServerJsonContext.Compact.PtyControlFrame);
        if (control is null)
        {
            return;
        }

        switch (control.Type)
        {
            case "resize" when control.Cols is int cols && control.Rows is int rows:
                session.Resize(cols, rows);
                break;
            case "signal" when control.Signal is string signal:
                session.SendSignal(signal);
                break;
            case "ack" when control.Bytes is long bytes:
                onAck(bytes);
                break;
        }
    }

    private static async Task SendControlAsync(WebSocket webSocket, PtyControlFrame control, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        buffer.GetSpan(1)[0] = 0x01;
        buffer.Advance(1);
        using var writer = new Utf8JsonWriter(buffer);
        JsonSerializer.Serialize(writer, control, ParleyServerJsonContext.Compact.PtyControlFrame);
        writer.Flush();
        await webSocket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
    }

    private sealed class BackpressureGate : IDisposable
    {
        private readonly object syncLock = new();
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
                    long unacked = sent - acked;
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

    private readonly record struct OutputChunk(byte[] Buffer, int Length);
}
