namespace RedrainCast.Receive.Core;

public enum ReceiverOperation { Read, Admission, Video, Audio, Write }

public sealed class ReceiverActivity
{
    private readonly record struct Detail(string? Text, PacketType Type = default, uint Track = 0,
        uint Generation = 0, int Bytes = 0, int Received = -1)
    {
        public override string ToString() => Text ?? (Received >= 0
            ? $"{Type} track={Track} generation={Generation} payload={Received}/{Bytes}"
            : Track == 0 ? $"{Type} generation={Generation} bytes={Bytes}"
            : $"{Type} track={Track} generation={Generation} bytes={Bytes}");
    }

    private sealed class Operation
    {
        internal readonly object Gate = new();
        internal bool Active;
        internal long StartedAt, ProgressAt, MaximumMs, Completed;
        internal Detail Detail = new("idle"), MaximumDetail = new("none");
    }

    private readonly record struct OperationSnapshot(bool Active, long StartedAt, long ProgressAt,
        long MaximumMs, long Completed, Detail Detail, Detail MaximumDetail);
    private readonly record struct SlowOperation(ReceiverOperation Kind, long ElapsedMs, Detail Detail);
    private readonly record struct TransportProbe(long AtMs, long NoProgressMs, string Snapshot);
    private readonly object historyGate = new();
    private readonly Func<long> now;
    private readonly Operation[] operations = Enumerable.Range(0, 5).Select(_ => new Operation()).ToArray();
    private readonly Queue<SlowOperation> recentSlowOperations = new();
    private readonly Queue<TransportProbe> transportProbes = new();
    public Action<Packet, int, int> PayloadProgress { get; }

    public ReceiverActivity(Func<long>? nowMs = null)
    {
        now = nowMs ?? (() => Environment.TickCount64);
        PayloadProgress = (packet, received, total) => Progress(ReceiverOperation.Read,
            new Detail(null, packet.Type, packet.Track, packet.Generation, total, received));
    }

    public long ReadNoProgressMs
    {
        get
        {
            var operation = operations[(int)ReceiverOperation.Read];
            lock (operation.Gate) return operation.Active ? now() - operation.ProgressAt : 0;
        }
    }

    public void RecordTransport(string snapshot)
    {
        var probe = new TransportProbe(now(), ReadNoProgressMs, snapshot);
        lock (historyGate)
        {
            transportProbes.Enqueue(probe);
            while (transportProbes.Count > 8) transportProbes.Dequeue();
        }
    }

    public void Begin(ReceiverOperation kind, string detail) => Begin(kind, new Detail(detail));

    public void Begin(ReceiverOperation kind, Packet packet, bool includeTrack = false) =>
        Begin(kind, new Detail(null, packet.Type, includeTrack ? packet.Track : 0,
            packet.Generation, packet.Payload.Length));

    private void Begin(ReceiverOperation kind, Detail detail)
    {
        var operation = operations[(int)kind];
        lock (operation.Gate)
        {
            if (operation.Active) throw new InvalidOperationException($"Receiver {kind} operation is already active.");
            operation.Active = true;
            operation.StartedAt = operation.ProgressAt = now();
            operation.Detail = detail;
        }
    }

    public void Progress(ReceiverOperation kind, string detail) => Progress(kind, new Detail(detail));

    private void Progress(ReceiverOperation kind, Detail detail)
    {
        var operation = operations[(int)kind];
        lock (operation.Gate)
        {
            if (!operation.Active) throw new InvalidOperationException($"Receiver {kind} operation is not active.");
            operation.ProgressAt = now();
            operation.Detail = detail;
        }
    }

    public void Complete(ReceiverOperation kind)
    {
        var operation = operations[(int)kind];
        SlowOperation? slow = null;
        lock (operation.Gate)
        {
            if (!operation.Active) throw new InvalidOperationException($"Receiver {kind} operation is not active.");
            var elapsed = now() - operation.StartedAt;
            if (elapsed > operation.MaximumMs)
            {
                operation.MaximumMs = elapsed;
                operation.MaximumDetail = operation.Detail;
            }
            if (elapsed >= 100) slow = new(kind, elapsed, operation.Detail);
            operation.Active = false;
            operation.Completed++;
        }
        if (slow is { } completed)
            lock (historyGate)
            {
                recentSlowOperations.Enqueue(completed);
                while (recentSlowOperations.Count > 8) recentSlowOperations.Dequeue();
            }
    }

    public string Diagnostics
    {
        get
        {
            var snapshots = operations.Select(operation =>
            {
                lock (operation.Gate)
                    return new OperationSnapshot(operation.Active, operation.StartedAt, operation.ProgressAt,
                        operation.MaximumMs, operation.Completed, operation.Detail, operation.MaximumDetail);
            }).ToArray();
            var at = now();
            SlowOperation[] slow;
            TransportProbe[] probes;
            lock (historyGate)
            {
                slow = recentSlowOperations.ToArray();
                probes = transportProbes.ToArray();
            }
            return "activity " + string.Join("; ", snapshots.Select((operation, index) =>
                    $"{(ReceiverOperation)index}={(operation.Active ? operation.Detail.ToString() : "idle")} " +
                    $"ageMs={(operation.Active ? at - operation.StartedAt : 0)} " +
                    $"noProgressMs={(operation.Active ? at - operation.ProgressAt : 0)} " +
                    $"completed={operation.Completed} maxMs={operation.MaximumMs} maxDetail={operation.MaximumDetail}")) +
                    "; recentSlow=[" + string.Join(" | ", slow.Select(item =>
                        $"{item.Kind} {item.ElapsedMs}ms {item.Detail}")) + "]" +
                    "; transportStalls=[" + string.Join(" | ", probes.Select(item =>
                        $"atMs={item.AtMs} readNoProgressMs={item.NoProgressMs} {item.Snapshot}")) + "]";
        }
    }
}
