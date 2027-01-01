using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class ManualVideoAudioSyncTests
{
    [Fact]
    public void ManualPreferenceDefaultsOffAndPersistsWithoutRejectingSettings()
    {
        Assert.False(CaptureSettings.ReadSaved("{}").SyncVideoToAudio);
        var saved = new CaptureSettings(EnableAudio: true, SyncVideoToAudio: true);
        saved.Validate();
        var restored = CaptureSettings.ReadSaved(JsonSerializer.Serialize(saved,
            CaptureSettingsJsonContext.Default.CaptureSettings));
        Assert.Equal(saved, restored);
        Assert.Equal(VideoClockProtocol.WindowsEstimatedProfile,
            restored.Request("hardware")["videoClock"]!["sourceTiming"]!.GetValue<string>());

        var optedOut = restored with { SyncVideoToAudio = false };
        var request = optedOut.Request("hardware");
        Assert.Equal("independent", request["videoClock"]!["mode"]!.GetValue<string>());
        Assert.Null(request["SyncVideoToAudio"]);
        Assert.Null(request["videoClock"]!["sourceTiming"]);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("opus")]
    public void SelectedDualTracksUseOnlyTheApprovedWindowsIdentity(string codec)
    {
        var settings = new CaptureSettings(EnableAudio: true, AudioCodec: codec, SyncVideoToAudio: true);
        var clock = settings.Request("hardware")["videoClock"]!;
        Assert.Equal(VideoClockProtocol.WindowsEstimatedProfile, clock["sourceTiming"]!.GetValue<string>());
        Assert.Equal("audio-led", clock["mode"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SingleTrackKeepsManualPreferenceButDoesNotSelectASharedClock(bool video, bool audio)
    {
        var settings = new CaptureSettings(EnableVideo: video, EnableAudio: audio, SyncVideoToAudio: true);
        var request = settings.Request(video ? "hardware" : "");
        Assert.Null(request["videoClock"]);
        Assert.True(settings.SyncVideoToAudio);
        Assert.Equal(VideoClockProtocol.WindowsEstimatedProfile,
            (settings with { EnableVideo = true, EnableAudio = true }).Request("hardware")
                ["videoClock"]!["sourceTiming"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("windowsEstimatedAudioLedPresentationVersion")]
    [InlineData("audioRecoveryCommitRevision")]
    [InlineData("streamRecoveryVersion")]
    [InlineData("videoClockVersion")]
    [InlineData("windows-v1")]
    public async Task UnsupportedPeerIsRejectedBeforeCaptureMediaSetupOrMuting(string missing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var video = new UnstartedVideo();
        var audio = new UnstartedAudio();
        var endpoint = new ReceiverEndpoint(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Receiver", false);
        var cast = new SenderSession().RunAsync(endpoint,
                new CaptureSettings(EnableAudio: true, SyncVideoToAudio: true),
                video, _ => { }, limit.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var hello = await Wire.ReadAsync(peer.GetStream(), limit.Token);
        Assert.True(VideoClockProtocol.WindowsEstimatedCapability(hello.Json()));
        var acknowledgement = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
                ("name", "Synthetic"), ("uncappedFps", true), ("audioRecoveryCommitRevision", 2),
                ("streamRecovery", true), ("streamRecoveryVersion", 2), ("videoClockVersion", 1),
                ("windowsEstimatedAudioLedPresentationVersion", 2));
        if (missing == "windows-v1")
            acknowledgement["windowsEstimatedAudioLedPresentationVersion"] = 1;
        else acknowledgement.Remove(missing);
        await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, 0, acknowledgement), limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.IsType<VideoSyncNegotiationException>(error.InnerException);
        Assert.True(VideoSyncNegotiationException.Contains(new IOException("UI wrapper", new AggregateException(error))));
        Assert.Contains("UNSUPPORTED_CONFIG", error.Message);
        Assert.False(listener.Pending());
        Assert.False(video.Started);
        Assert.False(audio.Started);
        Assert.True(video.Disposed);
        Assert.True(audio.Disposed);
    }

    [Theory]
    [InlineData("videoClockVersion", "\"1\"")]
    [InlineData("streamRecoveryVersion", "1.0")]
    [InlineData("windowsEstimatedAudioLedPresentationVersion", "null")]
    [InlineData("streamRecovery", "\"true\"")]
    public void MalformedSelectedAcknowledgementsRemainProtocolFailures(string field, string value)
    {
        var hello = JsonData.Object(("audioRecoveryCommitRevision", 2), ("streamRecovery", true),
            ("streamRecoveryVersion", 2), ("videoClockVersion", 1),
            ("windowsEstimatedAudioLedPresentationVersion", 2));
        hello[field] = JsonNode.Parse(value);
        var error = Assert.Throws<ProtocolException>(() =>
            VideoSyncNegotiationException.RequireAcknowledgement(JsonSerializer.SerializeToElement(hello), true));
        Assert.False(VideoSyncNegotiationException.Contains(error));
        Assert.False(VideoSyncNegotiationException.Contains(new IOException("Network failed.")));
        Assert.False(VideoSyncNegotiationException.Contains(new VideoSyncEncoderException("Native timestamp failed.")));
    }

    [Theory]
    [InlineData("uncappedFps", "\"true\"")]
    [InlineData("audioOnlyVersion", "\"1\"")]
    [InlineData("receiverOptions", "\"invalid\"")]
    [InlineData("sessionTelemetry", "\"invalid\"")]
    [InlineData("receiveCapabilities", "\"invalid\"")]
    [InlineData("optionalFeatures", "\"invalid\"")]
    public void MixedMissingWindowsAckAndMalformedKnownCapabilityRemainsProtocolFailure(string field, string value)
    {
        var hello = JsonData.Object(("audioRecoveryCommitRevision", 2), ("streamRecovery", true),
            ("streamRecoveryVersion", 2), ("videoClockVersion", 1));
        hello[field] = JsonNode.Parse(value);
        var error = Assert.Throws<ProtocolException>(() =>
            VideoSyncNegotiationException.RequireAcknowledgement(JsonSerializer.SerializeToElement(hello), true));
        Assert.False(VideoSyncNegotiationException.Contains(new IOException("Session wrapper", error)));
    }

    [Theory]
    [InlineData("windowsEstimatedAudioLedPresentationVersion", 1)]
    [InlineData("windowsEstimatedAudioLedPresentationVersion", 3)]
    [InlineData("streamRecoveryVersion", 3)]
    [InlineData("videoClockVersion", 2)]
    public void WellFormedWrongSelectedRevisionRetainsUnavailableClassification(string field, int revision)
    {
        var hello = JsonData.Object(("audioRecoveryCommitRevision", 2), ("streamRecovery", true),
            ("streamRecoveryVersion", 2), ("videoClockVersion", 1),
            ("windowsEstimatedAudioLedPresentationVersion", 2), ("uncappedFps", true));
        hello[field] = revision;
        var error = Assert.Throws<VideoSyncNegotiationException>(() =>
            VideoSyncNegotiationException.RequireAcknowledgement(JsonSerializer.SerializeToElement(hello), true));
        Assert.True(VideoSyncNegotiationException.Contains(new IOException("Session wrapper", error)));
    }

    [Theory]
    [InlineData("av1", false, VideoClockProtocol.WindowsAv1Sdr)]
    [InlineData("h265", true, VideoClockProtocol.WindowsHevcHdr10)]
    public void CombinationAgreementIsExactAndNotTheCartesianProductOfBaseTimingAndHdr(string codec, bool hdr, string feature)
    {
        var hello = JsonData.Object(("audioRecoveryCommitRevision", 2), ("streamRecovery", true),
            ("streamRecoveryVersion", 2), ("videoClockVersion", 1),
            ("windowsEstimatedAudioLedPresentationVersion", 2),
            ("receiveCapabilities", new HdrReceiverCapabilities(true, true, true).WireValue));
        var color = new HdrVideoFormat(hdr);
        Assert.Throws<VideoSyncNegotiationException>(() => VideoSyncNegotiationException.RequireCombination(
            JsonSerializer.SerializeToElement(hello), codec, color, VideoClockProtocol.WindowsCombinations));
        hello["optionalFeatures"] = new OptionalFeatureCapabilities(feature).WireValue;
        Assert.Throws<VideoSyncNegotiationException>(() => VideoSyncNegotiationException.RequireCombination(
            JsonSerializer.SerializeToElement(hello), codec, color, OptionalFeatureCapabilities.None));
        VideoSyncNegotiationException.RequireCombination(JsonSerializer.SerializeToElement(hello),
            codec, color, VideoClockProtocol.WindowsCombinations);
        hello["optionalFeatures"] = new OptionalFeatureCapabilities(feature.ToUpperInvariant()).WireValue;
        Assert.Throws<VideoSyncNegotiationException>(() => VideoSyncNegotiationException.RequireCombination(
            JsonSerializer.SerializeToElement(hello), codec, color, VideoClockProtocol.WindowsCombinations));
        hello["optionalFeatures"] = JsonNode.Parse("""{"version":1,"supported":["duplicate","duplicate"]}""");
        var malformed = Assert.Throws<ProtocolException>(() => VideoSyncNegotiationException.RequireCombination(
            JsonSerializer.SerializeToElement(hello), codec, color, VideoClockProtocol.WindowsCombinations));
        Assert.False(VideoSyncNegotiationException.Contains(malformed));
    }

    private sealed class UnstartedVideo : IRecoverableVideoSource
    {
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public string EncoderName => "test";
        public int Width => 640;
        public int Height => 360;
        public bool SupportsStreamRecovery => true;
        public ValueTask PrepareAsync(CancellationToken token)
        {
            Started = true;
            throw new InvalidOperationException("Video must not be prepared.");
        }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) =>
            throw new InvalidOperationException("Video must not start.");
        public IAsyncEnumerable<EncodedVideo> ReadFramesAsync(CancellationToken token)
        {
            Started = true;
            throw new InvalidOperationException("Video must not start.");
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class UnstartedAudio : IAudioSource
    {
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public JsonNode Configuration => throw new InvalidOperationException("Audio must not be configured.");
        public void BeginTransmission()
        {
            Started = true;
            throw new InvalidOperationException("Audio must not mute or start.");
        }
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken token)
        {
            Started = true;
            throw new InvalidOperationException("Audio must not start.");
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
