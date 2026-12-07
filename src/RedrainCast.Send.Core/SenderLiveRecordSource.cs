using System.Globalization;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

/// <summary>
/// Bounded source for actual sender session observations. Construction emits nothing: a late
/// attachment must not invent startup. This source is not hosted or advertised.
/// </summary>
internal sealed class SenderLiveRecordSource
{
    internal enum Outcome { Ended, Failed }
    internal enum StopReason { Requested, LeaseExpired, SessionEnded, OwnerRevoked, SourceError }
    internal sealed record Snapshot(long Session, string CaptureId, string ClockId,
        bool AdmissionClosed, bool TerminalRecorded, JsonArray Watermarks, IReadOnlyList<byte[]> Records);
    private sealed record Entry(long Sequence, byte[] Payload);

    private const int MaximumRecordBytes = 2048;
    private readonly object gate = new();
    private readonly Queue<Entry> retained = new();
    private readonly Func<long> clock;
    private readonly int maximumRecords;
    private readonly int maximumBytes;
    private readonly long session;
    private readonly string captureId = Guid.NewGuid().ToString("N");
    private readonly string clockId = Guid.NewGuid().ToString("N");
    private long sequence;
    private long lastTime;
    private long evicted;
    private long firstEvicted;
    private long lastEvicted;
    private int retainedBytes;
    private bool closed;
    private bool terminalRecorded;
    private bool clockFailed;
    private bool startedObserved;
    private bool outcomeObserved;

    internal SenderLiveRecordSource(long session, Func<long> monotonicNanoseconds,
        int maximumRecords = 512, int maximumBytes = 512 * 1024)
    {
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        if (maximumRecords is < 1 or > 512) throw new ArgumentOutOfRangeException(nameof(maximumRecords));
        if (maximumBytes is < MaximumRecordBytes or > 512 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        this.session = session;
        clock = monotonicNanoseconds;
        this.maximumRecords = maximumRecords;
        this.maximumBytes = maximumBytes;
    }

    internal bool TryObserveSessionStarted() => TryObserve("started", "none");

    internal bool TryObserveSessionOutcome(Outcome outcome) => outcome switch
    {
        Outcome.Ended => TryObserve("ended", "stopped"),
        Outcome.Failed => TryObserve("failed", "failure"),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    private bool TryObserve(string stage, string reason)
    {
        if (!Monitor.TryEnter(gate))
            return false;
        try
        {
            var isStart = stage == "started";
            if (closed || outcomeObserved || isStart && startedObserved) return false;
            if (!Append("SESSION", JsonData.Object(("stage", stage), ("reason", reason),
                    ("point", "unspecified")))) return false;
            if (isStart) startedObserved = true;
            else outcomeObserved = true;
            return true;
        }
        finally { Monitor.Exit(gate); }
    }

    internal bool Close(StopReason reason)
    {
        var wireReason = reason switch
        {
            StopReason.Requested => "requested",
            StopReason.LeaseExpired => "lease_expired",
            StopReason.SessionEnded => "session_ended",
            StopReason.OwnerRevoked => "owner_revoked",
            StopReason.SourceError => "source_error",
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        lock (gate)
        {
            if (closed) return false;
            closed = true;
            terminalRecorded = Append("diagnostic_stopped", JsonData.Object(("reason", wireReason),
                ("pendingProducers", null), ("tailTruncated", null)));
            return terminalRecorded;
        }
    }

    internal void Discard()
    {
        lock (gate) closed = true;
    }

    // Called with the gate held. No source ticket is consumed when admission fails.
    private bool Append(string kind, JsonObject data)
    {
        if (clockFailed || sequence == long.MaxValue)
            return false;
        long now;
        try { now = clock(); }
        catch (Exception) { clockFailed = true; return false; }
        if (now < 0 || now < lastTime)
        {
            clockFailed = true;
            return false;
        }
        var next = sequence + 1;
        var record = JsonData.Object(("captureId", captureId), ("seq", Decimal(next)),
            ("monoNs", Decimal(now)), ("kind", kind), ("data", data),
            ("role", "sender"), ("session", Decimal(session)));
        var bytes = JsonData.Bytes(record);
        if (bytes.Length > MaximumRecordBytes || bytes.Length > maximumBytes)
            return false;
        while (retained.Count >= maximumRecords || retainedBytes > maximumBytes - bytes.Length)
        {
            var removed = retained.Dequeue();
            retainedBytes -= removed.Payload.Length;
            if (evicted == 0) firstEvicted = removed.Sequence;
            lastEvicted = removed.Sequence;
            evicted++;
        }
        retained.Enqueue(new(next, bytes));
        retainedBytes += bytes.Length;
        sequence = next;
        lastTime = now;
        return true;
    }

    internal Snapshot CopySnapshot()
    {
        lock (gate)
        {
            var records = retained.Select(entry => entry.Payload.ToArray()).ToArray();
            var oldest = retained.TryPeek(out var first) ? first.Sequence : 0;
            var latest = retained.Count == 0 ? 0 : retained.Last().Sequence;
            JsonArray UnknownAdmission() => new(null, null, null);
            JsonArray EmptyRetention() => new("0", null, null, false);
            var criticalRetention = new JsonArray(Decimal(evicted),
                evicted == 0 ? null : Decimal(firstEvicted), evicted == 0 ? null : Decimal(lastEvicted),
                evicted > 0 && lastEvicted - firstEvicted == evicted - 1);
            // This source cannot yet distinguish all source-side admission losses.
            var admissions = new JsonArray(UnknownAdmission(), UnknownAdmission(), UnknownAdmission(),
                UnknownAdmission(), UnknownAdmission());
            var retention = new JsonArray(EmptyRetention(), criticalRetention, EmptyRetention());
            var watermarks = new JsonArray("live1", Decimal(sequence), Decimal(oldest), Decimal(latest),
                null, admissions, retention);
            return new(session, captureId, clockId, closed, terminalRecorded, watermarks, records);
        }
    }

    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);
}
