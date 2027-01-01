namespace RedrainCast.Receive.Core;

public sealed record AudioMixedSource(AudioMixSupport Support, int Offset)
{
    public long Position(int frames) => Support.Position(checked(Offset + frames));
    public long ContinuityStart => Offset == 0 ? Position(0) : Support.ForwardPosition(Offset);
    public long ContinuityEnd(int frames) => Support.ForwardPosition(checked(Offset + frames));
}

public sealed class AudioMixSupport
{
    private sealed record PositionSpan(int Start, int Frames, long FirstPtsUs, long EndPtsUs)
    {
        public int End => Start + Frames;
    }
    private readonly PositionSpan[] positions;
    private readonly int splice, skip;
    public int Frames { get; }

    internal AudioMixSupport(AudioSpan[] source, int splice, int skip, int frames)
    {
        positions = source.Select(span =>
            new PositionSpan(span.Offset, span.Frames, span.FirstPtsUs, span.EndPtsUs)).ToArray();
        this.splice = splice;
        this.skip = skip;
        Frames = frames;
    }

    public long Position(int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, Frames);
        // The oldest audible branch bounds pacing; the last blend sample is right-only.
        return SourcePosition(splice + offset + (offset == Frames ? skip : 0));
    }

    internal long ForwardPosition(int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, Frames);
        return SourcePosition(splice + skip + offset);
    }

    private long SourcePosition(int frame)
    {
        var low = 0;
        var high = positions.Length - 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (positions[middle].End < frame) low = middle + 1;
            else high = middle;
        }
        var span = positions[low];
        return checked(span.FirstPtsUs +
            (long)((Int128)(span.EndPtsUs - span.FirstPtsUs) * (frame - span.Start) / span.Frames));
    }
}
