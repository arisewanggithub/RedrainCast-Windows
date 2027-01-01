namespace RedrainCast.Receive.Core;

public sealed class AudioBacklogStretcher(bool mapWaveformSupport = false)
{
    public const int HopFrames = AudioFormat.Rate * 15 / 1000;
    public const int MaximumPendingFrames = HopFrames + HopFrames / 10;
    private sealed class Input(AudioSpan span, int start, int end)
    {
        public readonly AudioSpan Span = span;
        public int Used = start;
        public readonly int End = end;
    }
    private readonly byte[] pcm = new byte[MaximumPendingFrames * 4];
    private readonly Queue<Input> mapping = new();
    private int frames, fraction;
    private long? lastEndPts;
    private long region;
    public int PendingFrames => frames;
    public long PendingSourceUnits => mapping.Sum(input => Units(input.Span, input.Used, input.End));
    private static long TotalUnits(AudioSpan span) =>
        span.SourceUnits ?? (long)(span.SourceFrames ?? span.Frames) * 1_000_000;
    private static long Units(AudioSpan span, int start, int end) =>
        TotalUnits(span) * end / span.Frames - TotalUnits(span) * start / span.Frames;
    private static long Pts(AudioSpan span, int offset) =>
        span.FirstPtsUs + (span.EndPtsUs - span.FirstPtsUs) * offset / span.Frames;

    public AudioBlock Process(AudioBlock input, int extraRate)
    {
        JsonObject.Require(extraRate is > 0 and <= 1000 && input.Data.Length % 4 == 0 &&
            input.Frames <= AudioBuffer.MaximumConvertedFrames &&
            input.Spans.Sum(span => span.Frames) == input.Frames,
            "Invalid Q5 stretcher input.", "AUDIO_FAILED");
        var output = new List<AudioBlock>();
        var expectedOffset = 0;
        foreach (var span in input.Spans)
        {
            JsonObject.Require(span.Frames > 0 && span.Offset == expectedOffset && span.Offset <= input.Frames - span.Frames &&
                span.EndPtsUs >= span.FirstPtsUs && TotalUnits(span) > 0 &&
                (lastEndPts is null || Math.Abs(span.FirstPtsUs - lastEndPts.Value) <= 1 &&
                    span.SourceRegion == region),
                "Q5 source discontinuity requires tail retirement.", "AUDIO_FAILED");
            expectedOffset += span.Frames;
            var used = 0;
            while (true)
            {
                var step = HopFrames * extraRate + fraction;
                var skip = step / 10_000;
                var needed = HopFrames + skip;
                var take = Math.Min(Math.Max(0, needed - frames), span.Frames - used);
                if (take > 0)
                {
                    input.Data.AsSpan((span.Offset + used) * 4, take * 4).CopyTo(pcm.AsSpan(frames * 4));
                    mapping.Enqueue(new(span, used, used + take));
                    frames += take;
                    used += take;
                }
                if (frames < needed) break;
                fraction = step % 10_000;
                var window = Window(needed);
                output.Add(skip == 0 ? window : AudioQ5Splice.Compress(window, skip, mapWaveformSupport));
                Consume(needed);
                if (used == span.Frames) break;
            }
            lastEndPts = span.EndPtsUs;
            region = span.SourceRegion;
        }
        return Join(output);
    }

    private AudioBlock Window(int count)
    {
        var first = mapping.Peek();
        var remaining = count;
        long units = 0, endPts = 0;
        var spans = new List<AudioSpan>();
        foreach (var input in mapping)
        {
            var take = Math.Min(input.End - input.Used, remaining);
            var takeUnits = Units(input.Span, input.Used, input.Used + take);
            units += takeUnits;
            endPts = Pts(input.Span, input.Used + take);
            if (mapWaveformSupport)
                spans.Add(new(count - remaining, take, Pts(input.Span, input.Used), endPts,
                    SourceUnits: takeUnits, SourceRegion: input.Span.SourceRegion));
            remaining -= take;
            if (remaining == 0) break;
        }
        return new(pcm.AsSpan(0, count * 4).ToArray(),
            mapWaveformSupport ? spans.ToArray() : [new(0, count, Pts(first.Span, first.Used), endPts,
                SourceUnits: units, SourceRegion: first.Span.SourceRegion)]);
    }

    private void Consume(int count)
    {
        var remaining = count;
        while (remaining > 0)
        {
            var input = mapping.Peek();
            var take = Math.Min(input.End - input.Used, remaining);
            input.Used += take;
            remaining -= take;
            if (input.Used == input.End) mapping.Dequeue();
        }
        frames -= count;
        if (frames > 0) pcm.AsSpan(count * 4, frames * 4).CopyTo(pcm);
    }

    public AudioBlock Drain()
    {
        var data = pcm.AsSpan(0, frames * 4).ToArray();
        var spans = new List<AudioSpan>();
        var offset = 0;
        foreach (var input in mapping)
        {
            var count = input.End - input.Used;
            spans.Add(new(offset, count, Pts(input.Span, input.Used), Pts(input.Span, input.End),
                SourceUnits: Units(input.Span, input.Used, input.End), SourceRegion: input.Span.SourceRegion));
            offset += count;
        }
        Discard();
        return new(data, spans.ToArray());
    }

    public (int Frames, long SourceUnits) Discard()
    {
        var result = (frames, PendingSourceUnits);
        frames = fraction = 0;
        lastEndPts = null;
        mapping.Clear();
        return result;
    }

    private static AudioBlock Join(List<AudioBlock> blocks)
    {
        var count = blocks.Sum(block => block.Frames);
        var data = new byte[count * 4];
        var spans = new List<AudioSpan>();
        var offset = 0;
        foreach (var block in blocks)
        {
            block.Data.CopyTo(data, offset * 4);
            spans.AddRange(block.Spans.Select(span => span with { Offset = span.Offset + offset }));
            offset += block.Frames;
        }
        return new(data, spans.ToArray());
    }
}
