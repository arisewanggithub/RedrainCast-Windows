using System.Reflection;
using System.Runtime.CompilerServices;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Video.Tests;

public sealed class WasapiOutputClockTests
{
    [Theory]
    [InlineData(480ul)]
    [InlineData(481ul)]
    public void QualifiedAdapterPositionRetainsRawFramesWhileLegacyPlaybackStaysConsumptionBounded(ulong frames)
    {
        var output = (WasapiOutput)RuntimeHelpers.GetUninitializedObject(typeof(WasapiOutput));
        const ulong timestamp = 1_234_560;
        var update = typeof(WasapiOutput).GetMethod("UpdatePlayedPosition",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        Assert.Equal(480L, (long)update.Invoke(output, [(long)frames, timestamp, timestamp, 480L, 0L, true])!);

        var native = Assert.IsType<NativeAudioClock>(output.NativeClock);
        Assert.Equal((long)frames, native.Frames);
        Assert.Equal((long)(timestamp / 10), native.ObservedAtUs);
        var position = new AudioPresentation(nativeTiming: true);
        position.Submit(0, new(new byte[480 * 4], [new(0, 480, 1_000_000, 1_010_000)]));
        position.NativeCurrent(native.Frames, out var region, out var mappedPts);
        if (frames > 480)
        {
            Assert.Equal(NativeAudioMappingRegion.BeyondSubmitted, region);
            Assert.Null(mappedPts);
        }
        else Assert.Equal(1_010_000L, mappedPts);
    }

    [Fact]
    public void InaccurateNativeReadingCannotBeAnAnchorButKeepsTheLegacyEstimate()
    {
        var output = (WasapiOutput)RuntimeHelpers.GetUninitializedObject(typeof(WasapiOutput));
        const ulong timestamp = 1_234_560;
        var update = typeof(WasapiOutput).GetMethod("UpdatePlayedPosition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(480L, (long)update.Invoke(output, [480L, timestamp, timestamp, 480L, 0L, false])!);
        Assert.Null(output.NativeClock);
        Assert.Equal(480L, (long)update.Invoke(output, [480L, timestamp, timestamp, 480L, 0L, true])!);
        Assert.IsType<NativeAudioClock>(output.NativeClock);
    }
}
