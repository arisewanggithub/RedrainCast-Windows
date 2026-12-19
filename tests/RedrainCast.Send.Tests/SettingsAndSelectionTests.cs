using System.Globalization;
using System.Net;
using System.Text.Json;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SettingsAndSelectionTests
{
    private static ReceiverEndpoint Receiver(int number, bool busy = false, string name = "TV") =>
        new(IPAddress.Parse($"192.168.1.{number}"), 27184, name, busy);

    [Fact]
    public void FirstAvailableReceiverIsSelectedAndManualEntryIsAlwaysLast()
    {
        var selection = new ReceiverSelection();
        selection.Refresh([]);
        Assert.Null(selection.Selected);
        Assert.Same(ReceiverChoice.Manual, Assert.Single(selection.Choices));
        selection.Refresh([Receiver(1, true), Receiver(2), Receiver(3)]);
        Assert.Equal(Receiver(2).Key, selection.Selected!.Endpoint!.Key);
        Assert.Same(ReceiverChoice.Manual, selection.Choices.Last());
    }

    [Fact]
    public void BusyReceiversDoNotPreventLaterInitialSelection()
    {
        var selection = new ReceiverSelection();
        selection.Refresh([Receiver(1, true)]);
        Assert.Null(selection.Selected);
        selection.Refresh([Receiver(1)]);
        Assert.Equal(Receiver(1).Key, selection.Selected!.Endpoint!.Key);
    }

    [Fact]
    public void ManualChoiceSurvivesDiscoveryAndDiscoveredChoiceIgnoresHiddenManualInput()
    {
        var selection = new ReceiverSelection();
        selection.Select(ReceiverChoice.Manual);
        selection.Refresh([Receiver(1)]);
        Assert.True(selection.Selected!.IsManual);
        Assert.Equal(IPAddress.Loopback, selection.Resolve("127.0.0.1", "27184").Address);
        selection.Select(selection.Choices[0]);
        Assert.Equal(Receiver(1), selection.Resolve("invalid hidden IP", "invalid hidden port"));
    }

    [Fact]
    public void SelectionTracksEndpointNotOrderOrNameAndDoesNotRedirectOnExpiry()
    {
        var selection = new ReceiverSelection();
        selection.Refresh([Receiver(1), Receiver(2)]);
        selection.Select(selection.Choices[1]);
        selection.Refresh([Receiver(3, name: "TV"), Receiver(2, name: "Renamed")]);
        Assert.Equal(Receiver(2).Key, selection.Selected!.Endpoint!.Key);
        Assert.Equal("Renamed", selection.Selected.Endpoint.Name);
        selection.Refresh([Receiver(3, name: "Renamed")]);
        Assert.False(selection.Selected.IsCurrent);
        Assert.Equal(Receiver(2).Key, selection.Selected.Endpoint!.Key);
        Assert.Throws<ArgumentException>(() => selection.Resolve("", ""));
        Assert.Same(ReceiverChoice.Manual, selection.Choices.Last());
        selection.Refresh([Receiver(2)]);
        Assert.True(selection.Selected.IsCurrent);
    }

    [Fact]
    public void BusySelectionIsPreservedButCannotEvictAnExistingCast()
    {
        var selection = new ReceiverSelection();
        selection.Refresh([Receiver(1)]);
        selection.Refresh([Receiver(1, true), Receiver(2)]);
        Assert.Equal(Receiver(1).Key, selection.Selected!.Endpoint!.Key);
        Assert.Throws<ArgumentException>(() => selection.Resolve("", ""));
    }

    [Theory]
    [InlineData("", "27184")]
    [InlineData("TV", "27184")]
    [InlineData("127.0.0.1", "0")]
    [InlineData("127.0.0.1", "65536")]
    [InlineData("127.0.0.1", "27184.5")]
    public void InvalidManualValuesFailExplicitly(string ip, string port)
    {
        var selection = new ReceiverSelection();
        selection.Select(ReceiverChoice.Manual);
        Assert.Throws<ArgumentException>(() => selection.Resolve(ip, port));
    }

    [Fact]
    public void UntouchedEmptyManualAddressHasNoRedFeedbackButRemainsInvalid()
    {
        var input = ManualReceiverInput.Parse("", "27184");
        Assert.Null(input.Endpoint);
        Assert.Equal("Enter the receiver's IP address.", input.AddressError);
        Assert.Null(input.PortError);
        Assert.Equal((null, (string?)null), input.Feedback(false, false));
        Assert.Equal(("Enter the receiver's IP address.", (string?)null), input.Feedback(true, false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("65536")]
    [InlineData("0")]
    [InlineData("27184.5")]
    public void PortFeedbackOnlyAppearsAfterPortInteraction(string port)
    {
        var input = ManualReceiverInput.Parse("127.0.0.1", port);
        Assert.Null(input.Endpoint);
        Assert.Null(input.AddressError);
        Assert.Null(input.Feedback(true, false).Port);
        Assert.Equal("Enter a whole-number TCP port from 1 to 65535.", input.Feedback(false, true).Port);
        Assert.Null(input.Feedback(false, true).Address);
    }

    [Fact]
    public void InvalidAddressDoesNotBlameAValidPortAndCorrectionsClearFeedback()
    {
        var invalid = ManualReceiverInput.Parse("not-an-ip", "27184");
        Assert.Equal("Enter a numeric IPv4 or IPv6 address.", invalid.Feedback(true, true).Address);
        Assert.Null(invalid.Feedback(true, true).Port);
        var corrected = ManualReceiverInput.Parse("127.0.0.1", "27184");
        Assert.Equal(IPAddress.Loopback, corrected.Endpoint!.Address);
        Assert.Equal((null, (string?)null), corrected.Feedback(true, true));
        Assert.Equal("Enter the receiver's IP address.",
            Assert.Throws<ArgumentException>(() => ReceiverEndpoint.Manual("", 27184)).Message);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void ValidManualAddressesAcceptTheDefaultPort(string address)
    {
        var input = ManualReceiverInput.Parse(address, "27184");
        Assert.NotNull(input.Endpoint);
        Assert.Null(input.AddressError);
        Assert.Null(input.PortError);
        Assert.Equal(27184, input.Endpoint.Port);
    }

    [Fact]
    public void NewSettingsDefaultToUncappedAndSavedCustomOrExistingRatesArePreserved()
    {
        Assert.Equal(0, new CaptureSettings().MaxFps);
        Assert.Equal(new[] { 0, 15, 24, 25, 30, 48, 50, 60, 90, 120 }, CaptureSettings.FpsPresets);
        foreach (var fps in new[] { 0, 1, 27, 30, 48, 60, 90, 120 })
        {
            var settings = new CaptureSettings(MaxFps: fps);
            settings.Validate();
            Assert.Equal(settings, JsonSerializer.Deserialize<CaptureSettings>(JsonSerializer.Serialize(settings)));
            var request = JsonSerializer.SerializeToElement(settings.Request("Hardware"));
            Assert.Equal(fps, request.GetProperty("video").GetProperty("maxFps").GetInt32());
            Assert.Equal(fps == 0 ? 60 : fps, settings.NominalFramesPerSecond);
        }

        Assert.Throws<ArgumentException>(() => new CaptureSettings(MaxFps: 121).Validate());
        Assert.Throws<ArgumentException>(() => new CaptureSettings(MaxFps: -1).Validate());
        Assert.Equal(60, CaptureSettings.ReadSaved("""{"MaxFps":60}""").MaxFps);
        Assert.Equal(0, CaptureSettings.ReadSaved("{}").MaxFps);
        Assert.Equal(0, CaptureSettings.ParseInput("1920", "8", 0, "auto", CultureInfo.InvariantCulture).Settings!.MaxFps);
    }

    [Fact]
    public void LegacySettingsGainOpusDefaultsWithoutReplacingExplicitAudioPreferences()
    {
        var legacy = CaptureSettings.ReadSaved("""{"EnableAudio":true,"MaxFps":30}""");
        Assert.Equal("opus", legacy.AudioCodec);
        Assert.Equal(192_000, legacy.AudioBitrate);
        Assert.Equal(30, legacy.MaxFps);
        Assert.Equal("aac", CaptureSettings.ReadSaved("""{"EnableAudio":true,"AudioCodec":"aac"}""").AudioCodec);
        Assert.Equal(192_000, CaptureSettings.ReadSaved("""{"EnableAudio":true,"AudioCodec":"aac"}""").AudioBitrate);
        Assert.Equal(128_000, CaptureSettings.ReadSaved("""{"AudioBitrate":128000}""").AudioBitrate);
        foreach (var codec in new[] { "opus", "aac" })
        {
            var settings = legacy with { AudioCodec = codec, AudioBitrate = 192_125 };
            Assert.Equal(settings, CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings,
                CaptureSettingsJsonContext.Default.CaptureSettings)));
            var audio = JsonSerializer.SerializeToElement(settings.Request("hardware")).GetProperty("audio");
            Assert.Equal(codec, audio.GetProperty("codec").GetString());
            Assert.Equal(codec == "aac" ? "aac" : "libopus", audio.GetProperty("encoder").GetString());
            Assert.Equal(192_125, audio.GetProperty("bitrate").GetInt32());
        }
    }

    [Theory]
    [InlineData("unknown", 192_000)]
    [InlineData("AAC", 192_000)]
    [InlineData("aac", 15_999)]
    [InlineData("opus", 512_001)]
    public void InvalidEnabledAudioFailsEvenWhenVideoIsDisabled(string codec, int bitrate)
    {
        var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true,
            AudioCodec: codec, AudioBitrate: bitrate);
        Assert.Throws<ArgumentException>(() => settings.Validate());
        Assert.Throws<ArgumentException>(() => CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings)));
        Assert.Throws<ArgumentException>(() => settings.Request(""));
    }

    [Fact]
    public void ExplicitLegacyRawAudioRemainsRawUntilUserChoosesAnEncodedCodec()
    {
        var settings = CaptureSettings.ReadSaved("""{"EnableAudio":true,"AudioCodec":"raw","AudioBitrate":128000}""");
        Assert.Equal("raw", settings.AudioCodec);
        Assert.Equal(128_000, settings.AudioBitrate);
        Assert.Equal(settings, CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings,
            CaptureSettingsJsonContext.Default.CaptureSettings)));
        var audio = JsonSerializer.SerializeToElement(settings.Request("hardware")).GetProperty("audio");
        Assert.Equal("raw", audio.GetProperty("codec").GetString());
        Assert.Equal("", audio.GetProperty("encoder").GetString());
        Assert.Equal(1_536_000, audio.GetProperty("bitrate").GetInt32());
        Assert.Throws<ArgumentException>(() => (settings with { AudioBitrate = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => (settings with { AudioBitrate = -1 }).Validate());
    }

    [Fact]
    public void DisabledAudioRetainsPreferencesWithoutLeakingThemIntoTheRequest()
    {
        var settings = new CaptureSettings(AudioCodec: "aac", AudioBitrate: 128_000);
        var restored = CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings, CaptureSettingsJsonContext.Default.CaptureSettings));
        Assert.Equal(settings, restored);
        var audio = JsonSerializer.SerializeToElement(restored.Request("hardware")).GetProperty("audio");
        Assert.False(audio.GetProperty("enabled").GetBoolean());
        Assert.Equal("raw", audio.GetProperty("codec").GetString());
        Assert.Equal(1_536_000, audio.GetProperty("bitrate").GetInt32());
        var enabled = restored with { EnableVideo = false, EnableAudio = true };
        audio = JsonSerializer.SerializeToElement(enabled.Request("")).GetProperty("audio");
        Assert.Equal("aac", audio.GetProperty("codec").GetString());
        Assert.Equal(128_000, audio.GetProperty("bitrate").GetInt32());
    }

    [Theory]
    [InlineData("en-US", "16", 16_000)]
    [InlineData("en-US", "512", 512_000)]
    [InlineData("en-US", " 192.125 ", 192_125)]
    [InlineData("fr-FR", "192,125", 192_125)]
    public void AudioBitrateParsingUsesRetainedCultureAndExactBits(string culture, string text, int expected)
    {
        Assert.True(CaptureSettings.TryParseAudioBitrate(text, CultureInfo.GetCultureInfo(culture), out var bitrate));
        Assert.Equal(expected, bitrate);
        new CaptureSettings(EnableVideo: false, EnableAudio: true, AudioCodec: "aac", AudioBitrate: bitrate).Validate();
        new CaptureSettings(EnableVideo: false, EnableAudio: true, AudioBitrate: bitrate).Validate();
    }

    [Theory]
    [InlineData("")]
    [InlineData("15.999")]
    [InlineData("512.001")]
    [InlineData("192.0001")]
    [InlineData("192,125")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e2")]
    [InlineData("-192")]
    public void InvalidAudioBitratesAreNotClampedOrDefaulted(string text) =>
        Assert.False(CaptureSettings.TryParseAudioBitrate(text, CultureInfo.InvariantCulture, out _));

    [Fact]
    public void RemoteLiveTelemetryRequiresExplicitPersistedConsentAndIsNotSentToReceiver()
    {
        Assert.False(CaptureSettings.ReadSaved("{}").AllowRemoteLiveTelemetry);
        var optedIn = new CaptureSettings(AllowRemoteLiveTelemetry: true);
        var json = JsonSerializer.Serialize(optedIn, CaptureSettingsJsonContext.Default.CaptureSettings);
        Assert.True(CaptureSettings.ReadSaved(json).AllowRemoteLiveTelemetry);
        Assert.False(CaptureSettings.ReadSaved("""{"AllowRemoteLiveTelemetry":false}""").AllowRemoteLiveTelemetry);
        Assert.DoesNotContain("AllowRemoteLiveTelemetry", optedIn.Request("hardware").ToJsonString());
    }

    [Fact]
    public void LegacyTelemetryConsentDoesNotGrantDiagnosticRecordsAndRevocationClearsBoth()
    {
        var legacy = CaptureSettings.ReadSaved("""{"MaxFps":30,"AllowRemoteLiveTelemetry":true}""");
        Assert.True(legacy.AllowRemoteLiveTelemetry);
        Assert.False(legacy.AllowRemoteLiveDiagnostics);
        Assert.Equal(0, legacy.RemoteLiveDisclosureRevision);

        var draft = new CaptureSettings.RemoteLiveConsentDraft(legacy);
        var unchanged = draft.Apply(legacy);
        Assert.True(unchanged.AllowRemoteLiveTelemetry);
        Assert.False(unchanged.AllowRemoteLiveDiagnostics);
        Assert.Equal(30, unchanged.MaxFps);

        draft.AcceptDiagnosticRecords();
        Assert.False(legacy.AllowRemoteLiveDiagnostics);
        var accepted = draft.Apply(unchanged);
        var saved = JsonSerializer.Serialize(accepted, CaptureSettingsJsonContext.Default.CaptureSettings);
        var restored = CaptureSettings.ReadSaved(saved);
        Assert.True(restored.AllowRemoteLiveTelemetry);
        Assert.True(restored.AllowRemoteLiveDiagnostics);
        Assert.Equal(CaptureSettings.CurrentRemoteLiveDisclosureRevision, restored.RemoteLiveDisclosureRevision);
        Assert.DoesNotContain("RemoteLiveDisclosureRevision", restored.Request("hardware").ToJsonString());
        Assert.DoesNotContain("AllowRemoteLiveDiagnostics", saved);

        var edit = new CaptureSettings.RemoteLiveConsentDraft(restored);
        edit.SetTelemetryAllowed(false);
        Assert.Throws<InvalidOperationException>(edit.AcceptDiagnosticRecords);
        var revoked = edit.Apply(restored);
        Assert.False(revoked.AllowRemoteLiveTelemetry);
        Assert.False(revoked.AllowRemoteLiveDiagnostics);
        Assert.Equal(0, revoked.RemoteLiveDisclosureRevision);
        Assert.False(CaptureSettings.ReadSaved(JsonSerializer.Serialize(revoked,
            CaptureSettingsJsonContext.Default.CaptureSettings)).AllowRemoteLiveDiagnostics);
        edit.SetTelemetryAllowed(true);
        Assert.False(edit.Apply(revoked).AllowRemoteLiveDiagnostics);
        Assert.False(CaptureSettings.ReadSaved(
            """{"AllowRemoteLiveTelemetry":true,"RemoteLiveDisclosureRevision":2}""").AllowRemoteLiveDiagnostics);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SelectedTracksAndQueueLimitsPersistAndOnlyEnabledTracksHaveReceiverOptions(bool video, bool audio)
    {
        var settings = new CaptureSettings(EnableVideo: video, EnableAudio: audio,
            VideoQueueLimitMs: 500, AudioQueueLimitMs: 750);
        var saved = CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings, CaptureSettingsJsonContext.Default.CaptureSettings));
        Assert.Equal(settings, saved);
        var request = JsonSerializer.SerializeToElement(saved.Request("hardware"));
        Assert.Equal(video, request.GetProperty("video").GetProperty("enabled").GetBoolean());
        Assert.Equal(audio, request.GetProperty("audio").GetProperty("enabled").GetBoolean());
        var options = request.GetProperty("receiverOptions");
        Assert.Equal(video, options.TryGetProperty("videoQueueLimitMs", out var videoLimit));
        Assert.Equal(audio, options.TryGetProperty("audioQueueLimitMs", out var audioLimit));
        if (video) Assert.Equal(500, videoLimit.GetInt32());
        if (audio) Assert.Equal(750, audioLimit.GetInt32());
        Assert.Equal(video && audio, request.TryGetProperty("videoClock", out var clock));
        if (video && audio)
        {
            Assert.Equal(1, clock.GetProperty("version").GetInt32());
            Assert.Equal("independent", clock.GetProperty("mode").GetString());
        }

        Assert.True(CaptureSettings.ReadSaved("{}").EnableVideo);
        Assert.False(CaptureSettings.ReadSaved("{}").EnableAudio);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TwoSecondSelectionsPersistAndUseExistingWireFields(bool video, bool audio)
    {
        Assert.Equal(new[] { 250, 500, 750, 1000, 2000 }, CaptureSettings.QueueLimitPresets);
        var settings = new CaptureSettings(EnableVideo: video, EnableAudio: audio,
            VideoQueueLimitMs: 2000, AudioQueueLimitMs: 2000);
        var saved = CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings, CaptureSettingsJsonContext.Default.CaptureSettings));
        Assert.Equal(settings, saved);
        var options = JsonSerializer.SerializeToElement(saved.Request("hardware")).GetProperty("receiverOptions");
        Assert.Equal(1, options.GetProperty("version").GetInt32());
        Assert.Equal(video, options.TryGetProperty("videoQueueLimitMs", out var videoLimit));
        Assert.Equal(audio, options.TryGetProperty("audioQueueLimitMs", out var audioLimit));
        if (video) Assert.Equal(2000, videoLimit.GetInt32());
        if (audio) Assert.Equal(2000, audioLimit.GetInt32());
    }

    [Fact]
    public void AudioOnlyRetainsSavedVideoPreferencesButSendsAndroidsValidDisabledVideoPlaceholders()
    {
        var videoSettings = new CaptureSettings(720, 90, 5_500_000, ReceiverOrientation: "portrait", VideoCodec: "h265");
        var settings = videoSettings with { EnableVideo = false, EnableAudio = true };
        var saved = CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings, CaptureSettingsJsonContext.Default.CaptureSettings));
        Assert.Equal(videoSettings, saved with { EnableVideo = true, EnableAudio = false });
        var request = JsonSerializer.SerializeToElement(saved.Request("must not be sent"));
        var video = request.GetProperty("video");
        Assert.False(video.GetProperty("enabled").GetBoolean());
        Assert.Equal("h264", video.GetProperty("codec").GetString());
        Assert.Equal("", video.GetProperty("encoder").GetString());
        Assert.Equal(8_000_000, video.GetProperty("bitrate").GetInt32());
        Assert.Equal(1920, video.GetProperty("maxSize").GetInt32());
        Assert.Equal(0, video.GetProperty("maxFps").GetInt32());
        Assert.Equal(0, video.GetProperty("displayId").GetInt32());
        Assert.Equal("0", video.GetProperty("orientation").GetString());
        Assert.Equal(JsonValueKind.Null, video.GetProperty("crop").ValueKind);
        Assert.Equal("", video.GetProperty("codecOptions").GetString());
        Assert.Equal("auto", request.GetProperty("receiverOrientation").GetString());
    }

    [Fact]
    public void EmptyTrackSelectionAndInvalidSavedQueueLimitsFailClosed()
    {
        Assert.Throws<ArgumentException>(() => new CaptureSettings(EnableVideo: false, EnableAudio: false).Validate());
        Assert.Throws<ArgumentException>(() => CaptureSettings.ReadSaved("""{"EnableVideo":false,"EnableAudio":false}"""));
        Assert.Throws<ArgumentException>(() => new CaptureSettings(VideoQueueLimitMs: 249).Validate());
        Assert.Throws<ArgumentException>(() => new CaptureSettings(EnableVideo: false, EnableAudio: true, AudioQueueLimitMs: 1001).Request(""));
        var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true);
        Assert.Throws<FormatException>(() => settings.Request("", new(VideoQueueLimitMs: 250, AudioQueueLimitMs: 250)));
    }

    [Theory]
    [InlineData("", "8", true, false)]
    [InlineData("720.5", "8", true, false)]
    [InlineData("63", "8", true, false)]
    [InlineData("3841", "8", true, false)]
    [InlineData("720", "", false, true)]
    [InlineData("720", "NaN", false, true)]
    [InlineData("720", "Infinity", false, true)]
    [InlineData("720", "8e1", false, true)]
    [InlineData("720", "0.09", false, true)]
    [InlineData("720", "100.1", false, true)]
    [InlineData("720", "8.0000001", false, true)]
    [InlineData("720", "1,5", false, true)]
    public void InvalidTextIsReportedWithoutClampingOrSubstitution(string size, string mbps,
        bool dimensionError, bool bitrateError)
    {
        var result = CaptureSettings.ParseInput(size, mbps, 60, "auto", CultureInfo.InvariantCulture);
        Assert.Null(result.Settings);
        Assert.Equal(dimensionError, result.DimensionError != null);
        Assert.Equal(bitrateError, result.BitrateError != null);
    }

    [Theory]
    [InlineData("en-US", "8.5")]
    [InlineData("fr-FR", "8,5")]
    public void DecimalBitrateUsesTheUiCultureAndRetainsExactBits(string culture, string mbps)
    {
        var input = CaptureSettings.ParseInput("720", mbps, 120, "auto", CultureInfo.GetCultureInfo(culture));
        Assert.Equal(new CaptureSettings(720, 120, 8_500_000), input.Settings);
        Assert.Null(input.DimensionError);
        Assert.Null(input.BitrateError);
        Assert.Null(input.FpsError);
    }

    [Theory]
    [InlineData("1920", "8", 0)]
    [InlineData("1920", "8", 1)]
    [InlineData("64", "0.1", 15)]
    [InlineData("3840", "100", 120)]
    [InlineData("1920", "8.123456", 90)]
    public void ValidBoundariesAndFractionalMbpsAreAccepted(string size, string mbps, int fps)
    {
        Assert.NotNull(CaptureSettings.ParseInput(size, mbps, fps, "auto", CultureInfo.InvariantCulture).Settings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(121)]
    public void InvalidFpsChoicesFailWithoutDefaultingToUncapped(int? fps)
    {
        var input = CaptureSettings.ParseInput("1920", "8", fps, "auto", CultureInfo.InvariantCulture);
        Assert.Null(input.Settings);
        Assert.Equal("Choose Uncapped or an FPS cap from 1 to 120.", input.FpsError);
    }
}
