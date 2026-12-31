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
    }

    [Theory]
    [InlineData("""{"EnableAudio":true,"MaxFps":30}""", "opus", "libopus", 256_000)]
    [InlineData("""{"EnableAudio":true,"MaxFps":30,"AudioCodec":"opus","AudioBitrate":128000}""", "opus", "libopus", 256_000)]
    [InlineData("""{"EnableAudio":true,"MaxFps":30,"AudioCodec":"raw","AudioBitrate":"obsolete"}""", "raw", "", 1_536_000)]
    public void SavedSettingsIgnoreObsoleteBitrateAndKeepTheSelectedCodec(
        string saved, string codec, string encoder, int bitrate)
    {
        var settings = CaptureSettings.ReadSaved(saved);
        Assert.Equal(codec, settings.AudioCodec);
        Assert.Equal(30, settings.MaxFps);
        Assert.Equal(settings, CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings,
            CaptureSettingsJsonContext.Default.CaptureSettings)));
        var audio = JsonSerializer.SerializeToElement(settings.Request("hardware")).GetProperty("audio");
        Assert.True(audio.GetProperty("enabled").GetBoolean());
        Assert.Equal(codec, audio.GetProperty("codec").GetString());
        Assert.Equal(encoder, audio.GetProperty("encoder").GetString());
        Assert.Equal(bitrate, audio.GetProperty("bitrate").GetInt32());
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("OPUS")]
    public void InvalidEnabledAudioFailsEvenWhenVideoIsDisabled(string codec)
    {
        var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true, AudioCodec: codec);
        Assert.Throws<ArgumentException>(() => settings.Validate());
        Assert.Throws<ArgumentException>(() => CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings)));
        Assert.Throws<ArgumentException>(() => settings.Request(""));
    }

    [Fact]
    public void SavedUnsupportedAudioCodecFailsEvenWhenAudioIsDisabled()
    {
        Assert.Throws<ArgumentException>(() =>
            CaptureSettings.ReadSaved("""{"EnableAudio":false,"AudioCodec":"unknown"}"""));
    }

    [Theory]
    [InlineData("opus", 256_000)]
    [InlineData("raw", 1_536_000)]
    public void DisabledAudioRetainsPreferencesWithoutLeakingThemIntoTheRequest(string codec, int bitrate)
    {
        var settings = new CaptureSettings(AudioCodec: codec);
        var restored = CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings, CaptureSettingsJsonContext.Default.CaptureSettings));
        Assert.Equal(settings, restored);
        var audio = JsonSerializer.SerializeToElement(restored.Request("hardware")).GetProperty("audio");
        Assert.False(audio.GetProperty("enabled").GetBoolean());
        Assert.Equal("raw", audio.GetProperty("codec").GetString());
        Assert.Equal("", audio.GetProperty("encoder").GetString());
        Assert.Equal(1_536_000, audio.GetProperty("bitrate").GetInt32());
        var enabled = restored with { EnableVideo = false, EnableAudio = true };
        audio = JsonSerializer.SerializeToElement(enabled.Request("")).GetProperty("audio");
        Assert.Equal(codec, audio.GetProperty("codec").GetString());
        Assert.Equal(bitrate, audio.GetProperty("bitrate").GetInt32());
    }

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
    public void LegacyQueuePreferencesAreIgnoredAndOnlyEnabledTracksRequestTwoSeconds(bool video, bool audio)
    {
        var saved = CaptureSettings.ReadSaved(JsonSerializer.Serialize(new
        {
            EnableVideo = video, EnableAudio = audio, VideoQueueLimitMs = 500, AudioQueueLimitMs = "obsolete"
        }));
        var persisted = JsonSerializer.SerializeToElement(saved, CaptureSettingsJsonContext.Default.CaptureSettings);
        Assert.False(persisted.TryGetProperty("VideoQueueLimitMs", out _));
        Assert.False(persisted.TryGetProperty("AudioQueueLimitMs", out _));
        var request = JsonSerializer.SerializeToElement(saved.Request("hardware"));
        Assert.Equal(video, request.GetProperty("video").GetProperty("enabled").GetBoolean());
        Assert.Equal(audio, request.GetProperty("audio").GetProperty("enabled").GetBoolean());
        var options = request.GetProperty("receiverOptions");
        Assert.Equal(1, options.GetProperty("version").GetInt32());
        Assert.Equal(video, options.TryGetProperty("videoQueueLimitMs", out var videoLimit));
        Assert.Equal(audio, options.TryGetProperty("audioQueueLimitMs", out var audioLimit));
        if (video) Assert.Equal(2000, videoLimit.GetInt32());
        if (audio) Assert.Equal(2000, audioLimit.GetInt32());
        Assert.Equal(video && audio, request.TryGetProperty("videoClock", out var clock));
        if (video && audio)
        {
            Assert.Equal(1, clock.GetProperty("version").GetInt32());
            Assert.Equal("independent", clock.GetProperty("mode").GetString());
        }

        Assert.True(CaptureSettings.ReadSaved("{}").EnableVideo);
        Assert.False(CaptureSettings.ReadSaved("{}").EnableAudio);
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
    public void EmptyTrackSelectionAndLegacyQueueOverridesFailClosed()
    {
        Assert.Throws<ArgumentException>(() => new CaptureSettings(EnableVideo: false, EnableAudio: false).Validate());
        Assert.Throws<ArgumentException>(() => CaptureSettings.ReadSaved("""{"EnableVideo":false,"EnableAudio":false}"""));
        var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true);
        Assert.Throws<FormatException>(() => settings.Request("", new(AudioQueueLimitMs: 250)));
        Assert.Throws<FormatException>(() => settings.Request("", new(VideoQueueLimitMs: 2000, AudioQueueLimitMs: 2000)));
    }

    [Fact]
    public void SizeChoicesMatchAndroidPresetsAndRetainTheSavedCap()
    {
        Assert.Equal(new[] { 0, 1280, 1920, 2560, 3840 }, CaptureSettings.SizeChoices(1920, 1920, null));
        Assert.Equal(new[] { 0, 1280, 1920 }, CaptureSettings.SizeChoices(1920, 1920, 1600));
        Assert.Equal(new[] { 0, 1280, 1920, 2560, 3840 }, CaptureSettings.SizeChoices(1920, 1920, 3840));
        Assert.Equal(new[] { 1280, 1920, 2560, 3000, 3840 }, CaptureSettings.SizeChoices(3000, 1280, 5120));
        Assert.Equal(new[] { 0, 1280, 3000 }, CaptureSettings.SizeChoices(3000, 1280, 1600));
        Assert.Equal(new[] { 0, 1280, 1920, 2560, 3840 }, CaptureSettings.SizeChoices(0, 0, 5120));
    }

    [Fact]
    public void OriginalSizePersistsAndRejectsOversizeRatherThanDownscaling()
    {
        var preferences = CaptureSettings.ReadSaved("""{"MaxSize":0}""");
        Assert.Equal(0, JsonSerializer.SerializeToElement(preferences.Request("Hardware")).GetProperty("video").GetProperty("maxSize").GetInt32());
        Assert.Equal((2560, 1440), preferences.OutputSize(2560, 1440));
        Assert.Equal((2160, 3840), preferences.OutputSize(2160, 3840));
        Assert.Equal((1920, 1080), preferences.OutputSize(1921, 1081));
        Assert.Throws<ArgumentException>(() => preferences.OutputSize(3841, 2160));
        Assert.Equal((3840, 1620), (preferences with { MaxSize = 3840 }).OutputSize(5120, 2160));
        Assert.Throws<ArgumentException>(() => (preferences with { MaxSize = -1 }).Validate());
    }
}
