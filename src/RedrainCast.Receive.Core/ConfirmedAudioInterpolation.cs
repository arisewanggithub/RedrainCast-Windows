namespace RedrainCast.Receive.Core;

public sealed class ConfirmedAudioRegion
{
    internal ConfirmedAudioRegion() { }
}

// The producer must certify the entire region between points, not just that both endpoints map.
internal sealed record ConfirmedAudioPoint(PlayedAudioClock Clock, ConfirmedAudioRegion Region,
    NativeAudioClock? Native = null, AudioDeviceFrameBracket? Bracket = null);

internal static class ConfirmedAudioInterpolation
{
    internal const long DelayUs = 36_000;
    internal const int MaximumAnchors = 64;

    public static long? Position(ConfirmedAudioPoint left, ConfirmedAudioPoint right, ConfirmedAudioPoint? publication,
        long targetUs, long nowUs, bool checkEpoch = true)
    {
        if (publication is not { } current ||
            !ReferenceEquals(left.Region, right.Region) || !ReferenceEquals(right.Region, current.Region) ||
            !ReferenceEquals(left.Clock.Epoch, current.Clock.Epoch) ||
            !ReferenceEquals(right.Clock.Epoch, current.Clock.Epoch))
            return null;

        var start = left.Clock.ObservedAtUs;
        var end = right.Clock.ObservedAtUs;
        var low = left.Clock.PtsUs;
        var high = right.Clock.PtsUs;
        if (start < 0 || end <= start || end - start > AudioLedVideoTiming.MaximumAgeUs ||
            targetUs < start || targetUs > end || end > current.Clock.ObservedAtUs ||
            low < 0 ||
            !AudioLedVideoTiming.FreshObservation(left.Clock, nowUs) ||
            !AudioLedVideoTiming.FreshObservation(current.Clock, nowUs) || checkEpoch && !current.Clock.Epoch.Active)
            return null;

        if (left.Native is { } nativeLeft && right.Native is { } nativeRight && current.Native is { } latest)
        {
            if (right.Bracket is not { } bracket ||
                nativeLeft.ObservedAtUs != start || nativeRight.ObservedAtUs != end ||
                latest.ObservedAtUs != current.Clock.ObservedAtUs ||
                !bracket.Matches(nativeLeft, nativeRight) ||
                high < low || current.Clock.PtsUs < high ||
                (end == latest.ObservedAtUs ? nativeRight.Frames != latest.Frames :
                    nativeRight.Frames >= latest.Frames))
                return null;
            var frame = nativeLeft.Frames +
                (long)((Int128)(nativeRight.Frames - nativeLeft.Frames) * (targetUs - start) / (end - start));
            var position = frame == nativeLeft.Frames ? low : frame == nativeRight.Frames ? high : bracket.Position(frame);
            return Math.Min(position, current.Clock.PtsUs);
        }
        if (left.Native is not null || right.Native is not null || current.Native is not null ||
            high <= low ||
            (end == current.Clock.ObservedAtUs ? high != current.Clock.PtsUs : high >= current.Clock.PtsUs))
            return null;
        return low + (long)((Int128)(high - low) * (targetUs - start) / (end - start));
    }

    // Find the first anchor at or after the target in the immutable publication snapshot.
    internal static int LowerBound(ConfirmedAudioPoint[] points, long targetUs)
    {
        var low = 0;
        var high = points.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (points[middle].Clock.ObservedAtUs < targetUs) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}
