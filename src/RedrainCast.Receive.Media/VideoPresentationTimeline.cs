using System.Diagnostics;

namespace RedrainCast.Receive.Media;

internal sealed class VideoPresentationTimeline(Func<long>? microseconds = null)
{
    private readonly object gate = new();
    private readonly Func<long> now = microseconds ?? (() => (long)Stopwatch.GetElapsedTime(0).TotalMicroseconds);
    private long? anchorPts;
    private long anchorTime, submittedDeadline;

    public long Now => now();

    public bool Anchor(long pts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pts);
        lock (gate)
        {
            if (anchorPts is not null) return false;
            anchorPts = pts;
            anchorTime = now();
            return true;
        }
    }

    private long Deadline(long pts) => anchorPts is { } anchor
        ? (long)Int128.Clamp((Int128)anchorTime + pts - anchor, 0, long.MaxValue)
        : throw new InvalidOperationException("Video timeline is not anchored.");

    public bool IsPast(long pts, long observedAt)
    {
        lock (gate) return Math.Max(Deadline(pts), submittedDeadline) < observedAt;
    }

    public long PresentationDeadline(long pts)
    {
        lock (gate) return Math.Max(Deadline(pts), submittedDeadline);
    }

    public void Submitted(long deadline)
    {
        lock (gate) submittedDeadline = Math.Max(submittedDeadline, deadline);
    }

    public static int WaitMilliseconds(long deadline, long observedAt) =>
        deadline <= observedAt ? 0 : (int)Int128.Min(int.MaxValue, ((Int128)deadline - observedAt + 999) / 1000);
}
