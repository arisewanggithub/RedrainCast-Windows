using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class EncoderSampleAccountingTests
{
    [Fact]
    public void EmptySampleRetiresItsMatchedInputWithoutProducingMedia()
    {
        var samples = new EncoderSampleAccounting();
        samples.Submitted(10);
        Assert.Equal((1, 1), samples.Complete(10, empty: true));
        Assert.Throws<IOException>(() => samples.Complete(10, empty: true));
    }

    [Fact]
    public void LaterOutputRetiresInputsSilentlyDroppedByTheDriver()
    {
        var samples = new EncoderSampleAccounting();
        foreach (var time in new long[] { 10, 20, 30 }) samples.Submitted(time);
        Assert.Equal((3, 2), samples.Complete(30, empty: false));
        Assert.Throws<IOException>(() => samples.Complete(20, empty: false));
    }

    [Fact]
    public void RepeatedInputTimestampsRemainIndividuallyAccountedFor()
    {
        var samples = new EncoderSampleAccounting();
        foreach (var time in new long[] { 10, 10, 20 }) samples.Submitted(time);
        Assert.Equal((1, 0), samples.Complete(10, empty: false));
        Assert.Equal((2, 1), samples.Complete(20, empty: false));
    }

    [Fact]
    public void UnknownOutputDoesNotConsumePendingInputs()
    {
        var samples = new EncoderSampleAccounting();
        samples.Submitted(10);
        samples.Submitted(20);
        Assert.Throws<IOException>(() => samples.Complete(15, empty: true));
        Assert.Equal((1, 0), samples.Complete(10, empty: false));
        Assert.Equal((1, 0), samples.Complete(20, empty: false));
    }

    [Fact]
    public void InvalidInputOrderIsRejected()
    {
        var samples = new EncoderSampleAccounting();
        Assert.Throws<ArgumentException>(() => samples.Submitted(-1));
        samples.Submitted(20);
        Assert.Throws<ArgumentException>(() => samples.Submitted(10));
        Assert.Equal((1, 0), samples.Complete(20, empty: false));
    }

    [Fact]
    public void ExactIdentityChecksNativeTicksBeforeMicrosecondTruncation()
    {
        var identity = new EncoderTimestampIdentity();
        const long submitted = 9_876_543_217;
        identity.Submitted(submitted);
        Assert.Throws<VideoSyncEncoderException>(() => identity.Complete(submitted + 1));
        Assert.Throws<VideoSyncEncoderException>(() => identity.Complete(-1));
        Assert.Equal(1, identity.PendingCount);
        identity.Complete(submitted);
        Assert.Throws<VideoSyncEncoderException>(() => identity.Complete(submitted));
    }

    [Fact]
    public void ExactIdentityDoesNotAssumeOutputOrderOrRetireUnmatchedPredecessors()
    {
        var identity = new EncoderTimestampIdentity();
        foreach (var time in new long[] { 10, 20, 30 }) identity.Submitted(time);
        identity.Complete(30);
        Assert.Equal(2, identity.PendingCount);
        identity.Complete(10);
        identity.Complete(20);
        Assert.Equal(0, identity.PendingCount);
    }

    [Fact]
    public void ExactIdentityRejectsAmbiguousRepeatedOrReversedSubmissionEvenAfterCompletion()
    {
        var identity = new EncoderTimestampIdentity();
        identity.Submitted(10);
        identity.Complete(10);
        Assert.Throws<VideoSyncEncoderException>(() => identity.Submitted(10));
        Assert.Throws<VideoSyncEncoderException>(() => identity.Submitted(9));
        identity.Submitted(11);
        identity.Complete(11);
    }

    [Fact]
    public void ExactIdentityBoundsUnmatchedInputsWithoutGuessingDropsOrConsumingAnOverflow()
    {
        var identity = new EncoderTimestampIdentity();
        for (var index = 0; index < EncoderSampleAccounting.MaximumPending; index++) identity.Submitted(index);
        Assert.Throws<VideoSyncEncoderException>(() => identity.Submitted(EncoderSampleAccounting.MaximumPending));
        Assert.Equal(EncoderSampleAccounting.MaximumPending, identity.PendingCount);
        identity.Complete(0);
        identity.Submitted(EncoderSampleAccounting.MaximumPending);
        Assert.Equal(EncoderSampleAccounting.MaximumPending, identity.PendingCount);
    }

    [Fact]
    public void GenericOutputCannotRetirePredecessorsOrReleaseBackwardsEvenWhenIdentityMatches()
    {
        var identity = new EncoderTimestampIdentity();
        foreach (var time in new long[] { 10, 20, 30 }) identity.Submitted(time);
        identity.ObserveOutput(30);
        identity.Complete(30);
        Assert.Equal(2, identity.PendingCount);
        Assert.Throws<VideoSyncEncoderException>(() => identity.ObserveOutput(20));
        Assert.Throws<VideoSyncEncoderException>(() => identity.ObserveOutput(30));
        Assert.Equal(2, identity.PendingCount);
    }

}
