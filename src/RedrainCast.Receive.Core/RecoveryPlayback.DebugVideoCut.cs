#if DEBUG
namespace RedrainCast.Receive.Core;

internal sealed partial class RecoveryPlayback
{
    private DebugVideoCut? videoCut;
    private Timer? videoCutLease;
    internal DebugVideoCutSnapshot? VideoCutSnapshot
    {
        get
        {
            if (videoCut is null) return null;
            if (disposed || lifetime.IsCancellationRequested)
                videoCut.Incomplete("Session stopping; coverage invalidated.", stopped: true);
            return videoCut.Snapshot with { QueuePackets = queue.WaitingSnapshot(1).Entries };
        }
    }

    private void InitializeVideoCut()
    {
        if (!request.Tracks.Contains(1u) || playback is not IDebugVideoCutPlayback native) return;
        videoCut = new(session, now);
        native.AttachVideoCut(videoCut);
        videoCutLease = new Timer(_ =>
        {
            using var observations = queue.DeferTelemetry();
            lock (tracks[0].Gate)
            {
                if (disposed || lifetime.IsCancellationRequested || videoCut is null || !videoCut.Expired) return;
                try { RestoreVideoCut("Diagnostic lease expired."); }
                catch (Exception error)
                {
                    videoCut.Incomplete($"Automatic restoration failed: {error}");
                    Quarantine(tracks[0], 1, $"Diagnostic restoration failed: {error.Message}");
                    queue.AfterMediaLocks(() => diagnostic($"Video diagnostic restoration failed: {error}"));
                }
            }
        }, null, Timeout.Infinite, Timeout.Infinite);
    }

    internal DebugVideoCutSnapshot SetVideoCut(DebugVideoCutSnapshot expected, DebugVideoCutMode mode, int leaseMs)
    {
        using var observations = queue.DeferTelemetry();
        lock (tracks[0].Gate)
        {
            if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            if (videoCut is null || disposed || lifetime.IsCancellationRequested || !videoCut.Matches(expected))
                throw new InvalidOperationException("Video diagnostic owner/session/generation/revision is stale or unavailable.");
            var track = tracks[0];
            if (mode == DebugVideoCutMode.Normal)
            {
                if (videoCut.Cutting) RestoreVideoCut("Local NORMAL requested.");
                return VideoCutSnapshot!;
            }
            if (leaseMs is < 1000 or > 30000) throw new ArgumentOutOfRangeException(nameof(leaseMs), "Lease must be 1–30 seconds.");
            if (!track.Complete || track.Discard || !track.ReadyWritten || track.Active != track.Generation ||
                videoCut.Snapshot.State != "Normal")
                throw new InvalidOperationException("A cut requires confirmed NORMAL video; restore first.");
            try
            {
                videoCut.Start(mode, track.Generation, leaseMs);
                videoCutLease!.Change(leaseMs, Timeout.Infinite);
                ((IDebugVideoCutPlayback)playback).FenceVideoCut();
                if (videoCut.Expired) RestoreVideoCut("Diagnostic lease expired during output fencing.");
                else videoCut.Arm();
            }
            catch (Exception error)
            {
                if (disposed || lifetime.IsCancellationRequested)
                    videoCut.Incomplete("Session stopped during diagnostic transition.", stopped: true);
                else
                {
                    try { RestoreVideoCut($"Cut transition failed: {error.Message}."); }
                    catch (Exception restoreError)
                    { throw new AggregateException("Diagnostic transition and video restoration failed.", error, restoreError); }
                }
                throw;
            }
            return VideoCutSnapshot!;
        }
    }

    private void RestoreVideoCut(string reason)
    {
        videoCut!.Restoring(reason);
        try
        {
            videoCutLease!.Change(Timeout.Infinite, Timeout.Infinite);
            // Pre-decode drops destroy reference dependencies; merely resuming deltas is unsafe.
            Pressure(1, reason);
        }
        catch (Exception error)
        {
            videoCut.Incomplete($"Video restoration failed: {error}");
            Quarantine(tracks[0], 1, $"Diagnostic restoration failed: {error.Message}");
            throw;
        }
    }
}
#endif
