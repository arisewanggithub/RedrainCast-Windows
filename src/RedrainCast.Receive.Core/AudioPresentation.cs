namespace RedrainCast.Receive.Core;

public sealed class AudioPresentation(bool nativeTiming = false)
{
    internal sealed record Span(long Start, int Frames, long FirstPtsUs, long EndPtsUs, ConfirmedAudioRegion? Continuity,
        long SourceUnits, AudioMixedSource? MixedSource, bool RecoverySource)
    {
        public long End => Start + Frames;
        public long Pts(long offset) => MixedSource is { } mixed ? mixed.Position(checked((int)offset)) :
            checked(FirstPtsUs + (EndPtsUs - FirstPtsUs) * offset / Frames);
    }
    private readonly object gate = new();
    private readonly Queue<Span> spans = new();
    private readonly Queue<Span>? nativeSpans = nativeTiming ? new() : null;
    private long submitted, played, completedContent;
    private long? lastPts;
    private bool lastRecoverySource;
    private long nativePlayed, nativeCompletedContent;
    private long? nativeLastPts;
    private (long ContentFrames, long? PtsUs) nativeResult;
    private (long Position, long Pts, ConfirmedAudioRegion Continuity)? nativeMappedPoint;
    private (long End, long EndPtsUs, ConfirmedAudioRegion Continuity, long SourceRegion)? nativeSubmittedTail;

    public void Submit(long outputPosition, AudioBlock block)
    {
        lock (gate)
        {
            JsonObject.Require(block.Data.Length % 4 == 0 && block.Frames is > 0 and <= AudioFormat.MaximumFrames,
                "Invalid audio output block.", "AUDIO_FAILED");
            JsonObject.Require(outputPosition == submitted, "Audio output submission is not sequential.", "AUDIO_FAILED");
            var end = 0;
            foreach (var span in block.Spans)
            {
                JsonObject.Require(span.Offset == end && span.Frames > 0 &&
                    span.Frames <= block.Frames - end && span.FirstPtsUs >= 0 && span.EndPtsUs >= span.FirstPtsUs &&
                    (span.SourceFrames is null || span.SourceFrames > 0) &&
                    (span.SourceUnits is null || span.SourceUnits > 0) &&
                    (span.MixedSource is null || span.MixedSource.Offset >= 0 &&
                        span.Frames <= span.MixedSource.Support.Frames - span.MixedSource.Offset),
                    "Invalid source-audio presentation span.", "AUDIO_FAILED");
                end += span.Frames;
            }
            JsonObject.Require(spans.Count + block.Spans.Length <= AudioFormat.MaximumFrames &&
                (nativeSpans is null || nativeSpans.Count + block.Spans.Length <= AudioFormat.MaximumFrames),
                "Audio presentation history exceeded bounds.", "CONGESTION");
            foreach (var span in block.Spans)
            {
                var start = outputPosition + span.Offset;
                ConfirmedAudioRegion? continuity = null;
                if (nativeSpans is not null)
                {
                    // Independent integer-us rounding at a PCM boundary can differ by one microsecond.
                    continuity = nativeSubmittedTail is { } tail && tail.End == start &&
                        tail.SourceRegion == span.SourceRegion &&
                        Math.Abs((span.MixedSource?.ContinuityStart ?? span.FirstPtsUs) - tail.EndPtsUs) <= 1
                        ? tail.Continuity : new();
                    nativeSubmittedTail = (start + span.Frames,
                        span.MixedSource?.ContinuityEnd(span.Frames) ?? span.EndPtsUs, continuity, span.SourceRegion);
                }
                var entry = new Span(start, span.Frames, span.FirstPtsUs, span.EndPtsUs, continuity,
                    span.SourceUnits ?? (long)(span.SourceFrames ?? span.Frames) * 1_000_000, span.MixedSource,
                    span.RecoverySource && span.MixedSource is null);
                spans.Enqueue(entry);
                nativeSpans?.Enqueue(entry);
            }
            submitted = checked(submitted + block.Frames);
        }
    }

    public AudioDeviceFrameBracket? CaptureDeviceBracket(NativeAudioClock left, NativeAudioClock right)
    {
        if (!AudioDeviceFrameBracket.HasCadence(left, right)) return null;
        lock (gate)
        {
            if (nativeSpans is null) throw new InvalidOperationException("Native source mapping was not enabled.");
            if (right.Frames > submitted) return null;
            var captured = new List<Span>();
            var end = left.Frames;
            ConfirmedAudioRegion? continuity = null;
            foreach (var span in nativeSpans)
            {
                if (span.End <= left.Frames) continue;
                if (span.Start >= right.Frames) break;
                if (span.Start > end || continuity is not null && !ReferenceEquals(continuity, span.Continuity))
                    return null;
                continuity = span.Continuity;
                captured.Add(span);
                end = span.End;
                if (end >= right.Frames) break;
            }
            return end < right.Frames || captured.Count == 0 || continuity is null
                ? null : new(left, right, captured.ToArray(), continuity);
        }
    }

    public (long ContentFrames, long? PtsUs) Current(long outputPosition) => Current(outputPosition, out _);

    public (long ContentFrames, long? PtsUs) Current(long outputPosition, out bool recoverySource)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(outputPosition);
        lock (gate)
        {
            var result = Current(spans, outputPosition, ref played, ref completedContent, ref lastPts,
                trackRecovery: true);
            recoverySource = lastRecoverySource;
            return result;
        }
    }

    public (long ContentFrames, long? PtsUs) NativeCurrent(long outputPosition) =>
        NativeCurrent(outputPosition, out _, out _);

    public (long ContentFrames, long? PtsUs) NativeCurrent(long outputPosition, out NativeAudioMappingRegion region) =>
        NativeCurrent(outputPosition, out region, out _);

    public (long ContentFrames, long? PtsUs) NativeCurrent(long outputPosition, out NativeAudioMappingRegion region,
        out long? mappedSourcePtsUs) =>
        NativeCurrent(outputPosition, out region, out mappedSourcePtsUs, out _);

    public (long ContentFrames, long? PtsUs) NativeCurrent(long outputPosition, out NativeAudioMappingRegion region,
        out long? mappedSourcePtsUs, out ConfirmedAudioRegion? continuity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(outputPosition);
        lock (gate)
        {
            if (nativeSpans is null) throw new InvalidOperationException("Native source mapping was not enabled.");
            if (outputPosition > submitted)
            {
                region = NativeAudioMappingRegion.BeyondSubmitted;
                mappedSourcePtsUs = null;
                continuity = null;
                return nativeResult;
            }
            if (outputPosition < nativePlayed)
            {
                region = NativeAudioMappingRegion.PositionRegressed;
                mappedSourcePtsUs = null;
                continuity = null;
                return default;
            }
            // Completed content remains diagnostic progress, not a clock through output padding.
            // Pruning preserves only this exact mapped position, never a later position in padding.
            var mapped = nativeMappedPoint;
            if (mapped?.Position != outputPosition) mapped = null;
            foreach (var entry in nativeSpans)
            {
                if (entry.Start > outputPosition) break;
                if (outputPosition <= entry.End)
                    mapped = (outputPosition, entry.Pts(outputPosition - entry.Start), entry.Continuity!);
            }
            mappedSourcePtsUs = mapped?.Pts;
            continuity = mapped?.Continuity;
            nativeMappedPoint = mapped;
            nativeResult = Current(nativeSpans, outputPosition, ref nativePlayed, ref nativeCompletedContent, ref nativeLastPts);
            region = !nativeSpans.TryPeek(out var span) ? nativeCompletedContent == 0
                    ? NativeAudioMappingRegion.NoSourceSpans : NativeAudioMappingRegion.AfterLastSource :
                outputPosition == span.Start ? NativeAudioMappingRegion.AtSourceStart :
                outputPosition > span.Start ? NativeAudioMappingRegion.InsideSource :
                nativeCompletedContent == 0 ? NativeAudioMappingRegion.BeforeFirstSource : NativeAudioMappingRegion.BetweenSourceSpans;
            return nativeResult;
        }
    }

    private (long ContentFrames, long? PtsUs) Current(Queue<Span> history, long outputPosition,
        ref long position, ref long completed, ref long? pts, bool trackRecovery = false)
    {
        position = Math.Max(position, Math.Min(outputPosition, submitted));
        while (history.TryPeek(out var span) && span.End <= position)
        {
            completed += span.SourceUnits;
            pts = span.EndPtsUs;
            if (trackRecovery) lastRecoverySource = span.RecoverySource;
            history.Dequeue();
        }
        var content = completed;
        if (history.TryPeek(out var current) && current.Start < position)
        {
            var count = position - current.Start;
            content += count * current.SourceUnits / current.Frames;
            pts = current.Pts(count);
            if (trackRecovery) lastRecoverySource = current.RecoverySource;
        }
        return (content / 1_000_000, pts);
    }
}
