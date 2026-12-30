using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;
using JsonObject = System.Text.Json.Nodes.JsonObject;

namespace RedrainCast.Receive.Tests;

public sealed class WindowsVideoClockProfileTests
{
    [Theory]
    [InlineData("h264", false, true, true)]
    [InlineData("h265", false, true, true)]
    [InlineData("av1", false, true, false)]
    [InlineData("h265", true, true, false)]
    [InlineData("av1", false, false, true)]
    [InlineData("h265", true, false, true)]
    public void BaselineWindowsTimingDoesNotImplyExpandedCombinationsOrRestrictIndependentFormats(
        string codec, bool hdr, bool selected, bool accepted)
    {
        var root = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        root["video"]!["codec"] = codec;
        root["videoClock"] = selected ? VideoClockProtocol.WindowsEstimatedSelection :
            TrackNegotiation.IndependentVideoClock;
        HdrVideoProtocol.AddFormat(root, new(hdr));
        CastRequest Parse() => CastRequest.Parse(JsonSerializer.SerializeToElement(root),
            ReceiverOptionCapabilities.Implemented, new(Hdr10: true, NativeHdrAvailable: true),
            independentVideoClock: true, windowsEstimatedAudioLed: true);
        if (accepted)
        {
            var request = Parse();
            Assert.Equal(codec, request.VideoCodec);
            Assert.Equal(hdr, request.ColorFormat.Hdr10);
            Assert.Equal(selected, request.WindowsEstimatedAudioLed);
            Assert.Equal(!selected, request.IndependentVideoClock);
        }
        else Assert.Equal("UNSUPPORTED_CONFIG", Assert.Throws<ProtocolException>(Parse).Code);
    }

    [Theory]
    [InlineData("av1", false)]
    [InlineData("h265", true)]
    public void AndroidEstimatedProfileDoesNotAcquireWindowsCombinationRequirements(string codec, bool hdr)
    {
        var root = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        root["video"]!["codec"] = codec;
        root["videoClock"] = VideoClockProtocol.EstimatedSelection;
        HdrVideoProtocol.AddFormat(root, new(hdr));
        var request = CastRequest.Parse(JsonSerializer.SerializeToElement(root),
            ReceiverOptionCapabilities.Implemented, new(Hdr10: true, HdrToSdr: true),
            independentVideoClock: true, estimatedAudioLed: true);
        Assert.True(request.EstimatedAudioLed);
        Assert.False(request.WindowsEstimatedAudioLed);
        Assert.Equal(codec, request.VideoCodec);
        Assert.Equal(hdr, request.ColorFormat.Hdr10);
    }

    [Theory]
    [InlineData("av1", false, VideoClockProtocol.WindowsAv1Sdr)]
    [InlineData("h265", true, VideoClockProtocol.WindowsHevcHdr10)]
    public void ExpandedWindowsCombinationsRequireTheirOwnExactNegotiatedFeature(string codec, bool hdr, string feature)
    {
        var root = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        root["video"]!["codec"] = codec;
        root["videoClock"] = VideoClockProtocol.WindowsEstimatedSelection;
        HdrVideoProtocol.AddFormat(root, new(hdr));
        CastRequest Parse(OptionalFeatureCapabilities features) =>
            CastRequest.Parse(JsonSerializer.SerializeToElement(root), ReceiverOptionCapabilities.Implemented,
                new(Hdr10: true, HdrToSdr: true), independentVideoClock: true,
                windowsEstimatedAudioLed: true, optionalFeatures: features);
        Assert.Equal("UNSUPPORTED_CONFIG",
            Assert.Throws<ProtocolException>(() => Parse(OptionalFeatureCapabilities.None)).Code);
        Assert.Throws<ProtocolException>(() => Parse(new(feature.ToUpperInvariant())));
        Assert.Throws<ProtocolException>(() => Parse(new(feature == VideoClockProtocol.WindowsAv1Sdr
            ? VideoClockProtocol.WindowsHevcHdr10 : VideoClockProtocol.WindowsAv1Sdr)));
        Assert.True(Parse(new(feature)).WindowsEstimatedAudioLed);
        if (hdr)
            Assert.Throws<ProtocolException>(() => CastRequest.Parse(JsonSerializer.SerializeToElement(root),
                ReceiverOptionCapabilities.Implemented, new(Hdr10: true), independentVideoClock: true,
                windowsEstimatedAudioLed: true, optionalFeatures: new(feature)));
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("aac")]
    [InlineData("opus")]
    public void WindowsSelectionRequiresItsExactCapabilityAndOutputSource(string codec)
    {
        var root = JsonSerializer.SerializeToNode(RequestTests.Settings(audioCodec: codec))!.AsObject();
        root["videoClock"] = VideoClockProtocol.WindowsEstimatedSelection;
        var request = CastRequest.Parse(JsonSerializer.SerializeToElement(root),
            ReceiverOptionCapabilities.Implemented, independentVideoClock: true, windowsEstimatedAudioLed: true);
        Assert.True(request.WindowsEstimatedAudioLed);
        Assert.True(request.EstimatedAudioLed);
        Assert.False(request.IndependentVideoClock);
        Assert.Throws<ProtocolException>(() => CastRequest.Parse(JsonSerializer.SerializeToElement(root),
            ReceiverOptionCapabilities.Implemented, independentVideoClock: true, estimatedAudioLed: true));
        root["audio"]!["source"] = "playback";
        Assert.Throws<ProtocolException>(() => CastRequest.Parse(JsonSerializer.SerializeToElement(root),
            ReceiverOptionCapabilities.Implemented, independentVideoClock: true, windowsEstimatedAudioLed: true));
    }

    [Theory]
    [InlineData("audioRecoveryCommitRevision")]
    [InlineData("streamRecoveryVersion")]
    [InlineData("videoClockVersion")]
    [InlineData("windowsEstimatedAudioLedPresentationVersion")]
    public void ExactWindowsAckDoesNotReplaceAnyBasePrerequisite(string missing)
    {
        var hello = JsonData.Object(("streamRecovery", true), ("streamRecoveryVersion", 2),
            ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
            ("windowsEstimatedAudioLedPresentationVersion", 1));
        VideoClockProtocol.RequireWindowsAcknowledgement(JsonSerializer.SerializeToElement(hello), true);
        hello.Remove(missing);
        Assert.Throws<FormatException>(() =>
            VideoClockProtocol.RequireWindowsAcknowledgement(JsonSerializer.SerializeToElement(hello), true));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1e0")]
    [InlineData("\"1\"")]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("2147483648")]
    public void WindowsRevisionRejectsCoercions(string version)
    {
        using var document = JsonDocument.Parse($$"""{"windowsEstimatedAudioLedPresentationVersion":{{version}}}""");
        Assert.Throws<FormatException>(() => VideoClockProtocol.WindowsEstimatedCapability(document.RootElement));
    }

    [Fact]
    public void WindowsAckRejectsUnsolicitedOrDifferentRevisionWithoutDowngrading()
    {
        using var exact = JsonDocument.Parse("""{"windowsEstimatedAudioLedPresentationVersion":1}""");
        using var newer = JsonDocument.Parse("""{"windowsEstimatedAudioLedPresentationVersion":2}""");
        Assert.Throws<FormatException>(() => VideoClockProtocol.RequireWindowsAcknowledgement(exact.RootElement, false));
        Assert.False(VideoClockProtocol.WindowsEstimatedCapability(newer.RootElement));
        Assert.Throws<FormatException>(() => VideoClockProtocol.WindowsEstimatedCapability(newer.RootElement,
            acknowledgement: true));
    }

    [Theory]
    [InlineData("aac", "estimatedSourcePcmOriginUs")]
    [InlineData("aac", "sourcePrimingFrames")]
    [InlineData("aac", "audioRecovery")]
    [InlineData("opus", "estimatedSourcePcmOriginUs")]
    [InlineData("opus", "audioRecovery")]
    public void MissingWindowsConfigMappingFailsInsteadOfTakingAndroidOmissionPath(string codec, string missing)
    {
        var config = Configuration(codec);
        config.Remove(missing);
        Assert.Throws<ProtocolException>(() => AudioFormat.Parse(JsonSerializer.SerializeToElement(config),
            codec, estimatedAudioLed: true, windowsEstimatedAudioLed: true));
        if (missing != "audioRecovery" && missing != "estimatedSourcePcmOriginUs")
            Assert.NotNull(AudioFormat.Parse(JsonSerializer.SerializeToElement(config), codec, estimatedAudioLed: true));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(9600, true)]
    [InlineData(9601, false)]
    public void WindowsOpusRangeUsesCanonicalZeroLowerBoundAndTwoHundredMsUpperBound(int skip, bool supported)
    {
        var config = Configuration("opus");
        var head = Convert.FromBase64String(config["csd"]![0]!.GetValue<string>());
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)skip);
        config["csd"] = JsonData.Value(new[] { Convert.ToBase64String(head) });
        config["codecDelayNs"] = skip * 1_000_000_000L / 48000;
        if (supported)
            Assert.Equal(skip, AudioFormat.Parse(JsonSerializer.SerializeToElement(config), "opus", true, true).PreSkip);
        else
            Assert.Throws<ProtocolException>(() =>
                AudioFormat.Parse(JsonSerializer.SerializeToElement(config), "opus", true, true));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("05000007")]
    [InlineData("+5000007")]
    [InlineData("5000007 ")]
    public void WindowsOriginIsCanonicalPositiveNotAnOptionalHint(string origin)
    {
        var config = Configuration("aac");
        config["estimatedSourcePcmOriginUs"] = origin;
        Assert.Throws<ProtocolException>(() => AudioFormat.Parse(JsonSerializer.SerializeToElement(config), "aac", true, true));
    }

    [Theory]
    [InlineData("aac", 2112, 43999L, false)]
    [InlineData("aac", 2112, 44000L, true)]
    [InlineData("opus", 312, 6499L, false)]
    [InlineData("opus", 312, 6500L, true)]
    [InlineData("aac", 1, 20L, false)]
    [InlineData("aac", 1, 21L, true)]
    [InlineData("opus", 1, 20L, false)]
    [InlineData("opus", 1, 21L, true)]
    public void WindowsConfigRequiresANonnegativeAuZeroButAllowsExactZero(string codec, int priming, long origin, bool valid)
    {
        var config = Configuration(codec);
        if (codec == "aac") config["sourcePrimingFrames"] = priming;
        else
        {
            var head = Convert.FromBase64String(config["csd"]![0]!.GetValue<string>());
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)priming);
            config["csd"] = JsonData.Value(new[] { Convert.ToBase64String(head) });
            config["codecDelayNs"] = priming * 1_000_000_000L / 48000;
        }
        config["estimatedSourcePcmOriginUs"] = origin.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (valid)
            Assert.NotNull(AudioFormat.Parse(JsonSerializer.SerializeToElement(config), codec, true, true));
        else
            Assert.Equal("UNSUPPORTED_CONFIG", Assert.Throws<ProtocolException>(() =>
                AudioFormat.Parse(JsonSerializer.SerializeToElement(config), codec, true, true)).Code);
        Assert.NotNull(AudioFormat.Parse(JsonSerializer.SerializeToElement(config), codec, true));
    }

    [Theory]
    [InlineData("aac", 4956007L, 1024, true, 0L)]
    [InlineData("aac", 4998673L, 1024, false, 2048L)]
    [InlineData("opus", 4993507L, 960, true, 0L)]
    [InlineData("opus", 6993507L, 960, false, 96000L)]
    public void WindowsCodedMappingUsesExactSignedFloorAndValidatedCumulativeOrdinals(
        string codec, long pts, int frames, bool initial, long ordinal)
    {
        var format = AudioFormat.Parse(JsonSerializer.SerializeToElement(Configuration(codec)), codec, true, true);
        Assert.Equal(ordinal, format.ValidateWindowsCodedPts(pts, frames, null, initial));
        Assert.Equal(ordinal, format.ValidateWindowsCodedPts(pts, frames, ordinal, initial));
        Assert.Throws<ProtocolException>(() => format.ValidateWindowsCodedPts(pts + 1, frames, null, initial));
        Assert.Throws<ProtocolException>(() => format.ValidateWindowsCodedPts(pts, frames, ordinal + frames, initial));
        Assert.Throws<ProtocolException>(() => format.ValidateWindowsCodedPts(pts, frames, null, !initial));
    }

    internal static JsonObject Configuration(string codec)
    {
        var config = JsonSerializer.SerializeToNode(QueueAndTrackTests.Configuration(2, codec: codec).Object())!.AsObject();
        config["estimatedSourcePcmOriginUs"] = "5000007";
        if (codec == "aac") config["sourcePrimingFrames"] = 2112;
        config["audioRecovery"] = "deferred-v1";
        config.Remove("recoveryPtsUs");
        return config;
    }
}
