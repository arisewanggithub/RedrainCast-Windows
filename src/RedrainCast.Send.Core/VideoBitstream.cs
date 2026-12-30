using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public static class VideoBitstream
{
    // At most 5,464 base64 characters, or 32,784 bytes even if every character is JSON-escaped.
    // This leaves over 31 KiB for the fixed SDR envelope and also fits the 64 KiB binary pipe.
    public const int MaximumSelectedAv1ConfigurationBytes = 4 * 1024;

    public static void ValidateSelectedAv1Output(byte[] data, byte[] configuration, int width, int height, bool initial)
    {
        if (configuration.Length > MaximumSelectedAv1ConfigurationBytes)
            throw new VideoSyncEncoderException("Selected AV1 configuration exceeds the 4 KiB transport-safe CSD budget.");
        try
        {
            Av1Bitstream.ValidateConfiguration(configuration, width, height);
            var key = Av1Bitstream.ValidateFrame(data, configuration, selected: true);
            if (initial && !key)
                throw new VideoSyncEncoderException("Selected AV1 initial output must be an actual keyframe before configuration or pictures are released.");
        }
        catch (Av1BitstreamException error) { throw new VideoSyncEncoderException(error.Message, error); }
    }

    public static bool HasConfiguration(string codec, byte[] bytes) => codec switch
    {
        "h264" => AnnexB.Units(bytes).Any(unit => (unit[0] & 31) is 7 or 8),
        "h265" => AnnexB.Units(bytes).Any(unit => (unit[0] >> 1 & 63) is 32 or 33 or 34),
        "av1" => Av1.HasSequenceHeader(bytes),
        _ => throw new ProtocolException("Unsupported video codec.")
    };

    public static byte[] Configuration(string codec, byte[] bytes) => codec switch
    {
        "h264" => AnnexB.ParameterSets(bytes),
        "h265" => Hevc.ParameterSets(bytes),
        "av1" => Av1.SequenceHeader(bytes),
        _ => throw new ProtocolException("Unsupported video codec.")
    };

    public static bool IsKeyFrame(string codec, byte[] data, byte[] configuration) => codec switch
    {
        "h264" => AnnexB.IsIdr(data),
        "h265" => Hevc.IsKeyFrame(data),
        "av1" => Av1.IsKeyFrame(data, configuration),
        _ => throw new ProtocolException("Unsupported video codec.")
    };

    public static void ValidateConfiguration(string codec, byte[] configuration, int width, int height,
        RedrainCast.Protocol.HdrVideoFormat? color = null)
    {
        color?.Validate(codec);
        switch (codec)
        {
            case "h264": H264.ValidateConfiguration(configuration, width, height); break;
            case "h265": Hevc.ValidateConfiguration(configuration, width, height, color); break;
            case "av1": Av1.ValidateConfiguration(configuration, width, height); break;
            default: throw new ProtocolException("Unsupported video codec.");
        }
    }

    public static void ValidateFrame(string codec, byte[] data, byte[] configuration)
    {
        if (codec is "h264" or "h265")
        {
            var declared = AnnexB.Units(configuration);
            foreach (var unit in AnnexB.Units(data))
            {
                var parameter = codec == "h264" ? (unit[0] & 31) is 7 or 8 : (unit[0] >> 1 & 63) is 32 or 33 or 34;
                if (parameter && !declared.Any(candidate => candidate.AsSpan().SequenceEqual(unit)))
                    throw new ProtocolException("Video picture contains unannounced parameter sets.");
            }
        }
        else if (codec == "av1" && Av1.HasSequenceHeader(data) &&
            !Av1.SequenceHeader(data).AsSpan().SequenceEqual(configuration))
            throw new ProtocolException("Video picture contains an unannounced sequence header.");
        switch (codec)
        {
            case "h264": H264.ValidateAccessUnit(data); break;
            case "h265": Hevc.ValidateAccessUnit(data, configuration); break;
            case "av1": Av1.ValidateAccessUnit(data, configuration); break;
            default: throw new ProtocolException("Unsupported video codec.");
        }
    }
}
