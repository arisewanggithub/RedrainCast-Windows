namespace RedrainCast.Send.Core;

public sealed class EncoderTimestampIdentity(string encoder = "hardware encoder")
{
    private readonly HashSet<long> pending = [];
    private long previousInput = -1;
    private long previousOutput = -1;
    public int PendingCount => pending.Count;

    public void ValidateSubmission(long timestamp100ns)
    {
        if (timestamp100ns < 0 || timestamp100ns <= previousInput)
            throw new VideoSyncEncoderException($"{encoder}: submitted timestamps must be nonnegative and strictly increasing for unambiguous identity.");
        if (pending.Count >= EncoderSampleAccounting.MaximumPending)
            throw new VideoSyncEncoderException($"{encoder}: bounded unmatched-input timestamp budget exceeded.");
    }

    public void Submitted(long timestamp100ns)
    {
        ValidateSubmission(timestamp100ns);
        pending.Add(timestamp100ns);
        previousInput = timestamp100ns;
    }

    public void ValidateCompletion(long timestamp100ns)
    {
        if (!pending.Contains(timestamp100ns))
            throw new VideoSyncEncoderException($"{encoder}: output timestamp does not exactly identify a pending submitted frame. No timing fallback is allowed.");
    }

    public void Complete(long timestamp100ns)
    {
        ValidateCompletion(timestamp100ns);
        pending.Remove(timestamp100ns);
    }

    public void ObserveOutput(long timestamp100ns)
    {
        ValidateCompletion(timestamp100ns);
        if (timestamp100ns <= previousOutput)
            throw new VideoSyncEncoderException($"{encoder}: duplicate/backwards picture timestamp cannot be released in monotonic wire order.");
        previousOutput = timestamp100ns;
    }
}
