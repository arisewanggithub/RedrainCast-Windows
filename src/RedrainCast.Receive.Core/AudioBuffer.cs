namespace RedrainCast.Receive.Core;

public sealed record AudioSpan(int Offset, int Frames, long FirstPtsUs, long EndPtsUs, int? SourceFrames = null,
    long? SourceUnits = null, long SourceRegion = 0, AudioMixedSource? MixedSource = null,
    bool RecoverySource = true);
public sealed record AudioBlock(byte[] Data, AudioSpan[] Spans)
{
    public int Frames => Data.Length / 4;
}

public sealed class AudioBuffer
{
    public const int TargetFrames = AudioFormat.Rate / 20;
    public const int InitialMaximumFrames = TargetFrames + AudioFormat.Rate / 100;
    public const int PlayingMaximumFrames = TargetFrames * 11 / 10 + AudioFormat.Rate * 60 / 1000;
    public const int MaximumTargetFrames = AudioFormat.Rate / 2;
    public const int MaximumBufferedFrames = MaximumTargetFrames * 11 / 10 + AudioFormat.Rate * 60 / 1000;
    public const int MaximumConvertedFrames = AudioFormat.MaximumFrames + AudioFormat.Rate / 100;
    private const int FastShrinkFloorFrames = AudioFormat.Rate * 150 / 1000;
    private const int FastShrinkFrames = AudioFormat.Rate / 10;
    private const int ShrinkStepFrames = AudioFormat.Rate * 25 / 1000;
    private sealed class Chunk(byte[] data, long pts, int sourceFrames, long? sourceEndPtsUs,
        long? sourceUnits, long sourceRegion, AudioMixedSource? mixedSource, bool recoverySource)
    {
        public readonly byte[] Data = data;
        public readonly int Frames = data.Length / 4;
        public int Offset;
        public long? Units(int start, int end) => sourceUnits is { } units
            ? units * end / Frames - units * start / Frames : null;
        public long AccountedUnits(int start, int end)
        {
            var units = sourceUnits ?? (long)sourceFrames * 1_000_000;
            return units * end / Frames - units * start / Frames;
        }
        public long Region => sourceRegion;
        public bool RecoverySource => recoverySource;
        public AudioMixedSource? Mixed(int offset) => mixedSource is { } mixed
            ? mixed with { Offset = checked(mixed.Offset + offset) } : null;
        public int SourceCount(int start, int end) =>
            (int)((long)sourceFrames * end / Frames - (long)sourceFrames * start / Frames);
        public long Pts(int offset) => mixedSource is { } mixed ? mixed.Position(offset) : sourceEndPtsUs is { } end
            ? checked(pts + (end - pts) * offset / Frames)
            : checked(pts + (long)sourceFrames * offset * 1_000_000 / Frames / AudioFormat.Rate);
    }

    private readonly object gate = new();
    // Every retained chunk contributes at least one frame, so the FIFO frame ceiling also bounds count.
    private readonly Queue<Chunk> chunks = new();
    private int frames;
    private bool playing, draining;
    private long silence, dropped;
    private long droppedSourceUnits, bufferedSourceUnits;
    private int upstreamPendingFrames, upstreamStorageFrames;
    private int targetFrames = TargetFrames;
    private readonly Func<long> now;
    private long? inputAt, refillAt, progressAt, pressureAt, stableAt;
    private long playedFrames;
    private bool clipped;
    private bool preservingSource;
    private bool catchUpActive;
    private int catchUpExtraRate;
    private AudioQ5ReserveObservation? catchUpEvidence;
    private int? slowdownCap;
    private long sourceRegion;
    public long SourceRegion { get { lock (gate) return sourceRegion; } }
    public long BeginSourceRegion()
    {
        lock (gate)
        {
            catchUpActive = false;
            catchUpExtraRate = 0;
            catchUpEvidence = null;
            slowdownCap = null;
            return ++sourceRegion;
        }
    }
    public (bool CatchUpActive, int ExtraRate, int? TargetCap, AudioQ5ReserveObservation? Evidence) Regulation
    {
        get { lock (gate) return (catchUpActive, catchUpExtraRate, slowdownCap, catchUpEvidence); }
    }
    public bool SetCatchUp(int extraRate, int? cap, long? expectedRegion = null, AudioQ5ReserveObservation? evidence = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(extraRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(extraRate, 1000);
        lock (gate)
        {
            if (expectedRegion is { } expected && expected != sourceRegion) return false;
            catchUpActive = extraRate > 0;
            catchUpExtraRate = extraRate;
            catchUpEvidence = extraRate > 0 || cap is not null ? evidence : null;
            slowdownCap = cap;
            return true;
        }
    }
    public AudioBuffer(Func<long>? now = null) => this.now = now ?? (() => Environment.TickCount64);
    public void PreserveStartupSource(bool preserve)
    {
        lock (gate)
        {
            preservingSource = preserve;
            catchUpActive = false;
            catchUpExtraRate = 0;
            catchUpEvidence = null;
            slowdownCap = null;
            ResetPressure();
        }
    }
    public int Frames { get { lock (gate) return frames; } }
    public int UpstreamPendingFrames { get { lock (gate) return upstreamPendingFrames; } }
    public long DroppedSourceUnits { get { lock (gate) return droppedSourceUnits; } }
    public long BufferedSourceUnits { get { lock (gate) return bufferedSourceUnits; } }
    public void SetUpstreamPending(int pendingFrames, int storageFrames)
    {
        JsonObject.Require(pendingFrames >= 0 && pendingFrames <= storageFrames &&
            storageFrames <= AudioBacklogStretcher.MaximumPendingFrames,
            "Invalid Q5 retained PCM reservation.", "AUDIO_FAILED");
        lock (gate)
        {
            JsonObject.Require(storageFrames == 0 || playing && !draining && !preservingSource,
                "Q5 retained PCM is unavailable during startup or recovery.", "AUDIO_FAILED");
            upstreamPendingFrames = pendingFrames;
            upstreamStorageFrames = storageFrames;
            var excess = frames + storageFrames - Ceiling(targetFrames);
            if (storageFrames > 0 && excess > 0)
            {
                clipped = true;
                Discard(excess);
            }
        }
    }
    public void DrainUpstream(AudioBlock block)
    {
        lock (gate)
        {
            JsonObject.Require(block.Data.Length % 4 == 0 && block.Frames > 0 &&
                block.Frames == upstreamPendingFrames && block.Frames <= upstreamStorageFrames &&
                block.Spans.Sum(span => span.Frames) == block.Frames,
                "Invalid Q5 retained PCM transfer.", "AUDIO_FAILED");
            // Release the reservation and enqueue together so padding cannot overtake retained source.
            upstreamPendingFrames = upstreamStorageFrames = 0;
            Push(block);
        }
    }
    public long? HeadPtsUs { get { lock (gate) return chunks.TryPeek(out var chunk) ? chunk.Pts(chunk.Offset) : null; } }
    public bool Draining { get { lock (gate) return draining; } }
    public int Target { get { lock (gate) return targetFrames; } }
    public long? LastInputAt { get { lock (gate) return inputAt; } }
    public (int Frames, long Silence, long Dropped, int Target, bool PreservingSource) Snapshot
    {
        get { lock (gate) return (frames, silence, dropped, targetFrames, preservingSource); }
    }
    public void Start() { lock (gate) playing = true; }
    public void BeginDrain() { lock (gate) draining = true; }

    public void Push(AudioBlock block)
    {
        foreach (var span in block.Spans)
        {
            var units = span.SourceUnits ?? (long)(span.SourceFrames ?? span.Frames) * 1_000_000;
            var data = span.Offset == 0 && span.Frames == block.Frames
                ? block.Data : block.Data.AsSpan(span.Offset * 4, span.Frames * 4).ToArray();
            Push(data, span.FirstPtsUs, checked((int)((units + 999_999) / 1_000_000)),
                span.EndPtsUs, units, span.SourceRegion, span.MixedSource, span.RecoverySource);
        }
    }

    public void RecordTailDiscard(int outputFrames, long sourceUnits = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(outputFrames);
        ArgumentOutOfRangeException.ThrowIfNegative(sourceUnits);
        lock (gate)
        {
            dropped += outputFrames;
            droppedSourceUnits += sourceUnits;
        }
    }

    public void Push(byte[] data, long ptsUs, int sourceFrames, long? sourceEndPtsUs = null,
        long? sourceUnits = null, long sourceRegion = 0, AudioMixedSource? mixedSource = null,
        bool recoverySource = true)
    {
        JsonObject.Require(data.Length % 4 == 0 && data.Length / 4 is > 0 and <= MaximumConvertedFrames &&
            sourceFrames is > 0 and <= AudioFormat.MaximumFrames && ptsUs >= 0,
            "Invalid converted audio block.", "AUDIO_FAILED");
        JsonObject.Require(sourceEndPtsUs is null || sourceEndPtsUs >= ptsUs,
            "Invalid converted source interval.", "AUDIO_FAILED");
        JsonObject.Require(sourceUnits is null || sourceUnits is > 0 and <= (long)AudioFormat.MaximumFrames * 1_000_000,
            "Invalid original-source accounting interval.", "AUDIO_FAILED");
        JsonObject.Require(mixedSource is null || mixedSource.Offset >= 0 &&
            data.Length / 4 <= mixedSource.Support.Frames - mixedSource.Offset,
            "Invalid mixed-source mapping interval.", "AUDIO_FAILED");
        lock (gate)
        {
            JsonObject.Require(!draining, "Audio arrived during generation drain.", "AUDIO_FAILED");
            var nextFrames = frames + data.Length / 4;
            var excess = nextFrames + upstreamStorageFrames - (preservingSource ? MaximumBufferedFrames :
                playing ? Ceiling(targetFrames) :
                targetFrames + AudioFormat.Rate / 100);
            JsonObject.Require(!preservingSource || excess <= 0,
                "Startup source FIFO exceeded its bounded capacity.", "CONGESTION");
            chunks.Enqueue(new(data, ptsUs, sourceFrames, sourceEndPtsUs, sourceUnits, sourceRegion, mixedSource,
                recoverySource));
            frames = nextFrames;
            bufferedSourceUnits += sourceUnits ?? (long)sourceFrames * 1_000_000;
            inputAt = now();
            if (excess > 0)
            {
                if (playing) clipped = true;
                Discard(excess);
            }
        }
    }

    private static int Ceiling(int target) => target * 11 / 10 + AudioFormat.Rate * 60 / 1000;

    private void ResetPressure()
    {
        refillAt = progressAt = pressureAt = stableAt = null;
        clipped = false;
    }

    public void ObserveOutput(long devicePlayedFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(devicePlayedFrames);
        lock (gate)
        {
            var at = now();
            var continuous = refillAt is { } previous && at >= previous && at - previous <= 100;
            if (continuous && devicePlayedFrames > playedFrames) progressAt = at;
            if (!continuous || devicePlayedFrames < playedFrames) progressAt = null;
            playedFrames = devicePlayedFrames;
            refillAt = at;
            var qualified = playing && !draining && !preservingSource && continuous &&
                inputAt is { } input && at >= input && at - input <= 250 &&
                progressAt is { } progress && at >= progress && at - progress <= 250;
            if (!qualified)
            {
                pressureAt = stableAt = null;
                clipped = false;
                return;
            }

            // Producer-side trimming is retained; only an accepted, progressing refill
            // may use that clipping as pressure for future PCM.
            var pressure = clipped || frames + AudioFormat.Rate * 25 / 1000 > Ceiling(targetFrames);
            if (pressure)
            {
                stableAt = null;
                pressureAt ??= at;
                if (clipped || at - pressureAt.Value >= 40)
                {
                    do { targetFrames = Math.Min(MaximumTargetFrames, targetFrames * 2); }
                    while (targetFrames < MaximumTargetFrames &&
                        frames + AudioFormat.Rate * 25 / 1000 > Ceiling(targetFrames));
                    pressureAt = null;
                }
            }
            else
            {
                pressureAt = null;
                stableAt ??= at;
                if (targetFrames > TargetFrames && at - stableAt.Value >= 30_000)
                {
                    var fast = targetFrames > FastShrinkFloorFrames;
                    var floor = fast ? FastShrinkFloorFrames : TargetFrames;
                    var requiredFrames = frames + AudioFormat.Rate * 30 / 1000;
                    for (var step = fast ? FastShrinkFrames : ShrinkStepFrames; step >= ShrinkStepFrames;
                         step -= ShrinkStepFrames)
                    {
                        var candidate = Math.Max(floor, targetFrames - step);
                        if (requiredFrames > Ceiling(candidate)) continue;
                        targetFrames = candidate;
                        stableAt = at;
                        break;
                    }
                }
            }
            clipped = false;
        }
    }

    private void Discard(int count)
    {
        dropped += count;
        frames -= count;
        while (count > 0)
        {
            var chunk = chunks.Peek();
            var take = Math.Min(count, chunk.Frames - chunk.Offset);
            var units = chunk.AccountedUnits(chunk.Offset, chunk.Offset + take);
            droppedSourceUnits += units;
            bufferedSourceUnits -= units;
            chunk.Offset += take;
            count -= take;
            if (chunk.Offset == chunk.Frames) chunks.Dequeue();
        }
    }

    public void DiscardBefore(long cutoffPtsUs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cutoffPtsUs);
        lock (gate)
        {
            while (chunks.TryPeek(out var chunk))
            {
                if (chunk.Pts(chunk.Offset) >= cutoffPtsUs) return;
                var low = chunk.Offset;
                var high = chunk.Frames;
                while (low < high)
                {
                    var middle = low + (high - low) / 2;
                    if (chunk.Pts(middle) < cutoffPtsUs) low = middle + 1;
                    else high = middle;
                }
                var count = low - chunk.Offset;
                if (count == 0) return;
                Discard(count);
            }
        }
    }

    public AudioBlock Pull(int requestedFrames, int extraRate = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedFrames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestedFrames, AudioFormat.MaximumFrames);
        ArgumentOutOfRangeException.ThrowIfNegative(extraRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(extraRate, 1000);
        lock (gate)
        {
            var hop = Math.Min(720, requestedFrames);
            var skip = hop * extraRate / 10_000;
            if (skip > 0 && hop >= 240 && playing && !draining && !preservingSource &&
                frames >= hop + skip)
            {
                var remaining = hop + skip;
                long? end = null;
                var contiguous = true;
                var sourceCounts = new List<int>();
                foreach (var chunk in chunks)
                {
                    if (end is { } previous && Math.Abs(chunk.Pts(chunk.Offset) - previous) > 1)
                    { contiguous = false; break; }
                    var take = Math.Min(remaining, chunk.Frames - chunk.Offset);
                    sourceCounts.Add(chunk.SourceCount(chunk.Offset, chunk.Offset + take));
                    end = chunk.Pts(chunk.Offset + take);
                    remaining -= take;
                    if (remaining == 0) break;
                }
                if (contiguous && sourceCounts.All(count => count > 0))
                {
                    var source = Pull(hop + skip);
                    source = source with { Spans = source.Spans.Select((span, index) =>
                        span with { SourceFrames = sourceCounts[index] }).ToArray() };
                    return AudioQ5Splice.Compress(source, skip);
                }
            }
            var awaitingTail = upstreamPendingFrames > 0 && frames < requestedFrames;
            if (awaitingTail)
            {
                catchUpActive = false;
                catchUpExtraRate = 0;
                catchUpEvidence = null;
                slowdownCap = null;
            }
            var count = draining || awaitingTail ? Math.Min(requestedFrames, frames) : requestedFrames;
            var data = new byte[count * 4];
            var spans = new List<AudioSpan>();
            var offset = 0;
            while (offset < count && chunks.TryPeek(out var chunk))
            {
                var take = Math.Min(count - offset, chunk.Frames - chunk.Offset);
                Buffer.BlockCopy(chunk.Data, chunk.Offset * 4, data, offset * 4, take * 4);
                spans.Add(new(offset, take, chunk.Pts(chunk.Offset), chunk.Pts(chunk.Offset + take),
                    SourceUnits: chunk.Units(chunk.Offset, chunk.Offset + take), SourceRegion: chunk.Region,
                    MixedSource: chunk.Mixed(chunk.Offset), RecoverySource: chunk.RecoverySource));
                bufferedSourceUnits -= chunk.AccountedUnits(chunk.Offset, chunk.Offset + take);
                chunk.Offset += take;
                frames -= take;
                offset += take;
                if (chunk.Offset == chunk.Frames) chunks.Dequeue();
            }
            silence += count - offset;
            if (playing && !draining)
            {
                var missing = count - offset;
                if (missing > 0)
                {
                    var step = AudioFormat.Rate / 100;
                    var growth = ((missing + step - 1) / step) * step;
                    targetFrames = Math.Min(MaximumTargetFrames, targetFrames + growth);
                    pressureAt = stableAt = null;
                }
            }
            return new(data, spans.ToArray());
        }
    }
}
