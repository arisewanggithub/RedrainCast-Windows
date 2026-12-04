namespace RedrainCast.Receive.Core;

public sealed class ReceiveDiagnostics(Func<long>? nowMs = null)
{
    private sealed class Track
    {
        public readonly object Gate = new();
        public long Count, Bytes, Pts, MaximumGapMs, MaximumReadMs;
        public long? ArrivedAt;
        public SchedulingSnapshot? MaximumGapScheduling;
    }

    private readonly record struct TrackSnapshot(long Count, long Bytes, long Pts, long MaximumGapMs,
        long MaximumReadMs, long? ArrivedAt, SchedulingSnapshot? MaximumGapScheduling);

    private readonly record struct SchedulingSnapshot(int Processors, int Threads, long Pending, long Completed,
        int AvailableWorkers, int MinimumWorkers, int MaximumWorkers, int AvailableIo, int MinimumIo, int MaximumIo)
    {
        public override string ToString() =>
            $"processors={Processors}, threads={Threads}, pending={Pending}, completed={Completed}, " +
            $"availableWorkers={AvailableWorkers}, minWorkers={MinimumWorkers}, maxWorkers={MaximumWorkers}, " +
            $"availableIo={AvailableIo}, minIo={MinimumIo}, maxIo={MaximumIo}";
    }

    private readonly object gate = new();
    private readonly Func<long> now = nowMs ?? (() => Environment.TickCount64);
    private readonly Track[] tracks = [new(), new()];
    private long maximumHandlingMs;
    public TrackStatistics Snapshot(uint id)
    {
        if (id is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(id));
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            return new(track.Count, track.Bytes, track.ArrivedAt is { } at ? Math.Max(0, now() - at) : null);
        }
    }

    public void Received(Packet packet, long readMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(readMs);
        if (!Wire.IsMedia(packet.Type)) return;
        JsonObject.Require(packet.Track is 1 or 2, "Received media requires a valid track.");
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            var at = now();
            if (track.ArrivedAt is { } previous && at - previous > track.MaximumGapMs)
            {
                track.MaximumGapMs = at - previous;
                track.MaximumGapScheduling = track.MaximumGapMs >= 100 ? CaptureScheduling() : null;
            }
            track.ArrivedAt = at;
            track.Count++;
            track.Bytes = checked(track.Bytes + packet.Payload.Length);
            track.Pts = packet.PtsUs;
            track.MaximumReadMs = Math.Max(track.MaximumReadMs, readMs);
        }
    }

    public void Handled(long elapsedMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedMs);
        lock (gate) maximumHandlingMs = Math.Max(maximumHandlingMs, elapsedMs);
    }

    public string Diagnostics
    {
        get
        {
            long handling;
            lock (gate) handling = maximumHandlingMs;
            var snapshots = tracks.Select(track =>
            {
                lock (track.Gate)
                    return new TrackSnapshot(track.Count, track.Bytes, track.Pts, track.MaximumGapMs,
                        track.MaximumReadMs, track.ArrivedAt, track.MaximumGapScheduling);
            }).ToArray();
            var at = now();
            return $"receive handlingMaxMs={handling}; " +
                    string.Join("; ", snapshots.Select((track, index) =>
                        $"track={index + 1} received={track.Count} bytes={track.Bytes} lastPts={track.Pts} " +
                        $"ageMs={(track.ArrivedAt is { } arrived ? at - arrived : -1)} " +
                        $"gapMaxMs={track.MaximumGapMs} readMaxMs={track.MaximumReadMs} " +
                        $"gapScheduling=[{(track.MaximumGapMs == 0 ? "none" :
                            track.MaximumGapScheduling?.ToString() ?? "below100ms")}]"));

        }
    }

    public static string ThreadPoolStatus() => CaptureScheduling().ToString();

    private static SchedulingSnapshot CaptureScheduling()
    {
        ThreadPool.GetAvailableThreads(out var availableWorkers, out var availableIo);
        ThreadPool.GetMinThreads(out var minimumWorkers, out var minimumIo);
        ThreadPool.GetMaxThreads(out var maximumWorkers, out var maximumIo);
        return new(Environment.ProcessorCount, ThreadPool.ThreadCount,
            ThreadPool.PendingWorkItemCount, ThreadPool.CompletedWorkItemCount,
            availableWorkers, minimumWorkers, maximumWorkers, availableIo, minimumIo, maximumIo);
    }
}
