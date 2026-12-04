using System.Diagnostics;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

/// <summary>
/// Bounded, in-memory receiver metadata. Producers never encode JSON or inspect playback.
/// </summary>
internal sealed class ReceiverTelemetryCollector : IReceiverMediaTelemetrySink
{
    private sealed record Entry(TelemetryRow Row, int Bytes);
    private sealed record FrozenCausal(int Generation, uint Track, long AtNs, Entry?[] Checkpoints, Entry? FirstGate);
    private readonly Entry?[] current = new Entry?[48];
    private readonly Entry?[] operations = new Entry?[16];
    private readonly Entry?[] ingress = new Entry?[128];
    private readonly Queue<Entry> pending = new(64);
    private readonly object consumer = new();
    private readonly Entry?[] checkpoints = new Entry?[8];
    private readonly Entry?[] transitions = new Entry?[6];
    private readonly ReceiverTelemetryQueueMutation?[] queues = new ReceiverTelemetryQueueMutation?[2];
    private Entry? firstGate;
    private Entry? firstRejection;
    private FrozenCausal? frozen;
    private long laterSequence;
    private long laterOmitted;
    private readonly Action<uint, uint, long, ReceiverTelemetryRetirementResource>? retirementFailure;
    private Entry? firstPressure;
    private Entry? firstFailure;
    private long nextEvent;
    private long dropped;
    private long coalesced;
    private long omitted;
    private long unsent;
    private long sequence;
    private int stateOffset;
    // The sign bit closes admission atomically with the count; sealing cannot race a late increment.
    private int producers;
    private int sealedState;
    private readonly TaskCompletionSource quiesced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<long> clock;

    public ReceiverTelemetryCollector(Func<long>? clock = null,
        Action<uint, uint, long, ReceiverTelemetryRetirementResource>? retirementFailure = null)
    {
        this.clock = clock ?? NowNs;
        this.retirementFailure = retirementFailure;
    }

    public static long NowNs() => (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));
    public int ActiveProducers => Volatile.Read(ref producers) & int.MaxValue;

    public bool State(int slot, TelemetryRow row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, current.Length);
        var entry = Copy(row);
        if (row.Kind == 11) throw new ArgumentException("Causal checkpoints belong in the causal event bundle.", nameof(row));
        return Produce(() =>
        {
            if (Interlocked.Exchange(ref current[slot], entry) is not null) Increment(ref coalesced);
        });
    }

    public bool Operation(int slot, TelemetryRow row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, operations.Length);
        var entry = Copy(row);
        if (row.Kind is < 1 or > 8 || row.Details.Count != 5 || row.Details[4] <= 0 ||
            row.Stage is not (1 or 3 or 4 or 5))
            throw new ArgumentException("Operation requires BEGIN or completion with a positive operation ID.", nameof(row));
        return Produce(() =>
        {
            while (true)
            {
                var previous = Volatile.Read(ref operations[slot]);
                if (row.Stage == 3)
                {
                    if (previous is not null && previous.Row.Details[4] >= row.Details[4]) return;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref operations[slot], entry, previous), previous)) return;
                }
                else
                {
                    if (previous is null || previous.Row.Generation != row.Generation ||
                        previous.Row.Details[4] != row.Details[4]) return;
                    if (ReferenceEquals(Interlocked.CompareExchange(ref operations[slot], null, previous), previous)) return;
                }
            }
        });
    }

    public bool Event(TelemetryRow row, bool pressure = false, bool failure = false)
    {
        var entry = Copy(row);
        if (pressure || failure)
        {
            if (pressure) ValidateAnchor(entry.Row, true);
            if (failure) ValidateAnchor(entry.Row, false);
        }
        return Produce(() =>
        {
            if (pressure || failure) FreezeCore(row.Generation, (uint)row.Track, row.AtNs);
            if (pressure) Interlocked.CompareExchange(ref firstPressure, entry, null);
            if (failure) Interlocked.CompareExchange(ref firstFailure, entry, null);
            var slot = (int)((ulong)Interlocked.Increment(ref nextEvent) % (uint)ingress.Length);
            if (Interlocked.CompareExchange(ref ingress[slot], entry, null) is not null) Increment(ref dropped);
        });
    }

    public void PublicationUnsent() => Increment(ref unsent);
    public void MetadataOmitted() => Increment(ref omitted);

    public bool Checkpoint(ReceiverTelemetryCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var entry = Copy(checkpoint.Row);
        return Produce(() => RecordCheckpoint(entry));
    }

    public bool FreezeCausal(uint generation, uint triggerTrack, long atNs)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(generation, (uint)int.MaxValue);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(triggerTrack, 2u);
        ArgumentOutOfRangeException.ThrowIfNegative(atNs);
        return Produce(() => FreezeCore((int)generation, triggerTrack, atNs));
    }

    private void FreezeCore(int generation, uint track, long atNs)
    {
        if (Volatile.Read(ref frozen) is not null) return;
        var snapshot = new Entry?[checkpoints.Length];
        for (var index = 0; index < snapshot.Length; index++)
            snapshot[index] = Volatile.Read(ref checkpoints[index]);
        Interlocked.CompareExchange(ref frozen, new(generation, track, atNs, snapshot,
            Volatile.Read(ref firstGate)), null);
    }

    private void RecordCheckpoint(Entry entry)
    {
        var row = entry.Row;
        while (true)
        {
            var previous = Volatile.Read(ref checkpoints[row.Stage]);
            if (previous is not null && (previous.Row.Generation > row.Generation ||
                previous.Row.Generation == row.Generation && previous.Row.AtNs > row.AtNs))
            {
                if (row.Stage is 5 or 6 && Volatile.Read(ref frozen) is not null)
                {
                    Increment(ref laterSequence);
                    Increment(ref laterOmitted);
                }
                return;
            }
            if (ReferenceEquals(Interlocked.CompareExchange(ref checkpoints[row.Stage], entry, previous), previous)) break;
        }
        if (row.Stage == 6)
        {
            while (true)
            {
                var previous = Volatile.Read(ref firstGate);
                if (previous is not null && previous.Row.Generation >= row.Generation) break;
                var gateEntry = Copy(row with { Value = 4 });
                if (ReferenceEquals(Interlocked.CompareExchange(ref firstGate, gateEntry, previous), previous)) break;
            }
        }
        if (row.Stage is not (5 or 6) || Volatile.Read(ref frozen) is null) return;
        Increment(ref laterSequence);
        var transition = Copy(row with { Value = 2 });
        var slot = row.Stage == 5 ? 0 : 2;
        Interlocked.CompareExchange(ref transitions[slot], transition, null);
        if (row.Stage == 5)
        {
            if (row.Details[0] == (long)ReceiverTelemetryMappingReason.Detach)
                Interlocked.CompareExchange(ref transitions[4], transition, null);
            if (row.Details[0] == (long)ReceiverTelemetryMappingReason.Prepare)
                Interlocked.CompareExchange(ref transitions[5], transition, null);
        }
        while (true)
        {
            var previous = Volatile.Read(ref transitions[slot + 1]);
            if (previous is not null && previous.Row.AtNs > row.AtNs)
            {
                Increment(ref laterOmitted);
                return;
            }
            if (!ReferenceEquals(Interlocked.CompareExchange(ref transitions[slot + 1], transition, previous), previous)) continue;
            if (previous is not null && !ReferenceEquals(previous, Volatile.Read(ref transitions[slot])) &&
                !ReferenceEquals(previous, Volatile.Read(ref transitions[4])) &&
                !ReferenceEquals(previous, Volatile.Read(ref transitions[5])))
                Increment(ref laterOmitted);
            return;
        }
    }

    public bool QueueMutation(ReceiverTelemetryQueueMutation mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (mutation.Track is not (1 or 2) || mutation.Generation > int.MaxValue || mutation.Revision <= 0 ||
            mutation.AtNs < 0 || mutation.WaitingPackets < 0 || mutation.WaitingBytes < 0 ||
            mutation.OwnedPackets < 0 || mutation.OwnedBytes < 0 || mutation.MaximumPackets <= 0 ||
            mutation.MaximumBytes <= 0 || mutation.MaximumSpanUs <= 0 ||
            mutation.RetainedDecodedBytes < 0 || mutation.ReservedDecodedBytes < 0 ||
            !Enum.IsDefined(mutation.Change) ||
            (mutation.Change == ReceiverTelemetryQueueChange.Rejected) != (mutation.Rejection is not null) ||
            mutation.Rejection is { } limit && !Enum.IsDefined(limit))
            throw new ArgumentException("Invalid receiver queue telemetry.", nameof(mutation));
        return Produce(() =>
        {
            var index = (int)mutation.Track - 1;
            while (true)
            {
                var previous = Volatile.Read(ref queues[index]);
                if (previous is not null && previous.Revision >= mutation.Revision)
                {
                    Increment(ref omitted);
                    break;
                }
                if (ReferenceEquals(Interlocked.CompareExchange(ref queues[index], mutation, previous), previous)) break;
            }
            if (mutation.Rejection is not { } reason) return;
            FreezeCore((int)mutation.Generation, mutation.Track, mutation.AtNs);
            var chargedBytes = checked(mutation.OwnedBytes +
                mutation.RetainedDecodedBytes + mutation.ReservedDecodedBytes);
            var pressure = Copy(new(5, 8, 2, (int)mutation.Generation, mutation.AtNs, mutation.IncomingPtsUs,
                [chargedBytes, mutation.AttemptedSpanUs, 3, 8, 0]));
            if (mutation.Track == 1)
                pressure = Copy(pressure.Row with { Kind = 7, Track = 1 });
            Interlocked.CompareExchange(ref firstPressure, pressure, null);
            if (mutation.Track == 2)
                Interlocked.CompareExchange(ref firstRejection, Copy(new(5, 7, 2, (int)mutation.Generation,
                    mutation.AtNs, mutation.IncomingPtsUs,
                    [mutation.OwnedBytes, mutation.RetainedDecodedBytes,
                        mutation.OwnedPackets, mutation.AttemptedBytes,
                        mutation.AttemptedSpanUs, (long)reason])), null);
        });
    }

    public bool RecoveryOperation(uint track, uint generation, long operationId,
        ReceiverTelemetryRecoveryPoint point, ReceiverTelemetryOperationOutcome outcome, long atNs)
    {
        if (track is not (1 or 2) || generation > int.MaxValue || operationId <= 0 ||
            !Enum.IsDefined(point) || !Enum.IsDefined(outcome))
            throw new ArgumentException("Invalid receiver recovery operation.");
        var stage = outcome switch
        {
            ReceiverTelemetryOperationOutcome.Begin => 3,
            ReceiverTelemetryOperationOutcome.Complete => 4,
            ReceiverTelemetryOperationOutcome.Failed => 5,
            ReceiverTelemetryOperationOutcome.Cancelled => 1,
            _ => throw new InvalidOperationException("Invalid recovery outcome.")
        };
        return Operation((int)track - 1, new(2, stage, (int)track, (int)generation, atNs, 0,
            [0, -1, outcome == ReceiverTelemetryOperationOutcome.Failed ? 9 : 0, (long)point, operationId]));
    }

    public void ResourceRetirementFailed(uint track, uint generation, long atNs,
        ReceiverTelemetryRetirementResource resource = ReceiverTelemetryRetirementResource.Player)
    {
        if (track is not (1 or 2) || generation > int.MaxValue || atNs < 0 || !Enum.IsDefined(resource))
            throw new ArgumentException("Invalid receiver retirement failure.");
        // Ownership fencing is independent of producer quiescence and publication availability.
        retirementFailure?.Invoke(track, generation, atNs, resource);
        Event(new(1, 5, 0, 0, atNs, 10, [4]), failure: true);
        Event(new(10, 9, (int)track, (int)generation, atNs, 0, [(long)resource, -1]));
    }

    public void BuildIdentity(string versionName)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(versionName);
        if (bytes.Length is < 1 or > 112 || versionName.Any(char.IsControl))
            throw new ArgumentException("Build identity requires 1..112 UTF-8 bytes without controls.", nameof(versionName));
        var details = new List<long>(18) { -1, bytes.Length };
        for (var offset = 0; offset < bytes.Length; offset += 7)
        {
            long packed = 0;
            for (var index = offset; index < Math.Min(offset + 7, bytes.Length); index++)
                packed = (packed << 8) | bytes[index];
            details.Add(packed);
        }
        State(45, new(1, 12, 0, 0, clock(), -20261126, details));
        Checkpoint(ReceiverTelemetryCheckpoint.Build(0, clock(), -1));
    }
    public Task Quiesce()
    {
        int previous;
        do { previous = Volatile.Read(ref producers); }
        while (previous >= 0 && Interlocked.CompareExchange(ref producers, previous | int.MinValue, previous) != previous);
        Interlocked.CompareExchange(ref sealedState, 1, 0);
        if (ActiveProducers == 0) quiesced.TrySetResult();
        return quiesced.Task;
    }

    public byte[] Publish(bool final = false)
    {
        lock (consumer)
        {
            if (Volatile.Read(ref sealedState) == 2)
                throw new InvalidOperationException("Receiver telemetry is already final.");
            if (final && (Volatile.Read(ref sealedState) != 1 || ActiveProducers != 0))
                throw new InvalidOperationException("Final telemetry requires quiesced producers.");
            for (var index = 0; index < ingress.Length; index++)
            {
                var entry = Interlocked.Exchange(ref ingress[index], null);
                if (entry is null) continue;
                if (pending.Count < 64) pending.Enqueue(entry);
                else Increment(ref dropped);
            }
            var pressure = Volatile.Read(ref firstPressure)?.Row;
            var failure = Volatile.Read(ref firstFailure)?.Row;
            if (sequence == long.MaxValue) throw new InvalidOperationException("Telemetry sequence exhausted.");
            var batch = new TelemetryBatch(++sequence, clock(), final, [], [], pressure, failure,
                Volatile.Read(ref dropped), Volatile.Read(ref coalesced), omitted, Volatile.Read(ref unsent));
            // Reserve maximum decimal-counter growth, then encode each candidate just once.
            var used = SessionTelemetryV2.Serialize(batch, TelemetryEndpoint.Receiver, true).Length + 80;
            var states = new List<TelemetryRow>(64);
            var events = new List<TelemetryRow>(64);
            foreach (var entry in CausalEntries())
            {
                var added = entry.Bytes + (events.Count == 0 ? 0 : 1);
                if (used + added > SessionTelemetryV2.MaximumBatchBytes)
                {
                    Increment(ref omitted);
                    continue;
                }
                events.Add(entry.Row);
                used += added;
            }
            var stateBudget = Math.Min(4096, SessionTelemetryV2.MaximumBatchBytes - used);
            var stateBytes = 0;
            void AddState(Entry? entry)
            {
                if (entry is null) return;
                var added = entry.Bytes + (states.Count == 0 ? 0 : 1);
                if (states.Count >= 64 || added + stateBytes > stateBudget ||
                    used + added > SessionTelemetryV2.MaximumBatchBytes)
                {
                    Increment(ref omitted);
                    return;
                }
                states.Add(entry.Row);
                stateBytes += added;
                used += added;
            }
            AddState(Volatile.Read(ref firstRejection));
            AddState(Volatile.Read(ref current[45]));
            for (var index = 0; index < operations.Length; index++)
                AddState(Volatile.Read(ref operations[index]));
            var queueRows = new Entry?[4];
            for (var index = 0; index < queues.Length; index++)
            {
                if (Volatile.Read(ref queues[index]) is not { } snapshot) continue;
                var packets = (long)snapshot.OwnedPackets;
                var bytes = snapshot.OwnedBytes;
                var span = snapshot.WaitingPackets == 0 ? 0 : snapshot.WaitingMaximumPtsUs - snapshot.WaitingMinimumPtsUs;
                queueRows[index * 2] = Copy(new(9, 12, (int)snapshot.Track, (int)snapshot.Generation,
                    snapshot.AtNs, span, [packets, snapshot.MaximumPackets, bytes, snapshot.MaximumBytes,
                        snapshot.OldestAtNs < 0 ? -1 : Math.Max(0, snapshot.AtNs - snapshot.OldestAtNs) / 1_000_000]));
                queueRows[index * 2 + 1] = Copy(new(10, 21, (int)snapshot.Track, (int)snapshot.Generation,
                    snapshot.AtNs, 0, [packets, bytes, span, snapshot.OldestAtNs]));
            }
            foreach (var row in queueRows) AddState(row);
            for (var index = 0; index < current.Length; index++)
            {
                var slot = (stateOffset + index) % current.Length;
                if (slot == 45 || slot == 47 && Volatile.Read(ref firstRejection) is not null ||
                    slot is >= 2 and <= 5 && queueRows[slot - 2] is not null) continue;
                AddState(Volatile.Read(ref current[slot]));
            }
            stateOffset = (stateOffset + 1) % current.Length;
            while (events.Count < SessionTelemetryV2.MaximumRows && pending.TryPeek(out var entry))
            {
                var added = entry.Bytes + (events.Count == 0 ? 0 : 1);
                if (used + added > SessionTelemetryV2.MaximumBatchBytes) break;
                events.Add(pending.Dequeue().Row);
                used += added;
            }
            if (final)
            {
                Add(ref omitted, pending.Count);
                pending.Clear();
            }
            var payload = SessionTelemetryV2.Serialize(batch with
            {
                Current = states, Events = events, Omitted = Volatile.Read(ref omitted)
            }, TelemetryEndpoint.Receiver, true);
            if (final) Volatile.Write(ref sealedState, 2);
            return payload;
        }
    }

    private IEnumerable<Entry> CausalEntries()
    {
        var captured = Volatile.Read(ref frozen);
        var rows = captured?.Checkpoints ?? checkpoints;
        long mask = 0;
        for (var index = 0; index < rows.Length; index++)
        {
            var entry = captured is null ? Volatile.Read(ref rows[index]) : rows[index];
            if (entry is null) continue;
            mask |= 1L << entry.Row.Stage;
            yield return entry with { Row = entry.Row with { Value = captured is null ? 0 : 1 } };
        }
        var gate = captured is null ? Volatile.Read(ref firstGate) : captured.FirstGate;
        if (gate is not null) { mask |= 1L << 6; yield return gate; }
        if (mask == 0 && captured is null) yield break;
        yield return Copy(new(11, 8, 2, captured?.Generation ?? 0, captured?.AtNs ?? 0, 3,
            [1, mask, Volatile.Read(ref laterOmitted), Volatile.Read(ref laterSequence),
                captured is null ? -1 : (long)captured.Track]));
        var seen = new HashSet<Entry>(ReferenceEqualityComparer.Instance);
        foreach (var index in new[] { 4, 5, 0, 1, 2, 3 })
        {
            var entry = Volatile.Read(ref transitions[index]);
            if (entry is not null && seen.Add(entry)) yield return entry;
        }
    }

    private bool Produce(Action action)
    {
        int previous;
        do
        {
            previous = Volatile.Read(ref producers);
            if (previous < 0) return false;
            if (previous == int.MaxValue) throw new InvalidOperationException("Telemetry producer count exhausted.");
        }
        while (Interlocked.CompareExchange(ref producers, previous + 1, previous) != previous);
        try
        {
            action();
            return true;
        }
        finally
        {
            if (Interlocked.Decrement(ref producers) == int.MinValue)
                quiesced.TrySetResult();
        }
    }

    private static Entry Copy(TelemetryRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(row.Details);
        var stages = row.Kind switch { 0 => 16, >= 1 and <= 9 => 17, 10 => 32, 11 => 9, _ => 0 };
        if (row.Stage < 0 || row.Stage >= stages || row.Track is < 0 or > 2 ||
            row.Generation < 0 || row.AtNs < 0 || row.Details.Count > 20)
            throw new ArgumentException("Invalid receiver telemetry row.", nameof(row));
        var details = row.Details.ToArray();
        if (row.Kind == 11)
        {
            int[] counts = [3, 17, 18, 20, 15, 20, 13, 7, 5];
            if (row.Track != 2 || row.Value is < 0 or > 4 ||
                row.Value == 4 && row.Stage != 6 || row.Value == 2 && row.Stage is not (5 or 6) ||
                (row.Value == 3) != (row.Stage == 8) || details.Length != counts[row.Stage] ||
                row.Stage == 0 && details[2] != 1 || row.Stage == 8 && details[0] != 1)
                throw new ArgumentException("Invalid causal telemetry layout.", nameof(row));
        }
        // All row characters are ASCII numbers, commas, brackets and decimal-string quotes.
        var bytes = 14 + Digits(row.Kind) + Digits(row.Stage) + Digits(row.Track) +
            Digits(row.Generation) + Digits(row.AtNs) + Digits(row.Value) +
            details.Sum(value => Digits(value) + 3) - (details.Length == 0 ? 0 : 1);
        if (bytes > SessionTelemetryV2.MaximumRowBytes)
            throw new ArgumentException("Receiver telemetry row exceeds 512 bytes.", nameof(row));
        return new(row with { Details = Array.AsReadOnly(details) }, bytes);
    }

    private static int Digits(long value)
    {
        var digits = value < 0 ? 2 : 1;
        while (value is <= -10 or >= 10)
        {
            value /= 10;
            digits++;
        }
        return digits;
    }

    private static void ValidateAnchor(TelemetryRow row, bool pressure)
    {
        var details = row.Details;
        var generic = row.Kind is >= 1 and <= 8 && row.Kind != 3 &&
            (row.Kind is not (4 or 5 or 6) || row.Track == 2) &&
            (row.Kind != 7 || row.Track == 1) && details.Count == 5 &&
            details[2] is >= 0 and < 14 && details[3] is >= 0 and < 13;
        var structured = pressure
            ? row.Kind == 2 && row.Track is 1 or 2 && details.Count == 9 && details[0] is >= 0 and < 3
            : row.Kind switch
            {
                1 => row.Value is >= 0 and < 11 && details.Count == 1 && details[0] is >= 0 and < 6,
                2 => row.Track is 1 or 2 && details.Count == 12,
                _ => false
            };
        if (row.Stage != (pressure ? 8 : 5) || !(structured || generic && (pressure || row.Kind is 1 or 2)))
            throw new ArgumentException("Invalid receiver telemetry anchor.", nameof(row));
    }

    public bool SessionFailure(string code)
    {
        var cause = code switch
        {
            "VERSION" => 1, "BUSY" => 2, "UNSUPPORTED_CONFIG" => 3, "PROTOCOL" => 4,
            "CAPTURE_FAILED" => 5, "AUDIO_FAILED" => 6, "DECODER_FAILED" => 7,
            "TIMEOUT" => 8, "CONGESTION" => 9, "INTERNAL" => 10,
            _ => 0
        };
        // SESSION / FAILED, with the SESSION failure origin (2), not arbitrary error text.
        return Event(new(1, 5, 0, 0, clock(), cause, [2]), failure: true);
    }

    private static void Add(ref long value, long added)
    {
        long previous;
        do { previous = Volatile.Read(ref value); }
        while (previous != long.MaxValue && Interlocked.CompareExchange(ref value,
            previous > long.MaxValue - added ? long.MaxValue : previous + added, previous) != previous);
    }
    private static void Increment(ref long value)
    {
        long previous;
        do { previous = Volatile.Read(ref value); }
        while (previous != long.MaxValue && Interlocked.CompareExchange(ref value, previous + 1, previous) != previous);
    }
}
