namespace RedrainCast.Receive.Core;

public static class AudioPosition
{
    public static long RetainedTransit(long consumedFrames, long transitFrames, long previous) =>
        Math.Min(consumedFrames, Math.Max(previous, Math.Max(0, consumedFrames - transitFrames)));
    public static long Presented(long deviceFrames, ulong timestamp100Ns, ulong now100Ns, long consumedFrames, long previous, float speed = 1f)
    {
        var estimate = deviceFrames;
        if (timestamp100Ns > 0 && timestamp100Ns <= now100Ns && now100Ns - timestamp100Ns <= 1_000_000)
            estimate = checked(deviceFrames + (long)((now100Ns - timestamp100Ns) * AudioFormat.Rate / 10_000_000.0 * speed));
        return Math.Min(consumedFrames, Math.Max(previous, estimate));
    }

    public sealed class AudioPresentationClock
    {
        private bool valid;
        private ulong lastPosition, lastTimestamp;

        public AudioPresentationClock(int status, ulong position, ulong timestamp100Ns, ulong now100Ns)
        {
            valid = status == 0 && position == 0 && Fresh(timestamp100Ns, now100Ns);
            lastPosition = position;
            lastTimestamp = timestamp100Ns;
        }

        public long? Observe(int status, ulong position, ulong timestamp100Ns, ulong now100Ns, ulong frequency, long written)
        {
            if (!valid || status != 0 || !Fresh(timestamp100Ns, now100Ns)) return null;
            if (position < lastPosition || timestamp100Ns < lastTimestamp || frequency == 0 || written < 0)
            {
                valid = false;
                return null;
            }
            var frames = (UInt128)position * AudioFormat.Rate / frequency;
            if (frames > (UInt128)written)
            {
                valid = false;
                return null;
            }
            lastPosition = position;
            lastTimestamp = timestamp100Ns;
            return frames == 0 ? 0 : (long)frames - 1;
        }

        private static bool Fresh(ulong timestamp, ulong now) =>
            timestamp > 0 && timestamp <= now && now - timestamp <= 1_000_000;
    }
}
