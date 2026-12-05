using System.Text.Json;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class AudioTests
{
    [Theory]
    [InlineData("raw", 0)]
    [InlineData("aac", 0)]
    [InlineData("opus", 312)]
    public void PairedAudioConfigurationsValidate(string codec, int skip)
    {
        var format = AudioFormat.Parse(QueueAndTrackTests.Configuration(2, codec: codec).Object(), codec);
        Assert.Equal(codec, format.Codec);
        Assert.Equal(skip, format.PreSkip);
        Assert.Equal(2, format.Channels);
    }

    [Theory]
    [InlineData("aac", "EnA=")]
    [InlineData("aac", "EZA=AA")]
    [InlineData("opus", "")]
    [InlineData("opus", "T3B1c0hlYWQBAjgBgLsAAAAAAAE=")]
    public void InvalidCompressedAudioConfigurationFailsBeforeReadiness(string codec, string csd)
    {
        var body = JsonObject.Parse(JsonSerializer.SerializeToUtf8Bytes(new
        {
            codec, sampleRate = 48000, channels = 2, csd = new[] { csd },
            codecDelayNs = 6500000, seekPrerollNs = 80000000
        }));
        Assert.Throws<ProtocolException>(() => AudioFormat.Parse(body, codec));
    }

    [Fact]
    public void QualifiedHardwareTimestampInterpolatesButNeverPassesClientConsumption()
    {
        Assert.Equal(480, AudioPosition.Presented(0, 10_000_000, 10_100_000, 960, 0));
        Assert.Equal(240, AudioPosition.Presented(0, 10_000_000, 10_100_000, 240, 0));
        Assert.Equal(480, AudioPosition.Presented(0, 0, 10_100_000, 960, 480));
        Assert.Equal(480, AudioPosition.Presented(0, 1, 20_000_000, 960, 480));
    }

    [Fact]
    public void ProofClockRequiresAccurateFreshZeroOriginAndNeverExtrapolates()
    {
        Assert.Null(new AudioPosition.AudioPresentationClock(1, 0, 10_000_000, 10_000_000)
            .Observe(0, 480, 10_100_000, 10_200_000, 48_000, 960));
        Assert.Null(new AudioPosition.AudioPresentationClock(0, 1, 10_000_000, 10_000_000)
            .Observe(0, 480, 10_100_000, 10_200_000, 48_000, 960));
        Assert.Null(new AudioPosition.AudioPresentationClock(0, 0, 0, 10_000_000)
            .Observe(0, 480, 10_100_000, 10_200_000, 48_000, 960));
        var clock = new AudioPosition.AudioPresentationClock(0, 0, 10_000_000, 10_000_000);
        Assert.Null(clock.Observe(1, 480, 10_100_000, 10_200_000, 48_000, 960));
        Assert.Null(clock.Observe(0, 480, 10_300_000, 10_200_000, 48_000, 960));
        Assert.Null(clock.Observe(0, 480, 10_100_000, 11_200_001, 48_000, 960));
        Assert.Equal(479, clock.Observe(0, 480, 10_100_000, 10_200_000, 48_000, 960));
        Assert.Equal(239, new AudioPosition.AudioPresentationClock(0, 0, 10_000_000, 10_000_000)
            .Observe(0, 480, 10_100_000, 10_200_000, 96_000, 960));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProofClockPermanentlyRejectsRollbackAndUnwrittenPosition(bool rollback)
    {
        var clock = new AudioPosition.AudioPresentationClock(0, 0, 10_000_000, 10_000_000);
        Assert.Equal(479, clock.Observe(0, 480, 10_100_000, 10_200_000, 48_000, 960));
        Assert.Null(rollback
            ? clock.Observe(0, 479, 10_200_000, 10_300_000, 48_000, 960)
            : clock.Observe(0, 961, 10_200_000, 10_300_000, 48_000, 960));
        Assert.Null(clock.Observe(0, 960, 10_300_000, 10_400_000, 48_000, 1920));
    }

    [Fact]
    public void ProofClockRejectsTimestampRollbackAndOverflowingCoverage()
    {
        var clock = new AudioPosition.AudioPresentationClock(0, 0, 10_000_000, 10_000_000);
        Assert.Equal(479, clock.Observe(0, 480, 10_100_000, 10_200_000, 48_000, 960));
        Assert.Null(clock.Observe(0, 481, 10_099_999, 10_200_000, 48_000, 960));
        Assert.Null(clock.Observe(0, 482, 10_300_000, 10_400_000, 48_000, 960));
        var overflow = new AudioPosition.AudioPresentationClock(0, 0, 10_000_000, 10_000_000);
        Assert.Null(overflow.Observe(0, ulong.MaxValue, 10_100_000, 10_200_000, 1, long.MaxValue));
    }

    [Fact]
    public async Task AudioTrackRetainsItsDedicatedThreadAcrossAsyncWaits()
    {
        await TrackThread.Run(async () =>
        {
            var thread = Environment.CurrentManagedThreadId;
            await Task.Delay(10);
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            await Task.Yield();
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
        });
    }

    [Fact]
    public void StaleHardwareTimestampKeepsLearnedTransitAndFollowsRealConsumption()
    {
        Assert.Equal(4800, AudioPosition.RetainedTransit(5280, 480, 4600));
        Assert.Equal(5280, AudioPosition.RetainedTransit(5760, 480, 4800));
        Assert.Equal(5280, AudioPosition.RetainedTransit(5760, 480, 5280));
        Assert.Equal(0, AudioPosition.RetainedTransit(0, 480, 0));
    }
}
