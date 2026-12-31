using System.Globalization;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public interface IWindowsSenderTimingSource
{
    void EnableWindowsEstimatedTiming();
}

public sealed record CodedAudioTiming(long OriginUs, int PrimingFrames, long Ordinal, int Frames)
{
    public long WirePtsUs => Map(OriginUs, checked(Ordinal - PrimingFrames));
    public long CaptureEndUs => Map(OriginUs, checked(Ordinal + Frames));

    public static long Map(long originUs, long frames)
    {
        if (originUs is <= 0 or > long.MaxValue / RecoveryAudio.Rate)
            throw new ProtocolException("AUDIO_FAILED: unsupported estimated PCM origin.");
        var numerator = checked(frames * 1_000_000L);
        var delta = numerator / RecoveryAudio.Rate;
        if (numerator % RecoveryAudio.Rate < 0) delta = checked(delta - 1);
        var pts = checked(originUs + delta);
        if (pts < 0)
            throw new ProtocolException("AUDIO_FAILED: estimated PCM mapping is outside the supported timestamp range.");
        return pts;
    }

    public void Validate(string codec)
    {
        ValidateFormat(codec, PrimingFrames, Frames);
        if (Ordinal < 0 || Ordinal % Frames != 0)
            throw new ProtocolException("AUDIO_FAILED: invalid coded source ordinal, frame count or reported priming.");
        _ = WirePtsUs;
        _ = CaptureEndUs;
    }

    internal static void ValidateFormat(string codec, int primingFrames, int frames)
    {
        if (codec is not ("aac" or "opus") || frames != (codec == "aac" ? 1024 : 960) ||
            (codec == "aac" ? primingFrames is < 1 or > 8192 : primingFrames is < 0 or > 9600))
            throw new ProtocolException("AUDIO_FAILED: unsupported coded frame count or reported encoder priming.");
    }

    public static (long Origin, int Priming) Configuration(JsonElement configuration, AudioPacketFormat format)
    {
        if (format.Codec is not ("aac" or "opus"))
            throw new ProtocolException("Estimated coded timing requires AAC or Opus.");
        var text = StrictJson.String(configuration, "estimatedSourcePcmOriginUs", 32);
        if (text.Length == 0 || text[0] is < '1' or > '9' || text.Any(c => c is < '0' or > '9') ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var origin))
            throw new ProtocolException("AUDIO_FAILED: estimated PCM origin must be a canonical positive decimal string.");
        int priming;
        if (format.Codec == "aac")
        {
            var value = StrictJson.Integer(configuration, "sourcePrimingFrames");
            if (value is < 1 or > 8192 || format.SamplesPerFrame != 1024)
                throw new ProtocolException("AUDIO_FAILED: unsupported reported AAC priming.");
            priming = (int)value;
        }
        else
        {
            if (configuration.TryGetProperty("sourcePrimingFrames", out _))
                throw new ProtocolException("AUDIO_FAILED: Opus must not carry AAC priming.");
            var data = Convert.FromBase64String(configuration.GetProperty("csd")[0].GetString()!);
            priming = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
        }
        new CodedAudioTiming(origin, priming, 0, format.Codec == "aac" ? 1024 : 960).Validate(format.Codec);
        foreach (var field in new[] { "sourceClockQualified", "sourcePcmOriginUs", "sourceTiming", "audioOrigin", "audioOriginEpoch" })
            if (configuration.TryGetProperty(field, out _))
                throw new ProtocolException("AUDIO_FAILED: unsupported source timing metadata.");
        return (origin, priming);
    }

    public static int SelectBootstrap(IReadOnlyList<CodedAudioTiming> packets, string codec, long cutoffUs)
    {
        if (packets.Count == 0) return -1;
        var required = codec == "opus" ? 3840 : 1024;
        long count = 0;
        var first = packets.Count;
        while (first > 0 && count < required)
        {
            var current = packets[--first];
            current.Validate(codec);
            if (current.CaptureEndUs <= cutoffUs) return -1;
            if (first + 1 < packets.Count)
            {
                var next = packets[first + 1];
                if (current.OriginUs != next.OriginUs || current.PrimingFrames != next.PrimingFrames ||
                    checked(current.Ordinal + current.Frames) != next.Ordinal)
                    throw new ProtocolException("AUDIO_FAILED: recovery warmup has a source coverage hole.");
            }
            count = checked(count + current.Frames);
        }
        return count >= required || packets[first].Ordinal == 0 ? first : -1;
    }
}
