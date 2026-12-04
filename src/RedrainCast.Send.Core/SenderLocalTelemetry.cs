using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public enum SenderPressureReason { Pressure = 3, ProofCapacity = 7, Capacity = 11, WindowGap = 12 }
public enum SenderFailureOrigin { Startup = 0, Capture = 1, ReceiverRead = 2, ReceiverWrite = 3, Watchdog = 4, Cleanup = 5 }

// The receiver-only causal vocabulary is never emitted by a sender. These are sender observations.
public sealed class SenderLocalTelemetry
{
    private readonly ReceiverTelemetryIntake intake;
    private readonly LiveTelemetryRegistry.Session? live;
    private bool receiverNegotiated;
    private readonly TelemetryReportWorker? reports;
    private readonly TelemetryRow configuration;
    private abstract class Checkpoint(long updates)
    {
        public long Updates { get; } = updates;
        public abstract TelemetryRow Materialize();
    }

    private sealed class RowCheckpoint(TelemetryRow row, long updates) : Checkpoint(updates)
    {
        public override TelemetryRow Materialize() => row;
    }

    private sealed class ScalarCheckpoint(int kind, int stage, int track, int generation, long atNs, long value,
        long detail0, long detail1, long detail2, long detail3, long detail4, long updates) : Checkpoint(updates)
    {
        public int Generation { get; } = generation;
        public long Operation { get; } = detail4;
        public override TelemetryRow Materialize() =>
            new(kind, stage, track, Generation, atNs, value, [detail0, detail1, detail2, detail3, Operation]);
    }
    private sealed record FailureEvidence(TelemetryRow Row, TelemetryLocalFailure Cause, Exception Error);
    private readonly Checkpoint?[] current = new Checkpoint?[12];
    private readonly long[] publishedUpdates = new long[12];
    private readonly Channel<TelemetryRow> events = Channel.CreateBounded<TelemetryRow>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource stop = new();
    private readonly object intakeGate = new();
    private readonly Task worker;
    private readonly long startedAt = NowNs();
    private FailureEvidence? firstFailure;
    private TelemetryRow? firstPressure, outcome;
    private TelemetryRow[]? frozen;
    private int phase = 5;
    private long sequence, pressureCount, admittedPressureCount, dropped, coalesced, lastPublicationNs;
    private bool receiverTerminal, controlLost, sealedLocal;
    public bool ReceiverNegotiated => Volatile.Read(ref receiverNegotiated);
    internal bool ReceiverTelemetrySelected { get; private set; }

    public SenderLocalTelemetry(ReceiverTelemetryIntake intake, CaptureSettings settings, bool receiverNegotiated = false,
        TelemetryReportWorker? reports = null, LiveTelemetryRegistry.Session? live = null)
    {
        ArgumentNullException.ThrowIfNull(intake);
        ArgumentNullException.ThrowIfNull(settings);
        this.intake = intake;
        this.live = live;
        this.receiverNegotiated = receiverNegotiated;
        if (receiverNegotiated) live?.ReceiverNegotiated();
        this.reports = reports;
        configuration = new(1, 2, 0, 0, startedAt, 0,
            [settings.EnableVideo ? Codec(settings.VideoCodec) : -1, settings.EnableAudio ? 4 : -1,
                settings.MaxFps, settings.VideoBitrate, -1]);
        worker = Task.Run(async () =>
        {
            try
            {
                Publish(final: false);
                while (true)
                {
                    await Task.Delay(SessionTelemetryV2.IntervalMs, stop.Token);
                    Publish(final: false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
    }

    public void State(string value)
    {
        var next = value switch
        {
            "Connecting" => 3, "Negotiating" => 4,
            "Preparing capture" or "Initializing capture" => 5, "Streaming" => 6, _ => -1
        };
        if (next >= 0) Volatile.Write(ref phase, next);
    }

    public void EnableReceiverTelemetry()
    {
        lock (intakeGate)
        {
            if (sealedLocal || receiverNegotiated || controlLost)
                throw new InvalidOperationException("Receiver telemetry negotiation is no longer available.");
            intake.EnableReceiverTelemetry();
            Volatile.Write(ref receiverNegotiated, true);
            live?.ReceiverNegotiated();
        }
    }

    internal void SelectReceiverTelemetry()
    {
        lock (intakeGate)
        {
            if (sealedLocal || receiverNegotiated || controlLost || ReceiverTelemetrySelected)
                throw new InvalidOperationException("Receiver telemetry selection is no longer available.");
            ReceiverTelemetrySelected = true;
        }
    }

    public void SourceObserved(uint track, uint generation, long ptsUs, int bytes) =>
        SampleScalars(Index(track), track == 1 ? 7 : 3, 12, track, generation, ptsUs, bytes, -1, 0, 1, 0);

    public void QueueChanged(uint track, uint generation, int count, long bytes, long spanUs) =>
        SampleScalars(2 + Index(track), 9, 12, track, generation, spanUs, count, -1, bytes, -1, -1);

    public void WriteObserved(uint track, uint generation, long ptsUs, int bytes, long operation, bool completed)
    {
        var slot = 4 + Index(track);
        if (generation > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(generation));
        var atNs = NowNs();
        while (true)
        {
            var previous = Volatile.Read(ref current[slot]);
            if (completed && (previous is not ScalarCheckpoint writing || writing.Generation != (int)generation ||
                writing.Operation != operation)) return;
            var next = new ScalarCheckpoint(8, completed ? 4 : 3, (int)track, (int)generation, atNs,
                ptsUs, bytes, -1, 0, 2, operation, checked((previous?.Updates ?? 0) + 1));
            if (ReferenceEquals(Interlocked.CompareExchange(ref current[slot], next, previous), previous)) return;
        }
    }

    public void RecoveryObserved(uint track, uint generation, int stage, long ptsUs)
    {
        if (stage is not (4 or 9 or 10 or 13)) throw new ArgumentOutOfRangeException(nameof(stage));
        var row = Row(2, stage, track, generation, ptsUs, [0, -1, 0, 9, 0]);
        Sample(6 + Index(track), row);
        Event(row);
    }

    public void Pressure(uint track, uint generation, long ptsUs, long bytes, long cutoffUs, SenderPressureReason reason)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        var row = Row(2, 8, track, generation, ptsUs, [bytes, cutoffUs, (int)reason, 8, 0]);
        if (Interlocked.CompareExchange(ref firstPressure, row, null) is null)
            FreezeContext();
        Interlocked.Increment(ref pressureCount);
        Event(row);
    }

    public void RecordFailure(Exception error, bool cleanup = false, string? code = null,
        SenderFailureOrigin? observedOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (observedOrigin is { } requested && !Enum.IsDefined(requested))
            throw new ArgumentOutOfRangeException(nameof(observedOrigin));
        var evidence = ClassifyFailure(error, cleanup, code, observedOrigin);
        if (cleanup) Sample(11, evidence.Row);
        if (Interlocked.CompareExchange(ref firstFailure, evidence, null) is null)
            FreezeContext();
    }

    private FailureEvidence ClassifyFailure(Exception error, bool cleanup, string? code,
        SenderFailureOrigin? observedOrigin)
    {
        var atPhase = cleanup ? 7 : Volatile.Read(ref phase);
        var cause = cleanup ? TelemetryLocalFailure.Cleanup :
            atPhase < 6 ? TelemetryLocalFailure.Startup : TelemetryLocalFailure.Capture;
        var number = cleanup ? 10 : Cause(code);
        var origin = cleanup ? SenderFailureOrigin.Cleanup :
            observedOrigin ?? (atPhase < 6 ? SenderFailureOrigin.Startup : SenderFailureOrigin.Capture);
        Exception? item = error;
        for (var depth = 0; !cleanup && depth < 8 && item is not null; depth++, item = item.InnerException)
        {
            if (item is PeerFatalException) { cause = TelemetryLocalFailure.Receiver; origin = SenderFailureOrigin.ReceiverRead; break; }
            if (item is TimeoutException) { cause = TelemetryLocalFailure.Watchdog; origin = SenderFailureOrigin.Watchdog; number = 8; break; }
            if (code is null && item is ProtocolException) number = 4;
            if (code is null && item is NotSupportedException) number = 3;
        }
        var row = new TelemetryRow(1, 5, 0, 0, NowNs(), number, [atPhase, (int)origin]);
        return new(row, cause, error);
    }

    public void RecordOutcome(Exception? error, string? code = null, bool cleanup = false)
    {
        var evidence = error is null ? null : ClassifyFailure(error, cleanup, code, null).Row;
        if (!cleanup && Volatile.Read(ref firstFailure) is { } first)
        {
            var item = error;
            for (var depth = 0; depth < 8 && item is not null; depth++, item = item.InnerException)
                if (ReferenceEquals(item, first.Error)) { evidence = first.Row; break; }
        }
        var row = new TelemetryRow(1, 16, 0, 0, NowNs(), evidence?.Value ?? 0,
            evidence?.Details ?? [Volatile.Read(ref phase), (int)SenderFailureOrigin.Startup]);
        Volatile.Write(ref outcome, row);
    }

    private void FreezeContext()
    {
        if (Volatile.Read(ref frozen) is not null) return;
        var context = new List<TelemetryRow>(8);
        for (var slot = 0; slot < 8; slot++)
            if (Volatile.Read(ref current[slot]) is { } checkpoint) context.Add(checkpoint.Materialize());
        Interlocked.CompareExchange(ref frozen, context.ToArray(), null);
    }

    public bool AcceptReceiver(Message message)
    {
        if (message.Type == MessageType.Status &&
            StrictJson.String(message.Json(), "state", 80) != "session-telemetry") return false;
        if (message.Type == MessageType.Error && !StrictJson.Boolean(message.Json(), "fatal")) return false;
        if (message.Type is not (MessageType.Status or MessageType.Stop or MessageType.SessionEnd or MessageType.Error))
            return false;
        if (!ReceiverNegotiated)
        {
            if (message.Type == MessageType.Status) throw new FormatException("Unnegotiated receiver telemetry.");
            return false;
        }
        lock (intakeGate)
        {
            if (sealedLocal) throw new InvalidOperationException("Sender telemetry is sealed.");
            var now = NowNs();
            if (message.Type == MessageType.Status)
            {
                intake.AcceptStatus(message, now);
                if (live is not null)
                    live.PublishReceiver(long.Parse(message.Json().GetProperty("seq").GetString()!,
                        System.Globalization.CultureInfo.InvariantCulture), now, message.Payload);
            }
            else { intake.AcceptTerminal(message, now); receiverTerminal = true; }
            DrainSnapshots(now);
        }
        return true;
    }

    public void ReceiverControlLost()
    {
        lock (intakeGate)
        {
            if (receiverTerminal || controlLost || sealedLocal) return;
            controlLost = true;
            if (!receiverNegotiated) return;
            intake.MarkControlLost(NowNs());
            DrainSnapshots(NowNs());
        }
    }

    public async Task FinishAsync(bool? cleanupSucceeded)
    {
        try
        {
            stop.Cancel();
            await worker;
            Publish(final: true);
            lock (intakeGate)
            {
                var fields = JsonData.Object(("finalSeq", sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (cleanupSucceeded is { } cleanup) fields["cleanupSucceeded"] = cleanup;
                using var terminal = JsonDocument.Parse(JsonData.Bytes(fields));
                intake.AcceptSenderTerminal(terminal.RootElement, NowNs());
                sealedLocal = true;
                if (reports is not null)
                {
                    var now = NowNs();
                    DrainSnapshots(now);
                    if (intake.FinishSnapshot(now) is { } snapshot)
                        reports.PersistInBackground(snapshot);
                }
            }
        }
        finally { stop.Dispose(); }
    }

    private void Publish(bool final)
    {
        if (!final && sequence > 0 && NowNs() - lastPublicationNs < SessionTelemetryV2.IntervalMs * 1_000_000L) return;
        var failure = Volatile.Read(ref firstFailure);
        var anchor = failure?.Row;
        var pressure = Volatile.Read(ref firstPressure);
        var rows = new List<TelemetryRow> { configuration };
        for (var slot = 0; slot < current.Length; slot++)
        {
            if (Volatile.Read(ref current[slot]) is not { } checkpoint) continue;
            coalesced += Math.Max(0, checkpoint.Updates - publishedUpdates[slot] - 1);
            publishedUpdates[slot] = checkpoint.Updates;
            rows.Add(checkpoint.Materialize());
        }
        if (final)
            rows.Add(Volatile.Read(ref outcome) ?? new(1, 16, 0, 0, NowNs(), anchor?.Value ?? 0,
                anchor?.Details ?? [Volatile.Read(ref phase), 0]));
        // Our fixed layouts are <=256 bytes each; 24 rows plus anchors/header fit an 8192-byte batch.
        var publishedEvents = new List<TelemetryRow>();
        if (Volatile.Read(ref frozen) is { } context) publishedEvents.AddRange(context);
        if (sequence == 0) publishedEvents.Add(new(1, 0, 0, 0, startedAt, 0, []));
        while (rows.Count + publishedEvents.Count < 24 && events.Reader.TryRead(out var row))
            publishedEvents.Add(row);
        lock (intakeGate)
        {
            var now = NowNs();
            var totalPressure = Interlocked.Read(ref pressureCount);
            if (totalPressure > admittedPressureCount)
            {
                intake.MarkLocalPressure(now, totalPressure - admittedPressureCount);
                admittedPressureCount = totalPressure;
            }
            var localFailure = failure?.Cause ?? TelemetryLocalFailure.None;
            if (localFailure != TelemetryLocalFailure.None) intake.MarkLocalFailure(localFailure, now);
            var payload = SessionTelemetryV2.Serialize(new(++sequence, now, final, rows, publishedEvents,
                pressure, anchor, Interlocked.Read(ref dropped), Interlocked.Read(ref coalesced),
                final ? events.Reader.Count : 0, 0),
                TelemetryEndpoint.Sender, negotiated: true);
            intake.AcceptSenderStatus(payload, now);
            live?.PublishSender(sequence, now, payload);
            DrainSnapshots(now);
            lastPublicationNs = now;
        }
    }

    private void DrainSnapshots(long nowNs)
    {
        if (reports is null) return;
        while (intake.TakePendingSnapshot(nowNs) is { } snapshot)
            reports.PersistInBackground(snapshot);
    }

    private void Sample(int slot, TelemetryRow row)
    {
        while (true)
        {
            var previous = Volatile.Read(ref current[slot]);
            var next = new RowCheckpoint(row, checked((previous?.Updates ?? 0) + 1));
            if (ReferenceEquals(Interlocked.CompareExchange(ref current[slot], next, previous), previous)) return;
        }
    }

    private void SampleScalars(int slot, int kind, int stage, uint track, uint generation, long value,
        long detail0, long detail1, long detail2, long detail3, long detail4)
    {
        if (generation > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(generation));
        var atNs = NowNs();
        while (true)
        {
            var previous = Volatile.Read(ref current[slot]);
            var next = new ScalarCheckpoint(kind, stage, (int)track, (int)generation, atNs, value,
                detail0, detail1, detail2, detail3, detail4, checked((previous?.Updates ?? 0) + 1));
            if (ReferenceEquals(Interlocked.CompareExchange(ref current[slot], next, previous), previous)) return;
        }
    }

    private void Event(TelemetryRow row)
    {
        if (!events.Writer.TryWrite(row)) Interlocked.Increment(ref dropped);
    }

    private static int Index(uint track) => track is 1 or 2 ? (int)track - 1 : throw new ArgumentOutOfRangeException(nameof(track));
    private static TelemetryRow Row(int kind, int stage, uint track, uint generation, long value, long[] details)
    {
        _ = Index(track);
        if (generation > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(generation));
        return new(kind, stage, (int)track, (int)generation, NowNs(), value, details);
    }
    private static long Codec(string codec) => codec switch { "h264" => 1, "h265" => 2, "av1" => 3, _ => 0 };
    private static int Cause(string? code) => code switch
    {
        "VERSION" => 1, "BUSY" => 2, "UNSUPPORTED_CONFIG" => 3, "PROTOCOL" => 4, "CAPTURE_FAILED" => 5,
        "AUDIO_FAILED" => 6, "DECODER_FAILED" => 7, "TIMEOUT" => 8, "CONGESTION" => 9, "INTERNAL" => 10, _ => 0
    };
    private static long NowNs() => checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency));
}
