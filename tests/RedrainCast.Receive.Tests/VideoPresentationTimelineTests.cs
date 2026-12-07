using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class VideoPresentationTimelineTests
{
    [Fact]
    public void FirstDecoderInputAnchorsTimelineBeforeDecodeLatency()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "VideoPlayback.cs.txt"));
        var present = source.IndexOf("public async ValueTask PresentAsync", StringComparison.Ordinal);
        Assert.True(present >= 0);
        var anchor = source.IndexOf("videoTimeline.Anchor(media.PtsUs)", present, StringComparison.Ordinal);
        var recoveryAnchor = source.IndexOf("clock.AnchorVideo(media.PtsUs)", present, StringComparison.Ordinal);
        var decode = source.IndexOf("frames = decoder.Decode(media)", present, StringComparison.Ordinal);
        Assert.True(present >= 0 && anchor > present && decode > anchor);
        Assert.True(recoveryAnchor > present && recoveryAnchor < decode);
        Assert.Contains("if (videoTimeline.Anchor(media.PtsUs)) clock.AnchorVideo(media.PtsUs);", source);

        long now = 100_000;
        var timeline = new VideoPresentationTimeline(() => now);
        Assert.True(timeline.Anchor(5_000_000));
        now += 80_000;
        Assert.Equal(120_000, timeline.PresentationDeadline(5_020_000));
        Assert.True(timeline.IsPast(5_020_000, now));
    }

    [Fact]
    public void FuturePicturesUseVideoPtsAndRecoveryCannotReanchorTimeline()
    {
        long now = 100_000;
        var timeline = new VideoPresentationTimeline(() => now);
        timeline.Anchor(5_000_000);
        Assert.Equal(120_000, timeline.PresentationDeadline(5_020_000));
        Assert.Equal(20, VideoPresentationTimeline.WaitMilliseconds(120_000, now));
        now = 120_000;
        Assert.False(timeline.IsPast(5_020_000, now));
        Assert.True(timeline.IsPast(5_020_000, now + 1));
        Assert.False(timeline.Anchor(20_000_000));
        Assert.Equal(140_000, timeline.PresentationDeadline(5_040_000));
        timeline.Submitted(140_000);
        Assert.Equal(140_000, timeline.PresentationDeadline(5_030_000));
    }

    [Fact]
    public void IsolatedLatePictureIsImmediatelyDueWithoutMovingVideoAnchor()
    {
        long now = 0;
        var timeline = new VideoPresentationTimeline(() => now);
        timeline.Anchor(0);
        now = 300_001;
        Assert.Equal(0, timeline.PresentationDeadline(0));
        Assert.Equal(0, VideoPresentationTimeline.WaitMilliseconds(timeline.PresentationDeadline(0), now));
        Assert.Equal(900_000, timeline.PresentationDeadline(900_000));
    }

    [Fact]
    public void LatePictureDoesNotDeferFollowingPicturesOrRewindSubmittedDeadline()
    {
        long now = 0;
        var timeline = new VideoPresentationTimeline(() => now);
        timeline.Anchor(0);
        now = 800_000;
        var lateDeadline = timeline.PresentationDeadline(20_000);
        Assert.Equal(0, VideoPresentationTimeline.WaitMilliseconds(lateDeadline, now));
        timeline.Submitted(lateDeadline);
        Assert.Equal(30_000, timeline.PresentationDeadline(30_000));
        Assert.Equal(20_000, timeline.PresentationDeadline(10_000));
        Assert.Equal(900_000, timeline.PresentationDeadline(900_000));
    }
}
