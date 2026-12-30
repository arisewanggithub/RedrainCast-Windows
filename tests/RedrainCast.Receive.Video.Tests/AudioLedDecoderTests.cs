using System.Text.Json;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Video.Tests;

public sealed class AudioLedDecoderTests
{
    private static AudioFormat Opus(bool windows = false, bool origin = true)
    {
        var json = JsonSerializer.SerializeToNode(new
        {
            codec = "opus", sampleRate = 48000, channels = 2,
            csd = new[] { "T3B1c0hlYWQBAjgBgLsAAAAAAA==" },
            codecDelayNs = 6500000, seekPrerollNs = 80000000,
            estimatedSourcePcmOriginUs = "1000000", audioRecovery = "deferred-v1"
        })!.AsObject();
        if (!origin) json.Remove("estimatedSourcePcmOriginUs");
        return AudioFormat.Parse(JsonSerializer.SerializeToElement(json), "opus", true, windows);
    }

    private static Packet Silence(long pts) => new(PacketType.AudioPacket, 1, 2, 1, pts, 0, [0xf8, 0xff, 0xfe]);

    [Theory]
    [InlineData(true, 648, 1006500L)]
    [InlineData(false, 960, 1000000L)]
    public void AndroidOriginlessOpusUsesOnlyInitialHeaderSkipWithoutTimingAuthority(bool initial, int frames, long pts)
    {
        using var decoder = new AudioDecoder(Opus(origin: false));
        decoder.SetRecoveryBootstrap(initial);
        var first = decoder.Decode(Silence(1_000_000));
        Assert.Equal(frames * 4, first.Data.Length);
        Assert.Equal(pts, first.PtsUs);
        Assert.False(decoder.SourceTimingUsable);
        var second = decoder.Decode(Silence(1_020_000));
        Assert.Equal(960 * 4, second.Data.Length);
        Assert.Equal(1_020_000, second.PtsUs);
        Assert.False(decoder.SourceTimingUsable);
    }

    [Theory]
    [InlineData(true, 993500, 648)]
    [InlineData(false, 999000, 912)]
    [InlineData(false, 1013500, 960)]
    public void NativeOpusUsesActualDecodedDurationAndTrimsOnlyBeforeSourceOrigin(bool initial, long pts, int frames)
    {
        using var decoder = new AudioDecoder(Opus());
        decoder.SetRecoveryBootstrap(initial);
        var output = decoder.Decode(Silence(pts));
        Assert.Equal(frames * 4, output.Data.Length);
        Assert.Equal(Math.Max(1_000_000, pts), output.PtsUs);
        Assert.True(decoder.SourceTimingUsable);
        decoder.Decode(Silence(pts + 20_000));
        Assert.True(decoder.SourceTimingUsable);
        decoder.Decode(Silence(pts + 45_000));
        Assert.False(decoder.SourceTimingUsable);
        decoder.Decode(Silence(pts + 65_000));
        Assert.False(decoder.SourceTimingUsable);
    }

    [Theory]
    [InlineData(true, 993500L, 648)]
    [InlineData(false, 1013500L, 960)]
    public void WindowsNativeOpusMapsOnlyActualDecodedSamples(bool initial, long pts, int frames)
    {
        using var decoder = new AudioDecoder(Opus(windows: true));
        decoder.SetRecoveryBootstrap(initial);
        var output = decoder.Decode(Silence(pts));
        Assert.Equal(frames * 4, output.Data.Length);
        Assert.Equal(Math.Max(1_000_000, pts), output.PtsUs);
        Assert.True(decoder.SourceTimingUsable);
        output = decoder.Decode(Silence(pts + 20_000));
        Assert.Equal(960 * 4, output.Data.Length);
        Assert.Equal(pts + 20_000, output.PtsUs);
        Assert.True(decoder.SourceTimingUsable);
    }

    [Theory]
    [InlineData(true, 993501L)]
    [InlineData(true, 1013500L)]
    [InlineData(false, 1013501L)]
    [InlineData(false, 1013520L)]
    public void WindowsNativeOpusRejectsShiftedOrMisalignedFirstAccessUnit(bool initial, long pts)
    {
        using var decoder = new AudioDecoder(Opus(windows: true));
        decoder.SetRecoveryBootstrap(initial);
        Assert.Equal("AUDIO_FAILED", Assert.Throws<ProtocolException>(() => decoder.Decode(Silence(pts))).Code);
        Assert.False(decoder.SourceTimingUsable);
        Assert.Throws<ProtocolException>(() => decoder.Decode(Silence(pts + 20_000)));
        Assert.False(decoder.SourceTimingUsable);
    }

    [Theory]
    [InlineData(20001L)]
    [InlineData(40000L)]
    public void WindowsNativeOpusRejectsRoundingToleranceAndMissingAccessUnits(long nextOffset)
    {
        using var decoder = new AudioDecoder(Opus(windows: true));
        decoder.SetRecoveryBootstrap(false);
        decoder.Decode(Silence(1013500));
        Assert.True(decoder.SourceTimingUsable);
        Assert.Throws<ProtocolException>(() => decoder.Decode(Silence(1013500 + nextOffset)));
        Assert.False(decoder.SourceTimingUsable);
    }
}
