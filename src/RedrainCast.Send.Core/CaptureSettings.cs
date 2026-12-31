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
    string AudioCodec = "opus",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SyncVideoToAudio = false)
{
    public const int CurrentRemoteLiveDisclosureRevision = 1;
    public const int OriginalSize = 0;
    public const int MaximumOutputDimension = 3840;
    private const int ReceiverQueueLimitMs = 2000;
    private static readonly int[] SizePresets = [OriginalSize, 1280, 1920, 2560, MaximumOutputDimension];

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

    public static bool IsOriginalSizeAvailable(int? sourceLongEdge) => sourceLongEdge is null or <= MaximumOutputDimension;

    public static IEnumerable<int> SizeChoices(int saved, int selected, int? sourceLongEdge) =>
        SizePresets.Append(saved).Append(selected).Distinct()
            .Where(size => size == selected || (size == saved && !SizePresets.Contains(size)) || (size == OriginalSize
                ? IsOriginalSizeAvailable(sourceLongEdge) : sourceLongEdge is null || size <= sourceLongEdge))
            .Order();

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
        if (AudioCodec is not ("opus" or "raw"))
            throw new ArgumentException("Choose PCM or Opus.");
        if (!EnableVideo) return;
        if (MaxSize != OriginalSize && MaxSize is (< 64 or > MaximumOutputDimension))
            throw new ArgumentException($"Size must be original (0) or 64-{MaximumOutputDimension}.");
        if (MaxFps is < 0 or > 120 || VideoBitrate is < 100_000 or > 100_000_000)
            throw new ArgumentException("FPS must be uncapped (0) or 1-120 and bitrate 100000-100000000 bits/s.");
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

    internal static int AudioBitrateForCodec(string codec) => codec switch
    {
        "opus" => 256_000,
        "raw" => 1_536_000,
        _ => throw new ArgumentException("Choose PCM or Opus.", nameof(codec))
    };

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
                ("encoder", EnableAudio && AudioCodec == "opus" ? "libopus" : ""),
                ("bitrate", AudioBitrateForCodec(EnableAudio ? AudioCodec : "raw")),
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

    public (int Width, int Height) OutputSize(int width, int height)
    {
        Validate();
        if (width <= 0 || height <= 0) throw new ArgumentException("Invalid capture dimensions.");
        var sourceLongEdge = Math.Max(width, height);
        if (MaxSize == OriginalSize && !IsOriginalSizeAvailable(sourceLongEdge))
            throw new ArgumentException($"Original size exceeds the {MaximumOutputDimension} px limit. Choose a size cap in Sharing settings.");
        var scale = MaxSize == OriginalSize ? 1.0 : Math.Min(1.0, (double)MaxSize / sourceLongEdge);
        return (Math.Max(2, (int)(width * scale) & ~1), Math.Max(2, (int)(height * scale) & ~1));
    }
}
