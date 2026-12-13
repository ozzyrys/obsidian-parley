using System.Buffers;

namespace Parley.Pty;

/// <summary>
/// Lock-guarded circular byte buffer for PTY scrollback. The backing array is rented from
/// <see cref="ArrayPool{T}"/> for the lifetime of the buffer. Snapshots are aligned so they
/// never start or end mid-UTF-8-sequence and never contain a dangling CSI escape sequence.
/// </summary>
public sealed class PtyRingBuffer : IDisposable
{
    private sealed class Subscription(PtyRingBuffer owner, Subscriber subscriber) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.syncLock)
            {
                owner.subscribers.Remove(subscriber);
            }
        }
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private const int DefaultCapacity = 2 * 1024 * 1024;

    private readonly byte[] storage;
    private readonly object syncLock = new();
    private readonly List<Subscriber> subscribers = [];
    private int head;
    private int count;
    private int prefixEscapeState;
    private bool exited;
    private int? exitCode;
    private long lastOutputTicks;
    private bool disposed;

    private int Capacity { get; }

    /// <summary>
    /// UTC time of the most recent non-empty output write into the buffer, or null before
    /// the first byte arrives. Written under <see cref="syncLock"/> and read lock-free via
    /// a volatile tick value, so polling never contends with the output pump.
    /// </summary>
    public DateTimeOffset? LastOutputUtc
    {
        get
        {
            var ticks = Volatile.Read(ref lastOutputTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    private sealed record Subscriber(Action<ReadOnlyMemory<byte>> OnOutput, Action<int?>? OnExited);

    public PtyRingBuffer(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        storage = ArrayPool<byte>.Shared.Rent(capacity);
    }

    /// <summary>
    /// Appends bytes and synchronously publishes them under the subscription lock. Callback
    /// memory is borrowed until the callback returns; subscribers retaining it must copy it.
    /// </summary>
    public void Write(ReadOnlyMemory<byte> chunk)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        lock (syncLock)
        {
            ThrowIfDisposed();
            if (exited)
            {
                throw new InvalidOperationException("Cannot write output after the stream has exited.");
            }

            Volatile.Write(ref lastOutputTicks, DateTimeOffset.UtcNow.UtcTicks);

            var data = chunk.Span;
            var evicted = (int)Math.Min(count, Math.Max(0L, (long)count + data.Length - Capacity));
            var readStart = (head - count + Capacity) % Capacity;
            var firstEvicted = Math.Min(evicted, Capacity - readStart);
            AdvanceEscapeState(storage.AsSpan(readStart, firstEvicted), ref prefixEscapeState);
            AdvanceEscapeState(storage.AsSpan(0, evicted - firstEvicted), ref prefixEscapeState);

            if (data.Length > Capacity)
            {
                AdvanceEscapeState(data[..^Capacity], ref prefixEscapeState);
                data = data[^Capacity..];
            }

            var first = Math.Min(data.Length, Capacity - head);
            data[..first].CopyTo(storage.AsSpan(head));
            data[first..].CopyTo(storage);
            head = (head + data.Length) % Capacity;
            count = Math.Min(count + data.Length, Capacity);

            foreach (var subscriber in subscribers)
            {
                subscriber.OnOutput(chunk);
            }
        }
    }

    /// <summary>
    /// Returns a byte[] copy of the current contents aligned to UTF-8 and CSI boundaries:
    /// leading continuation bytes are skipped, a dangling leading CSI prefix is dropped,
    /// a trailing incomplete CSI sequence is trimmed, and a trailing incomplete UTF-8
    /// sequence is removed.
    /// </summary>
    public byte[] SnapshotValidUtf8AndCsi()
    {
        lock (syncLock)
        {
            ThrowIfDisposed();
            return SnapshotLocked();
        }
    }

    /// <summary>
    /// Captures a replay snapshot and registers the live subscriber under the same lock,
    /// guaranteeing strict byte ordering with no gap or duplication between replay and live.
    /// If the stream already exited, <paramref name="onExited"/> fires immediately.
    /// </summary>
    public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int?>? onExited, out byte[] replaySnapshot)
    {
        ArgumentNullException.ThrowIfNull(onOutput);

        lock (syncLock)
        {
            ThrowIfDisposed();
            var data = CopyLocked();
            var (start, end) = AlignedRange(data, prefixEscapeState);
            replaySnapshot = start == 0 && end == data.Length ? data : data[start..end];

            // A terminal decoder can continue a trailing UTF-8/CSI fragment in the live
            // stream, but the replay itself must end at a complete boundary.
            if (end < data.Length)
            {
                onOutput(data.AsMemory(end));
            }

            if (exited)
            {
                onExited?.Invoke(exitCode);
                return NullDisposable.Instance;
            }

            var subscriber = new Subscriber(onOutput, onExited);
            subscribers.Add(subscriber);
            return new Subscription(this, subscriber);
        }
    }

    /// <summary>Marks the stream as finished and fires onExited exactly once per subscriber.</summary>
    public void NotifyExited(int? code)
    {
        lock (syncLock)
        {
            if (exited)
            {
                return;
            }

            exited = true;
            exitCode = code;
            foreach (var subscriber in subscribers)
            {
                subscriber.OnExited?.Invoke(code);
            }

            subscribers.Clear();
        }
    }

    public void Dispose()
    {
        lock (syncLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            subscribers.Clear();
        }

        ArrayPool<byte>.Shared.Return(storage);
    }

    private byte[] SnapshotLocked()
    {
        var data = CopyLocked();
        var (start, end) = AlignedRange(data, prefixEscapeState);
        return start == 0 && end == data.Length ? data : data[start..end];
    }

    private byte[] CopyLocked()
    {
        if (count == 0)
        {
            return [];
        }

        var readStart = (head - count + Capacity) % Capacity;
        var data = new byte[count];
        var first = Math.Min(count, Capacity - readStart);
        storage.AsSpan(readStart, first).CopyTo(data);
        storage.AsSpan(0, count - first).CopyTo(data.AsSpan(first));
        return data;
    }

    private static (int Start, int End) AlignedRange(ReadOnlySpan<byte> data, int prefixState)
    {
        var start = 0;
        var end = data.Length;
        if (prefixState == 1 && start < end && data[start] == '[')
        {
            prefixState = 2;
            start++;
        }

        if (prefixState == 2)
        {
            while (start < end && data[start] is not (>= 0x40 and <= 0x7E) && data[start] != 0x1B)
            {
                start++;
            }

            if (start < end && data[start] != 0x1B)
            {
                start++;
            }
        }

        while (start < end && (data[start] & 0xC0) == 0x80)
        {
            start++;
        }

        for (var i = end - 1; i >= start; i--)
        {
            if (data[i] != 0x1B)
            {
                continue;
            }

            if (i == end - 1 || (data[i + 1] == '[' && FindCsiFinalByte(data, i + 2) < 0))
            {
                end = i;
            }

            break;
        }

        if (start < end)
        {
            var sequenceStart = end - 1;
            while (sequenceStart > start && (data[sequenceStart] & 0xC0) == 0x80)
            {
                sequenceStart--;
            }

            var lead = data[sequenceStart];
            var expected = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC2 ? 2 : 1;
            if (end - sequenceStart < expected)
            {
                end = sequenceStart;
            }
        }

        return (start, end);
    }

    private static int FindCsiFinalByte(ReadOnlySpan<byte> data, int from)
    {
        for (var i = from; i < data.Length; i++)
        {
            if (data[i] is >= 0x40 and <= 0x7E)
            {
                return i;
            }

            if (data[i] == 0x1B)
            {
                break;
            }
        }

        return -1;
    }

    private static void AdvanceEscapeState(ReadOnlySpan<byte> data, ref int state)
    {
        foreach (var value in data)
        {
            state = value == 0x1B ? 1
                : state == 1 && value == '[' ? 2
                : state == 2 && value is not (>= 0x40 and <= 0x7E) ? 2
                : 0;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }
}
