#if DEBUG
using System.Runtime.CompilerServices;

namespace RedrainCast.Receive.Core;

public enum DebugVideoCutMode { Normal, ReceiveDrop, QueueDrop, DecodeDrop }

public sealed record DebugVideoCutSnapshot(Guid Owner, long Session, uint Generation, long Revision,
    DebugVideoCutMode Requested, string State, bool Covered, long LeaseRemainingMs,
    long ReceivedDrops, long QueueDrops, long DecodedOutputs, long? FirstPtsUs, long? LastPtsUs,
    long? LastProgressMs, long MaximumQueueAgeMs, string Detail)
{
    public int QueuePackets { get; init; }
    public long ObservedAtMs { get; init; }
    public long ValidatedPackets { get; init; }
    public long? FirstInputPtsUs { get; init; }
    public long? LastInputPtsUs { get; init; }
    public long? LastValidatedAtMs { get; init; }
    public long DequeuedPackets { get; init; }
    public long? LastDequeuedAtMs { get; init; }
}

public interface IDebugVideoCutPlayback
{
    void AttachVideoCut(DebugVideoCut control);
    // Must fence decoding/publication/rendering and release pending output before returning.
    void FenceVideoCut();
}

/// <summary>Local-only evidence. No network telemetry or control authority is implied.</summary>
public sealed class DebugVideoCut
{
    private sealed record Receipt(long Revision, long At);
    private readonly object gate = new();
    private readonly ConditionalWeakTable<Packet, Receipt> receipts = new();
    private readonly Func<long> now;
    private readonly Guid owner = Guid.NewGuid();
    private readonly long session;
    private uint generation;
    private long revision, expires, received, queued, decoded, maximumAge;
    private long? firstPts, lastPts, progress;
    private long validatedPackets, dequeuedPackets;
    private long? firstInputPts, lastInputPts, validatedAt, dequeuedAt;
    private DebugVideoCutMode mode;
    private string state = "Unconfirmed", detail = "Waiting for real video recovery completion.";
    private bool covered;

    public DebugVideoCut(long session, Func<long> milliseconds)
    { this.session = session; now = milliseconds; }

    public DebugVideoCutSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                ExpireIfNeeded();
                return new DebugVideoCutSnapshot(owner, session, generation, revision, mode, state, covered,
                    Math.Max(0, expires - now()), received, queued, decoded, firstPts, lastPts, progress,
                    maximumAge, detail)
                {
                    ObservedAtMs = now(), ValidatedPackets = validatedPackets,
                    FirstInputPtsUs = firstInputPts, LastInputPtsUs = lastInputPts, LastValidatedAtMs = validatedAt,
                    DequeuedPackets = dequeuedPackets, LastDequeuedAtMs = dequeuedAt
                };
            }
        }
    }

    public bool Matches(DebugVideoCutSnapshot expected)
    {
        lock (gate) return expected.Owner == owner && expected.Session == session &&
            expected.Generation == generation && expected.Revision == revision;
    }

    internal void Start(DebugVideoCutMode requested, uint currentGeneration, int leaseMs)
    {
        lock (gate)
        {
            revision++;
            generation = currentGeneration;
            mode = requested;
            state = "Transitioning";
            detail = "Waiting to fence in-flight decode/publication/presentation; no coverage yet.";
            covered = false;
            received = queued = decoded = maximumAge = 0;
            firstPts = lastPts = progress = null;
            validatedPackets = dequeuedPackets = 0;
            firstInputPts = lastInputPts = validatedAt = dequeuedAt = null;
            expires = checked(now() + leaseMs);
        }
    }

    internal void Arm()
    {
        lock (gate)
        {
            if (state != "Transitioning") throw new InvalidOperationException("Diagnostic transition was retired.");
            state = "Armed";
            detail = "Output fenced; waiting for current-transition boundary evidence.";
        }
    }

    internal bool Expired { get { lock (gate) return mode != DebugVideoCutMode.Normal && now() >= expires; } }
    internal bool Cutting { get { lock (gate) return mode != DebugVideoCutMode.Normal; } }

    internal void Restoring(string reason)
    {
        lock (gate)
        {
            if (state is "Stopped" or "Incomplete") return;
            revision++;
            mode = DebugVideoCutMode.Normal;
            state = "Restoring";
            covered = false;
            expires = 0;
            detail = reason + " Waiting for real current-lane decoded/presented recovery proof.";
        }
    }

    internal void Confirm(uint currentGeneration)
    {
        lock (gate)
        {
            if (mode != DebugVideoCutMode.Normal || state == "Stopped") return;
            revision++;
            generation = currentGeneration;
            state = "Normal";
            covered = false;
            detail = "Current-lane real decode, presentation and recovery completion confirmed.";
        }
    }

    internal void Incomplete(string reason, bool stopped = false)
    {
        lock (gate)
        {
            revision++;
            mode = DebugVideoCutMode.Normal;
            state = stopped ? "Stopped" : "Incomplete";
            covered = false;
            expires = 0;
            detail = reason;
        }
    }

    internal bool Receive(Packet packet)
    {
        lock (gate)
        {
            if (mode == DebugVideoCutMode.Normal) return false;
            if (packet.Session != session || packet.Generation != generation || packet.Track != 1)
                throw new InvalidOperationException("Diagnostic evidence does not belong to the current video epoch.");
            receipts.Add(packet, new(revision, now()));
            validatedPackets++;
            firstInputPts ??= packet.PtsUs;
            lastInputPts = packet.PtsUs;
            validatedAt = now();
            if (mode != DebugVideoCutMode.ReceiveDrop) return false;
            received++;
            Progress(packet.PtsUs);
            return true;
        }
    }

    internal bool Dequeue(Packet packet)
    {
        lock (gate)
        {
            if (receipts.TryGetValue(packet, out var receipt) && receipt.Revision == revision)
            {
                maximumAge = Math.Max(maximumAge, now() - receipt.At);
                dequeuedPackets++;
                dequeuedAt = now();
                if (mode == DebugVideoCutMode.QueueDrop) { queued++; Progress(packet.PtsUs); }
            }
            return mode is DebugVideoCutMode.ReceiveDrop or DebugVideoCutMode.QueueDrop;
        }
    }

    public void DecodedAndReleased(Packet packet, IReadOnlyList<long> outputPts)
    {
        lock (gate)
        {
            if (mode != DebugVideoCutMode.DecodeDrop || !receipts.TryGetValue(packet, out var receipt) ||
                receipt.Revision != revision) return;
            decoded += outputPts.Count;
            foreach (var pts in outputPts) Progress(pts);
        }
    }

    private void Progress(long pts)
    {
        ExpireIfNeeded();
        if (state is not ("Armed" or "Covered")) return;
        firstPts ??= pts;
        lastPts = pts;
        progress = now();
        covered = true;
        state = "Covered";
        detail = "Real boundary observed; source progression requires comparing first/last PTS and samples.";
    }

    private void ExpireIfNeeded()
    {
        if (mode == DebugVideoCutMode.Normal || now() < expires) return;
        covered = false;
        state = "Expired";
        detail = "Lease expired; no current coverage. Waiting for video-only restoration admission.";
    }
}
#endif
