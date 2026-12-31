using System.Buffers.Binary;
using System.Text.Json;

namespace RedrainCast.Receive.Core;

public sealed record AudioFormat(string Codec, int Channels, byte[] Configuration, int PreSkip, int GainQ8,
    bool EstimatedAudioLed = false, long? EstimatedSourcePcmOriginUs = null,
    bool WindowsEstimatedAudioLed = false)
{
    public const int Rate = 48000;
    public const int MaximumFrames = Rate / 4;

    public long ValidateWindowsCodedPts(long ptsUs, int frames, long? expectedOrdinal, bool initial)
    {
        JsonObject.Require(WindowsEstimatedAudioLed && Codec == "opus",
            "Windows coded mapping was not configured.", "AUDIO_FAILED");
        var origin = EstimatedSourcePcmOriginUs ??
            throw new ProtocolException("Windows coded origin was not configured.", "AUDIO_FAILED");
        var scaled = ((Int128)ptsUs - origin) * Rate;
        var sourceFrame = scaled >= 0 ? (scaled + 999_999) / 1_000_000 : scaled / 1_000_000;
        var ordinal = sourceFrame + PreSkip;
        JsonObject.Require(frames == 960 &&
            ordinal >= 0 && ordinal <= long.MaxValue && ordinal % frames == 0 &&
            (expectedOrdinal is { } expected ? ordinal == expected : initial ? ordinal == 0 : ordinal > 0),
            "Windows coded audio does not match the source AU ordinal.", "AUDIO_FAILED");
        var numerator = sourceFrame * 1_000_000;
        var offset = numerator >= 0 ? numerator / Rate : (numerator - Rate + 1) / Rate;
        JsonObject.Require((Int128)origin + offset == ptsUs && ptsUs >= 0,
            "Windows coded audio does not match the exact source PTS mapping.", "AUDIO_FAILED");
        return (long)ordinal;
    }

    public (int Frames, long PtsUs) TrimEstimatedPriming(long ptsUs, int frames)
    {
        if (!EstimatedAudioLed || EstimatedSourcePcmOriginUs is not { } origin || ptsUs >= origin)
            return (0, ptsUs);
        // Invert the wire's signed floor, rather than rounding a partial sample up twice.
        var ordinal = ((Int128)ptsUs - origin) * Rate / 1_000_000;
        var trim = (int)Int128.Min(frames, -ordinal);
        var remainingOrdinal = ordinal + trim;
        var offset = remainingOrdinal * 1_000_000;
        var time = offset >= 0 ? offset / Rate : (offset - Rate + 1) / Rate;
        return (trim, checked(origin + (long)time));
    }

    public static AudioFormat Parse(JsonElement json, string requested, bool estimatedAudioLed = false,
        bool windowsEstimatedAudioLed = false)
    {
        JsonObject.Require(!windowsEstimatedAudioLed || estimatedAudioLed,
            "Windows timing requires explicit selected audio-led presentation.", "UNSUPPORTED_CONFIG");
        var codec = JsonObject.Text(json, "codec");
        JsonObject.Require(codec == requested, "Audio codec substitution is forbidden.", "UNSUPPORTED_CONFIG");
        JsonObject.Require(codec is "raw" or "opus", "Unsupported audio codec.", "UNSUPPORTED_CONFIG");
        JsonObject.Require(!json.TryGetProperty("sourceClockQualified", out _) &&
            !json.TryGetProperty("sourcePcmOriginUs", out _) &&
            !json.TryGetProperty("audioOrigin", out _) && !json.TryGetProperty("audioOriginEpoch", out _),
            "Qualified or retired audio source profiles were not negotiated.", "UNSUPPORTED_CONFIG");
        long? origin = null;
        if (json.TryGetProperty("estimatedSourcePcmOriginUs", out _))
        {
            JsonObject.Require(estimatedAudioLed && codec == "opus",
                "Unexpected estimated PCM origin.", "UNSUPPORTED_CONFIG");
            try { origin = RedrainCast.Protocol.StreamRecovery.Timestamp(json, "estimatedSourcePcmOriginUs"); }
            catch (FormatException error) { throw new ProtocolException(error.Message); }
            JsonObject.Require(origin is > 0 and <= long.MaxValue / Rate, "Invalid estimated PCM origin.");
        }
        if (windowsEstimatedAudioLed && codec == "opus")
        {
            JsonObject.Require(origin is not null, "Windows coded timing requires an origin.", "UNSUPPORTED_CONFIG");
            JsonObject.Require(json.TryGetProperty("audioRecovery", out var recovery) &&
                recovery.ValueKind == JsonValueKind.String && recovery.GetString() == "deferred-v1" &&
                !json.TryGetProperty("recoveryPtsUs", out _),
                "Windows coded timing requires deferred-v1 recovery.", "UNSUPPORTED_CONFIG");
        }
        var channels = JsonObject.Number(json, "channels");
        JsonObject.Require(JsonObject.Number(json, "sampleRate") == Rate && channels is 1 or 2,
            "Audio requires 48 kHz mono/stereo.", "UNSUPPORTED_CONFIG");
        JsonObject.Require(!windowsEstimatedAudioLed || channels == 2,
            "Windows capture timing requires stereo.", "UNSUPPORTED_CONFIG");
        var data = CodecConfiguration.Buffers(json);
        if (codec == "raw")
        {
            JsonObject.Require(channels == 2 && data.Length == 0 && JsonObject.Text(json, "sampleFormat") == "s16le",
                "PCM requires stereo s16le.", "UNSUPPORTED_CONFIG");
            return new(codec, channels, [], 0, 0, estimatedAudioLed,
                WindowsEstimatedAudioLed: windowsEstimatedAudioLed);
        }
        JsonObject.Require(data.Length == 1, "Opus requires one configuration buffer.", "UNSUPPORTED_CONFIG");
        var head = data[0];
        JsonObject.Require(head.Length == 19 && head.AsSpan(0, 8).SequenceEqual("OpusHead"u8) &&
            head[8] == 1 && head[9] == channels && head[18] == 0,
            "Canonical OpusHead v1 mapping-family 0 is required.", "UNSUPPORTED_CONFIG");
        var skip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
        JsonObject.Require(!windowsEstimatedAudioLed || skip <= 9600,
            "Windows Opus pre-skip exceeds the 200 ms source mapping bound.", "UNSUPPORTED_CONFIG");
        JsonObject.Require(JsonObject.Number(json, "codecDelayNs") == skip * 1_000_000_000L / Rate &&
            JsonObject.Number(json, "seekPrerollNs") == 80_000_000, "Opus delay/preroll differs from OpusHead.");
        if (windowsEstimatedAudioLed) RequireWindowsMapping(origin!.Value, skip);
        return new(codec, channels, head, skip, BinaryPrimitives.ReadInt16LittleEndian(head.AsSpan(16)),
            estimatedAudioLed, origin, windowsEstimatedAudioLed);
    }

    private static void RequireWindowsMapping(long origin, int priming)
    {
        var firstOffset = (-(long)priming * 1_000_000 - Rate + 1) / Rate;
        JsonObject.Require(checked(origin + firstOffset) >= 0,
            "Windows coded origin/priming maps AU0 outside the wire timestamp range.", "UNSUPPORTED_CONFIG");
    }
}
