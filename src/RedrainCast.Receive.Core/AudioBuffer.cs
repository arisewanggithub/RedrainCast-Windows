namespace RedrainCast.Receive.Core;

public sealed record AudioSpan(int Offset, int Frames, long FirstPtsUs, long EndPtsUs);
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
    private sealed class Chunk(byte[] data, long pts, int sourceFrames, long? sourceEndPtsUs)
    {
        public readonly byte[] Data = data;
        public readonly int Frames = data.Length / 4;
        public int Offset;
        public long Pts(int offset) => sourceEndPtsUs is { } end
            ? checked(pts + (end - pts) * offset / Frames)
            : checked(pts + (long)sourceFrames * offset * 1_000_000 / Frames / AudioFormat.Rate);
    }

    private readonly object gate = new();
    // Every retained chunk contributes at least one frame, so the FIFO frame ceiling also bounds count.
    private readonly Queue<Chunk> chunks = new();
    private int frames;
    private bool playing, draining;
    private long silence, dropped;
    private int targetFrames = TargetFrames;
    private readonly Func<long> now;
    private long? inputAt, refillAt, progressAt, pressureAt, stableAt;
    private long playedFrames;
    private bool clipped;
    private bool preservingSource;
    public AudioBuffer(Func<long>? now = null) => this.now = now ?? (() => Environment.TickCount64);
    public void PreserveStartupSource(bool preserve)
    {
        lock (gate)
        {
            preservingSource = preserve;
            ResetPressure();
        }
    }
    public int Frames { get { lock (gate) return frames; } }
    public bool Draining { get { lock (gate) return draining; } }
    public int Target { get { lock (gate) return targetFrames; } }
    public (int Frames, long Silence, long Dropped, int Target, bool PreservingSource) Snapshot
    {
        get { lock (gate) return (frames, silence, dropped, targetFrames, preservingSource); }
    }
    public void Start() { lock (gate) playing = true; }
    public void BeginDrain() { lock (gate) draining = true; }

    public void Push(byte[] data, long ptsUs, int sourceFrames, long? sourceEndPtsUs = null)
    {
        JsonObject.Require(data.Length % 4 == 0 && data.Length / 4 is > 0 and <= MaximumConvertedFrames &&
            sourceFrames is > 0 and <= AudioFormat.MaximumFrames && ptsUs >= 0,
            "Invalid converted audio block.", "AUDIO_FAILED");
        JsonObject.Require(sourceEndPtsUs is null || sourceEndPtsUs >= ptsUs,
            "Invalid converted source interval.", "AUDIO_FAILED");
        lock (gate)
        {
            JsonObject.Require(!draining, "Audio arrived during generation drain.", "AUDIO_FAILED");
            var nextFrames = frames + data.Length / 4;
            var excess = nextFrames - (preservingSource ? MaximumBufferedFrames :
                playing ? Ceiling(targetFrames) :
                targetFrames + AudioFormat.Rate / 100);
            JsonObject.Require(!preservingSource || excess <= 0,
                "Startup source FIFO exceeded its bounded capacity.", "CONGESTION");
            chunks.Enqueue(new(data, ptsUs, sourceFrames, sourceEndPtsUs));
            frames = nextFrames;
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

    public AudioBlock Pull(int requestedFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedFrames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestedFrames, AudioFormat.MaximumFrames);
        lock (gate)
        {
            var count = draining ? Math.Min(requestedFrames, frames) : requestedFrames;
            var data = new byte[count * 4];
            var spans = new List<AudioSpan>();
            var offset = 0;
            while (offset < count && chunks.TryPeek(out var chunk))
            {
                var take = Math.Min(count - offset, chunk.Frames - chunk.Offset);
                Buffer.BlockCopy(chunk.Data, chunk.Offset * 4, data, offset * 4, take * 4);
                spans.Add(new(offset, take, chunk.Pts(chunk.Offset), chunk.Pts(chunk.Offset + take)));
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
