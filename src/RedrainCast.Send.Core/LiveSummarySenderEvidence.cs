using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace RedrainCast.Send.Core;

public enum LiveSummaryAudioMode { PlaybackOutput, VirtualDiscard }
public enum LiveSummaryAudioCoverage
{
    NotApplicable, Unavailable, SourceError, WorkerChanged, Baseline, Delta,
    Discontinuity, NoNewSample, SizeError
}
public enum LiveSummaryVideoStage
{
    Encoded, SourceDropped, Queued, QueueRemoved, QueueDropped, WriteStarted, Written,
    WriteFailed, Received, Admitted, Rejected, DecoderInput, Decoded, Skipped, Released, Rendered
}
public enum LiveSummaryQueueStatus { Available, Stale, Unavailable, WorkerChanged, SourceError, RequestExhausted }
public enum LiveSummaryAnomalySource { Audio, Video, Queue, System }
public enum LiveSummaryAnomalyReason { SourceError, WorkerChanged, NativeCounterReset, QueuePressure, AdmissionDrop }

public sealed record LiveSummaryAudioCounters(long? SilenceFrames, long? SilenceEpisodes,
    long? DiscardedFrames, long? ZeroWrites);
public sealed record LiveSummaryNativeRead(long ReadAtNs, long? Underruns, long? ResetsObserved);
public sealed record LiveSummaryAudioSnapshot(string ClockId, string Producer, long Epoch, int Generation,
    long SampleId, long ObservedAtNs, int SampleRate, LiveSummaryAudioMode Mode,
    LiveSummaryAudioCounters Counters, LiveSummaryNativeRead? Native = null);
public sealed record LiveSummaryAudioEvidence(string ClockId, string Producer, long Epoch, int Generation, long SampleId,
    int SampleRate, LiveSummaryAudioMode Mode, long? FromNs, long ToNs, long? BaselineNs, bool Partial,
    long? MissedSamples, LiveSummaryAudioCounters Counters, bool NativeAvailable, long? NativeReadNs,
    long? NativeBaselineNs, long? NativeFromNs, long? NativeToNs, long? NativeUnderruns,
    long? NativeResetsObserved, bool AttachGap = false, bool NativeAttachGap = false,
    bool WorkerChanged = false, bool SourceError = false);
public sealed record LiveSummaryAudioSample(LiveSummaryAudioCoverage Coverage, LiveSummaryAudioEvidence? Audio);
public sealed record LiveSummaryStageCounter(LiveSummaryVideoStage Stage, long? Value);
public sealed record LiveSummaryVideoEvidence(string ClockId, int Generation, long? BaselineFromNs, long? BaselineThroughNs,
    long? SampledFromNs, long? SampledThroughNs, bool Partial, bool PreviousGenerationTailUnknown,
    long? Replacements, bool UnsampledEarlierGenerationUnknown, bool ConcurrentGenerationChange,
    long? ContentionDrops, bool CounterOverflow, ImmutableArray<LiveSummaryStageCounter> Stages,
    long? GenerationContentionDrops = null, bool GenerationCoverageUnknown = false);
public sealed record LiveSummaryQueueEvidence(LiveSummaryQueueStatus Status, string? ClockId = null, int? Generation = null,
    long? ObservedAtNs = null, long? RequestId = null, int? Entries = null, int? Bytes = null,
    long? OldestAtNs = null, int? MaxEntries = null, int? MaxMediaBytes = null, bool WorkerChanged = false);
public sealed record LiveSummaryQueues(LiveSummaryQueueEvidence? Video, LiveSummaryQueueEvidence? Audio);
public sealed record LiveSummaryAnomalyWindow(string ClockId, LiveSummaryAnomalySource Source, string Producer,
    long Epoch, long FromNs, long ToNs);
public sealed record LiveSummaryAnomalyExample(LiveSummaryAnomalyReason Reason, long? ObservedAtNs);
public sealed record LiveSummaryAnomalies(LiveSummaryAnomalyWindow? Window,
    ImmutableArray<LiveSummaryAnomalyExample> Examples, long? SuppressedExamples);
public sealed record LiveSummarySenderSnapshot(long SampledAtNs, bool Final,
    LiveSummaryVideoEvidence? Video, LiveSummaryAudioSample Audio, LiveSummaryQueues? Queue,
    long? VideoProducersPending, bool VideoTailUnknown, bool AudioTailUnknown, bool NativeTailUnknown,
    long? AdmissionDrops, long? AudioStopNs = null, bool? AudioFenceAcknowledged = null,
    LiveSummaryAnomalies? Anomalies = null, ImmutableArray<LiveSummaryMetric> Metrics = default);

public sealed class LiveSummaryMetric
{
    private readonly JsonElement value;
    public LiveSummaryMetric(string name, JsonElement value)
    {
        LiveSummarySenderAdapter.Identifier(name);
        if (value.ValueKind == JsonValueKind.Undefined) throw new ArgumentException("Undefined metric.", nameof(value));
        Validate(value, 0);
        Name = name;
        this.value = value.Clone();
    }
    public string Name { get; }
    internal JsonElement Value => value;
    private static void Validate(JsonElement value, int depth)
    {
        if (depth > 7) throw new JsonException("Metric nesting exceeds the source bound.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Duplicate metric key.");
                Validate(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Validate(item, depth + 1);
    }
}

// This aggregator consumes coherent producer snapshots; it does not read media or legacy telemetry.
public sealed class LiveSummarySenderAudioAggregator
{
    private readonly string clockId;
    private readonly long attachedAtNs;
    private LiveSummaryAudioSnapshot? previous;
    private LiveSummaryNativeRead? nativePrevious;
    private long? baselineNs, nativeBaselineNs;

    public LiveSummarySenderAudioAggregator(string clockId, long attachedAtNs)
    {
        LiveSummarySenderAdapter.Identifier(clockId);
        this.clockId = clockId;
        this.attachedAtNs = attachedAtNs;
    }

    public LiveSummaryAudioSample Observe(LiveSummaryAudioSnapshot? snapshot, bool provenAudioDisabled = false)
    {
        if (provenAudioDisabled)
        {
            Reset();
            return new(LiveSummaryAudioCoverage.NotApplicable, null);
        }
        if (snapshot is null)
        {
            Reset();
            return new(LiveSummaryAudioCoverage.Unavailable, null);
        }
        LiveSummarySenderAdapter.Identifier(snapshot.Producer);
        if (snapshot.Epoch <= 0 || snapshot.Generation <= 0 || snapshot.SampleId <= 0 || snapshot.SampleRate <= 0)
            throw new ArgumentException("Invalid producer snapshot identity.", nameof(snapshot));
        ValidateCounters(snapshot.Counters);
        if (snapshot.ClockId != clockId || snapshot.ObservedAtNs < attachedAtNs ||
            !Elapsed(attachedAtNs, snapshot.ObservedAtNs, out _))
        {
            Reset();
            return new(LiveSummaryAudioCoverage.Discontinuity, null);
        }
        var old = previous;
        var replaced = old is not null && (old.Producer != snapshot.Producer || old.Epoch != snapshot.Epoch ||
            old.Generation != snapshot.Generation || old.SampleRate != snapshot.SampleRate || old.Mode != snapshot.Mode);
        var valid = old is not null && !replaced && snapshot.SampleId > old.SampleId &&
            Elapsed(old.ObservedAtNs, snapshot.ObservedAtNs, out _) && Increasing(old.Counters, snapshot.Counters);
        var repeated = old is not null && !replaced && snapshot == old;
        var discontinuity = old is not null && !valid && !repeated && !replaced;
        if (old is null || replaced || discontinuity)
        {
            baselineNs = snapshot.ObservedAtNs;
            nativePrevious = null;
            nativeBaselineNs = null;
        }
        var counters = valid ? Subtract(old!.Counters, snapshot.Counters) : UnknownCounters();
        var missed = valid ? snapshot.SampleId - old!.SampleId - 1 : (long?)null;
        long? nativeFrom = null, nativeTo = null, nativeDelta = null, resets = null, readAt = null;
        var native = snapshot.Mode == LiveSummaryAudioMode.VirtualDiscard ? null : snapshot.Native;
        var nativeAvailable = false;
        if (native is not null)
        {
            Nonnegative(native.Underruns);
            Nonnegative(native.ResetsObserved);
            if (native.ReadAtNs >= attachedAtNs && native.ReadAtNs <= snapshot.ObservedAtNs &&
                Elapsed(attachedAtNs, native.ReadAtNs, out _))
            {
                nativeAvailable = true;
                readAt = native.ReadAtNs;
                var prior = nativePrevious;
                if (prior is not null && native.ReadAtNs > prior.ReadAtNs &&
                    Elapsed(prior.ReadAtNs, native.ReadAtNs, out _) &&
                    prior.ResetsObserved is { } a && native.ResetsObserved is { } b && b >= a)
                {
                    resets = b - a;
                    if (a == b && prior.Underruns is { } before && native.Underruns is { } after && after >= before)
                    {
                        nativeFrom = prior.ReadAtNs;
                        nativeTo = native.ReadAtNs;
                        nativeDelta = after - before;
                    }
                    else nativeBaselineNs = native.ReadAtNs;
                }
                else if (prior != native)
                    nativeBaselineNs = native.ReadAtNs;
                nativePrevious = native;
            }
            else { nativePrevious = null; nativeBaselineNs = null; }
        }
        else { nativePrevious = null; nativeBaselineNs = null; }
        previous = snapshot;
        var coverage = replaced ? LiveSummaryAudioCoverage.WorkerChanged :
            discontinuity ? LiveSummaryAudioCoverage.Discontinuity :
            repeated ? LiveSummaryAudioCoverage.NoNewSample :
            valid ? LiveSummaryAudioCoverage.Delta : LiveSummaryAudioCoverage.Baseline;
        return new(coverage, new(clockId, snapshot.Producer, snapshot.Epoch, snapshot.Generation, snapshot.SampleId,
            snapshot.SampleRate, snapshot.Mode, valid ? old!.ObservedAtNs : null, snapshot.ObservedAtNs,
            baselineNs, !valid, missed, counters, nativeAvailable, readAt, nativeBaselineNs,
            nativeFrom, nativeTo, nativeDelta, resets, AttachGap: baselineNs > attachedAtNs,
            NativeAttachGap: nativeAvailable && nativeBaselineNs > attachedAtNs,
            WorkerChanged: replaced));
    }

    public LiveSummaryAudioSample Unavailable(LiveSummaryAudioCoverage reason)
    {
        if (reason is not (LiveSummaryAudioCoverage.Unavailable or LiveSummaryAudioCoverage.SourceError or
            LiveSummaryAudioCoverage.WorkerChanged or LiveSummaryAudioCoverage.Discontinuity))
            throw new ArgumentOutOfRangeException(nameof(reason));
        Reset();
        return new(reason, null);
    }

    private void Reset() { previous = null; nativePrevious = null; baselineNs = nativeBaselineNs = null; }
    private static LiveSummaryAudioCounters UnknownCounters() => new(null, null, null, null);
    private static bool Increasing(LiveSummaryAudioCounters a, LiveSummaryAudioCounters b) =>
        Increasing(a.SilenceFrames, b.SilenceFrames) && Increasing(a.SilenceEpisodes, b.SilenceEpisodes) &&
        Increasing(a.DiscardedFrames, b.DiscardedFrames) && Increasing(a.ZeroWrites, b.ZeroWrites);
    private static bool Increasing(long? a, long? b) => a is null || b is null || b >= a;
    private static long? Difference(long? a, long? b) => a is { } x && b is { } y ? checked(y - x) : null;
    private static LiveSummaryAudioCounters Subtract(LiveSummaryAudioCounters a, LiveSummaryAudioCounters b) =>
        new(Difference(a.SilenceFrames, b.SilenceFrames), Difference(a.SilenceEpisodes, b.SilenceEpisodes),
            Difference(a.DiscardedFrames, b.DiscardedFrames), Difference(a.ZeroWrites, b.ZeroWrites));
    private static void ValidateCounters(LiveSummaryAudioCounters value)
    {
        Nonnegative(value.SilenceFrames); Nonnegative(value.SilenceEpisodes);
        Nonnegative(value.DiscardedFrames); Nonnegative(value.ZeroWrites);
    }
    internal static void Nonnegative(long? value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
    }
    internal static bool Elapsed(long from, long to, out long elapsed)
    {
        elapsed = 0;
        if (to < from) return false;
        try { elapsed = checked(to - from); return true; }
        catch (OverflowException) { return false; }
    }
}

public sealed class LiveSummarySenderRecord
{
    private readonly byte[] payload;
    internal LiveSummarySenderRecord(long sequence, byte[] payload) { Sequence = sequence; this.payload = payload; }
    public long Sequence { get; }
    public bool Complete => false;
    public byte[] CopyPayload() => payload.ToArray();
}
public sealed record LiveSummarySenderFit(LiveSummarySenderRecord? Record, string? LossReason);

// Ticket allocation occurs only after the whole source wrapper fits. No recorder or transport is invoked.
public sealed class LiveSummarySenderAdapter
{
    private readonly string captureId;
    private readonly string clockId;
    private readonly long session, attachedAtNs;
    private long sequence;
    private long? oversizedRecords = 0;
    private readonly Dictionary<LiveSummaryAnomalyWindow, int> anomalyExamples = new();
    public long? OversizedRecords => oversizedRecords;

    public LiveSummarySenderAdapter(string captureId, string clockId, long session, long attachedAtNs)
    {
        Identifier(captureId);
        Identifier(clockId);
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        this.captureId = captureId; this.clockId = clockId; this.session = session; this.attachedAtNs = attachedAtNs;
    }

    public LiveSummarySenderFit Fit(LiveSummarySenderSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!LiveSummarySenderAudioAggregator.Elapsed(attachedAtNs, snapshot.SampledAtNs, out _))
            throw new ArgumentException("Summary sample is not in the attach interval.", nameof(snapshot));
        if (!snapshot.Final && (snapshot.AudioStopNs is not null || snapshot.AudioFenceAcknowledged is not null))
            throw new ArgumentException("Stop fields are final-only.", nameof(snapshot));
        var next = checked(sequence + 1);
        var data = Data(snapshot);
        var window = snapshot.Anomalies?.Window;
        var examples = snapshot.Anomalies?.Examples is { IsDefault: false } supplied ? supplied.Length : 0;
        if (window is not null &&
            (!anomalyExamples.TryGetValue(window, out var emitted) && anomalyExamples.Count >= 4096 ||
                emitted + examples > 4))
            data.Remove("anomalies");
        for (var trim = 0; ; trim++)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
            {
                ["captureId"] = captureId, ["seq"] = Decimal(next), ["monoNs"] = Decimal(snapshot.SampledAtNs),
                ["kind"] = "LIVE_SUMMARY", ["data"] = data, ["role"] = "sender", ["session"] = Decimal(session)
            });
            if (bytes.Length <= 2048)
            {
                sequence = next;
                if (window is not null && data.ContainsKey("anomalies"))
                    anomalyExamples[window] = anomalyExamples.GetValueOrDefault(window) + examples;
                return new(new(next, bytes), null);
            }
            switch (trim)
            {
                case 0: data.Remove("anomalies"); break;
                case 1: data["queue"] = null; data["queueSizeOmitted"] = true; break;
                case 2: data["video"] = null; data["videoSizeOmitted"] = true; data["videoTailUnknown"] = true; break;
                case 3:
                    data["audio"] = null; data["audioCoverage"] = "size_error";
                    data["audioTailUnknown"] = data["nativeTailUnknown"] = true;
                    break;
                default:
                    oversizedRecords = oversizedRecords == long.MaxValue ? null : oversizedRecords + 1;
                    return new(null, "oversized_record");
            }
        }
    }

    private Dictionary<string, object?> Data(LiveSummarySenderSnapshot s)
    {
        Count(s.VideoProducersPending); Count(s.AdmissionDrops);
        if (s.Audio.Coverage == LiveSummaryAudioCoverage.NotApplicable && s.Audio.Audio is not null ||
            s.Audio.Coverage is LiveSummaryAudioCoverage.Baseline or LiveSummaryAudioCoverage.Delta or
                LiveSummaryAudioCoverage.NoNewSample && s.Audio.Audio is null)
            throw new ArgumentException("Audio coverage does not match its evidence.");
        var data = new Dictionary<string, object?>
        {
            ["schema"] = "live_summary_v1", ["startedNs"] = Decimal(attachedAtNs),
            ["sampledAtNs"] = Decimal(s.SampledAtNs), ["final"] = s.Final,
            ["video"] = Video(s.Video), ["audio"] = Audio(s.Audio.Audio),
            ["queue"] = s.Queue is null ? null : new Dictionary<string, object?>
                { ["video"] = Queue(s.Queue.Video, s.SampledAtNs), ["audio"] = Queue(s.Queue.Audio, s.SampledAtNs) },
            ["videoProducersPending"] = Count(s.VideoProducersPending), ["videoTailUnknown"] = s.VideoTailUnknown,
            ["audioCoverage"] = Name(s.Audio.Coverage), ["audioTailUnknown"] = s.AudioTailUnknown,
            ["nativeTailUnknown"] = s.NativeTailUnknown, ["admissionDrops"] = Count(Sum(s.AdmissionDrops, oversizedRecords))
        };
        if (s.Final)
        {
            data["audioStopNs"] = Time(s.AudioStopNs);
            data["audioFenceAcknowledged"] = s.AudioFenceAcknowledged;
        }
        if (s.Anomalies is { } anomalies) data["anomalies"] = Anomalies(anomalies, s.Audio.Audio);
        foreach (var metric in s.Metrics.IsDefault ? ImmutableArray<LiveSummaryMetric>.Empty : s.Metrics)
        {
            if (metric.Name is "queueSizeOmitted" or "videoSizeOmitted" or "audioStopNs" or "audioFenceAcknowledged" ||
                !data.TryAdd(metric.Name, metric.Value))
                throw new ArgumentException("Metric cannot replace a schema field.");
        }
        // Seven containers includes the source wrapper. Extensions cannot bypass this bound.
        using (var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(data),
            new JsonDocumentOptions { MaxDepth = 6 })) { }
        return data;
    }

    private Dictionary<string, object?>? Audio(LiveSummaryAudioEvidence? a)
    {
        if (a is null) return null;
        Identifier(a.Producer);
        if (a.ClockId != clockId || a.ToNs < attachedAtNs ||
            a.BaselineNs is { } baseline && (baseline < attachedAtNs ||
                !LiveSummarySenderAudioAggregator.Elapsed(baseline, a.ToNs, out _)) ||
            a.FromNs is { } from && (from < attachedAtNs ||
                !LiveSummarySenderAudioAggregator.Elapsed(from, a.ToNs, out _)))
            throw new ArgumentException("Audio evidence requires valid post-attach same-clock endpoints.");
        if (a.NativeAvailable && (a.NativeReadNs is not { } read || read < attachedAtNs || read > a.ToNs ||
            a.NativeBaselineNs is { } nativeBaseline && (nativeBaseline < attachedAtNs || nativeBaseline > read)))
            throw new ArgumentException("Native evidence requires an actual post-attach read.");
        if (!ValidInterval(a.NativeFromNs, a.NativeToNs) ||
            a.NativeToNs is { } nativeTo && nativeTo > a.NativeReadNs)
            throw new ArgumentException("Native delta endpoints require a valid read interval.");
        Positive(a.Epoch); Positive(a.SampleId); Positive(a.Generation); Positive(a.SampleRate);
        if (!a.NativeAvailable && (a.NativeReadNs is not null || a.NativeBaselineNs is not null ||
            a.NativeFromNs is not null || a.NativeToNs is not null || a.NativeUnderruns is not null ||
            a.NativeResetsObserved is not null) || a.Mode == LiveSummaryAudioMode.VirtualDiscard && a.NativeAvailable)
            throw new ArgumentException("Unsupported native metrics must be null.");
        var d = new Dictionary<string, object?>
        {
            ["producer"] = a.Producer, ["epoch"] = Decimal(a.Epoch), ["generation"] = a.Generation,
            ["sampleId"] = Decimal(a.SampleId), ["sampleRate"] = a.SampleRate,
            ["mode"] = a.Mode == LiveSummaryAudioMode.PlaybackOutput ? "playback_output" :
                a.Mode == LiveSummaryAudioMode.VirtualDiscard ? "virtual_discard" : throw new ArgumentException("Invalid audio mode."),
            ["fromNs"] = Time(a.FromNs), ["toNs"] = Decimal(a.ToNs), ["baselineNs"] = Time(a.BaselineNs),
            ["partial"] = a.Partial, ["missedSamples"] = Count(a.MissedSamples),
            ["silenceFrames"] = Count(a.Counters.SilenceFrames), ["silenceEpisodes"] = Count(a.Counters.SilenceEpisodes),
            ["discardedFrames"] = Count(a.Counters.DiscardedFrames), ["zeroWrites"] = Count(a.Counters.ZeroWrites),
            ["nativeAvailable"] = a.NativeAvailable, ["nativeReadNs"] = Time(a.NativeReadNs),
            ["nativeBaselineNs"] = Time(a.NativeBaselineNs), ["nativeFromNs"] = Time(a.NativeFromNs),
            ["nativeToNs"] = Time(a.NativeToNs), ["nativeUnderruns"] = Count(a.NativeUnderruns),
            ["nativeResetsObserved"] = Count(a.NativeResetsObserved)
        };
        Flag(d, "attachGap", a.AttachGap); Flag(d, "nativeAttachGap", a.NativeAttachGap);
        Flag(d, "workerChanged", a.WorkerChanged); Flag(d, "sourceError", a.SourceError);
        return d;
    }

    private object? Video(LiveSummaryVideoEvidence? v)
    {
        if (v is null) return null;
        Positive(v.Generation);
        if (v.ClockId != clockId ||
            !ValidInterval(v.BaselineFromNs, v.BaselineThroughNs) ||
            !ValidInterval(v.SampledFromNs, v.SampledThroughNs))
            throw new ArgumentException("Video evidence requires valid post-attach same-clock intervals.");
        var stages = new Dictionary<string, object?>();
        foreach (var stage in v.Stages.IsDefault ? ImmutableArray<LiveSummaryStageCounter>.Empty : v.Stages)
            if (!stages.TryAdd(Name(stage.Stage), Count(stage.Value))) throw new ArgumentException("Duplicate video stage.");
        var d = new Dictionary<string, object?>
        {
            ["generation"] = v.Generation, ["baselineFromNs"] = Time(v.BaselineFromNs),
            ["baselineThroughNs"] = Time(v.BaselineThroughNs), ["sampledFromNs"] = Time(v.SampledFromNs),
            ["sampledThroughNs"] = Time(v.SampledThroughNs), ["partial"] = v.Partial,
            ["previousGenerationTailUnknown"] = v.PreviousGenerationTailUnknown, ["replacements"] = Count(v.Replacements),
            ["unsampledEarlierGenerationUnknown"] = v.UnsampledEarlierGenerationUnknown,
            ["concurrentGenerationChange"] = v.ConcurrentGenerationChange, ["contentionDrops"] = Count(v.ContentionDrops),
            ["counterOverflow"] = v.CounterOverflow, ["stages"] = stages
        };
        if (v.GenerationContentionDrops is { } drops) d["generationContentionDrops"] = Count(drops);
        Flag(d, "generationCoverageUnknown", v.GenerationCoverageUnknown);
        return d;
    }

    private object? Queue(LiveSummaryQueueEvidence? q, long sampledAtNs)
    {
        if (q is null) return null;
        if (q.Status is not (LiveSummaryQueueStatus.Available or LiveSummaryQueueStatus.Stale))
        {
            if (q.ClockId is not null || q.Generation is not null || q.ObservedAtNs is not null || q.RequestId is not null ||
                q.Entries is not null || q.Bytes is not null || q.OldestAtNs is not null ||
                q.MaxEntries is not null || q.MaxMediaBytes is not null || q.WorkerChanged)
                throw new ArgumentException("Status-only queue cannot contain metrics.");
            return new Dictionary<string, object?> { ["status"] = Name(q.Status) };
        }
        if (q.Generation is not { } generation || generation <= 0 || q.ObservedAtNs is not { } at ||
            q.RequestId is not { } request || request <= 0) throw new ArgumentException("Invalid queue identity.");
        if (q.ClockId != clockId) return new Dictionary<string, object?> { ["status"] = "unavailable" };
        long? age = LiveSummarySenderAudioAggregator.Elapsed(at, sampledAtNs, out var elapsed) ? elapsed : null;
        var d = new Dictionary<string, object?>
        {
            ["status"] = q.Status == LiveSummaryQueueStatus.Stale || age >= 5_000_000_000 ? "stale" : "available",
            ["generation"] = generation, ["observedAtNs"] = Decimal(at), ["ageNs"] = Count(age),
            ["requestId"] = Decimal(request), ["entries"] = Integer(q.Entries), ["entryUnit"] = "messages",
            ["bytes"] = Integer(q.Bytes), ["oldestAtNs"] = Time(q.OldestAtNs),
            ["maxEntries"] = Integer(q.MaxEntries), ["maxMediaBytes"] = Integer(q.MaxMediaBytes)
        };
        Flag(d, "workerChanged", q.WorkerChanged);
        return d;
    }

    private object Anomalies(LiveSummaryAnomalies a, LiveSummaryAudioEvidence? audio)
    {
        var examples = a.Examples.IsDefault ? ImmutableArray<LiveSummaryAnomalyExample>.Empty : a.Examples;
        if (a.Window is null)
        {
            if (!examples.IsEmpty || a.SuppressedExamples is not null) throw new ArgumentException("Unknown anomaly window requires unknown accounting.");
            return new Dictionary<string, object?> { ["window"] = null, ["examples"] = Array.Empty<object>(), ["suppressedExamples"] = null };
        }
        var w = a.Window;
        Identifier(w.Producer); Positive(w.Epoch);
        if (w.ClockId != clockId || !LiveSummarySenderAudioAggregator.Elapsed(w.FromNs, w.ToNs, out _) || examples.Length > 4)
            throw new ArgumentException("Invalid anomaly window.");
        if (w.Source == LiveSummaryAnomalySource.Audio &&
            (audio is null || audio.Producer != w.Producer || audio.Epoch != w.Epoch))
            throw new ArgumentException("Audio anomaly identity does not match.");
        var rows = examples.Select(e => new Dictionary<string, object?>
            { ["reason"] = Name(e.Reason), ["observedAtNs"] = Time(e.ObservedAtNs) }).ToArray();
        if (rows.Any(row => JsonSerializer.SerializeToUtf8Bytes(row).Length > 192))
            throw new ArgumentException("Oversized anomaly example.");
        return new Dictionary<string, object?>
        {
            ["window"] = new Dictionary<string, object?> { ["source"] = Name(w.Source), ["producer"] = w.Producer,
                ["epoch"] = Decimal(w.Epoch), ["fromNs"] = Decimal(w.FromNs), ["toNs"] = Decimal(w.ToNs) },
            ["examples"] = rows, ["suppressedExamples"] = Count(a.SuppressedExamples)
        };
    }

    internal static void Identifier(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 ||
            value.Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')))
            throw new ArgumentException("Invalid source identifier.", nameof(value));
    }
    private static void Positive(long value) { if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value)); }
    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? Time(long? value) => value is { } n ? Decimal(n) : null;
    private static string? Count(long? value) { LiveSummarySenderAudioAggregator.Nonnegative(value); return Time(value); }
    private static long? Sum(long? a, long? b)
    {
        if (a is null || b is null) return null;
        try { return checked(a.Value + b.Value); }
        catch (OverflowException) { return null; }
    }
    private bool ValidInterval(long? from, long? to) => from is null && to is null ||
        from is { } a && to is { } b && a >= attachedAtNs &&
        LiveSummarySenderAudioAggregator.Elapsed(a, b, out _);
    private static int? Integer(int? value) { if (value < 0) throw new ArgumentOutOfRangeException(nameof(value)); return value; }
    private static void Flag(Dictionary<string, object?> d, string name, bool value) { if (value) d[name] = true; }
    private static string Name<T>(T value) where T : struct, Enum
    {
        if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
    }
}
