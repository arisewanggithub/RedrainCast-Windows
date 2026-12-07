using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverTelemetryLifecycleTests
{
    private static TelemetryBatch Parse(byte[] payload) => SessionTelemetryV2.Parse(payload, TelemetryEndpoint.Receiver, true);
    private static ReceiverTelemetryCheckpoint Mapping(uint generation, long atNs, ReceiverTelemetryMappingReason reason)
        => ReceiverTelemetryCheckpoint.Mapping(generation, atNs, reason, 1, 2, 100, 1000, 200, 2000,
            1, 1, 100, 200, -1, -1, 0, 0, -1, -1, long.MinValue, long.MinValue, 0);
    private static ReceiverTelemetryCheckpoint Input(uint generation, long atNs, long pts)
        => ReceiverTelemetryCheckpoint.Input(generation, atNs, atNs, pts, -1, -1, -1, -1, -1,
            -1, -1, 0, 1, -1, -1, -1, -1);

    [Fact]
    public async Task FrozenBundleFirstGateAndPinnedRecoveryTransitionsSurviveSaturationAndFinal()
    {
        var collector = new ReceiverTelemetryCollector(() => 1000);
        collector.Checkpoint(Input(3, 10, 123));
        collector.Checkpoint(ReceiverTelemetryCheckpoint.Start(3, 12, 1, 1, 1, 100, 90, 10, 1, 1, 10,
            -1, 100, 100, 0));
        collector.FreezeCausal(3, 2, 20);
        collector.Checkpoint(Input(4, 30, 999));
        collector.Checkpoint(Mapping(4, 40, ReceiverTelemetryMappingReason.Detach));
        collector.Checkpoint(Mapping(4, 50, ReceiverTelemetryMappingReason.Prepare));
        for (var index = 0; index < 500; index++)
            collector.Event(new(8, 12, 0, 0, 100, index, [long.MinValue, long.MaxValue]));
        collector.Checkpoint(Mapping(4, 60, ReceiverTelemetryMappingReason.Packet));
        var payload = collector.Publish();
        Assert.InRange(payload.Length, 1, 8192);
        var batch = Parse(payload);
        var input = Assert.Single(batch.Events, row => row.Kind == 11 && row.Stage == 4);
        Assert.Equal(1, input.Value);
        Assert.Equal(3, input.Generation);
        Assert.Equal(10, input.AtNs);
        Assert.Equal(123, input.Details[1]);
        Assert.Contains(batch.Events, row => row.Kind == 11 && row.Stage == 6 && row.Value == 4 && row.AtNs == 12);
        Assert.Contains(batch.Events, row => row.Kind == 11 && row.Stage == 5 && row.Value == 2 &&
            row.Details[0] == (long)ReceiverTelemetryMappingReason.Detach && row.AtNs == 40);
        Assert.Contains(batch.Events, row => row.Kind == 11 && row.Stage == 5 && row.Value == 2 &&
            row.Details[0] == (long)ReceiverTelemetryMappingReason.Prepare && row.AtNs == 50);
        await collector.Quiesce();
        var final = Parse(collector.Publish(final: true));
        Assert.Contains(final.Events, row => row.Kind == 11 && row.Stage == 4 && row.AtNs == 10 && row.Value == 1);
        Assert.True(final.Final);
        Assert.True(batch.Dropped > 0);
    }

    [Fact]
    public void ObsoleteTransitionsAreCountedWithoutOverwritingFrozenOrLatestContext()
    {
        var collector = new ReceiverTelemetryCollector(() => 1000);
        collector.Checkpoint(Input(3, 10, 123));
        collector.FreezeCausal(3, 2, 20);
        collector.Checkpoint(Mapping(4, 100, ReceiverTelemetryMappingReason.Detach));
        collector.Checkpoint(Mapping(3, 200, ReceiverTelemetryMappingReason.Prepare));
        collector.Checkpoint(Mapping(4, 90, ReceiverTelemetryMappingReason.Prepare));
        var batch = Parse(collector.Publish());
        var capture = Assert.Single(batch.Events, row => row.Kind == 11 && row.Stage == 8);
        Assert.Equal(2, capture.Details[2]);
        Assert.Equal(3, capture.Details[3]);
        Assert.DoesNotContain(batch.Events, row => row.Kind == 11 && row.Stage == 5 && row.AtNs is 90 or 200);
    }

    [Fact]
    public void QueueRevisionAndCoherentFirstRejectionKeepEncodedAndDecodedAccountingDistinct()
    {
        var collector = new ReceiverTelemetryCollector(() => 1000);
        var latest = new ReceiverTelemetryQueueMutation(2, ReceiverTelemetryQueueChange.Admitted, 2, 3, 100,
            2, 80, 10, 20, 90, 3, 100, 256, 512 * 1024, 250_000, 30, 50);
        collector.QueueMutation(latest);
        collector.QueueMutation(latest with { Revision = 1, WaitingBytes = 999 });
        var batch = Parse(collector.Publish());
        Assert.Equal(100, Assert.Single(batch.Current, row => row.Kind == 9).Details[2]);
        Assert.True(batch.Omitted > 0);
        collector.QueueMutation(latest with
        {
            Revision = 3, Change = ReceiverTelemetryQueueChange.Rejected, IncomingPtsUs = 123,
            IncomingBytes = 321, AttemptedBytes = 501, AttemptedSpanUs = 1000,
            Rejection = ReceiverTelemetryQueueLimit.Bytes
        });
        collector.QueueMutation(latest with
        {
            Revision = 4, Change = ReceiverTelemetryQueueChange.Rejected, IncomingPtsUs = 999,
            IncomingBytes = 777, AttemptedBytes = 957, AttemptedSpanUs = 2000,
            Rejection = ReceiverTelemetryQueueLimit.Span
        });
        batch = Parse(collector.Publish());
        var rejection = Assert.Single(batch.Current, row => row.Kind == 5 && row.Stage == 7);
        Assert.Equal(123, rejection.Value);
        Assert.Equal(new long[] { 100, 30, 3, 501, 1000, 0 }, rejection.Details);
        Assert.Equal(180, batch.FirstPressure!.Details[0]);
        Assert.Equal(123, batch.FirstPressure.Value);
    }

    [Fact]
    public async Task PublishedQueueAndRejectionCountWaitingAndHeldMediaOnce()
    {
        var collector = new ReceiverTelemetryCollector(() => 1000);
        using var queue = new ReceiveQueue(12, 8, true);
        queue.AttachTelemetry(collector);
        Packet Audio(long pts) => new(PacketType.AudioPacket, 1, 2, 1, pts, 0, new byte[4]);
        var held = Audio(0);
        queue.Add(held);
        Assert.Same(held, await queue.TakeAsync(2, default));
        queue.HoldMedia(held);
        queue.Complete(held);
        queue.Add(Audio(1));

        var batch = Parse(collector.Publish());
        var depth = Assert.Single(batch.Current, row => row.Kind == 9 && row.Track == 2);
        var snapshot = Assert.Single(batch.Current, row => row.Kind == 10 && row.Track == 2);
        Assert.Equal(2, depth.Details[0]);
        Assert.Equal(8, depth.Details[2]);
        Assert.Equal(2, snapshot.Details[0]);
        Assert.Equal(8, snapshot.Details[1]);

        Assert.Throws<ProtocolException>(() => queue.Add(Audio(2)));
        batch = Parse(collector.Publish());
        var rejection = Assert.Single(batch.Current, row => row.Kind == 5 && row.Stage == 7);
        Assert.Equal(8, rejection.Details[0]);
        Assert.Equal(2, rejection.Details[2]);
        Assert.Equal(12, rejection.Details[3]);
        Assert.Equal(8, batch.FirstPressure!.Details[0]);
        queue.ReleaseHeld(held);
    }

    [Fact]
    public async Task PeriodicPublicationSkipsMissedIntervalsWithoutCatchupAndAccountsReplacement()
    {
        var collector = new ReceiverTelemetryCollector(() => 1000);
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask,
            _ => throw new Xunit.Sdk.XunitException("Unexpected write failure"), () => { },
            collector.PublicationUnsent, CancellationToken.None);
        using var publication = new ReceiverTelemetryPublication(collector, writer,
            _ => throw new Xunit.Sdk.XunitException("Unexpected publication failure"), CancellationToken.None);
        await writer.WaitAsync(CancellationToken.None);
        Assert.True(publication.PublishDue(1_000_000_000));
        Assert.False(publication.PublishDue(1_100_000_000));
        Assert.True(publication.PublishDue(11_000_000_000));
        Assert.False(publication.PublishDue(11_100_000_000));
        await writer.Quiesce();
        writer.Release();
        var batch = Parse(collector.Publish());
        Assert.Equal(3, batch.Sequence);
        Assert.Equal(2, batch.Unsent);
    }

    [Fact]
    public void RetirementFailureAndControlFailureCannotEraseProofOrPrematurelyReleaseOwnership()
    {
        var fence = new ReceiverTelemetryRetirementFence();
        Assert.False(fence.ClaimRelease());
        fence.ResourceRetired();
        Assert.False(fence.ClaimRelease());
        fence.ControlFinished();
        fence.CleanupFailed();
        Assert.True(fence.ResourcesRetired);
        Assert.False(fence.CleanupSucceeded);
        Assert.False(fence.ClaimRelease());
        Assert.True(fence.ClaimRelease(destroyingListener: true));
        Assert.False(fence.ClaimRelease(destroyingListener: true));

        var failedResource = new ReceiverTelemetryRetirementFence();
        failedResource.ResourceFailed();
        failedResource.ResourceRetired();
        failedResource.ControlFinished();
        Assert.False(failedResource.ResourcesRetired);
        Assert.False(failedResource.ClaimRelease());
    }

    [Fact]
    public async Task RetirementFailureStillFencesAfterMetadataProducersQuiesce()
    {
        var fence = new ReceiverTelemetryRetirementFence();
        var collector = new ReceiverTelemetryCollector(() => 1000,
            (_, _, _, _) => fence.ResourceFailed());
        await collector.Quiesce();
        collector.ResourceRetirementFailed(2, 3, 100, ReceiverTelemetryRetirementResource.Output);
        fence.ResourceRetired();
        fence.ControlFinished();
        Assert.False(fence.ResourcesRetired);
        Assert.False(fence.ClaimRelease());
    }

    [Fact]
    public async Task BlockedPublicationPreparationHasBoundedTimeoutAndNoFinalReference()
    {
        var collector = new ReceiverTelemetryCollector(() => 1000);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReceiverTelemetryFinal.ReceiverTelemetryPreparationTimeout? diagnostic = null;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var final = await ReceiverTelemetryFinal.PrepareAsync(collector, true, true, CancellationToken.None,
            _ => throw new Xunit.Sdk.XunitException("Unexpected preparation failure"), timeout => diagnostic = timeout,
            blocked.Task);
        Assert.Null(final.Payload);
        Assert.Null(final.Sequence);
        Assert.Equal(TelemetryFinalSkipReason.PreparationTimeout, final.SkipReason);
        Assert.NotNull(diagnostic);
        Assert.Equal(ReceiverTelemetryFinal.ReceiverTelemetryPreparationPhase.Quiescing, diagnostic.Phase);
        Assert.InRange(watch.Elapsed.TotalMilliseconds, 200, 1000);
    }
}
