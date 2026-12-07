using System.Numerics;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class CaptureAudioEvidenceTests
{
    private static AudioPacket Packet(CaptureAudioEpoch epoch, long pts, ulong qpc, int frames, bool first) =>
        new(new byte[frames * 4], pts)
        {
            PcmDiscontinuityChecked = true,
            CaptureEvidence = epoch.Observe(qpc, frames, 0, first)
        };

    [Fact]
    public void CoveredBoundaryUsesOneExactDivisionAndRejectsInvalidResults()
    {
        var span = new CaptureAudioSpan(47_999, 48_002, 48_000, 1_000_000_001);
        Assert.Equal(999_979, span.TimestampUs(47_999));
        Assert.Equal(1_000_000, span.TimestampUs(48_000));
        Assert.Throws<IOException>(() => span.TimestampUs(48_002));
        Assert.Equal(999_979, span.Slice(47_999, 48_000).TimestampUs(47_999));
        Assert.Throws<IOException>(() => new CaptureAudioSpan(0, 2, 1, 0).TimestampUs(0));
        Assert.Throws<IOException>(() =>
            new CaptureAudioSpan(0, 1, 0, (BigInteger)long.MaxValue * 1000 + 1000).TimestampUs(0));
    }

    [Fact]
    public void UnevenPacketsCarryOriginalAnchorsAcrossFramedBoundaries()
    {
        var epoch = new CaptureAudioEpoch();
        var framer = new PcmAudioFramer(4, true);
        var first = Packet(epoch, 5_000_000, 50_000_007, 3, true);
        var second = Packet(epoch, 5_000_062, 50_000_631, 5, false);
        Assert.Empty(framer.Push(first));
        var frames = framer.Push(second).ToArray();
        Assert.Equal(2, frames.Length);
        Assert.Equal(new long[] { 5_000_000, 5_000_083 }, frames.Select(frame => frame.PtsUs));
        var prefix = Assert.IsType<CaptureAudioEvidence>(frames[0].CaptureEvidence);
        var suffix = Assert.IsType<CaptureAudioEvidence>(frames[1].CaptureEvidence);
        Assert.Equal(CaptureAudioEvidenceStatus.Unverified, prefix.Status);
        Assert.Equal(new long[] { 0, 3 }, prefix.Spans.Select(span => span.Start));
        Assert.Single(suffix.Spans);
        Assert.Equal(4, suffix.Spans[0].Start);
        Assert.Equal(3, suffix.Spans[0].AnchorFrame);
        Assert.Equal(5_000_083, suffix.TimestampUs(4));
        Assert.Throws<IOException>(() => suffix.TimestampUs(3));
    }

    [Fact]
    public void MissingOrDiscontinuousEvidenceRetiresTheEpoch()
    {
        var epoch = new CaptureAudioEpoch();
        var framer = new PcmAudioFramer(4, true);
        var first = Packet(epoch, 5_000_000, 50_000_000, 2, true);
        Assert.Empty(framer.Push(first));
        var next = Packet(epoch, 5_000_041, 50_000_416, 2, false);
        var original = Assert.IsType<CaptureAudioEvidence>(next.CaptureEvidence);
        next = next with { CaptureEvidence = original with { Spans = [original.Spans[0] with { Start = 3 }] } };
        Assert.Throws<IOException>(() => framer.Push(next));
        Assert.Throws<IOException>(() => first.CaptureEvidence!.TimestampUs(0));

        var missingEpoch = new CaptureAudioEpoch();
        var other = new PcmAudioFramer(4, true);
        Assert.Empty(other.Push(Packet(missingEpoch, 5_000_000, 50_000_000, 2, true)));
        Assert.Throws<IOException>(() => other.Push(new AudioPacket(new byte[8], 5_000_041)));
        Assert.Throws<IOException>(missingEpoch.Check);
    }

    [Fact]
    public void SpanCapacityAndEpochRetirementCannotLeaveUsableEvidence()
    {
        var epoch = new CaptureAudioEpoch();
        var framer = new PcmAudioFramer(129, true);
        for (var i = 0; i < 128; i++)
            Assert.Empty(framer.Push(Packet(epoch, 5_000_000 + i * 1_000_000L / 48_000,
                (ulong)(50_000_000 + i * 1_000_000L / 4_800), 1, i == 0)));
        Assert.Throws<IOException>(() => framer.Push(Packet(epoch, 5_002_666, 50_026_666, 1, false)));
        Assert.Throws<IOException>(epoch.Check);

        var stopped = new CaptureAudioEpoch();
        var packet = Packet(stopped, 5_000_000, 50_000_000, 4, true);
        var stoppedFramer = new PcmAudioFramer(4, true);
        stopped.Retire("capture stopped");
        Assert.Throws<IOException>(() => stoppedFramer.Push(packet));
        Assert.Throws<IOException>(() => packet.CaptureEvidence!.TimestampUs(0));
        var restarted = new CaptureAudioEpoch();
        Assert.Single(new PcmAudioFramer(4, true).Push(Packet(restarted, 5_000_000, 50_000_000, 4, true)));
    }
}
