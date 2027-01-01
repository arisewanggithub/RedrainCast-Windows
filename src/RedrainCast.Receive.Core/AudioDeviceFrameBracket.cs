namespace RedrainCast.Receive.Core;

public sealed class AudioDeviceFrameBracket
{
    internal const long MaximumGapUs = 80_000;
    private readonly AudioPresentation.Span[] spans;
    private readonly NativeAudioClock left, right;
    private readonly ConfirmedAudioRegion mapping;

    internal AudioDeviceFrameBracket(NativeAudioClock left, NativeAudioClock right, AudioPresentation.Span[] spans,
        ConfirmedAudioRegion mapping)
    {
        this.left = left;
        this.right = right;
        this.spans = spans;
        this.mapping = mapping;
    }

    internal static bool HasCadence(NativeAudioClock left, NativeAudioClock right)
    {
        if (left.Frames < 0 || right.Frames <= left.Frames || left.ObservedAtUs < 0 ||
            right.ObservedAtUs <= left.ObservedAtUs) return false;
        var elapsed = right.ObservedAtUs - left.ObservedAtUs;
        if (elapsed > MaximumGapUs) return false;
        var duration = (Int128)(right.Frames - left.Frames) * 1_000_000 / AudioFormat.Rate;
        return duration >= elapsed / 2 && duration <= elapsed * 2;
    }

    internal bool Matches(NativeAudioClock? previous, NativeAudioClock? current) =>
        previous == left && current == right;

    internal bool Connects(NativeAudioClock? previous, NativeAudioClock? current, ConfirmedAudioRegion region) =>
        Matches(previous, current) && ReferenceEquals(mapping, region);

    internal AudioDeviceFrameBracket? Append(AudioDeviceFrameBracket next)
    {
        if (right != next.left || !ReferenceEquals(mapping, next.mapping) || !HasCadence(left, next.right))
            return null;
        var skip = ReferenceEquals(spans[^1], next.spans[0]) ? 1 : 0;
        return new(left, next.right, [.. spans, .. next.spans.Skip(skip)], mapping);
    }

    internal long Position(long frame)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frame, left.Frames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(frame, right.Frames);
        var low = 0;
        var high = spans.Length - 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (spans[middle].End < frame) low = middle + 1;
            else high = middle;
        }
        var span = spans[low];
        return span.Pts(frame - span.Start);
    }
}
