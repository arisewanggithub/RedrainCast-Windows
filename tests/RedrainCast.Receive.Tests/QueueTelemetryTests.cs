using System.Collections.Concurrent;
using System.Reflection;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

internal sealed class MediaTelemetrySink : IReceiverMediaTelemetrySink
{
    public ConcurrentQueue<ReceiverTelemetryQueueMutation> Mutations { get; } = new();
    public ConcurrentQueue<(string Event, uint Track, uint Generation, long Operation)> Events { get; } = new();
    public Action? Observe;
    public bool QueueMutation(ReceiverTelemetryQueueMutation mutation)
    {
        Observe?.Invoke();
        Mutations.Enqueue(mutation);
        Events.Enqueue(("queue", mutation.Track, mutation.Generation, 0));
        return true;
    }
    public bool Checkpoint(ReceiverTelemetryCheckpoint checkpoint) { Observe?.Invoke(); return true; }
    public bool FreezeCausal(uint generation, uint triggerTrack, long atNs)
    {
        Observe?.Invoke(); Events.Enqueue(("freeze", triggerTrack, generation, 0)); return true;
    }
    public bool RecoveryOperation(uint track, uint generation, long operationId,
        ReceiverTelemetryRecoveryPoint point, ReceiverTelemetryOperationOutcome outcome, long atNs)
    {
        Observe?.Invoke(); Events.Enqueue(($"{point}:{outcome}", track, generation, operationId)); return true;
    }
    public void ResourceRetirementFailed(uint track, uint generation, long atNs,
        ReceiverTelemetryRetirementResource resource = ReceiverTelemetryRetirementResource.Player)
    {
        Observe?.Invoke(); Events.Enqueue(($"failed:{resource}", track, generation, 0));
    }
    public static object Gate(object owner, string name = "gate") =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
}

public sealed class QueueTelemetryTests
{
    private static Packet Audio(long pts = 0, int bytes = 4) =>
        new(PacketType.AudioPacket, 1, 2, 1, pts, 0, new byte[bytes]);

    [Fact]
    public void MutationAllocationDoesNotGrowWithWaitingQueueSize()
    {
        using var small = new ReceiveQueue();
        using var large = new ReceiveQueue();
        using var warmup = new ReceiveQueue();
        warmup.AttachTelemetry(new MediaTelemetrySink());
        warmup.Add(Audio());
        small.Add(Audio());
        for (var index = 0; index < 192; index++) large.Add(Audio(index * 1000));
        var smallSink = new MediaTelemetrySink();
        var largeSink = new MediaTelemetrySink();
        small.AttachTelemetry(smallSink);
        large.AttachTelemetry(largeSink);
        var next = Audio(192_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        small.Add(next);
        var smallAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        large.Add(next);
        var largeAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(largeAllocation, 0, smallAllocation + 1024);
        var row = Assert.Single(largeSink.Mutations);
        Assert.Equal((193, 772L, 0L, 192_000L), (row.WaitingPackets, row.WaitingBytes,
            row.WaitingMinimumPtsUs, row.WaitingMaximumPtsUs));
        Assert.Equal((193, 772L), (row.OwnedPackets, row.OwnedBytes));
    }

    [Fact]
    public async Task IncrementalOwnershipPreservesDuplicateReferencesAndDiscardedPreroll()
    {
        using var queue = new ReceiveQueue();
        var sink = new MediaTelemetrySink();
        queue.AttachTelemetry(sink);
        var packet = Audio();
        queue.Add(packet);
        queue.Add(packet);
        Assert.Equal((2, 8L, 1, 4L), (sink.Mutations.Last().WaitingPackets,
            sink.Mutations.Last().WaitingBytes, sink.Mutations.Last().OwnedPackets, sink.Mutations.Last().OwnedBytes));
        await queue.TakeAsync(2, default);
        queue.HoldMedia(packet);
        queue.HoldMedia(packet);
        queue.Complete(packet);
        queue.DiscardQueuedMedia(2);
        Assert.Equal((0, 1, 4L), (sink.Mutations.Last().WaitingPackets,
            sink.Mutations.Last().OwnedPackets, sink.Mutations.Last().OwnedBytes));
        queue.ReleaseHeld(packet);
        Assert.Equal((0, 0L), (sink.Mutations.Last().OwnedPackets, sink.Mutations.Last().OwnedBytes));
    }

    [Fact]
    public async Task EveryMutationHasCoherentOwnershipAndMonotonicRevision()
    {
        var queue = new ReceiveQueue();
        var sink = new MediaTelemetrySink { Observe = () => Assert.False(Monitor.IsEntered(MediaTelemetrySink.Gate(queue))) };
        queue.AttachTelemetry(sink);
        var packet = Audio();
        await queue.AddAsync(packet, default);
        Assert.Same(packet, await queue.TakeAsync(2, default));
        queue.HoldMedia(packet);
        queue.Complete(packet);
        queue.ReleaseHeld(packet);
        queue.Add(Audio(20_000));
        queue.DiscardQueuedMedia(2);
        queue.Dispose();
        var rows = sink.Mutations.Where(row => row.Track == 2).ToArray();
        Assert.Equal(new[] { ReceiverTelemetryQueueChange.Admitted, ReceiverTelemetryQueueChange.Taken,
            ReceiverTelemetryQueueChange.Held, ReceiverTelemetryQueueChange.Completed, ReceiverTelemetryQueueChange.Released,
            ReceiverTelemetryQueueChange.Admitted, ReceiverTelemetryQueueChange.Discarded, ReceiverTelemetryQueueChange.Disposed },
            rows.Select(row => row.Change));
        Assert.Equal(Enumerable.Range(1, rows.Length).Select(value => (long)value), rows.Select(row => row.Revision));
        Assert.Equal((1, 4L, 1, 4L), (rows[0].WaitingPackets, rows[0].WaitingBytes, rows[0].OwnedPackets, rows[0].OwnedBytes));
        Assert.Equal((0, 1, 4L), (rows[2].WaitingPackets, rows[2].OwnedPackets, rows[2].OwnedBytes));
        Assert.Equal((1, 4L), (rows[3].OwnedPackets, rows[3].OwnedBytes));
        Assert.Equal((0, 0L, -1L, -1L, -1L), (rows[^1].OwnedPackets, rows[^1].OwnedBytes,
            rows[^1].WaitingMinimumPtsUs, rows[^1].WaitingMaximumPtsUs, rows[^1].OldestAtNs));
    }

    [Fact]
    public void FirstRejectionRetainsIncomingAndAttemptedSnapshotAfterDiscard()
    {
        using var queue = new ReceiveQueue();
        var sink = new MediaTelemetrySink();
        queue.AttachTelemetry(sink);
        queue.Add(Audio());
        Assert.Throws<ProtocolException>(() => queue.Add(Audio(250_001)));
        var rejected = Assert.Single(sink.Mutations, row => row.Change == ReceiverTelemetryQueueChange.Rejected);
        Assert.Equal(ReceiverTelemetryQueueLimit.Span, rejected.Rejection);
        Assert.Equal((1, 4L, 0L, 0L), (rejected.WaitingPackets, rejected.WaitingBytes,
            rejected.WaitingMinimumPtsUs, rejected.WaitingMaximumPtsUs));
        Assert.Equal((250_001L, 4L, 8L, 250_001L), (rejected.IncomingPtsUs, rejected.IncomingBytes,
            rejected.AttemptedBytes, rejected.AttemptedSpanUs));
        queue.DiscardQueuedMedia(2);
        Assert.Equal(1, rejected.WaitingPackets);
        Assert.Equal(4, rejected.OwnedBytes);
        Assert.Equal(3, sink.Mutations.Last(row => row.Track == 2).Revision);
    }

    [Fact]
    public async Task HeldInflightBytesRemainChargedExactlyOnceOnRejection()
    {
        using var queue = new ReceiveQueue(12, 8, true);
        var sink = new MediaTelemetrySink();
        queue.AttachTelemetry(sink);
        var packet = Audio(0, 8);
        queue.Add(packet);
        await queue.TakeAsync(2, default);
        queue.HoldMedia(packet);
        Assert.Throws<ProtocolException>(() => queue.Add(Audio(1)));
        var row = sink.Mutations.Last();
        Assert.Equal(ReceiverTelemetryQueueLimit.Bytes, row.Rejection);
        Assert.Equal((0, 1, 8L, 12L, 0L), (row.WaitingPackets, row.OwnedPackets, row.OwnedBytes,
            row.AttemptedBytes, row.AttemptedSpanUs));
    }

    [Fact]
    public void NestedDeferralEmitsOnlyAfterTheOutermostMediaGate()
    {
        using var queue = new ReceiveQueue();
        var outerGate = new object();
        var sink = new MediaTelemetrySink { Observe = () =>
        {
            Assert.False(Monitor.IsEntered(outerGate));
            Assert.False(Monitor.IsEntered(MediaTelemetrySink.Gate(queue)));
        } };
        queue.AttachTelemetry(sink);
        using (queue.DeferTelemetry())
        lock (outerGate)
        {
            queue.Add(Audio());
            using (queue.DeferTelemetry()) queue.DiscardQueuedMedia(2);
            Assert.Empty(sink.Mutations);
        }
        Assert.Equal(2, sink.Mutations.Count);
    }

    [Fact]
    public void EntryRejectionUsesTheAudioTrackCapAndDoesNotAdmitTheIncomingPacket()
    {
        using var queue = new ReceiveQueue();
        var sink = new MediaTelemetrySink();
        queue.AttachTelemetry(sink);
        for (var index = 0; index < 256; index++) queue.Add(Audio(0, 1));
        Assert.Throws<ProtocolException>(() => queue.Add(Audio(0, 1)));
        var rejected = sink.Mutations.Last();
        Assert.Equal(ReceiverTelemetryQueueLimit.Entries, rejected.Rejection);
        Assert.Equal((256, 256L, 256, 257L), (rejected.WaitingPackets, rejected.OwnedBytes,
            rejected.MaximumPackets, rejected.AttemptedBytes));
    }
}
