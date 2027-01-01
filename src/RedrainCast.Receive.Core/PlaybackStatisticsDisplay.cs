using System.Globalization;

namespace RedrainCast.Receive.Core;

public sealed record StatisticsField(string Id, string Label, string? Unit = null);
public sealed record StatisticsCell(StatisticsField Field, string Value, double? Number = null, bool Highlight = false,
    long? Counter = null);
public sealed record StatisticsGroup(string Id, string Title, IReadOnlyList<StatisticsCell> Cells);
public sealed record StatisticsConnection(string Channel, string Packets, string Span, string Size, string LastActivity, string Rtt);
public sealed record StatisticsDisplay(IReadOnlyList<StatisticsCell> Kpis, IReadOnlyList<StatisticsCell> Totals,
    IReadOnlyList<StatisticsGroup> Groups, IReadOnlyList<StatisticsConnection> Connections,
    IReadOnlyList<StatisticsCell> Footer);

/// <summary>One-Hz UI observation, deliberately independent of the presenter's diagnostic maximum.</summary>
public sealed class StatisticsObservedPeak
{
    private (long Session, uint Generation, long Epoch)? identity;
    private double? peak;
    public void Reset() { identity = null; peak = null; }
    public double? Sample(PlaybackStatistics playback, ReceiveStatistics receive, bool baselineReset)
    {
        var current = (receive.Session, playback.Generation, playback.Epoch);
        if (baselineReset || identity != current) { peak = null; identity = current; }
        if (playback.Sync is { } sync && sync.Generation == playback.Generation)
            peak = Math.Max(peak ?? 0, Math.Abs(sync.SignedSkewUs / 1000.0));
        return peak;
    }
}

public static class PlaybackStatisticsDisplay
{
    public const string Title = "Playback statistics";
    public const string ConnectionsTitle = "CONNECTIONS & QUEUES";
    public static readonly string[] ConnectionColumns = ["Channel", "Packets", "Span ms", "Size KiB", "Last activity", "RTT"];
    public static readonly string[] Notes = ["Positive skew = video ahead",
        "Source timestamps · not end-to-end latency", "Peak observed skew uses 1-Hz samples."];
    public const string QueueNote = "Encoded queues: waiting packets; current (peak) / cap";
    public static readonly StatisticsField[] KpiFields =
    [
        new("receivedFps", "Received FPS", "FPS"), new("decodedFps", "Decoded FPS", "FPS"),
        new("presentedFps", "Presented FPS", "FPS"), new("recentSkippedPercent", "Skipped · recent", "%")
    ];
    public static readonly StatisticsField[] VideoPresentationFields =
    [
        new("videoDynamicRange", "Stream range"), new("videoDecodeFormat", "Profile / depth"),
        new("presentationOutput", "Output")
    ];
    public static readonly StatisticsField[] VideoFields =
    [
        new("videoCodec", "Codec"), .. VideoPresentationFields, new("encodedSize", "Encoded size", "px"),
        new("captureLimit", "Capture limit", "FPS"), new("canvasSize", "Receiver canvas", "px"),
        new("rotation", "Rotation"), new("videoBitrate", "Video bitrate", "Mbps"),
        new("configuredVideoBitrate", "Configured bitrate", "Mbps"), new("networkLoss", "Network loss"),
        new("videoClock", "Video clock")
    ];
    public static readonly StatisticsField[] AudioFields =
    [
        new("audioCodec", "Audio format"), new("audioBitrate", "Audio bitrate", "kbps"),
        new("pcmBufferTarget", "PCM buffer / target", "ms"), new("devicePadding", "Device padding", "ms"),
        new("insertedSilence", "Inserted silence", "ms"), new("discardedPcm", "Discarded PCM", "ms"),
        new("avSkew", "A/V skew", "ms"), new("peakObservedSkew", "Peak observed skew", "ms"),
        new("requestedQ5Speed", "Requested Q5 speed", "×")
    ];
    private static readonly StatisticsField[] TotalFields =
        [new("decodedTotal", "Decoded"), new("presentedTotal", "Presented"), new("skippedTotal", "Skipped")];
    private static readonly StatisticsField[] FooterFields =
        [new("state", "State"), new("generation", "Generation"), new("playbackEpoch", "Playback epoch"), new("occluded", "Occluded")];

    public static string Number(double? value, bool compact = false, bool signed = false, CultureInfo? culture = null)
    {
        if (value is not { } v || !double.IsFinite(v)) return "N/A";
        var format = Math.Abs(v) >= (compact ? 1000 : 1_000_000_000) ? "0.#E0" : compact ? "0.#" : "0.0";
        return (signed && v > 0 ? "+" : "") + v.ToString(format, culture ?? CultureInfo.InvariantCulture);
    }

    public static StatisticsDisplay Create(CastRequest request, PlaybackStatistics p, ReceiveStatistics r,
        PlaybackRates rates, int canvasWidth, int canvasHeight, double? observedPeakMs, bool compact = false,
        Func<string, string>? localize = null, CultureInfo? culture = null)
    {
        var formatCulture = culture ?? CultureInfo.InvariantCulture;
        string T(string key, string english) => localize?.Invoke(key) ?? english;
        var unavailable = T("NotAvailable", "N/A");
        string N(double? value) => value is null || !double.IsFinite(value.Value) ? unavailable : Number(value, compact, culture: formatCulture);
        string Unit(string unit) => unit switch
        {
            "ms" => T("UnitMilliseconds", unit), "Mbps" => T("UnitMegabits", unit),
            "px" => T("UnitPixels", unit), "FPS" => T("UnitFrames", unit), _ => unit
        };
        string WithUnit(double? value, string unit) => value is null ? unavailable : $"{N(value)} {Unit(unit)}";
        string Count(long value) => value >= (compact ? 1_000_000 : 1_000_000_000_000) ? N(value) : value.ToString(formatCulture);
        string Size(int width, int height) => width <= 0 || height <= 0 ? unavailable :
            $"{width.ToString(formatCulture)} × {height.ToString(formatCulture)} {Unit("px")}";
        StatisticsCell[] Cells(StatisticsField[] fields, string[] values) =>
            fields.Select((f, i) => new StatisticsCell(f, values[i])).ToArray();
        string AudioTotal(long? frames, double? delta) => frames is null ? unavailable :
            $"{N(frames / 48.0)} (+{N(delta)}) {Unit("ms")}";
        string Q5Speed(AudioStatistics? audio)
        {
            if (audio is null) return unavailable;
            var extra = audio.RequestedQ5ExtraRate;
            var decimals = extra is > 0 and < 50 ? 4 : 2;
            var multiplier = decimal.Round(1 + extra / 10_000m, decimals, MidpointRounding.AwayFromZero);
            var speed = multiplier.ToString(decimals == 4 ? "F4" : "F2", formatCulture) + "×";
            return extra > 0
                ? string.Format(formatCulture, T("StatisticsQ5CatchingUp", "{0} · Catching up"), speed)
                : speed;
        }
        string QueueSize(long bytes)
        {
            var kibibytes = bytes / 1024.0;
            return kibibytes is > 0 and < 0.1
                ? $"<{0.1.ToString("0.0", formatCulture)}"
                : kibibytes.ToString("0.0", formatCulture);
        }
        string QueueSpan(long us) => (us / 1000.0).ToString("0.0", formatCulture);
        static string QueueMetric(string current, string peak, string cap) => $"{current} ({peak}) / {cap}";
        StatisticsConnection Media(string channel, WaitingQueueStatistics? queue, long? age) =>
            queue is { } q
                ? new(channel, QueueMetric(Count(q.Entries), Count(q.PeakEntries), Count(q.EntryLimit)),
                    QueueMetric(QueueSpan(q.PtsSpanUs), QueueSpan(q.PeakPtsSpanUs), QueueSpan(q.SpanLimitUs)),
                    QueueMetric(QueueSize(q.Bytes), QueueSize(q.PeakBytes), q.ByteLimit is { } cap ? QueueSize(cap) : unavailable),
                    WithUnit(age, "ms"), "—")
                : new(channel, unavailable, unavailable, unavailable, WithUnit(age, "ms"), "—");
        var kpiNumbers = new[] { rates.ReceivedFps, rates.DecodedFps, rates.PresentedFps, rates.SkippedPercent };
        var kpis = KpiFields.Select((f, i) => new StatisticsCell(f,
            N(kpiNumbers[i]) + (i == 3 && kpiNumbers[i] is not null ? formatCulture.NumberFormat.PercentSymbol : ""), kpiNumbers[i],
            i == 3 && kpiNumbers[i] > 0)).ToArray();
        var codec = request.VideoCodec switch { "h264" => "H.264", "h265" => "H.265 (HEVC)", "av1" => "AV1", _ => unavailable };
        var transfer = p.Video?.Transfer switch
        {
            VideoTransfer.Bt709 => "BT.709", VideoTransfer.Smpte170M => "SMPTE 170M",
            VideoTransfer.Gamma22 => "Gamma 2.2",
            VideoTransfer.Gamma28 => "Gamma 2.8", VideoTransfer.Srgb => "sRGB",
            VideoTransfer.Pq => "PQ", VideoTransfer.Hlg => "HLG", _ => null
        };
        var dynamicRange = p.Video is { } decoded
            ? (decoded.StreamFormat.Hdr10 ? "HDR10" : "SDR") + (transfer is null ? "" : $" · {transfer}")
            : unavailable;
        var decodeFormat = p.Video is { } video
            ? $"{(string.IsNullOrWhiteSpace(video.CodecProfile) ? unavailable : video.CodecProfile)} · " +
              (video.BitDepth is > 0 ? string.Format(formatCulture, T("StatisticsBitDepth", "{0}-bit"), video.BitDepth) : unavailable)
            : unavailable;
        var presentation = p.Presentation?.Output switch
        {
            VideoPresentationOutput.Hdr => T("StatisticsHdrOutput", "HDR output"),
            VideoPresentationOutput.SdrToneMapped => T("StatisticsSdrToneMapped", "SDR (tone-mapped)"),
            VideoPresentationOutput.Sdr => T("StatisticsSdrOutput", "SDR output"), _ => unavailable
        };
        var audioCodec = request.AudioCodec?.ToLowerInvariant() switch
        { null => T("Off", "Off"), "raw" or "pcm" => "PCM", "opus" => "Opus", _ => unavailable };
        var orientation = request.ReceiverOrientation switch
        {
            "auto" => T("Auto", "Auto"), "landscape" => T("Landscape", "Landscape"), "portrait" => T("Portrait", "Portrait"),
            _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(request.ReceiverOrientation)
        };
        var audio = p.Audio;
        var skew = p.Sync is { } sync && sync.Generation == p.Generation ? sync.SignedSkewUs / 1000.0 : (double?)null;
        var totals = new[] { p.Decoded, p.Presented, p.Skipped };
        return new(kpis, TotalFields.Select((field, i) => new StatisticsCell(field, Count(totals[i]), Counter: totals[i])).ToArray(),
            [
                new("video", "VIDEO STREAM", Cells(VideoFields,
                    [codec, dynamicRange, decodeFormat, presentation,
                     Size(p.EncodedWidth, p.EncodedHeight), request.FramesPerSecond == 0 ? T("Uncapped", "Uncapped") :
                        $"≤{request.FramesPerSecond.ToString(formatCulture)} {Unit("FPS")}",
                     Size(canvasWidth, canvasHeight),
                     $"{p.RotationDegrees.ToString(formatCulture)}° · {orientation}",
                     WithUnit(rates.VideoMbps, "Mbps"), WithUnit(request.ConfiguredVideoBitrate / 1_000_000.0, "Mbps"), unavailable,
                     p.VideoClock switch
                     {
                         VideoClockStatus.FollowingAudio => T("VideoClockFollowingAudio", "Following audio"),
                         VideoClockStatus.WaitingForAudio => T("VideoClockWaitingForAudio", "Waiting for audio"),
                         VideoClockStatus.AudioTimingUnavailable => T("VideoClockTimingUnavailable", "Timing unavailable"),
                         VideoClockStatus.AudioLost => T("VideoClockAudioLost", "Audio lost"),
                         _ => T("VideoClockIndependent", "Independent")
                     }])),
                new("audioSync", "AUDIO & SYNC", Cells(AudioFields,
                    [audioCodec, request.AudioCodec is null ? unavailable : WithUnit(rates.AudioMbps * 1000, "kbps"),
                     audio is null ? unavailable : $"{N(audio.BufferedFrames / 48.0)} / {N(audio.TargetFrames / 48.0)} {Unit("ms")}",
                     WithUnit(audio?.DevicePaddingFrames / 48.0, "ms"),
                     AudioTotal(audio?.SilenceFrames, rates.SilenceMs), AudioTotal(audio?.DiscardedFrames, rates.DiscardedMs),
                     skew is null ? unavailable : $"{Number(skew, compact, signed: true, culture: formatCulture)} {Unit("ms")}",
                     WithUnit(observedPeakMs, "ms"),
                     Q5Speed(audio)]))
            ],
            [Media(T("ChannelVideo", "Video"), request.HasVideo ? r.VideoWaitingQueue : null, r.Video.LastPacketAgeMs),
             Media(T("ChannelAudio", "Audio"), request.HasAudio ? r.AudioWaitingQueue : null, r.Audio.LastPacketAgeMs),
             new(T("ChannelControl", "Control"), "—", "—", "—", WithUnit(r.ControlAgeMs, "ms"), WithUnit(r.ControlRttMs, "ms"))],
            Cells(FooterFields, [r.Recovery?.Recovering == true ? T("Recovering", "Recovering") : T("Playing", "Playing"),
                p.Generation.ToString(formatCulture), p.Epoch.ToString(formatCulture),
                p.Occluded ? T("Yes", "Yes") : T("No", "No")]));
    }
}
