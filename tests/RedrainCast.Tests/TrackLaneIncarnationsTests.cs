using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

public sealed class TrackLaneIncarnationsTests
{
    [Fact]
    public void FirstAdmissionAndStrictlyNewerReplacementAreIndependentPerTrack()
    {
        var lanes = new TrackLaneIncarnations();
        Assert.Equal(0, lanes.Current(MediaLaneTrack.Video));
        Assert.True(lanes.TryAccept(MediaLaneTrack.Video, 7));
        Assert.True(lanes.TryAccept(MediaLaneTrack.Audio, 1));
        Assert.False(lanes.TryAccept(MediaLaneTrack.Video, 7));
        Assert.False(lanes.TryAccept(MediaLaneTrack.Video, 6));
        Assert.Equal(7, lanes.Current(MediaLaneTrack.Video));
        Assert.Equal(1, lanes.Current(MediaLaneTrack.Audio));
        Assert.True(lanes.TryAccept(MediaLaneTrack.Video, 8));
        Assert.Equal(8, lanes.Current(MediaLaneTrack.Video));
        Assert.Equal(2, lanes.Next(MediaLaneTrack.Audio));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NonpositiveIncarnationsFailWithoutReplacingOwnership(int incarnation)
    {
        var lanes = new TrackLaneIncarnations();
        Assert.True(lanes.TryAccept(MediaLaneTrack.Video, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => lanes.TryAccept(MediaLaneTrack.Video, incarnation));
        Assert.Equal(1, lanes.Current(MediaLaneTrack.Video));
    }

    [Fact]
    public void LocalAllocationStartsAtOneAndExhaustionDoesNotWrapOrAffectOtherTrack()
    {
        var lanes = new TrackLaneIncarnations();
        Assert.Equal(1, lanes.Next(MediaLaneTrack.Video));
        Assert.True(lanes.TryAccept(MediaLaneTrack.Video, int.MaxValue - 1));
        Assert.Equal(int.MaxValue, lanes.Next(MediaLaneTrack.Video));
        Assert.Throws<OverflowException>(() => lanes.Next(MediaLaneTrack.Video));
        Assert.Throws<OverflowException>(() => lanes.Next(MediaLaneTrack.Video));
        Assert.False(lanes.TryAccept(MediaLaneTrack.Video, int.MaxValue));
        Assert.False(lanes.TryAccept(MediaLaneTrack.Video, 1));
        Assert.Equal(int.MaxValue, lanes.Current(MediaLaneTrack.Video));
        Assert.Equal(1, lanes.Next(MediaLaneTrack.Audio));
    }

    [Fact]
    public void ConcurrentEqualAdmissionsHaveExactlyOneWinner()
    {
        var lanes = new TrackLaneIncarnations();
        var accepted = 0;
        Parallel.For(0, 64, _ =>
        {
            if (lanes.TryAccept(MediaLaneTrack.Video, 42)) Interlocked.Increment(ref accepted);
        });
        Assert.Equal(1, accepted);
        Assert.Equal(42, lanes.Current(MediaLaneTrack.Video));
        Assert.Equal(0, lanes.Current(MediaLaneTrack.Audio));
    }

    [Fact]
    public void ConcurrentOutOfOrderAdmissionsCannotReplaceTheNewestIncarnation()
    {
        var lanes = new TrackLaneIncarnations();
        Parallel.For(1, 129, incarnation => lanes.TryAccept(MediaLaneTrack.Video, incarnation));
        Assert.Equal(128, lanes.Current(MediaLaneTrack.Video));
        Assert.False(lanes.TryAccept(MediaLaneTrack.Video, 127));
        Assert.False(lanes.TryAccept(MediaLaneTrack.Video, 128));
    }

    [Fact]
    public void ConcurrentLocalAllocationsAreUniqueAndContiguous()
    {
        var lanes = new TrackLaneIncarnations();
        var incarnations = new int[64];
        Parallel.For(0, incarnations.Length, index => incarnations[index] = lanes.Next(MediaLaneTrack.Audio));
        Assert.Equal(Enumerable.Range(1, 64), incarnations.OrderBy(value => value));
        Assert.Equal(64, lanes.Current(MediaLaneTrack.Audio));
    }

    [Fact]
    public void UnknownTracksCannotAllocateOrAdmit()
    {
        var lanes = new TrackLaneIncarnations();
        Assert.Throws<ArgumentOutOfRangeException>(() => lanes.Current((MediaLaneTrack)0));
        Assert.Throws<ArgumentOutOfRangeException>(() => lanes.Next((MediaLaneTrack)3));
        Assert.Throws<ArgumentOutOfRangeException>(() => lanes.TryAccept((MediaLaneTrack)3, 1));
        Assert.Equal(0, lanes.Current(MediaLaneTrack.Video));
        Assert.Equal(0, lanes.Current(MediaLaneTrack.Audio));
    }
}
