using FFmpeg.AutoGen;
using RedrainCast.Receive.Core;

namespace RedrainCast.Receive.Media;

public sealed unsafe class AudioRegulator : IDisposable
{
    private SwrContext* converter;
    private readonly AudioRateControl control = new();
    private AudioCompensation? compensation;
    private int lastInputFrames;
    private bool catchUpActive;
    private readonly AudioConversionTimeline sourceTimeline = new();
    private AudioBacklogStretcher? stretcher;
    private readonly bool mapWaveformSupport;
    private Int128? lastInputEndUnits;
    private long pendingSourceUnits;
    private bool draining;
    public AudioBuffer Buffer { get; } = new();
    public long PendingSourceUnits => Interlocked.Read(ref pendingSourceUnits);
    public string Diagnostics
    {
        get
        {
            var snapshot = Buffer.Snapshot;
            var currentCompensation = Volatile.Read(ref compensation);
            return $"audio targetMs={snapshot.Target * 1000 / AudioFormat.Rate}, fifoFrames={snapshot.Frames}, silenceFrames={snapshot.Silence}, droppedFrames={snapshot.Dropped}, " +
                $"compensation={currentCompensation?.Samples ?? 0}/{currentCompensation?.Distance ?? 0}";
        }
    }

    public AudioRegulator(bool mapWaveformSupport = false)
    {
        this.mapWaveformSupport = mapWaveformSupport;
        NativeRuntime.Initialize();
        try
        {
            AVChannelLayout stereo;
            ffmpeg.av_channel_layout_default(&stereo, 2);
            SwrContext* resampler = null;
            NativeRuntime.Check(ffmpeg.swr_alloc_set_opts2(&resampler, &stereo, AVSampleFormat.AV_SAMPLE_FMT_S16,
                AudioFormat.Rate, &stereo, AVSampleFormat.AV_SAMPLE_FMT_S16, AudioFormat.Rate, 0, null), "Prepare audio regulation");
            converter = resampler;
            // Keep the resampler active even at 1:1 so compensation never resets its filter history.
            NativeRuntime.Check(ffmpeg.av_opt_set_int(converter, "flags", 1, 0), "Enable audio clock compensation");
            NativeRuntime.Check(ffmpeg.swr_init(converter), "Initialize audio regulator");
        }
        catch { Dispose(); throw; }
    }

    public void Push(DecodedAudio decoded)
    {
        var inputFrames = decoded.Data.Length / 4;
        if (inputFrames == 0) return;
        lastInputFrames = inputFrames;
        if (Buffer.Snapshot.PreservingSource) RetireTail();
        var inputStartUnits = (Int128)decoded.PtsUs * AudioFormat.Rate;
        if (lastInputEndUnits is { } previous &&
            Int128.Abs(inputStartUnits - previous) > AudioFormat.Rate)
        {
            RetireTail();
            Buffer.BeginSourceRegion();
        }
        lastInputEndUnits = inputStartUnits + inputFrames * 1_000_000L;
        var extraRate = QualifiedRate();
        if (extraRate == 0) DrainTail();
        if ((extraRate > 0) != catchUpActive)
        {
            NativeRuntime.Check(ffmpeg.swr_set_compensation(converter, 0, 0), "Set nominal Q5 regulation");
            Volatile.Write(ref compensation, null);
            control.Rebase(Buffer.Frames);
            catchUpActive = extraRate > 0;
        }
        sourceTimeline.Append(decoded.PtsUs, inputFrames, Buffer.SourceRegion);
        var capacity = ffmpeg.swr_get_out_samples(converter, inputFrames);
        JsonObject.Require(capacity is > 0 and <= AudioBuffer.MaximumConvertedFrames,
            "Regulated audio exceeds the converted-frame bound.", "CONGESTION");
        var data = new byte[capacity * 4];
        int converted;
        fixed (byte* input = decoded.Data)
        fixed (byte* output = data)
        {
            var source = input;
            var destination = output;
            converted = ffmpeg.swr_convert(converter, &destination, capacity, &source, inputFrames);
        }
        NativeRuntime.Check(converted, "Regulate decoded audio");
        if (converted > 0)
        {
            var retained = ffmpeg.swr_get_delay(converter, AudioFormat.Rate);
            JsonObject.Require(retained >= 0 && retained < sourceTimeline.PendingFrames,
                "Audio regulator reported an impossible source delay.", "AUDIO_FAILED");
            Submit(data.AsSpan(0, converted * 4).ToArray(), checked((int)retained));
        }
        var snapshot = Buffer.Snapshot;
        var next = control.Observe(snapshot.Frames, inputFrames, converted, snapshot.Silence, snapshot.Dropped,
            snapshot.Target, snapshot.PreservingSource, Buffer.Regulation.TargetCap);
        if (next is not null && !catchUpActive && Buffer.Regulation.ExtraRate == 0)
        {
            NativeRuntime.Check(ffmpeg.swr_set_compensation(converter, next.Samples, next.Distance), "Apply audio clock compensation");
            Volatile.Write(ref compensation, next);
        }
    }

    private int QualifiedRate()
    {
        if (draining) return 0;
        var regulation = Buffer.Regulation;
        if (regulation.ExtraRate == 0 && regulation.TargetCap is null) return 0;
        var nowUs = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 /
            System.Diagnostics.Stopwatch.Frequency);
        if (regulation.Evidence is { } evidence && AudioQ5OutputEvidence.HasFreshSource(evidence, nowUs))
            return regulation.ExtraRate;
        Buffer.SetCatchUp(0, null);
        return 0;
    }

    private AudioBlock Transform(AudioBlock mapped)
    {
        if (mapped.Spans[0].SourceRegion != Buffer.SourceRegion || Buffer.Snapshot.PreservingSource)
        {
            RetireTail();
            return mapped;
        }
        var rate = catchUpActive ? QualifiedRate() : 0;
        if (rate > 0)
        {
            stretcher ??= new(mapWaveformSupport);
            Buffer.SetUpstreamPending(stretcher.PendingFrames, AudioBacklogStretcher.MaximumPendingFrames);
            var output = stretcher.Process(mapped, rate);
            Buffer.SetUpstreamPending(stretcher.PendingFrames, AudioBacklogStretcher.MaximumPendingFrames);
            Interlocked.Exchange(ref pendingSourceUnits, stretcher.PendingSourceUnits);
            return output;
        }
        DrainTail();
        return mapped;
    }

    private void DrainTail()
    {
        if (stretcher is { PendingFrames: > 0 }) Buffer.DrainUpstream(stretcher.Drain());
        else Buffer.SetUpstreamPending(0, 0);
        stretcher = null;
        Interlocked.Exchange(ref pendingSourceUnits, 0);
    }

    private void RetireTail()
    {
        if (stretcher is not null)
        {
            var tail = stretcher.Discard();
            Buffer.RecordTailDiscard(tail.Frames, tail.SourceUnits);
            stretcher = null;
        }
        Buffer.SetUpstreamPending(0, 0);
        Interlocked.Exchange(ref pendingSourceUnits, 0);
    }

    private void Submit(byte[] data, int retained)
    {
        var before = sourceTimeline.UnrepresentedSourceFrames;
        sourceTimeline.Submit(Buffer, data, retained, Transform);
        Buffer.RecordTailDiscard(0, (sourceTimeline.UnrepresentedSourceFrames - before) * 1_000_000);
    }

    public void BeginDrain()
    {
        draining = true;
        DrainTail();
        Buffer.SetCatchUp(0, null);
        if (lastInputFrames > 0)
        {
            var capacity = ffmpeg.swr_get_out_samples(converter, 0);
            JsonObject.Require(capacity is >= 0 and <= AudioBuffer.MaximumConvertedFrames,
                "Audio regulator drain exceeded bounds.", "CONGESTION");
            if (capacity > 0)
            {
                var data = new byte[capacity * 4];
                int converted;
                fixed (byte* target = data)
                {
                    var destination = target;
                    converted = ffmpeg.swr_convert(converter, &destination, capacity, null, 0);
                }
                NativeRuntime.Check(converted, "Drain audio regulator");
                if (converted > 0)
                {
                    Submit(data.AsSpan(0, converted * 4).ToArray(), 0);
                }
            }
        }
        Buffer.BeginDrain();
    }

    public void Dispose()
    {
        var owned = converter;
        converter = null;
        RetireTail();
        if (owned != null) Buffer.RecordTailDiscard(0, sourceTimeline.PendingFrames * 1_000_000L);
        if (owned != null) ffmpeg.swr_free(&owned);
    }
}
