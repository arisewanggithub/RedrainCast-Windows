namespace RedrainCast.Receive.Core;

public sealed record AudioQ5ReserveObservation(long WrittenFrames, uint PaddingFrames, NativeAudioClock? Native,
    long ReadStartedAtUs, long ReadCompletedAtUs, uint CapacityFrames = 0, long SilenceEndFrames = 0);

public static class AudioQ5OutputEvidence
{
    // This qualifies practical source activity, not an unread-buffer or acoustic guarantee.
    public static bool HasFreshSource(AudioQ5ReserveObservation observation, long nowUs) =>
        observation.CapacityFrames >= 2 && observation.PaddingFrames <= observation.CapacityFrames &&
        observation.WrittenFrames > 0 && observation.SilenceEndFrames >= 0 &&
        observation.ReadStartedAtUs >= 0 && observation.ReadCompletedAtUs >= observation.ReadStartedAtUs &&
        nowUs >= observation.ReadCompletedAtUs && nowUs - observation.ReadStartedAtUs <= 100_000 &&
        observation.Native is { } native && native.Frames >= observation.SilenceEndFrames &&
        native.Frames <= observation.WrittenFrames && native.ObservedAtUs >= 0 &&
        native.ObservedAtUs <= observation.ReadCompletedAtUs && nowUs - native.ObservedAtUs <= 100_000;
}

public sealed class AudioQ5CatchUp
{
    private long? entryAt, observedAt, progressAt;
    private long previousPlayed;
    private bool exiting;
    private int? previousTarget;
    public int ExtraRate { get; private set; }
    public int? SlowdownCap { get; private set; }
    public bool CanApply(long nowMs, long? inputAtMs, long? nativePlayed, long nativeAtMs,
        long written, long silenceEnd, int capacity) =>
        observedAt is { } observed && nowMs - observed is >= 0 and <= 100 &&
        progressAt is { } progress && nowMs - progress is >= 0 and <= 250 &&
        inputAtMs is { } input && nowMs - input is >= 0 and <= 250 &&
        nativePlayed is { } head && head >= previousPlayed && head >= silenceEnd && head <= written &&
        written > 0 && capacity >= 2 && nowMs - nativeAtMs is >= 0 and <= 100;

    public void Reset()
    {
        entryAt = observedAt = progressAt = null;
        previousPlayed = 0;
        ExtraRate = 0;
        exiting = false;
        previousTarget = SlowdownCap = null;
    }

    public void Observe(long nowMs, int residualFrames, bool active, long? inputAtMs,
        long? nativePlayed, long nativeAtMs, long written, long silenceEnd,
        int capacity, int targetFrames = AudioBuffer.TargetFrames)
    {
        var age = nowMs - nativeAtMs;
        if (!active || capacity < 2 || written <= 0 || nativePlayed is null ||
            nativePlayed < silenceEnd || nativePlayed > written ||
            age is not (>= 0 and <= 100) || inputAtMs is not { } inputAt ||
            nowMs - inputAt is not (>= 0 and <= 250))
        {
            Reset();
            return;
        }
        var elapsed = observedAt is { } previous ? nowMs - previous : 0;
        var continuous = observedAt is not null && elapsed is >= 0 and <= 100;
        var freshProgress = nativePlayed is { } played && continuous && played > previousPlayed;
        if (freshProgress)
            progressAt = nowMs;
        if (!continuous || nativePlayed < previousPlayed) progressAt = null;
        previousPlayed = nativePlayed ?? 0;
        observedAt = nowMs;
        var qualified = active && continuous &&
            age is >= 0 and <= 100 && nativePlayed >= silenceEnd &&
            inputAtMs is { } input && nowMs - input is >= 0 and <= 250 &&
            progressAt is { } progress && nowMs - progress is >= 0 and <= 250;
        if (!qualified)
        {
            entryAt = null;
            ExtraRate = 0;
            exiting = false;
            SlowdownCap = null;
            return;
        }
        if (targetFrames <= AudioFormat.Rate * 150 / 1000 ||
            previousTarget is { } oldTarget && targetFrames > oldTarget)
            SlowdownCap = null;
        previousTarget = targetFrames;
        if (ExtraRate == 0)
        {
            if (residualFrames < AudioFormat.Rate * 180 / 1000) entryAt = null;
            else if (freshProgress)
            {
                entryAt ??= nowMs;
                if (nowMs - entryAt >= 100)
                {
                    ExtraRate = 300;
                    entryAt = null;
                }
            }
            return;
        }
        if (residualFrames <= AudioFormat.Rate * 150 / 1000) exiting = true;
        var requested = exiting ? 0 : 300 + (int)(Math.Clamp(
            (long)residualFrames * 1000 - AudioFormat.Rate * 180L, 0, AudioFormat.Rate * 170L)
            * 700 / (AudioFormat.Rate * 170L));
        var step = (int)elapsed * 2;
        ExtraRate += Math.Clamp(requested - ExtraRate, -step, step);
        if (ExtraRate == 0)
        {
            exiting = false;
            if (targetFrames > AudioFormat.Rate * 150 / 1000)
                SlowdownCap = AudioFormat.Rate * 150 / 1000;
        }
    }
}

public static class AudioQ5Splice
{
    public static AudioBlock Compress(AudioBlock source, int skip, bool mapWaveformSupport = false)
    {
        var frames = source.Frames - skip;
        JsonObject.Require(skip > 0 && skip <= frames / 10 && frames is >= 240 and <= 720 &&
            source.Spans.Sum(s => s.Frames) == source.Frames &&
            source.Spans.All(span => span.Frames > 0 && span.Offset >= 0 && span.FirstPtsUs >= 0 &&
                span.EndPtsUs >= span.FirstPtsUs && span.MixedSource is null) &&
            source.Spans[0].Offset == 0 &&
            source.Spans.Zip(source.Spans.Skip(1)).All(pair =>
                pair.First.Offset + pair.First.Frames == pair.Second.Offset &&
                pair.First.SourceRegion == pair.Second.SourceRegion &&
                Math.Abs(pair.First.EndPtsUs - pair.Second.FirstPtsUs) <= 1),
            "Invalid Q5 splice source window.", "AUDIO_FAILED");
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(source.Data);
        var overlap = Math.Min(240, frames / 3);
        var first = (frames - overlap) / 4;
        var last = frames - overlap - first;
        var splice = first;
        var best = double.PositiveInfinity;
        for (var start = first; start <= last; start += 6)
        {
            long error = 0, energy = 1;
            for (var i = 0; i < overlap; i += 6)
            for (var channel = 0; channel < 2; channel++)
            {
                var left = (long)samples[(start + i) * 2 + channel];
                var right = (long)samples[(start + skip + i) * 2 + channel];
                error += (left - right) * (left - right);
                energy += left * left + right * right;
            }
            var score = error / (double)energy;
            if (score < best) { best = score; splice = start; }
        }
        var data = new byte[frames * 4];
        source.Data.AsSpan(0, splice * 4).CopyTo(data);
        var output = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data.AsSpan());
        for (var i = 0; i < overlap; i++)
        for (var channel = 0; channel < 2; channel++)
            output[(splice + i) * 2 + channel] = (short)(
                ((long)samples[(splice + i) * 2 + channel] * (overlap - i - 1) +
                 (long)samples[(splice + skip + i) * 2 + channel] * (i + 1)) / overlap);
        source.Data.AsSpan((splice + overlap + skip) * 4)
            .CopyTo(data.AsSpan((splice + overlap) * 4));
        if (mapWaveformSupport)
        {
            var support = new AudioMixSupport(source.Spans, splice, skip, overlap);
            var spans = new List<AudioSpan>();
            CopyMapping(0, splice, 0);
            spans.Add(new(splice, overlap, support.Position(0), support.Position(overlap),
                SourceUnits: Units(splice, splice + overlap + skip),
                SourceRegion: source.Spans[0].SourceRegion, MixedSource: new(support, 0), RecoverySource: false));
            CopyMapping(splice + overlap + skip, source.Frames, splice + overlap);
            return new(data, spans.ToArray());

            long Units(int start, int end)
            {
                long result = 0;
                foreach (var span in source.Spans)
                {
                    var firstFrame = Math.Max(start, span.Offset);
                    var lastFrame = Math.Min(end, span.Offset + span.Frames);
                    if (lastFrame <= firstFrame) continue;
                    result += SpanUnits(span, firstFrame, lastFrame);
                }
                return result;
            }

            static long SpanUnits(AudioSpan span, int start, int end)
            {
                var total = span.SourceUnits ?? (long)(span.SourceFrames ?? span.Frames) * 1_000_000;
                return total * (end - span.Offset) / span.Frames - total * (start - span.Offset) / span.Frames;
            }

            void CopyMapping(int start, int end, int outputOffset)
            {
                foreach (var span in source.Spans)
                {
                    var firstFrame = Math.Max(start, span.Offset);
                    var lastFrame = Math.Min(end, span.Offset + span.Frames);
                    if (lastFrame <= firstFrame) continue;
                    long Pts(int frame) => checked(span.FirstPtsUs +
                        (long)((Int128)(span.EndPtsUs - span.FirstPtsUs) * (frame - span.Offset) / span.Frames));
                    spans.Add(new(outputOffset + firstFrame - start, lastFrame - firstFrame,
                        Pts(firstFrame), Pts(lastFrame), SourceUnits: SpanUnits(span, firstFrame, lastFrame),
                        SourceRegion: span.SourceRegion, RecoverySource: span.RecoverySource));
                }
            }
        }
        // The independent profile accounts for the complete consumed source interval.
        // This mapping is not exact waveform-support proof for an audio-led profile.
        var units = source.Spans.Sum(s => s.SourceUnits ?? (long)(s.SourceFrames ?? s.Frames) * 1_000_000);
        return new(data, [new(0, frames, source.Spans[0].FirstPtsUs, source.Spans[^1].EndPtsUs,
            units % 1_000_000 == 0 ? checked((int)(units / 1_000_000)) : null,
            units, source.Spans[0].SourceRegion, RecoverySource: false)]);
    }
}
