using System.Buffers.Binary;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public sealed record AudioPacketFormat(string Codec, int SamplesPerFrame = 1024)
{
    public static AudioPacketFormat Parse(JsonElement configuration, string requested)
    {
        var codec = StrictJson.String(configuration, "codec", 16);
        if (codec != requested || codec is not ("raw" or "aac" or "opus") ||
            StrictJson.Integer(configuration, "sampleRate") != RecoveryAudio.Rate ||
            StrictJson.Integer(configuration, "channels") != 2 || configuration.TryGetProperty("recoveryPtsUs", out _))
            throw new ProtocolException("Source audio differs from the requested stereo 48 kHz codec.");
        if (!configuration.TryGetProperty("csd", out var csd) || csd.ValueKind != JsonValueKind.Array)
            throw new ProtocolException("Source audio configuration buffers are missing.");
        if (codec == "raw")
        {
            if (csd.GetArrayLength() != 0 || StrictJson.String(configuration, "sampleFormat", 16) != "s16le")
                throw new ProtocolException("Source PCM requires stereo s16le without codec data.");
            return new(codec);
        }
        if (csd.GetArrayLength() != 1 || csd[0].ValueKind != JsonValueKind.String)
            throw new ProtocolException("Compressed audio requires one configuration buffer.");
        byte[] data;
        try { data = Convert.FromBase64String(csd[0].GetString()!); }
        catch (FormatException error) { throw new ProtocolException($"Invalid audio codec data: {error.Message}"); }
        if (codec == "aac")
        {
            if (data.Length != 2 || data[0] != 0x11 || (data[1] != 0x90 && data[1] != 0x94))
                throw new ProtocolException("Source AAC must be canonical stereo 48 kHz AAC-LC.");
            return new(codec, data[1] == 0x90 ? 1024 : 960);
        }
        if (data.Length != 19 || !data.AsSpan(0, 8).SequenceEqual("OpusHead"u8) ||
            data[8] != 1 || data[9] != 2 || data[18] != 0 ||
            StrictJson.Integer(configuration, "codecDelayNs") !=
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10)) * 1_000_000_000L / RecoveryAudio.Rate ||
            StrictJson.Integer(configuration, "seekPrerollNs") != 80_000_000)
            throw new ProtocolException("Source Opus requires canonical OpusHead and matching delay/preroll.");
        return new(codec);
    }

    public int Frames(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > 262144) throw new ProtocolException("Invalid audio access unit size.");
        try { return RecoveryAudio.Frames(Codec, data, SamplesPerFrame); }
        catch (FormatException error) { throw new ProtocolException(error.Message); }
    }

    public IEnumerable<AudioPacket> Packets(AudioPacket packet)
    {
        if (packet.PtsUs < 0) throw new ProtocolException("Invalid source audio timestamp.");
        if (Codec == "raw") return PcmPackets.Split(packet);
        _ = RecoveryAudio.End(packet.PtsUs, Frames(packet.Data));
        return [packet];
    }
}

public sealed class PcmAudioFramer(int framesPerPacket)
{
    private readonly byte[] pending = new byte[framesPerPacket is > 0 and <= 5760
        ? framesPerPacket * 4 : throw new ArgumentOutOfRangeException(nameof(framesPerPacket))];
    private int count;
    private long? origin;
    private long emittedFrames;
    private long receivedFrames;
    private long? expectedCapturePts;
    private long? previousCapturePts;
    private ulong? expectedCapturePosition;
    private bool discontinuityChecked;
    private long clockCorrectionUs, targetCorrectionUs;
    private readonly CaptureAudioFraming? captureEvidence;
    private readonly bool processLoopbackSampleClock;

    internal PcmAudioFramer(int framesPerPacket, bool collectCaptureEvidence,
        bool processLoopbackSampleClock = false) : this(framesPerPacket)
    {
        if (collectCaptureEvidence) captureEvidence = new();
        this.processLoopbackSampleClock = processLoopbackSampleClock;
    }

    public IEnumerable<AudioPacket> Push(AudioPacket packet)
    {
        try { return PushCore(packet); }
        catch
        {
            captureEvidence?.Retire("PCM framing failed");
            packet.CaptureEvidence?.Epoch.Retire("PCM framing failed");
            throw;
        }
    }

    private IEnumerable<AudioPacket> PushCore(AudioPacket packet)
    {
        if (packet.Data.Length is 0 or > 262144 || packet.Data.Length % 4 != 0 || packet.PtsUs < 0)
            throw new ProtocolException("Invalid encoder input PCM.");
        if (processLoopbackSampleClock && (!packet.PcmDiscontinuityChecked || packet.PcmFramePosition.HasValue))
            throw new ProtocolException("Process-loopback sample clock requires validated virtual capture packets.");
        captureEvidence?.Validate(packet);
        var frames = packet.Data.Length / 4;
        if (previousCapturePts is { } previous && packet.PtsUs < previous)
            throw new ProtocolException($"Encoder input PCM clock moved backwards: previousPtsUs={previous}, ptsUs={packet.PtsUs}.");
        if (expectedCapturePts.HasValue && packet.PcmFramePosition.HasValue != expectedCapturePosition.HasValue)
            throw new ProtocolException("Encoder input PCM device-position evidence changed during capture.");
        if (expectedCapturePts.HasValue && packet.PcmDiscontinuityChecked != discontinuityChecked)
            throw new ProtocolException("Encoder input PCM discontinuity validation changed during capture.");
        if (packet.PcmFramePosition is { } position)
        {
            if (expectedCapturePosition is { } expectedPosition && position != expectedPosition)
                throw new ProtocolException($"Encoder input PCM device position is discontinuous: expectedFrame={expectedPosition}, frame={position}, frames={frames}.");
        }
        else if (!packet.PcmDiscontinuityChecked && expectedCapturePts is { } expected &&
            Math.Abs(packet.PtsUs - expected) > 1_000)
            throw new ProtocolException($"Encoder input PCM clock is discontinuous: expectedPtsUs={expected}, ptsUs={packet.PtsUs}, deltaUs={packet.PtsUs - expected}, frames={frames}.");
        origin ??= packet.PtsUs;
        var sampleClockPts = checked(origin.Value + receivedFrames * 1_000_000L / RecoveryAudio.Rate);
        targetCorrectionUs = processLoopbackSampleClock ? 0 : checked(packet.PtsUs - sampleClockPts);
        if (Math.Abs(targetCorrectionUs - clockCorrectionUs) > 5_000)
            throw new ProtocolException($"Encoder input PCM clock exceeded the 5 ms residual audio/video tracking bound: ptsUs={packet.PtsUs}, sampleClockPtsUs={sampleClockPts}, correctionUs={clockCorrectionUs}, residualUs={targetCorrectionUs - clockCorrectionUs}, frames={frames}, deviceFrame={packet.PcmFramePosition}, discontinuityChecked={packet.PcmDiscontinuityChecked}.");
        expectedCapturePts = RecoveryAudio.End(packet.PtsUs, frames);
        previousCapturePts = packet.PtsUs;
        discontinuityChecked = packet.PcmDiscontinuityChecked;
        expectedCapturePosition = packet.PcmFramePosition is { } capturePosition
            ? checked(capturePosition + (ulong)frames) : null;
        receivedFrames = checked(receivedFrames + frames);
        var result = new List<AudioPacket>();
        for (var offset = 0; offset < packet.Data.Length;)
        {
            var take = Math.Min(pending.Length - count, packet.Data.Length - offset);
            packet.Data.AsSpan(offset, take).CopyTo(pending.AsSpan(count));
            if (captureEvidence is not null)
                captureEvidence.Add(packet.CaptureEvidence!, offset / 4, take / 4);
            offset += take;
            count += take;
            if (count != pending.Length) continue;
            // Track continuous device/QPC skew without timestamp steps larger than one decoded sample.
            var maximumSlewUs = Math.Max(1, framesPerPacket * 1_000_000L / RecoveryAudio.Rate / 2000);
            clockCorrectionUs += Math.Clamp(targetCorrectionUs - clockCorrectionUs, -maximumSlewUs, maximumSlewUs);
            var pts = checked(origin.Value + emittedFrames * 1_000_000L / RecoveryAudio.Rate + clockCorrectionUs);
            result.Add(new(pending.ToArray(), pts) { CaptureEvidence = captureEvidence?.Take() });
            emittedFrames = checked(emittedFrames + framesPerPacket);
            count = 0;
        }
        return result;
    }
}

internal sealed class EncodedAudioHistory
{
    private readonly Queue<AudioPacket> packets = [];
    private int bytes;

    public void Clear()
    {
        packets.Clear();
        bytes = 0;
    }

    public void Add(AudioPacket packet)
    {
        if (packet.PtsUs < 0) throw new ProtocolException("Invalid compressed audio history timestamp.");
        packets.Enqueue(packet);
        bytes += packet.Data.Length;
        while (packets.Count > 0 && (packets.Count > 128 || bytes > 256 * 1024 ||
            packets.Max(item => item.PtsUs) - packets.Min(item => item.PtsUs) > 250_000))
            bytes -= packets.Dequeue().Data.Length;
    }

    public AudioPacket[] From(long start, AudioPacketFormat format) =>
        packets.Where(packet => RecoveryAudio.End(packet.PtsUs, format.Frames(packet.Data)) > start).ToArray();

    public AudioPacket[] Snapshot() => packets.ToArray();
}
