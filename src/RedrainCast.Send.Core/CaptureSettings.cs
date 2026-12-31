using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public sealed record CaptureSettings(int MaxSize = 1920, int MaxFps = 0, int VideoBitrate = 8_000_000,
    bool EnableAudio = false, string ReceiverOrientation = "auto", string VideoCodec = "h264",
    bool ShowPlaybackStatistics = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HdrVideoFormat? VideoColor = null,
    bool EnableVideo = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowRemoteLiveTelemetry = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int RemoteLiveDisclosureRevision = 0,
    string AudioCodec = "opus", int AudioBitrate = 192_000,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SyncVideoToAudio = false)
{
    public const int CurrentRemoteLiveDisclosureRevision = 1;
    private const int ReceiverQueueLimitMs = 2000;

    [JsonIgnore]
    public bool AllowRemoteLiveDiagnostics =>
        AllowRemoteLiveTelemetry && RemoteLiveDisclosureRevision == CurrentRemoteLiveDisclosureRevision;

    public CaptureSettings WithRemoteLiveConsent(bool telemetryAllowed, bool diagnosticRecordsAccepted) =>
        this with
        {
            AllowRemoteLiveTelemetry = telemetryAllowed,
            RemoteLiveDisclosureRevision = telemetryAllowed && diagnosticRecordsAccepted
                ? CurrentRemoteLiveDisclosureRevision : 0
        };

    public static IReadOnlyList<int> FpsPresets { get; } = Array.AsReadOnly<int>([0, 15, 24, 25, 30, 48, 50, 60, 90, 120]);
    public ReceiverOptions SelectReceiverOptions(ReceiverOptionCapabilities capabilities) =>
        capabilities.Select(ShowPlaybackStatistics, EnableVideo, EnableAudio, ReceiverQueueLimitMs, ReceiverQueueLimitMs);

    internal ReceiverOptions QueueOptions => SelectReceiverOptions(ReceiverOptionCapabilities.Implemented with { PlaybackStats = false });

    // Positive media-type hint, never a replacement for the uncapped capture limit.
    [JsonIgnore]
    public int NominalFramesPerSecond => MaxFps == 0 ? 60 : MaxFps;

    public void Validate()
    {
        if (!EnableVideo && !EnableAudio)
            throw new ArgumentException("Enable video, audio, or both before sending.");
        if (EnableAudio && (AudioCodec is not ("aac" or "opus" or "raw") ||
            (AudioCodec == "raw" ? AudioBitrate <= 0 : AudioBitrate is < 16_000 or > 512_000)))
            throw new ArgumentException("Choose PCM, AAC or Opus; AAC and Opus require a bitrate from 16000 to 512000 bits/s, and PCM requires a positive saved bitrate.");
        if (!EnableVideo) return;
        if (MaxSize is < 64 or > 3840 || MaxFps is < 0 or > 120 || VideoBitrate is < 100_000 or > 100_000_000)
            throw new ArgumentException("Size must be 64-3840, FPS uncapped (0) or 1-120 and bitrate 100000-100000000 bits/s.");
        if (ReceiverOrientation is not ("auto" or "landscape" or "portrait"))
            throw new ArgumentException("Invalid receiver orientation.");
        if (VideoCodec is not ("h264" or "h265" or "av1")) throw new ArgumentException("Choose H.264, H.265 or AV1.");
        VideoColor?.Validate(VideoCodec);
    }
    public sealed class RemoteLiveConsentDraft
    {
        public bool TelemetryAllowed { get; private set; }
        public bool DiagnosticRecordsAccepted { get; private set; }

        public RemoteLiveConsentDraft(CaptureSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            TelemetryAllowed = settings.AllowRemoteLiveTelemetry;
            DiagnosticRecordsAccepted = settings.AllowRemoteLiveDiagnostics;
        }

        public void SetTelemetryAllowed(bool allowed)
        {
            TelemetryAllowed = allowed;
            if (!allowed) DiagnosticRecordsAccepted = false;
        }

        public void AcceptDiagnosticRecords()
        {
            if (!TelemetryAllowed) throw new InvalidOperationException("Remote telemetry must be enabled first.");
            DiagnosticRecordsAccepted = true;
        }

        public CaptureSettings Apply(CaptureSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            return settings.WithRemoteLiveConsent(TelemetryAllowed, DiagnosticRecordsAccepted);
        }
    }

    public static CaptureSettings ReadSaved(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Saved sharing settings must be an object.");
        if (document.RootElement.TryGetProperty("MediaTransport", out var transport) &&
            (transport.ValueKind != JsonValueKind.String || transport.GetString() != "tcp"))
            throw new NotSupportedException("Saved settings select an unsupported transport. Only TCP is supported. Open Settings and save to replace them.");
        var settings = document.RootElement.Deserialize(CaptureSettingsJsonContext.Default.CaptureSettings)
            ?? throw new InvalidDataException("Saved sharing settings are empty.");
        if (settings.EnableVideo && settings.VideoColor?.Hdr10 == true)
            throw new NotSupportedException("Saved native HDR settings require fresh receiver negotiation. Open Settings and save to replace them.");
        settings.Validate();
        return settings;
    }

    public static CaptureInput ParseInput(string maximumDimension, string bitrateMbps, int? fps,
        string receiverOrientation, CultureInfo culture, string videoCodec = "h264", bool enableAudio = false,
        bool showPlaybackStatistics = false)
    {
        string? dimensionError = null, bitrateError = null, fpsError = null;
        if (!int.TryParse(maximumDimension.Trim(), NumberStyles.None, culture, out var size) || size is < 64 or > 3840)
            dimensionError = "Enter a whole number from 64 to 3840 pixels.";
        const NumberStyles decimalStyle = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite |
                                          NumberStyles.AllowTrailingWhite;
        if (!decimal.TryParse(bitrateMbps, decimalStyle, culture, out var mbps) || mbps is < 0.1m or > 100m)
            bitrateError = $"Enter a bitrate from {0.1m.ToString(culture)} to 100 Mbps.";
        else if (mbps * 1_000_000 != decimal.Truncate(mbps * 1_000_000))
            bitrateError = "Bitrate must represent a whole number of bits/s (up to six fractional digits in Mbps).";
        if (fps is null or < 0 or > 120) fpsError = "Choose Uncapped or an FPS cap from 1 to 120.";
        CaptureSettings? settings = null;
        if (dimensionError == null && bitrateError == null && fpsError == null)
        {
            settings = new(size, fps!.Value, (int)(mbps * 1_000_000), enableAudio, receiverOrientation, videoCodec, showPlaybackStatistics);
            settings.Validate();
        }
        return new(settings, dimensionError, bitrateError, fpsError);
    }

    public static bool TryParseAudioBitrate(string bitrateKbps, CultureInfo culture, out int bitrate)
    {
        bitrate = 0;
        const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite |
                                   NumberStyles.AllowTrailingWhite;
        if (!decimal.TryParse(bitrateKbps, style, culture, out var kbps) || kbps is < 16m or > 512m ||
            kbps * 1_000 != decimal.Truncate(kbps * 1_000))
            return false;
        bitrate = (int)(kbps * 1_000);
        return true;
    }

    public JsonObject Request(string hardwareEncoder, ReceiverOptions? effectiveOptions = null, HdrVideoFormat? color = null)
    {
        Validate();
        var format = color ?? VideoColor ?? HdrVideoFormat.Sdr;
        if (EnableVideo) format.Validate(VideoCodec);
        var request = JsonData.Object(
            ("video", JsonData.Object(
                ("enabled", EnableVideo), ("codec", EnableVideo ? VideoCodec : "h264"),
                ("encoder", EnableVideo ? hardwareEncoder : ""), ("bitrate", EnableVideo ? VideoBitrate : 8_000_000),
                ("maxSize", EnableVideo ? MaxSize : 1920), ("maxFps", EnableVideo ? MaxFps : 0), ("displayId", 0), ("orientation", "0"),
                ("crop", null), ("codecOptions", ""))),
            ("receiverOrientation", EnableVideo ? ReceiverOrientation : "auto"),
            ("audio", JsonData.Object(
                ("enabled", EnableAudio), ("codec", EnableAudio ? AudioCodec : "raw"),
                ("encoder", EnableAudio ? AudioCodec switch { "aac" => "aac", "opus" => "libopus", _ => "" } : ""),
                ("bitrate", EnableAudio && AudioCodec != "raw" ? AudioBitrate : 1_536_000),
                ("source", "output"), ("codecOptions", ""))));
        var queueOptions = QueueOptions;
        var options = effectiveOptions ?? queueOptions;
        if (options.VideoQueueLimitMs != queueOptions.VideoQueueLimitMs || options.AudioQueueLimitMs != queueOptions.AudioQueueLimitMs)
            throw new FormatException("Windows sender requires a 2000 ms receiver queue limit for each enabled track only.");
        request["receiverOptions"] = ReceiverOptionProtocol.WireValue(options);
        if (EnableVideo && EnableAudio) request["videoClock"] = SyncVideoToAudio
            ? VideoClockProtocol.WindowsEstimatedSelection : TrackNegotiation.IndependentVideoClock;
        if (EnableVideo) HdrVideoProtocol.AddFormat(request, format);
        return request;
    }

    public sealed record CaptureInput(CaptureSettings? Settings, string? DimensionError, string? BitrateError, string? FpsError);

    public (int Width, int Height) OutputSize(int width, int height)
    {
        Validate();
        if (width <= 0 || height <= 0) throw new ArgumentException("Invalid capture dimensions.");
        var scale = Math.Min(1.0, (double)MaxSize / Math.Max(width, height));
        return (Math.Max(2, (int)(width * scale) & ~1), Math.Max(2, (int)(height * scale) & ~1));
    }
}
