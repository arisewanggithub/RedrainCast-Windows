using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

public sealed class ReceiveQueue : IDisposable, IReceiverTelemetryPlayback
{
    public const int MaximumBytes = 64 * 1024 * 1024;
    public const int AudioTrackBytes = 1024 * 1024;
    public const int MaximumIndependentBytes = MaximumBytes + AudioTrackBytes;
    public const int MaximumEntries = 512;
    public const int MaximumAudioEntries = 512;
    public const long MaximumSpanUs = 500_000;
    private sealed record Entry(Packet Packet, long AdmittedAt, long Sequence);
    private static readonly IComparer<Entry> PtsOrder = Comparer<Entry>.Create((left, right) =>
    {
        var pts = left.Packet.PtsUs.CompareTo(right.Packet.PtsUs);
        return pts != 0 ? pts : left.Sequence.CompareTo(right.Sequence);
    });
    private readonly object gate = new();
    private readonly object[] trackGates = [new(), new()];
    private object Gate(int index) => independentTrackBudgets ? trackGates[index] : gate;
    private readonly Queue<Entry>[] packets = [new(), new()];
    private readonly Queue<Entry>[] waitingMedia = [new(), new()];
    private readonly SortedSet<Entry>[] waitingByPts = [new(PtsOrder), new(PtsOrder)];
    private readonly Dictionary<Packet, int>[] owners =
        [new(ReferenceEqualityComparer.Instance), new(ReferenceEqualityComparer.Instance)];
    private readonly long[] waitingBytes = new long[2], ownedBytes = new long[2];
    private readonly (int Entries, long Bytes, long SpanUs)[] waitingPeaks = new (int, long, long)[2];
    private readonly long[] entrySequence = new long[2];
    private readonly SemaphoreSlim[] signals = [new(0), new(0)];
    private readonly Packet?[] inFlight = new Packet?[2];
    private readonly HashSet<Packet>[] held = [new(ReferenceEqualityComparer.Instance), new(ReferenceEqualityComparer.Instance)];
    private readonly int[] chargedBytes = new int[2];
    private readonly int[] controlBytes = new int[2], controls = new int[2];
    private readonly int maximumMediaBytes;
    public int MediaByteBudget => maximumMediaBytes;
    private readonly int audioReserveBytes;
    private readonly bool independentTrackBudgets;
    private readonly long[] maximumSpanUs;
    private IReceiverMediaTelemetrySink? telemetry;
    private readonly long[] revisions = new long[2];
    private readonly uint[] generations = new uint[2];
    [ThreadStatic] private static TelemetryDeferral? deferred;
    private sealed class TelemetryDeferral : IDisposable
    {
        internal readonly ReceiveQueue Owner;
        internal readonly TelemetryDeferral? Previous;
        internal readonly List<Action> Observations = [];
        internal TelemetryDeferral(ReceiveQueue owner, TelemetryDeferral? previous)
        {
            Owner = owner;
            Previous = previous;
        }
        public void Dispose()
        {
            deferred = Previous;
            foreach (var observation in Observations) Owner.AfterMediaLocks(observation);
        }
    }
    internal IDisposable DeferTelemetry()
    {
        // Scope synchronous monitor regions only; never carry this across an await.
        var scope = new TelemetryDeferral(this, deferred);
        deferred = scope;
        return scope;
    }
    public void AttachTelemetry(IReceiverMediaTelemetrySink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Volatile.Write(ref telemetry, sink);
    }
    private static long NowNs() => (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000_000 /
        System.Diagnostics.Stopwatch.Frequency);
    private void Publish(ReceiverTelemetryQueueMutation? mutation)
    {
        if (mutation is null) return;
        AfterMediaLocks(() => Volatile.Read(ref telemetry)?.QueueMutation(mutation));
    }
    internal void AfterMediaLocks(Action observation)
    {
        for (var scope = deferred; scope is not null; scope = scope.Previous)
            if (ReferenceEquals(scope.Owner, this)) { scope.Observations.Add(observation); return; }
        observation();
    }
    private ReceiverTelemetryQueueMutation? Mutation(uint track, ReceiverTelemetryQueueChange change,
        Packet? incoming = null, ReceiverTelemetryQueueLimit? rejection = null,
        long? attemptedBytes = null, long? attemptedSpan = null)
    {
        if (Volatile.Read(ref telemetry) is null) return null;
        var index = (int)track - 1;
        var waiting = waitingMedia[index];
        var minimum = waiting.Count == 0 ? -1 : waitingByPts[index].Min!.Packet.PtsUs;
        var maximum = waiting.Count == 0 ? -1 : waitingByPts[index].Max!.Packet.PtsUs;
        var bytes = ownedBytes[index];
        var attemptedMinimum = incoming is null ? -1 : minimum < 0 ? incoming.PtsUs : Math.Min(minimum, incoming.PtsUs);
        var attemptedMaximum = incoming is null ? -1 : maximum < 0 ? incoming.PtsUs : Math.Max(maximum, incoming.PtsUs);
        return new(++revisions[index], change, track, incoming?.Generation ?? generations[index], NowNs(),
            waiting.Count, waitingBytes[index], minimum, maximum,
            waiting.Count == 0 ? -1 : (long)((Int128)waiting.Peek().AdmittedAt * 1_000_000_000 /
                System.Diagnostics.Stopwatch.Frequency), owners[index].Count, bytes,
            index == 1 ? MaximumAudioEntries : MaximumEntries,
            independentTrackBudgets ? index == 1 ? audioReserveBytes : maximumMediaBytes - audioReserveBytes : maximumMediaBytes,
            maximumSpanUs[index], IncomingPtsUs: incoming?.PtsUs ?? -1, IncomingBytes: incoming?.Payload.Length ?? -1,
            AttemptedBytes: attemptedBytes ?? (incoming is null ? -1 : bytes + incoming.Payload.Length),
            AttemptedSpanUs: attemptedSpan ?? (incoming is null ? -1 : attemptedMaximum - attemptedMinimum),
            Rejection: rejection);
    }

    private void RetainOwner(int track, Packet packet)
    {
        if (owners[track].TryGetValue(packet, out var references)) owners[track][packet] = references + 1;
        else
        {
            owners[track].Add(packet, 1);
            ownedBytes[track] += packet.Payload.Length;
        }
    }

    private void ReleaseOwner(int track, Packet packet)
    {
        var references = owners[track][packet];
        if (references > 1) owners[track][packet] = references - 1;
        else
        {
            owners[track].Remove(packet);
            ownedBytes[track] -= packet.Payload.Length;
        }
    }

    private void RemoveWaiting(int track, Entry entry)
    {
        if (!ReferenceEquals(waitingMedia[track].Dequeue(), entry) || !waitingByPts[track].Remove(entry))
            throw new InvalidOperationException("Receiver media queue accounting is inconsistent.");
        waitingBytes[track] -= entry.Packet.Payload.Length;
    }
    private readonly TaskCompletionSource?[] space = new TaskCompletionSource?[2];
    private readonly long[] waitTotalUs = new long[2], waitMaximumUs = new long[2], mediaTaken = new long[2];
    public EncodedQueueStatistics Snapshot(uint track) => Snapshot(track, includeInFlight: true);
    public EncodedQueueStatistics WaitingSnapshot(uint track) => Snapshot(track, includeInFlight: false);
    public WaitingQueueStatistics WaitingStatistics(uint track)
    {
        if (track is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(track));
        var index = (int)track - 1;
        lock (Gate(index))
        {
            var count = waitingMedia[index].Count;
            var (minimum, maximum) = WaitingRange(index, count);
            var peak = waitingPeaks[index];
            return new(count, waitingBytes[index], count == 0 ? 0 : maximum - minimum,
                peak.Entries, peak.Bytes, peak.SpanUs, EntryLimit(index), maximumSpanUs[index],
                independentTrackBudgets ? index == 0 ? maximumMediaBytes - audioReserveBytes : audioReserveBytes : null);
        }
    }

    private (long Minimum, long Maximum) WaitingRange(int index, int count) => count == 0
        ? (long.MaxValue, 0)
        : (waitingByPts[index].Min!.Packet.PtsUs, Math.Max(0, waitingByPts[index].Max!.Packet.PtsUs));

    private EncodedQueueStatistics Snapshot(uint track, bool includeInFlight)
    {
        if (track is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(track));
        lock (Gate((int)track - 1))
        {
            var index = (int)track - 1;
            var count = waitingMedia[index].Count;
            long bytes = waitingBytes[index];
            var (minimum, maximum) = WaitingRange(index, count);
            void Include(Packet? packet)
            {
                if (packet is null || !Wire.IsMedia(packet.Type)) return;
                count++; bytes += packet.Payload.Length;
                minimum = Math.Min(minimum, packet.PtsUs);
                maximum = Math.Max(maximum, packet.PtsUs);
            }
            if (includeInFlight) Include(inFlight[track - 1]);
            if (includeInFlight)
                foreach (var packet in held[track - 1])
                    if (!ReferenceEquals(packet, inFlight[track - 1])) Include(packet);
            return new(count, bytes, count == 0 ? 0 : maximum - minimum);
        }
    }
    public string Diagnostics
    {
        get
        {
            DiagnosticSnapshot video, audio;
            if (independentTrackBudgets)
            {
                video = CaptureDiagnostics(0);
                audio = CaptureDiagnostics(1);
            }
            else
                lock (gate) { video = CaptureDiagnostics(0); audio = CaptureDiagnostics(1); }
            return $"queue videoWaitAvgUs={video.AverageUs}, videoWaitMaxUs={video.MaximumUs}, " +
                $"audioWaitAvgUs={audio.AverageUs}, audioWaitMaxUs={audio.MaximumUs}, " +
                $"mediaBytes={video.Bytes + audio.Bytes}/{maximumMediaBytes}, videoQueued={video.Queued}, audioQueued={audio.Queued}, " +
                $"videoInFlight={video.InFlight?.ToString() ?? "none"}, audioInFlight={audio.InFlight?.ToString() ?? "none"}";
        }
    }
    private readonly record struct DiagnosticSnapshot(long AverageUs, long MaximumUs, int Bytes, int Queued, PacketType? InFlight);
    private DiagnosticSnapshot CaptureDiagnostics(int index)
    {
        lock (Gate(index))
            return new(waitTotalUs[index] / Math.Max(1, mediaTaken[index]), waitMaximumUs[index],
                chargedBytes[index], packets[index].Count, inFlight[index]?.Type);
    }

    private int ChargedBytes(int index) => independentTrackBudgets
        ? chargedBytes[index] : chargedBytes[0] + chargedBytes[1];

    public ReceiveQueue(int maximumMediaBytes = MaximumBytes, int audioReserveBytes = 0,
        bool independentTrackBudgets = false, int videoQueueLimitMs = 250, int audioQueueLimitMs = 250)
    {
        if (maximumMediaBytes <= 0 || maximumMediaBytes > (independentTrackBudgets ? MaximumIndependentBytes : MaximumBytes))
            throw new ArgumentOutOfRangeException(nameof(maximumMediaBytes));
        if (audioReserveBytes < 0 || audioReserveBytes >= maximumMediaBytes)
            throw new ArgumentOutOfRangeException(nameof(audioReserveBytes));
        this.maximumMediaBytes = maximumMediaBytes;
        this.audioReserveBytes = audioReserveBytes;
        if (independentTrackBudgets && audioReserveBytes == 0)
            throw new ArgumentException("Independent budgets require an audio partition.", nameof(audioReserveBytes));
        this.independentTrackBudgets = independentTrackBudgets;
        if (!ReceiverOptionProtocol.IsQueueLimit(videoQueueLimitMs) || !ReceiverOptionProtocol.IsQueueLimit(audioQueueLimitMs))
            throw new ArgumentOutOfRangeException(nameof(videoQueueLimitMs), "Queue limits must be 250, 500, 750, 1000 or 2000 ms.");
        maximumSpanUs = [videoQueueLimitMs * 1000L, audioQueueLimitMs * 1000L];
    }

    public void Add(Packet packet)
    {
        JsonObject.Require(packet.Track is 1 or 2, "Queued packets require an enabled track.");
        ReceiverTelemetryQueueMutation? mutation = null;
        QueueTiming timing = default;
        AdmissionFailure? failure;
        try { lock (Gate((int)packet.Track - 1)) failure = AddLocked(packet, out mutation, out timing); }
        finally { timing.Publish(MediaStage.QueueAdmit); Publish(mutation); }
        if (failure is { } rejected) throw rejected.Exception(this, packet.Track);
    }

    private enum AdmissionLimit { Entries, Bytes, VideoBytes, AudioBytes, Span, Configuration }
    private readonly record struct AdmissionFailure(AdmissionLimit Limit, long Minimum = 0, long Maximum = 0,
        int Bytes = 0, int Entries = 0)
    {
        internal ProtocolException Exception(ReceiveQueue queue, uint track) => new(Limit switch
        {
            AdmissionLimit.Entries => $"Receiver track {track} queue entry limit reached.",
            AdmissionLimit.Bytes => $"Receiver media exceeds its {queue.maximumMediaBytes}-byte queue budget.",
            AdmissionLimit.VideoBytes => "Receiver video exceeds its queue budget reserved for audio.",
            AdmissionLimit.AudioBytes => "Receiver audio exceeds its independent queue byte budget.",
            AdmissionLimit.Span => $"Receiver track {track} queue exceeds {queue.maximumSpanUs[track - 1] / 1000} ms: min={Minimum}, max={Maximum}, bytes={Bytes}, entries={Entries}.",
            _ => "Receiver configuration queue limit reached."
        }, "CONGESTION");
        internal ReceiverTelemetryQueueLimit TelemetryLimit => Limit switch
        {
            AdmissionLimit.Entries => ReceiverTelemetryQueueLimit.Entries,
            AdmissionLimit.Span => ReceiverTelemetryQueueLimit.Span,
            _ => ReceiverTelemetryQueueLimit.Bytes
        };
    }

    private readonly record struct QueueTiming(Packet? Packet, int Entries, int Bytes)
    {
        internal void Publish(MediaStage stage)
        {
            if (Packet is { } packet)
                MediaTiming.Record(stage, packet.Session, packet.Track, packet.Generation,
                    packet.PtsUs, a: packet.Payload.Length, b: Entries, c: Bytes);
        }
    }

    private static int EntryLimit(int index) => index == 1 ? MaximumAudioEntries : MaximumEntries;

    private AdmissionFailure? CheckAdmissionLocked(Packet packet, out long attemptedBytes, out long attemptedSpan,
        out long waitingSpan)
    {
        var index = (int)packet.Track - 1;
        attemptedBytes = attemptedSpan = -1;
        waitingSpan = 0;
        if (packets[index].Count + held[index].Count +
            (inFlight[index] is null || held[index].Contains(inFlight[index]!) ? 0 : 1) >=
            EntryLimit(index))
            return new(AdmissionLimit.Entries);
        if (Wire.IsMedia(packet.Type))
        {
            if (!independentTrackBudgets && packet.Payload.Length > maximumMediaBytes - ChargedBytes(index))
                return new(AdmissionLimit.Bytes);
            if (index == 0 && packet.Payload.Length > maximumMediaBytes - audioReserveBytes - chargedBytes[index])
                return new(AdmissionLimit.VideoBytes);
            if (independentTrackBudgets && index == 1 && packet.Payload.Length > audioReserveBytes - chargedBytes[index])
                return new(AdmissionLimit.AudioBytes);
            var minimum = packet.PtsUs;
            var maximum = packet.PtsUs;
            if (waitingByPts[index].Count > 0)
            {
                minimum = Math.Min(minimum, waitingByPts[index].Min!.Packet.PtsUs);
                maximum = Math.Max(maximum, waitingByPts[index].Max!.Packet.PtsUs);
            }
            attemptedBytes = chargedBytes[index] + packet.Payload.Length;
            attemptedSpan = maximum - minimum;
            if (attemptedSpan > maximumSpanUs[index])
                return new(AdmissionLimit.Span, minimum, maximum, ChargedBytes(index),
                    independentTrackBudgets ? packets[index].Count : packets[0].Count + packets[1].Count);
            waitingSpan = Math.Max(0, maximum) - minimum;
        }
        else if (controls[index] >= 64 || packet.Payload.Length > 256 * 1024 - controlBytes[index])
            return new(AdmissionLimit.Configuration);
        return null;
    }

    private AdmissionFailure? AddLocked(Packet packet, out ReceiverTelemetryQueueMutation? mutation, out QueueTiming timing,
        bool reportRejection = true)
    {
        timing = default;
        var failure = CheckAdmissionLocked(packet, out var attemptedBytes, out var attemptedSpan, out var waitingSpan);
        if (failure is { } rejected)
        {
            mutation = !reportRejection || rejected.Limit == AdmissionLimit.Configuration ? null :
                Mutation(packet.Track, ReceiverTelemetryQueueChange.Rejected, packet, rejected.TelemetryLimit);
            return failure;
        }
        var index = (int)packet.Track - 1;
        var media = Wire.IsMedia(packet.Type);
        if (media) chargedBytes[index] += packet.Payload.Length;
        else
        {
            controls[index]++;
            controlBytes[index] += packet.Payload.Length;
        }
        var entry = new Entry(packet, System.Diagnostics.Stopwatch.GetTimestamp(), checked(++entrySequence[index]));
        packets[index].Enqueue(entry);
        if (media)
        {
            waitingMedia[index].Enqueue(entry);
            waitingByPts[index].Add(entry);
            waitingBytes[index] += packet.Payload.Length;
            // Removing a waiting packet cannot increase any of these peaks.
            ref var peak = ref waitingPeaks[index];
            peak.Entries = Math.Max(peak.Entries, waitingMedia[index].Count);
            peak.Bytes = Math.Max(peak.Bytes, waitingBytes[index]);
            peak.SpanUs = Math.Max(peak.SpanUs, waitingSpan);
            RetainOwner(index, packet);
        }
        generations[index] = packet.Generation;
        mutation = Mutation(packet.Track, ReceiverTelemetryQueueChange.Admitted, media ? packet : null,
            attemptedBytes: attemptedBytes, attemptedSpan: attemptedSpan);
        timing = new(packet, packets[index].Count, ChargedBytes(index));
        signals[packet.Track - 1].Release();
        return null;
    }

    internal readonly record struct AdmissionWait(Task SpaceChanged, ProtocolException Error,
        ReceiverTelemetryQueueLimit? Limit);

    internal AdmissionWait? AddOrWait(Packet packet)
    {
        JsonObject.Require(packet.Track is 1 or 2, "Queued packets require an enabled track.");
        var index = (int)packet.Track - 1;
        var budget = independentTrackBudgets ? index == 0 ? maximumMediaBytes - audioReserveBytes : audioReserveBytes : maximumMediaBytes;
        if (Wire.IsMedia(packet.Type) && packet.Payload.Length > budget) { Add(packet); return null; }
        ReceiverTelemetryQueueMutation? mutation = null;
        QueueTiming timing = default;
        try
        {
            lock (Gate(index))
            {
                var failure = AddLocked(packet, out mutation, out timing, reportRejection: false);
                if (failure is null) return null;
                var changed = (space[index] ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return new(changed, failure.Value.Exception(this, packet.Track),
                    failure.Value.Limit == AdmissionLimit.Configuration ? null : failure.Value.TelemetryLimit);
            }
        }
        finally { timing.Publish(MediaStage.QueueAdmit); Publish(mutation); }
    }

    internal void Reject(Packet packet, AdmissionWait waiting)
    {
        ReceiverTelemetryQueueMutation? mutation;
        lock (Gate((int)packet.Track - 1))
            mutation = waiting.Limit is { } limit
                ? Mutation(packet.Track, ReceiverTelemetryQueueChange.Rejected, packet, limit) : null;
        Publish(mutation);
    }

    public async ValueTask AddAsync(Packet packet, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (AddOrWait(packet) is not { } waiting) return;
        var until = Environment.TickCount64 + 500;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        while (true)
        {
            try { await waiting.SpaceChanged.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Reject(packet, waiting);
                throw waiting.Error;
            }
            token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested || Environment.TickCount64 >= until)
            {
                Reject(packet, waiting);
                throw waiting.Error;
            }
            if (AddOrWait(packet) is not { } next) return;
            waiting = next;
        }
    }

    private void SpaceChanged(int index)
    {
        Wake(index);
        if (!independentTrackBudgets) Wake(1 - index);
    }

    private void Wake(int index)
    {
        var previous = space[index];
        space[index] = null;
        previous?.TrySetResult();
    }

    public async ValueTask<Packet> TakeAsync(uint track, CancellationToken cancellationToken)
    {
        if (track is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(track));
        while (true)
        {
        await signals[track - 1].WaitAsync(cancellationToken);
        ReceiverTelemetryQueueMutation? mutation;
        Packet packet;
        QueueTiming timing;
        lock (Gate((int)track - 1))
        {
            if (inFlight[track - 1] is not null) throw new InvalidOperationException("Each track has one serial consumer.");
            if (!packets[track - 1].TryDequeue(out var entry)) continue;
            packet = entry.Packet;
            if (Wire.IsMedia(packet.Type))
            {
                RemoveWaiting((int)track - 1, entry);
                // A duplicate queued reference can become the packet already retained by preroll.
                if (held[track - 1].Contains(packet)) chargedBytes[track - 1] -= packet.Payload.Length;
                var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(entry.AdmittedAt).TotalMicroseconds;
                mediaTaken[track - 1]++;
                waitTotalUs[track - 1] += elapsed;
                waitMaximumUs[track - 1] = Math.Max(waitMaximumUs[track - 1], elapsed);
            }
            inFlight[track - 1] = packet;
            timing = new(packet, packets[track - 1].Count, ChargedBytes((int)track - 1));
            SpaceChanged((int)track - 1);
            mutation = Mutation(track, ReceiverTelemetryQueueChange.Taken);
        }
        timing.Publish(MediaStage.QueueTake);
        Publish(mutation);
        return packet;
        }
    }

    public void Complete(Packet packet)
    {
        if (packet.Track is not (1 or 2)) throw new InvalidOperationException("Completing an unowned track packet.");
        ReceiverTelemetryQueueMutation? mutation;
        lock (Gate((int)packet.Track - 1))
        {
            if (!ReferenceEquals(inFlight[packet.Track - 1], packet))
                throw new InvalidOperationException("Completing an unowned track packet.");
            inFlight[packet.Track - 1] = null;
            if (Wire.IsMedia(packet.Type)) ReleaseOwner((int)packet.Track - 1, packet);
            if (Wire.IsMedia(packet.Type) && !held[packet.Track - 1].Contains(packet))
            {
                chargedBytes[packet.Track - 1] -= packet.Payload.Length;
            }
            else if (!Wire.IsMedia(packet.Type))
            { controls[packet.Track - 1]--; controlBytes[packet.Track - 1] -= packet.Payload.Length; }
            SpaceChanged((int)packet.Track - 1);
            mutation = Mutation(packet.Track, ReceiverTelemetryQueueChange.Completed);
        }
        Publish(mutation);
    }

    internal void HoldMedia(Packet packet)
    {
        ReceiverTelemetryQueueMutation? mutation;
        lock (Gate((int)packet.Track - 1))
        {
            if (!Wire.IsMedia(packet.Type) || !ReferenceEquals(inFlight[packet.Track - 1], packet))
                throw new InvalidOperationException("Only an owned media packet can enter preroll.");
            if (held[packet.Track - 1].Add(packet)) RetainOwner((int)packet.Track - 1, packet);
            mutation = Mutation(packet.Track, ReceiverTelemetryQueueChange.Held);
        }
        Publish(mutation);
    }

    internal void ReleaseHeld(Packet packet)
    {
        ReceiverTelemetryQueueMutation? mutation;
        lock (Gate((int)packet.Track - 1))
        {
            if (!held[packet.Track - 1].Remove(packet)) throw new InvalidOperationException("Releasing unowned preroll.");
            ReleaseOwner((int)packet.Track - 1, packet);
            if (!ReferenceEquals(inFlight[packet.Track - 1], packet))
            {
                chargedBytes[packet.Track - 1] -= packet.Payload.Length;
            }
            SpaceChanged((int)packet.Track - 1);
            mutation = Mutation(packet.Track, ReceiverTelemetryQueueChange.Released);
        }
        Publish(mutation);
    }

    public void DiscardQueuedMedia(uint? affectedTrack = null)
    {
        if (affectedTrack is not (null or 1 or 2)) throw new ArgumentOutOfRangeException(nameof(affectedTrack));
        MutateTracks(affectedTrack, dispose: false);
    }

    public void Dispose() => MutateTracks(null, dispose: true);

    private void MutateTracks(uint? affectedTrack, bool dispose)
    {
        if (!independentTrackBudgets)
        {
            ReceiverTelemetryQueueMutation? video = null, audio = null;
            lock (gate)
            {
                if (affectedTrack is null or 1) video = MutateTrackLocked(0, dispose);
                if (affectedTrack is null or 2) audio = MutateTrackLocked(1, dispose);
            }
            Publish(video); Publish(audio);
            return;
        }
        for (var track = 0; track < packets.Length; track++)
        {
            if (affectedTrack is { } selected && selected != track + 1) continue;
            ReceiverTelemetryQueueMutation? mutation;
            lock (Gate(track)) mutation = MutateTrackLocked(track, dispose);
            Publish(mutation);
        }
    }

    private ReceiverTelemetryQueueMutation? MutateTrackLocked(int track, bool dispose)
    {
        if (dispose)
        {
            signals[track].Dispose();
            packets[track].Clear();
            waitingMedia[track].Clear();
            waitingByPts[track].Clear();
            owners[track].Clear();
            waitingBytes[track] = ownedBytes[track] = 0;
            inFlight[track] = null;
            held[track].Clear();
            chargedBytes[track] = controlBytes[track] = controls[track] = 0;
            return Mutation((uint)track + 1, ReceiverTelemetryQueueChange.Disposed);
        }
        var keep = new Queue<Entry>();
        while (packets[track].TryDequeue(out var entry))
        {
            if (Wire.IsMedia(entry.Packet.Type))
            {
                RemoveWaiting(track, entry);
                ReleaseOwner(track, entry.Packet);
                chargedBytes[track] -= entry.Packet.Payload.Length;
                // A waiting consumer may already own the semaphore signal.
            }
            else keep.Enqueue(entry);
        }
        foreach (var entry in keep) packets[track].Enqueue(entry);
        while (signals[track].Wait(0)) { }
        if (packets[track].Count > 0) signals[track].Release(packets[track].Count);
        SpaceChanged(track);
        return Mutation((uint)track + 1, ReceiverTelemetryQueueChange.Discarded);
    }
}
