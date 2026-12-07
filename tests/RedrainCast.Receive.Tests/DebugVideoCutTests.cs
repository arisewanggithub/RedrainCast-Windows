#if DEBUG
using RedrainCast.Receive.Core;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed partial class IndependentRecoveryTests
{
    private sealed partial class NativePlayback : IDebugVideoCutPlayback
    {
        private DebugVideoCut? debugCut;
        private bool debugSuppressed;
        public Action? DebugFenceAction;
        public void AttachVideoCut(DebugVideoCut control) => debugCut = control;
        public void FenceVideoCut() { debugSuppressed = true; DebugFenceAction?.Invoke(); }
    }

    private static async Task QueueDiagnosticPacket(Harness harness, Packet packet, bool expectedAdmission = true)
    {
        Assert.True(harness.Admit(packet));
        Assert.Equal(expectedAdmission, harness.Playback.Enqueue(packet));
        if (!expectedAdmission) return;
        Assert.Same(packet, await harness.Queue.TakeAsync(packet.Track, default));
        try { await harness.Playback.PresentAsync(packet, default); }
        finally { harness.Queue.Complete(packet); }
    }

    [Theory]
    [InlineData(DebugVideoCutMode.ReceiveDrop)]
    [InlineData(DebugVideoCutMode.QueueDrop)]
    [InlineData(DebugVideoCutMode.DecodeDrop)]
    public async Task DiagnosticCutTraversesRealAdmissionAndQueueThenRequiresRecoveryProof(DebugVideoCutMode mode)
    {
        await using var harness = new Harness();
        await harness.Start();
        var normal = Assert.IsType<DebugVideoCutSnapshot>(harness.Playback.VideoCutSnapshot);
        Assert.Equal("Normal", normal.State);
        var armed = harness.Playback.SetVideoCut(normal, mode, 30000);
        Assert.False(armed.Covered);
        var before = harness.Native.Presented.Count;
        await QueueDiagnosticPacket(harness, Video(20_000, key: false), mode != DebugVideoCutMode.ReceiveDrop);
        await QueueDiagnosticPacket(harness, Video(40_000, key: false), mode != DebugVideoCutMode.ReceiveDrop);
        Assert.Equal(before, harness.Native.Presented.Count);
        var covered = harness.Playback.VideoCutSnapshot!;
        Assert.True(covered.Covered);
        Assert.Equal(20_000L, covered.FirstPtsUs);
        Assert.Equal(40_000L, covered.LastPtsUs);
        Assert.Equal(mode == DebugVideoCutMode.ReceiveDrop ? 2 : 0, covered.ReceivedDrops);
        Assert.Equal(mode == DebugVideoCutMode.QueueDrop ? 2 : 0, covered.QueueDrops);
        Assert.Equal(mode == DebugVideoCutMode.DecodeDrop ? 2 : 0, covered.DecodedOutputs);
        await harness.AssertHealthyTrackAsync(2, 40_000);
        var restoring = harness.Playback.SetVideoCut(covered, DebugVideoCutMode.Normal, 0);
        Assert.Equal("Restoring", restoring.State);
        Assert.False(restoring.Covered);
        Assert.True(harness.Playback.State.VideoRecovering);
        Assert.False(harness.Playback.State.AudioRecovering);
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(restoring, mode, 30000));
        await harness.Configure(1, 2);
        Assert.Equal("Restoring", harness.Playback.VideoCutSnapshot!.State);
        harness.Native.PublishDecodedProof = false;
        await harness.Present(Video(60_000, 2));
        Assert.NotEqual("Normal", harness.Playback.VideoCutSnapshot!.State);
        harness.Native.PublishDecodedProof = true;
        await harness.Present(Video(80_000, 2, key: false));
        Assert.Equal("Normal", harness.Playback.VideoCutSnapshot!.State);
        Assert.Equal(2u, harness.Playback.VideoCutSnapshot!.Generation);
    }

    [Fact]
    public async Task DiagnosticOwnerRevisionAndLeaseAreFencedAndOldQueueIsNotCoverage()
    {
        await using var harness = new Harness();
        await harness.Start();
        var normal = harness.Playback.VideoCutSnapshot!;
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(
            normal with { Owner = Guid.NewGuid() }, DebugVideoCutMode.ReceiveDrop, 30000));
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(
            normal with { Session = 2 }, DebugVideoCutMode.ReceiveDrop, 30000));
        Assert.Throws<ArgumentOutOfRangeException>(() => harness.Playback.SetVideoCut(normal, DebugVideoCutMode.ReceiveDrop, 30001));
        var old = Video(20_000, key: false);
        Assert.True(harness.Admit(old));
        Assert.True(harness.Playback.Enqueue(old));
        var armed = harness.Playback.SetVideoCut(normal, DebugVideoCutMode.QueueDrop, 30000);
        Assert.Same(old, await harness.Queue.TakeAsync(1, default));
        try { await harness.Playback.PresentAsync(old, default); }
        finally { harness.Queue.Complete(old); }
        Assert.False(harness.Playback.VideoCutSnapshot!.Covered);
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(normal, DebugVideoCutMode.Normal, 0));
        harness.Time = 100;
        var queued = Video(40_000, key: false);
        Assert.True(harness.Admit(queued));
        Assert.True(harness.Playback.Enqueue(queued));
        harness.Time = 180;
        Assert.Same(queued, await harness.Queue.TakeAsync(1, default));
        try { await harness.Playback.PresentAsync(queued, default); }
        finally { harness.Queue.Complete(queued); }
        Assert.Equal(80, harness.Playback.VideoCutSnapshot!.MaximumQueueAgeMs);
        harness.Playback.SetVideoCut(armed, DebugVideoCutMode.Normal, 0);
        await harness.Configure(1, 2);
        await harness.Present(Video(60_000, 2));
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(armed, DebugVideoCutMode.Normal, 0));
    }

    [Fact]
    public async Task DiagnosticLeaseAutomaticallyRequestsOnlyVideoRecoveryWithoutIncomingPackets()
    {
        await using var harness = new Harness();
        await harness.Start();
        var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnSend = (packet, _) =>
        {
            if (JsonObject.Text(packet.Object(), "state") == StreamRecovery.Request)
                request.TrySetResult();
            return Task.CompletedTask;
        };
        harness.Playback.SetVideoCut(harness.Playback.VideoCutSnapshot!, DebugVideoCutMode.ReceiveDrop, 1000);
        harness.Time = 1000;
        await request.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Restoring", harness.Playback.VideoCutSnapshot!.State);
        Assert.True(harness.Playback.State.VideoRecovering);
        Assert.False(harness.Playback.State.AudioRecovering);
        await harness.AssertHealthyTrackAsync(2, 20_000);
    }

    [Fact]
    public async Task DiagnosticRecoveryTimeoutAndExternalGenerationInvalidateCoverage()
    {
        await using var harness = new Harness();
        await harness.Start();
        var cut = harness.Playback.SetVideoCut(harness.Playback.VideoCutSnapshot!, DebugVideoCutMode.ReceiveDrop, 30000);
        await QueueDiagnosticPacket(harness, Video(20_000, key: false), expectedAdmission: false);
        await harness.Configure(1, 2);
        Assert.False(harness.Playback.VideoCutSnapshot!.Covered);
        Assert.Equal("Restoring", harness.Playback.VideoCutSnapshot!.State);
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(cut, DebugVideoCutMode.Normal, 0));
        harness.Time = 10_000;
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => harness.Playback.CheckRecoveryHealth(1)).Code);
        Assert.Equal("Incomplete", harness.Playback.VideoCutSnapshot!.State);
        Assert.False(harness.Playback.VideoCutSnapshot!.Covered);
        Assert.NotEqual("Normal", harness.Playback.VideoCutSnapshot!.State);
    }

    [Fact]
    public async Task ConcurrentOwnersCannotReplaceAnArmedTransition()
    {
        await using var harness = new Harness();
        await harness.Start();
        var expected = harness.Playback.VideoCutSnapshot!;
        async Task<bool> TryCut(DebugVideoCutMode mode) => await Task.Run(() =>
        {
            try { harness.Playback.SetVideoCut(expected, mode, 30000); return true; }
            catch (InvalidOperationException) { return false; }
        });
        var results = await Task.WhenAll(TryCut(DebugVideoCutMode.ReceiveDrop), TryCut(DebugVideoCutMode.QueueDrop));
        Assert.Single(results, value => value);
        Assert.Equal("Armed", harness.Playback.VideoCutSnapshot!.State);
        harness.Playback.SetVideoCut(harness.Playback.VideoCutSnapshot!, DebugVideoCutMode.Normal, 0);
        await harness.Configure(1, 2);
        await harness.Present(Video(20_000, 2));
        harness.Time = 29_999;
        var current = harness.Playback.SetVideoCut(harness.Playback.VideoCutSnapshot!, DebugVideoCutMode.ReceiveDrop, 30000);
        Assert.Equal(30000, current.LeaseRemainingMs);
        Assert.Throws<InvalidOperationException>(() => harness.Playback.SetVideoCut(expected, DebugVideoCutMode.Normal, 0));
        Assert.Equal("Armed", harness.Playback.VideoCutSnapshot!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrOverdueNativeFencingNeverArmsOrClaimsNormal(bool fail)
    {
        await using var harness = new Harness();
        await harness.Start();
        harness.Native.DebugFenceAction = () =>
        {
            Assert.Equal("Transitioning", harness.Playback.VideoCutSnapshot!.State);
            Assert.False(harness.Playback.VideoCutSnapshot!.Covered);
            harness.Time = 1000;
            if (fail) throw new IOException("fence release failed");
        };
        var normal = harness.Playback.VideoCutSnapshot!;
        if (fail)
            Assert.Equal("fence release failed", Assert.Throws<IOException>(() =>
                harness.Playback.SetVideoCut(normal, DebugVideoCutMode.ReceiveDrop, 1000)).Message);
        else
            Assert.Equal("Restoring", harness.Playback.SetVideoCut(normal, DebugVideoCutMode.ReceiveDrop, 1000).State);
        Assert.False(harness.Playback.VideoCutSnapshot!.Covered);
        Assert.Equal("Restoring", harness.Playback.VideoCutSnapshot!.State);
        Assert.True(harness.Playback.State.VideoRecovering);
        Assert.False(harness.Playback.State.AudioRecovering);
    }
}

public sealed class DebugVideoCutEvidenceTests
{
    private static Packet Video(long pts) => new(PacketType.VideoFrame, 1, 1, 1, pts, 0, []);

    [Fact]
    public void InputAndDequeueProgressWithoutOutputAreNotDecodeCoverage()
    {
        long time = 0;
        var cut = new DebugVideoCut(1, () => time);
        cut.Start(DebugVideoCutMode.DecodeDrop, 1, 1000);
        cut.Arm();
        foreach (var pts in new[] { 100L, 200L })
        {
            var packet = Video(pts);
            Assert.False(cut.Receive(packet));
            time += 20;
            Assert.False(cut.Dequeue(packet));
        }
        var sample = cut.Snapshot;
        Assert.False(sample.Covered);
        Assert.Null(sample.FirstPtsUs);
        Assert.Equal(0, sample.DecodedOutputs);
        Assert.Equal(2, sample.ValidatedPackets);
        Assert.Equal(2, sample.DequeuedPackets);
        Assert.Equal(100L, sample.FirstInputPtsUs);
        Assert.Equal(200L, sample.LastInputPtsUs);
        Assert.Equal(20, sample.MaximumQueueAgeMs);
    }

    [Fact]
    public void ExpiryAndOldOutputCannotCoverAReplacementTransition()
    {
        long time = 0;
        var cut = new DebugVideoCut(1, () => time);
        cut.Confirm(1);
        cut.Start(DebugVideoCutMode.DecodeDrop, 1, 1000);
        cut.Arm();
        var old = Video(100);
        Assert.False(cut.Receive(old));
        time = 1000;
        Assert.True(cut.Expired);
        cut.Restoring("expired");
        cut.DecodedAndReleased(old, [100]);
        Assert.False(cut.Snapshot.Covered);
        cut.Confirm(2);
        cut.Start(DebugVideoCutMode.DecodeDrop, 2, 1000);
        cut.Arm();
        Assert.False(cut.Expired);
        cut.DecodedAndReleased(old, [200]);
        Assert.False(cut.Snapshot.Covered);
        cut.Incomplete("shutdown", stopped: true);
        cut.Confirm(2);
        Assert.Equal("Stopped", cut.Snapshot.State);
    }
}
#endif
