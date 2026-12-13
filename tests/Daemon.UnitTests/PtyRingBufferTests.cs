using System.Diagnostics;
using System.Text;
using Parley.Pty;
using Xunit;

namespace Parley.Daemon.UnitTests;

public sealed class PtyRingBufferTests
{
    [Fact]
    public void Write_EvictsOldestOnOverflow_KeepsTail()
    {
        using var buffer = new PtyRingBuffer(4);

        buffer.Write(Encoding.ASCII.GetBytes("ABCDEFGH"));

        Assert.Equal("EFGH", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public async Task LastOutputUtc_NullUntilFirstWrite_ThenStampsAndAdvances()
    {
        using var buffer = new PtyRingBuffer(64);
        Assert.Null(buffer.LastOutputUtc);

        // An empty write carries no bytes and must not stamp an activity time.
        buffer.Write(ReadOnlyMemory<byte>.Empty);
        Assert.Null(buffer.LastOutputUtc);

        var before = DateTimeOffset.UtcNow;
        buffer.Write(Encoding.ASCII.GetBytes("first"));
        var first = buffer.LastOutputUtc;
        Assert.NotNull(first);
        Assert.InRange(first!.Value, before, DateTimeOffset.UtcNow);

        // Cross the system clock tick so a re-stamp stays observable on coarse clocks.
        await Task.Delay(25);
        buffer.Write(Encoding.ASCII.GetBytes("second"));
        var second = buffer.LastOutputUtc;
        Assert.NotNull(second);
        Assert.True(second > first, "LastOutputUtc must advance on every write.");
    }

    [Fact]
    public void Write_WrapAround_KeepsMostRecentBytes()
    {
        using var buffer = new PtyRingBuffer(8);

        buffer.Write(Encoding.ASCII.GetBytes("abcd"));
        buffer.Write(Encoding.ASCII.GetBytes("efgh"));
        // head wraps to 0 here; next write evicts the oldest quarter
        buffer.Write(Encoding.ASCII.GetBytes("ijkl"));

        Assert.Equal("efghijkl", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Write_SplitsAcrossPhysicalEnd_AdvancesHeadByEntireChunk()
    {
        using var buffer = new PtyRingBuffer(8);
        buffer.Write(Encoding.ASCII.GetBytes("abcdef"));
        buffer.Write(Encoding.ASCII.GetBytes("ghijk"));
        Assert.Equal("defghijk", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));

        buffer.Write(Encoding.ASCII.GetBytes("lm"));
        Assert.Equal("fghijklm", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Write_OversizedChunkAfterWrap_PublishesAllBytesButRetainsOnlyTail()
    {
        using var buffer = new PtyRingBuffer(4);
        buffer.Write(Encoding.ASCII.GetBytes("ab"));
        var live = new List<byte>();
        using var subscription = buffer.SubscribeOutput(chunk => live.AddRange(chunk.Span), null, out _);

        buffer.Write(Encoding.ASCII.GetBytes("cdefghi"));
        Assert.Equal("cdefghi", Encoding.ASCII.GetString(live.ToArray()));
        Assert.Equal("fghi", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Snapshot_TrimsTrailingIncompleteEmoji()
    {
        using var buffer = new PtyRingBuffer(64);

        // U+1F600 (grinning face) is F0 9F 98 80; supply only the first three bytes.
        byte[] payload = [0x61, 0xF0, 0x9F, 0x98];
        buffer.Write(payload);

        Assert.Equal("a", Encoding.UTF8.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Snapshot_TrimsTrailingIncompleteCjkLead()
    {
        using var buffer = new PtyRingBuffer(64);

        // U+4E2D (中) is E4 B8 AD; supply only the first two bytes.
        byte[] payload = [0x78, 0xE4, 0xB8];
        buffer.Write(payload);

        Assert.Equal("x", Encoding.UTF8.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Snapshot_KeepsCompleteMultibyteSequence()
    {
        using var buffer = new PtyRingBuffer(64);

        byte[] payload = [0x78, 0xE4, 0xB8, 0xAD]; // x中
        buffer.Write(payload);

        Assert.Equal("x中", Encoding.UTF8.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Snapshot_TrimsTrailingIncompleteCsi()
    {
        using var buffer = new PtyRingBuffer(64);

        // "abc" + ESC [ 3 (no final byte 0x40-0x7E) -> dangling CSI trimmed.
        byte[] payload = [0x61, 0x62, 0x63, 0x1B, 0x5B, 0x33];
        buffer.Write(payload);

        Assert.Equal("abc", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Snapshot_KeepsCompleteCsi()
    {
        using var buffer = new PtyRingBuffer(64);

        // "hi" + ESC [ 3 2 m (complete CSI) -> kept intact.
        byte[] payload = [0x68, 0x69, 0x1B, 0x5B, 0x33, 0x32, 0x6D];
        buffer.Write(payload);

        Assert.Equal(7, buffer.SnapshotValidUtf8AndCsi().Length);
    }

    [Fact]
    public void Snapshot_DropsLeadingIncompleteCsi()
    {
        using var buffer = new PtyRingBuffer(4);

        // ESC [ 3 2 with no final byte -> the whole dangling escape is dropped.
        byte[] payload = [0x1B, 0x5B, 0x33, 0x32];
        buffer.Write(payload);

        Assert.Empty(buffer.SnapshotValidUtf8AndCsi());
    }

    [Fact]
    public void Snapshot_SkipsLeadingContinuationBytes()
    {
        using var buffer = new PtyRingBuffer(4);

        // A 3-byte CJK char split so only the two continuation bytes survive eviction.
        byte[] payload = [0x61, 0xE4, 0xB8, 0xAD, 0x62]; // a中b, capacity 4 keeps last 4
        buffer.Write(payload);

        // Last 4 bytes are E4 B8 AD 62 -> complete 中 + b.
        Assert.Equal("中b", Encoding.UTF8.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Theory]
    [InlineData("\u001b", "")]
    [InlineData("abc\u001b", "abc")]
    [InlineData("\u001b[", "")]
    [InlineData("abc\u001b[", "abc")]
    public void Snapshot_TrimsBareEscapeAndCsiIntroducer(string text, string expected)
    {
        using var buffer = new PtyRingBuffer(64);
        buffer.Write(Encoding.UTF8.GetBytes(text));
        Assert.Equal(expected, Encoding.UTF8.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void Snapshot_EvictsUtf8Lead_SkipsOnlyOrphanContinuationBytes()
    {
        using var buffer = new PtyRingBuffer(3);
        buffer.Write(Encoding.UTF8.GetBytes("a中b"));
        Assert.Equal("b", Encoding.UTF8.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    public void Snapshot_EvictsCsiIntroducer_DropsTheRetainedSequenceRemainder(int capacity)
    {
        using var buffer = new PtyRingBuffer(capacity);
        buffer.Write(Encoding.ASCII.GetBytes("\u001b[31mABC"));
        Assert.Equal("ABC", Encoding.ASCII.GetString(buffer.SnapshotValidUtf8AndCsi()));
    }

    [Fact]
    public void SubscribeOutput_SnapshotThenLive_HasNoGapOrDuplication()
    {
        using var buffer = new PtyRingBuffer(64);

        buffer.Write(Encoding.ASCII.GetBytes("hello "));

        var live = new System.Collections.Generic.List<byte>();
        using var subscription = buffer.SubscribeOutput(
            chunk => live.AddRange(chunk.Span),
            onExited: null,
            out var snapshot);

        Assert.Equal("hello ", Encoding.ASCII.GetString(snapshot));

        var world = Encoding.ASCII.GetBytes("world");
        buffer.Write(world);

        Assert.Equal("world", Encoding.ASCII.GetString(live.ToArray()));
    }

    [Fact]
    public void SubscribeOutput_AfterExit_FiresOnExitedImmediately()
    {
        using var buffer = new PtyRingBuffer(64);

        buffer.Write(Encoding.ASCII.GetBytes("done"));
        buffer.NotifyExited(3);

        int? observed = null;
        var subscription = buffer.SubscribeOutput(
            _ => { },
            code => observed = code,
            out var snapshot);

        Assert.Equal("done", Encoding.ASCII.GetString(snapshot));
        Assert.Equal(3, observed);
        subscription.Dispose();
    }

    [Theory]
    [InlineData("a中", 2)]
    [InlineData("a😀", 3)]
    [InlineData("a\u001b[32mZ", 4)]
    [InlineData("a\u001b[32mZ", 2)]
    public void SubscribeOutput_TrailingFragment_IsDeliveredOnceBeforeFutureLiveBytes(string text, int split)
    {
        using var buffer = new PtyRingBuffer(64);
        var bytes = Encoding.UTF8.GetBytes(text);
        buffer.Write(bytes.AsMemory(0, split));
        var live = new List<byte>();
        using var subscription = buffer.SubscribeOutput(chunk => live.AddRange(chunk.Span), null, out var snapshot);
        Assert.Equal("a", Encoding.UTF8.GetString(snapshot));

        buffer.Write(bytes.AsMemory(split));
        Assert.Equal(bytes, snapshot.Concat(live).ToArray());
        Assert.Equal(text, new UTF8Encoding(false, true).GetString(snapshot.Concat(live).ToArray()));
    }

    [Fact]
    public async Task SubscribeOutput_ConcurrentWriter_CannotInterleaveSnapshotAndPublication()
    {
        using var buffer = new PtyRingBuffer(64);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var blocker = buffer.SubscribeOutput(_ =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        }, null, out _);
        var writer = Task.Run(() => buffer.Write(Encoding.ASCII.GetBytes("before")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var live = new List<byte>();
        Task<(IDisposable Subscription, byte[] Snapshot)> attach = Task.Run(() =>
        {
            var handle = buffer.SubscribeOutput(chunk => live.AddRange(chunk.Span), null, out var replay);
            return (handle, replay);
        });
        release.Set();
        await writer.WaitAsync(TimeSpan.FromSeconds(5));
        var (subscription, snapshot) = await attach.WaitAsync(TimeSpan.FromSeconds(5));
        using (subscription)
        {
            buffer.Write(Encoding.ASCII.GetBytes("after"));
            Assert.Equal("before", Encoding.ASCII.GetString(snapshot));
            Assert.Equal("after", Encoding.ASCII.GetString(live.ToArray()));
        }
    }

    [Fact]
    public void NotifyExited_FollowsFinalOutputAndFiresOnlyOnce()
    {
        using var buffer = new PtyRingBuffer(64);
        var observations = new List<string>();
        using var subscription = buffer.SubscribeOutput(chunk => observations.Add(Encoding.UTF8.GetString(chunk.Span)), code => observations.Add($"exit:{code}"), out _);
        buffer.Write(Encoding.ASCII.GetBytes("final"));
        buffer.NotifyExited(17);
        buffer.NotifyExited(99);

        Assert.Equal(new[] { "final", "exit:17" }, observations);
        Assert.Throws<InvalidOperationException>(() => buffer.Write(Encoding.ASCII.GetBytes("too late")));
    }

    [Fact]
    public async Task BracketedPaste_AutoSubmit_WritesSanitizedPasteThenSettlesBeforeEnter()
    {
        await using var session = new RecordingInputSession();
        await session.InjectPromptAsync("first\u001b[201~second\u001b[200~third", autoSubmit: true);

        Assert.Equal(2, session.Writes.Count);
        Assert.Equal("\u001b[200~firstsecondthird\u001b[201~", Encoding.UTF8.GetString(session.Writes[0].Bytes));
        Assert.Equal(new byte[] { 0x0D }, session.Writes[1].Bytes);
        Assert.True(Stopwatch.GetElapsedTime(session.Writes[0].Timestamp, session.Writes[1].Timestamp) >= TimeSpan.FromMilliseconds(30));
    }

    [Fact]
    public async Task BracketedPaste_CanceledDuringSettle_DoesNotSubmit()
    {
        using var cts = new CancellationTokenSource();
        await using var session = new RecordingInputSession { AfterWrite = cts.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.InjectPromptAsync("text", autoSubmit: true, cts.Token).AsTask());
        Assert.Single(session.Writes);
        Assert.Equal("\u001b[200~text\u001b[201~", Encoding.UTF8.GetString(session.Writes[0].Bytes));
    }

    [Fact]
    public async Task BracketedPaste_WithoutAutoSubmit_WritesOnlyThePaste()
    {
        await using var session = new RecordingInputSession();
        await session.InjectPromptAsync("text", autoSubmit: false);
        Assert.Equal("\u001b[200~text\u001b[201~", Encoding.UTF8.GetString(Assert.Single(session.Writes).Bytes));
    }

    private sealed class RecordingInputSession : IPtySession
    {
        public string SessionId => "recording";
        public string VaultId => "vault";
        public string Label => "recording";
        public string WorkingDirectory => ".";
        public int Columns => 80;
        public int Rows => 24;
        public bool IsRunning => true;
        public int? ExitCode => null;
        public DateTimeOffset CreatedAtUtc => DateTimeOffset.UnixEpoch;
        public DateTimeOffset? LastOutputUtc => null;
        public CancellationToken Stopping => CancellationToken.None;
        public List<(byte[] Bytes, long Timestamp)> Writes { get; } = [];
        public Action? AfterWrite { get; init; }

        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add((bytes.ToArray(), Stopwatch.GetTimestamp()));
            AfterWrite?.Invoke();
            return ValueTask.CompletedTask;
        }

        public ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default) =>
            BracketedPaste.InjectAsync(this, promptText, autoSubmit, cancellationToken);

        public void Resize(int columns, int rows) => throw new NotSupportedException();
        public void SendSignal(string signalName) => throw new NotSupportedException();
        public IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
