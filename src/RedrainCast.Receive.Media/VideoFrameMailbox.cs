namespace RedrainCast.Receive.Media;

// Only reference transfer happens under gate. Native work, release and notification never do.
internal sealed class VideoFrameMailbox<T>(Action notify, Action<T, string> release,
    Action<T>? published = null) where T : class
{
    private readonly object gate = new();
    private T? pending;
    private long revision;
    private bool closed;
    private sealed record Coalescing(Func<T, T, bool>? Eligible);
    private Coalescing? coalescing;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Revision { get { lock (gate) return revision; } }
    public bool HasPending { get { lock (gate) return pending is not null; } }

    public void SetCoalescing(bool enabled, Func<T, T, bool>? eligible = null)
    {
        lock (gate)
        {
            if (!enabled && coalescing is null) return;
            if (enabled && coalescing is { } current && current.Eligible == eligible)
            {
                // Cached audio may advance without another mailbox mutation.
                if (eligible is not null) SignalChanged();
                return;
            }
            coalescing = enabled ? new(eligible) : null;
            SignalChanged();
        }
    }

    // Both Publish and Return consume ownership, including on retirement/replacement.
    public bool Publish(T frame, long expectedRevision) => Store(frame, expectedRevision, replace: true);
    public void Return(T frame, long expectedRevision) => Store(frame, expectedRevision, replace: false);

    public async ValueTask<bool> PublishAsync(T frame, long expectedRevision, CancellationToken token)
    {
        var consumed = false;
        var signal = false;
        T? replaced = null;
        var replacementReason = "presentation_suspended";
        try
        {
            while (true)
            {
                Task wait;
                bool retired;
                var policy = Volatile.Read(ref coalescing);
                var candidate = Volatile.Read(ref pending);
                var replace = policy is not null && (policy.Eligible is null ||
                    candidate is not null && policy.Eligible(candidate, frame));
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    retired = closed || revision != expectedRevision;
                    if (!retired && (pending is null || replace &&
                        ReferenceEquals(policy, coalescing) && ReferenceEquals(candidate, pending)))
                    {
                        replaced = pending;
                        replacementReason = policy?.Eligible is null ? "presentation_suspended" : "decoded_catchup";
                        signal = pending is null;
                        pending = frame;
                        consumed = true;
                        break;
                    }
                    if (!retired && (!ReferenceEquals(policy, coalescing) || !ReferenceEquals(candidate, pending)))
                        continue;
                    wait = changed.Task;
                }
                if (retired)
                {
                    consumed = true;
                    release(frame, "generation_retired");
                    return false;
                }
                await wait.WaitAsync(token);
            }
            try
            {
                if (replaced is not null) release(replaced, replacementReason);
                published?.Invoke(frame);
            }
            finally { if (signal) notify(); }
            return true;
        }
        finally { if (!consumed) release(frame, "publication_cancelled"); }
    }

    private bool Store(T frame, long expectedRevision, bool replace)
    {
        T? retired;
        string reason;
        bool accepted, signal;
        lock (gate)
        {
            accepted = !closed && revision == expectedRevision && (replace || pending is null);
            signal = accepted && replace && pending is null;
            retired = accepted ? pending : frame;
            reason = closed || revision != expectedRevision ? "generation_retired" : "pending_replaced";
            if (accepted) pending = frame;
        }
        try
        {
            if (retired is not null) release(retired, reason);
            if (accepted && replace) published?.Invoke(frame);
        }
        finally { if (signal) notify(); }
        return accepted;
    }

    public T? Take() => Take(out _);

    public T? TakeIf(Func<T, bool> eligible, out long currentRevision)
    {
        // Inspect only immutable metadata; reset may retire this borrowed reference.
        var candidate = Volatile.Read(ref pending);
        var accepted = candidate is not null && eligible(candidate);
        lock (gate)
        {
            currentRevision = revision;
            return accepted && ReferenceEquals(candidate, pending) ? TakePending() : null;
        }
    }

    public T? Take(out long currentRevision)
    {
        lock (gate)
        {
            currentRevision = revision;
            return TakePending();
        }
    }

    private T? TakePending()
    {
        var frame = pending;
        pending = null;
        SignalChanged();
        return frame;
    }

    private void SignalChanged()
    {
        var previous = changed;
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    public void Reset(string reason, bool close = false)
    {
        T? retired;
        lock (gate)
        {
            revision++;
            closed |= close;
            coalescing = null;
            retired = pending;
            pending = null;
            SignalChanged();
        }
        if (retired is not null) release(retired, reason);
    }
}
