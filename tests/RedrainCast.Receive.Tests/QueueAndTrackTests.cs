using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class QueueAndTrackTests
{
    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, 4096, 2048)]
    public async Task WaitingStatisticsTrackExactPeaksAndOnlyExposeIndependentByteCaps(bool independent,
        int? videoByteCap, int? audioByteCap)
    {
        using var queue = new ReceiveQueue(6144, 2048, independent, videoQueueLimitMs: 750, audioQueueLimitMs: 500);
        var audio = Media(200_000, 2, size: 400);
        queue.Add(Configuration(2));
        queue.Add(audio);
        queue.Add(Media(25_000, 2, size: 500));
        queue.Add(Media(25_000, 2, size: 300));
        Assert.Throws<ProtocolException>(() => queue.Add(Media(900_000, 2, size: 600)));

        var configuration = await queue.TakeAsync(2, default);
        queue.Complete(configuration);
        Assert.Same(audio, await queue.TakeAsync(2, default));
        queue.HoldMedia(audio);
        queue.Complete(audio);
        var remaining = queue.WaitingStatistics(2);
        Assert.Equal(new WaitingQueueStatistics(2, 800, 0, 3, 1200, 175_000, 512, 500_000, audioByteCap), remaining);
        Assert.Equal(3, queue.Snapshot(2).Entries);
        Assert.Equal(175_000, queue.Snapshot(2).PtsSpanUs);
        queue.DiscardQueuedMedia(2);
        Assert.Equal(remaining with { Entries = 0, Bytes = 0 },
            queue.WaitingStatistics(2));
        Assert.Equal(new WaitingQueueStatistics(0, 0, 0, 0, 0, 0, 512, 750_000, videoByteCap),
            queue.WaitingStatistics(1));
        queue.ReleaseHeld(audio);
    }

    [Fact]
    public async Task HeldVideoSynchronizationCannotBlockAudioQueueLifecycle()
    {
        using var queue = new ReceiveQueue(1024, 256, true);
        var getGate = typeof(ReceiveQueue).GetMethod("Gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var gates = new[] { getGate.Invoke(queue, [0])!, getGate.Invoke(queue, [1])! };
        var sink = new MediaTelemetrySink { Observe = () =>
        {
            Assert.False(Monitor.IsEntered(gates[0]));
            Assert.False(Monitor.IsEntered(gates[1]));
        } };
        queue.AttachTelemetry(sink);
        var first = Media(0, 2, size: 256);
        queue.Add(first);
        var next = Media(1, 2, size: 256);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Factory.StartNew(() =>
        {
            lock (gates[0])
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        }, default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? video = null;
        Task? audio = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var videoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            video = Task.Run(() => { videoStarted.SetResult(); queue.Add(Media(0)); });
            await videoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            audio = Task.Run(async () =>
            {
                Assert.Same(first, await queue.TakeAsync(2, default));
                var admission = queue.AddAsync(next, default).AsTask();
                Assert.False(admission.IsCompleted);
                queue.HoldMedia(first);
                queue.Complete(first);
                Assert.Equal(1, queue.Snapshot(2).Entries);
                Assert.Equal(0, queue.WaitingSnapshot(2).Entries);
                queue.ReleaseHeld(first);
                await admission;
                Assert.Same(next, await queue.TakeAsync(2, default));
                queue.Complete(next);
                queue.Add(Media(2, 2));
                var config = Configuration(2);
                queue.Add(config);
                queue.DiscardQueuedMedia(2);
                Assert.Same(config, await queue.TakeAsync(2, default));
                queue.Complete(config);
                using var stop = new CancellationTokenSource();
                var waiting = queue.TakeAsync(2, stop.Token).AsTask();
                Assert.False(waiting.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
                Assert.Equal(0, queue.Snapshot(2).Entries);
            });
            await audio.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(video.IsCompleted);
            var rows = sink.Mutations.Where(row => row.Track == 2).ToArray();
            Assert.Equal(Enumerable.Range(1, rows.Length).Select(value => (long)value), rows.Select(row => row.Revision));
        }
        finally
        {
            release.TrySetResult();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
            if (video is not null) await video.WaitAsync(TimeSpan.FromSeconds(5));
            if (audio is not null) await audio.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ProductionPartitionsRetainTheirExactBudgetsAcrossAudioDiscard()
    {
        using var queue = new ReceiveQueue(ReceiveQueue.MaximumIndependentBytes, ReceiveQueue.AudioTrackBytes, true);
        var video = Media(0, size: ReceiveQueue.MaximumBytes);
        var audio = Media(0, 2, size: ReceiveQueue.AudioTrackBytes);
        queue.Add(video);
        queue.Add(audio);
        Assert.Throws<ProtocolException>(() => queue.Add(Media(0, size: 1)));
        Assert.Throws<ProtocolException>(() => queue.Add(Media(0, 2, size: 1)));
        queue.DiscardQueuedMedia(2);
        Assert.Equal(ReceiveQueue.MaximumBytes, queue.WaitingSnapshot(1).Bytes);
        queue.Add(audio);
        Assert.Same(audio, await queue.TakeAsync(2, default));
        queue.Complete(audio);
        Assert.Same(video, await queue.TakeAsync(1, default));
        queue.Complete(video);
        Assert.Contains($"mediaBytes=0/{ReceiveQueue.MaximumIndependentBytes}", queue.Diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateQueuedReferenceAlreadyHeldDoesNotLeakItsByteCharge(bool independent)
    {
        using var queue = new ReceiveQueue(12, 8, independent);
        var packet = Media(0, 2, size: 4);
        queue.Add(packet);
        queue.Add(packet);
        Assert.Same(packet, await queue.TakeAsync(2, default));
        queue.HoldMedia(packet);
        queue.Complete(packet);
        Assert.Same(packet, await queue.TakeAsync(2, default));
        queue.HoldMedia(packet);
        queue.Complete(packet);
        queue.ReleaseHeld(packet);
        var fullBudget = Media(1, 2, size: independent ? 8 : 12);
        queue.Add(fullBudget);
        Assert.Same(fullBudget, await queue.TakeAsync(2, default));
        queue.Complete(fullBudget);
        Assert.Contains("mediaBytes=0/12", queue.Diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryDropsOnlyQueuedMediaAndRetainsStartedPacketAndConfiguration(bool independent)
    {
        using var queue = new ReceiveQueue(1024, 256, independent);
        var started = Media(0);
        queue.Add(started);
        Assert.Same(started, await queue.TakeAsync(1, default));
        queue.Add(Media(10));
        var configuration = Configuration(generation: 2);
        queue.Add(configuration);
        queue.Add(Media(20));
        queue.DiscardQueuedMedia();
        queue.Complete(started);
        Assert.Same(configuration, await queue.TakeAsync(1, default));
        queue.Complete(configuration);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.TakeAsync(1, stop.Token).AsTask());
        var next = Media(30, generation: 2);
        queue.Add(next);
        Assert.Same(next, await queue.TakeAsync(1, default));
        queue.Complete(next);
    }
    internal static Packet Media(long pts, uint track = 1, uint generation = 1, int size = 4) =>
        new(track == 1 ? PacketType.VideoFrame : PacketType.AudioPacket, 1, track, generation, pts, 0, new byte[size]);

    internal static Packet Configuration(uint track = 1, uint generation = 1, string codec = "raw")
    {
        var json = track == 1
            ? Packet.Control(PacketType.StreamConfig, 1, new { incarnation = 1, codec = "h264", width = 1280, height = 720, csd = new[] { "AAAAAQ==" } })
            : Packet.Control(PacketType.StreamConfig, 1, new
            {
                incarnation = 1, codec, sampleRate = 48000, channels = 2,
                csd = codec switch { "aac" => new[] { "EZA=" }, "opus" => ["T3B1c0hlYWQBAjgBgLsAAAAAAA=="], _ => [] },
                sampleFormat = "s16le", codecDelayNs = 6500000, seekPrerollNs = 80000000
            });
        return json with { Track = track, Generation = generation };
    }

    [Fact]
    public async Task VideoCannotConsumeTheReservedAudioBudget()
    {
        using var queue = new ReceiveQueue(1024, audioReserveBytes: 256);
        var video = Media(0, size: 768);
        queue.Add(video);
        Assert.Equal("CONGESTION", Assert.Throws<ProtocolException>(() => queue.Add(Media(1, size: 4))).Code);
        var audio = Media(0, track: 2, size: 256);
        queue.Add(audio);
        Assert.Same(audio, await queue.TakeAsync(2, default));
        queue.Complete(audio);
        Assert.Same(video, await queue.TakeAsync(1, default));
        queue.Complete(video);
        queue.Add(Media(1, size: 768));
    }

    [Fact]
    public async Task QueueIsFifoAndRestoresBudgetOnRemoval()
    {
        using var queue = new ReceiveQueue();
        queue.Add(Media(1, size: ReceiveQueue.MaximumBytes));
        Assert.Equal("CONGESTION", Assert.Throws<ProtocolException>(() => queue.Add(Media(1))).Code);
        var first = await queue.TakeAsync(1, default);
        Assert.Equal(ReceiveQueue.MaximumBytes, first.Payload.Length);
        Assert.Throws<ProtocolException>(() => queue.Add(Media(1)));
        queue.Complete(first);
        queue.Add(Media(2, size: ReceiveQueue.MaximumBytes));
        var second = await queue.TakeAsync(1, default);
        Assert.Equal(2, second.PtsUs);
        queue.Complete(second);
    }

    [Fact]
    public void SpanUsesMaximumMinusMinimumNotArrivalEndpoints()
    {
        using var queue = new ReceiveQueue(audioQueueLimitMs: 500);
        queue.Add(Media(500_000, 2));
        queue.Add(Media(0, 2));
        queue.Add(Media(250_000, 2));
        Assert.Equal("CONGESTION", Assert.Throws<ProtocolException>(() => queue.Add(Media(500_001, 2))).Code);
    }

    [Fact]
    public void SpanIsSeparatePerTrackAndExactBoundaryIsAccepted()
    {
        using var queue = new ReceiveQueue(videoQueueLimitMs: 500, audioQueueLimitMs: 500);
        queue.Add(Media(0));
        queue.Add(Media(500_000));
        queue.Add(Media(9_000_000, 2));
        queue.Add(Media(9_500_000, 2));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void TwoSecondSpanAcceptsExactBoundaryAndRejectsOneMicrosecondMore(uint track)
    {
        using var queue = new ReceiveQueue(videoQueueLimitMs: 2000, audioQueueLimitMs: 2000);
        queue.Add(Media(2_000_000, track));
        queue.Add(Media(0, track));
        Assert.Equal("CONGESTION", Assert.Throws<ProtocolException>(() => queue.Add(Media(2_000_001, track))).Code);
    }

    [Theory]
    [InlineData(1u, 64)]
    [InlineData(2u, 1)]
    public void ProductionTrackByteCapsApplyBeforeTheTwoSecondSpan(uint track, int mebibytes)
    {
        using var queue = new ReceiveQueue(ReceiveQueue.MaximumIndependentBytes, ReceiveQueue.AudioTrackBytes, true,
            videoQueueLimitMs: 2000, audioQueueLimitMs: 2000);
        var packet = Media(0, track, size: 1024 * 1024);
        for (var index = 0; index < mebibytes; index++) queue.Add(packet with { });
        Assert.Equal("CONGESTION", Assert.Throws<ProtocolException>(() => queue.Add(Media(0, track, size: 1))).Code);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void ProductionTrackPacketCapsApplyBeforeTheTwoSecondSpan(uint track)
    {
        using var queue = new ReceiveQueue(ReceiveQueue.MaximumIndependentBytes, ReceiveQueue.AudioTrackBytes, true,
            videoQueueLimitMs: 2000, audioQueueLimitMs: 2000);
        for (var index = 0; index < 512; index++) queue.Add(Media(0, track, size: 1));
        Assert.Equal("CONGESTION", Assert.Throws<ProtocolException>(() => queue.Add(Media(0, track, size: 1))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfigurationsAreBoundedAndDoNotContributePtsSpan(bool independent)
    {
        using var queue = new ReceiveQueue(1024, 256, independent);
        for (var index = 0; index < 64; index++) queue.Add(Configuration());
        queue.Add(Media(9_000_000));
        Assert.Throws<ProtocolException>(() => queue.Add(Configuration()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EntryCountIsExplicitlyBounded(bool independent)
    {
        using var queue = new ReceiveQueue(1024, 256, independent);
        for (var index = 0; index < ReceiveQueue.MaximumEntries; index++) queue.Add(Media(0, size: 1));
        Assert.Throws<ProtocolException>(() => queue.Add(Media(0, size: 1)));
    }

    [Theory]
    [InlineData(1u, 2u)]
    [InlineData(2u, 1u)]
    public async Task SaturatedTrackEntryBudgetDoesNotBlockOtherTrack(uint saturatedTrack, uint healthyTrack)
    {
        using var queue = new ReceiveQueue();
        var started = Media(0, saturatedTrack, size: 1);
        queue.Add(started);
        Assert.Same(started, await queue.TakeAsync(saturatedTrack, default));
        for (var index = 1; index < (saturatedTrack == 2 ? ReceiveQueue.MaximumAudioEntries : ReceiveQueue.MaximumEntries); index++)
            queue.Add(Media(0, saturatedTrack, size: 1));
        Assert.Equal("CONGESTION",
            Assert.Throws<ProtocolException>(() => queue.Add(Media(0, saturatedTrack, size: 1))).Code);

        var healthy = Media(0, healthyTrack, size: 1);
        queue.Add(healthy);
        Assert.Same(healthy, await queue.TakeAsync(healthyTrack, default));
        queue.Complete(healthy);
        queue.Complete(started);
        queue.Add(Media(0, saturatedTrack, size: 1));
    }

    [Fact]
    public async Task WaitingQueueHonorsCancellation()
    {
        using var queue = new ReceiveQueue();
        using var cancellation = new CancellationTokenSource();
        var wait = queue.TakeAsync(1, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await wait);
    }

    [Fact]
    public async Task AudioCanProgressWhileVideoConsumerIsWaiting()
    {
        using var queue = new ReceiveQueue();
        queue.Add(Media(0));
        queue.Add(Media(0, 2));
        var video = await queue.TakeAsync(1, default);
        var audio = await queue.TakeAsync(2, default);
        Assert.Equal(2u, audio.Track);
        queue.Complete(audio);
        queue.Add(Media(20_000, 2));
        var next = await queue.TakeAsync(2, default);
        Assert.Equal(20_000, next.PtsUs);
        queue.Complete(next);
        queue.Complete(video);
        Assert.Throws<InvalidOperationException>(() => queue.Complete(video));
    }

    [Fact]
    public void ProductionQueueReservesSpaceForNativePacketCopy()
    {
        using var queue = new ReceiveQueue(4 * 1024 * 1024);
        queue.Add(Media(0, size: 4 * 1024 * 1024));
        var error = Assert.Throws<ProtocolException>(() => queue.Add(Media(0)));
        Assert.Equal("CONGESTION", error.Code);
        Assert.Contains("4194304", error.Message);
    }

    [Fact]
    public void EachInitialTrackMustBeReadyBeforeItsOwnMedia()
    {
        var state = new TrackState(RequestTests.Request());
        state.Configure(Configuration());
        state.MarkReady(1);
        state.Media(Media(0));
        Assert.Throws<ProtocolException>(() => state.Media(Media(0, 2)));
        state.Configure(Configuration(2));
        state.MarkReady(2);
        state.Media(Media(0));
    }

    [Theory]
    [InlineData("raw", false)]
    [InlineData("aac", false)]
    [InlineData("opus", true)]
    public void OnlyExactOpusCodecPermitsNonnegativeTimestampReversals(string codec, bool allows)
    {
        var state = new TrackState(RequestTests.Request(codec: codec));
        state.Configure(Configuration());
        state.MarkReady(1);
        state.Configure(Configuration(2, codec: codec));
        state.MarkReady(2);
        state.Media(Media(100, 2));
        if (allows) state.Media(Media(0, 2));
        else Assert.Throws<ProtocolException>(() => state.Media(Media(0, 2)));
    }

    [Fact]
    public void GenerationChangesAreSequentialAndDoNotResetOtherTrack()
    {
        var state = new TrackState(RequestTests.Request());
        state.Configure(Configuration());
        state.MarkReady(1);
        state.Configure(Configuration(2));
        state.MarkReady(2);
        Assert.Throws<ProtocolException>(() => state.Configure(Configuration(generation: 3)));
        state.Configure(Configuration(generation: 2));
        state.Media(Media(0, 2));
        Assert.Throws<ProtocolException>(() => state.Media(Media(0)));
        state.MarkReady(1);
        state.Media(Media(0, generation: 2));
        Assert.Throws<ProtocolException>(() => state.Media(Media(0)));
    }

    [Fact]
    public void PcmMustBeStereoSampleAligned()
    {
        var state = new TrackState(RequestTests.Request());
        state.Configure(Configuration());
        state.MarkReady(1);
        state.Configure(Configuration(2));
        state.MarkReady(2);
        Assert.Throws<ProtocolException>(() => state.Media(Media(0, 2, size: 3)));
    }
}
