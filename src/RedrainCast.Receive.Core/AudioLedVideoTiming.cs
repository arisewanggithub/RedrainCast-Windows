namespace RedrainCast.Receive.Core;

public enum VideoClockStatus { Independent, FollowingAudio, WaitingForAudio, AudioTimingUnavailable, AudioLost }

public sealed class AudioClockEpoch
{
    private readonly AudioVideoAdmission? admission;
    private int retired;
    public AudioClockEpoch() { }
    internal AudioClockEpoch(AudioVideoAdmission admission) => this.admission = admission;
    public bool Active => admission?.IsCurrent(this) ?? Volatile.Read(ref retired) == 0;
    public void Retire()
    {
        if (admission is not null) admission.Retire(this);
        else Interlocked.Exchange(ref retired, 1);
    }
}

public sealed record PlayedAudioClock(long PtsUs, long ObservedAtUs, AudioClockEpoch Epoch);
public sealed record NativeAudioClock(long Frames, long ObservedAtUs);

public sealed class AudioLedVideoClock
{
    private readonly ConfirmedAudioPoint[]? history;
    private readonly ConfirmedAudioPoint? publication;
    public PlayedAudioClock Raw { get; }
    public NativeAudioClock? Native { get; }
    public ConfirmedAudioRegion? Continuity { get; }
    internal ConfirmedAudioRegion? Mapping { get; }

    internal AudioLedVideoClock(PlayedAudioClock raw) => Raw = raw;

    private AudioLedVideoClock(PlayedAudioClock raw, ConfirmedAudioRegion? mapping,
        ConfirmedAudioRegion? continuity, ConfirmedAudioPoint[] history, NativeAudioClock? native = null,
        AudioDeviceFrameBracket? bracket = null)
    {
        Raw = raw;
        Mapping = mapping;
        Continuity = continuity;
        this.history = history;
        Native = native;
        if (continuity is not null)
            publication = ReferenceEquals(history[^1].Clock, raw) ? history[^1] : new(raw, continuity, native, bracket);
    }

    internal static AudioLedVideoClock Confirm(AudioLedVideoClock? current, PlayedAudioClock point,
        ConfirmedAudioRegion mapping, long nowUs, NativeAudioClock? native = null,
        AudioDeviceFrameBracket? bracket = null)
    {
        if (current?.history is not { Length: > 0 } previous || !ReferenceEquals(current.Mapping, mapping) ||
            !AudioLedVideoTiming.FreshObservation(current.Raw, nowUs) ||
            (current.Native is null) != (native is null) ||
            native is not null && (bracket is null || !bracket.Connects(current.Native, native, mapping)))
        {
            var region = new ConfirmedAudioRegion();
            return new(point, mapping, region, [new(point, region, native, bracket)], native, bracket);
        }

        var start = Math.Max(0,
            ConfirmedAudioInterpolation.LowerBound(previous, nowUs - ConfirmedAudioInterpolation.DelayUs) - 1);
        var retained = previous.Length - start;
        var continuity = previous[^1].Region;
        if (native is not null && previous[^1].Native != current.Native && bracket is { } incoming)
        {
            bracket = current.publication?.Bracket?.Append(incoming);
            if (bracket is null)
            {
                var region = new ConfirmedAudioRegion();
                return new(point, mapping, region, [new(point, region, native)], native);
            }
        }
        // A producer delayed before CAS cannot replace any bracket a reader could already have used.
        if (retained == ConfirmedAudioInterpolation.MaximumAnchors)
            return new(point, mapping, continuity, previous, native, bracket);
        var next = new ConfirmedAudioPoint[retained + 1];
        Array.Copy(previous, start, next, 0, retained);
        next[^1] = new(point, continuity, native, bracket);
        return new(point, mapping, continuity, next, native, bracket);
    }

    public long? Position(long nowUs) => Position(nowUs, checkEpoch: true);

    internal long? Position(long nowUs, bool checkEpoch)
    {
        if (history is null)
            return AudioLedVideoTiming.FreshObservation(Raw, nowUs) && (!checkEpoch || Raw.Epoch.Active)
                ? Raw.PtsUs : null;
        if (history.Length < 2) return null;

        var target = nowUs - ConfirmedAudioInterpolation.DelayUs;
        var right = ConfirmedAudioInterpolation.LowerBound(history, target);
        if (right == history.Length) return null;
        right = Math.Max(1, right);
        return ConfirmedAudioInterpolation.Position(history[right - 1], history[right], publication, target, nowUs, checkEpoch);
    }

    public static bool Due(long ptsUs, bool protectedPicture, AudioLedVideoClock? clock, long nowUs) =>
        protectedPicture || clock?.Position(nowUs) is { } position && ptsUs <= position;

    internal AudioLedVideoClock Invalidate() => Continuity is null && history is not null
        ? this : new(Raw, Mapping, null, [], Native);

    internal static AudioLedVideoClock Unconfirmed(PlayedAudioClock raw, ConfirmedAudioRegion mapping,
        NativeAudioClock? native = null) => new(raw, mapping, null, [], native);
}

public sealed class AudioVideoAdmission
{
    private sealed record State(object? VideoOwner = null, AudioClockEpoch? AudioEpoch = null,
        AudioLedVideoClock? Clock = null, long? NativeTimestamp = null, bool Stopped = false,
        long AudioRevision = 0, long VideoRevision = 0);
    private State state = new();

    public AudioLedVideoClock? VideoClock => Volatile.Read(ref state).Clock;
    public PlayedAudioClock? Clock => VideoClock?.Raw;
    public long AudioRevision => Volatile.Read(ref state).AudioRevision;
    internal bool IsCurrent(AudioClockEpoch epoch) => ReferenceEquals(Volatile.Read(ref state).AudioEpoch, epoch);
    public bool IsCurrentVideoOwner(object owner)
    {
        var current = Volatile.Read(ref state);
        return !current.Stopped && ReferenceEquals(current.VideoOwner, owner);
    }
    internal bool TryObservePresentation(object owner, AudioClockEpoch epoch, ConfirmedAudioRegion? continuity = null)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Stopped || !ReferenceEquals(current.VideoOwner, owner) ||
                !ReferenceEquals(current.AudioEpoch, epoch) ||
                continuity is not null && !ReferenceEquals(current.Clock?.Continuity, continuity)) return false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, current with { }, current), current)) return true;
        }
    }

    public AudioClockEpoch BeginAudioEpoch(long? expectedRevision = null)
    {
        var epoch = new AudioClockEpoch(this);
        Update(current => current.Stopped || expectedRevision is { } revision && revision != current.AudioRevision
            ? current : current with { AudioEpoch = epoch, Clock = null, NativeTimestamp = null });
        return epoch;
    }

    internal void Retire(AudioClockEpoch epoch) =>
        Update(current => ReferenceEquals(current.AudioEpoch, epoch)
            ? current with { AudioEpoch = null, Clock = null, NativeTimestamp = null,
                AudioRevision = checked(current.AudioRevision + 1) } : current);

    public void FenceAudio() => Update(current => current with
        { AudioEpoch = null, Clock = null, NativeTimestamp = null, AudioRevision = checked(current.AudioRevision + 1) });

    // Direct clock injection for authority tests; production publishes only through ObserveNative.
    internal bool Publish(PlayedAudioClock clock)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (!ReferenceEquals(current.AudioEpoch, clock.Epoch) || current.Stopped) return false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref state,
                current with { Clock = new AudioLedVideoClock(clock) }, current), current))
                return true;
        }
    }

    public AudioClockTestReason ObserveNative(AudioClockEpoch epoch, NativeAudioClock? native,
        NativeAudioMappingRegion region, long? mappedSourcePtsUs, ConfirmedAudioRegion? continuity,
        long contentAdvance, long nowUs, bool deviceFrameTiming = false, AudioDeviceFrameBracket? bracket = null)
    {
        var gap = native is not null && mappedSourcePtsUs is null &&
            region is NativeAudioMappingRegion.NoSourceSpans or NativeAudioMappingRegion.BeforeFirstSource or
                NativeAudioMappingRegion.BetweenSourceSpans or NativeAudioMappingRegion.AfterLastSource;
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Stopped || !ReferenceEquals(current.AudioEpoch, epoch)) return AudioClockTestReason.RetiredEpoch;
            var clock = current.Clock;
            var changedRegion = continuity is not null && clock?.Mapping is { } earlier &&
                !ReferenceEquals(continuity, earlier);
            var timestamp = current.NativeTimestamp;
            AudioClockTestReason reason;
            AudioLedVideoClock? next;
            if (native is not null && mappedSourcePtsUs is { } pts && continuity is not null && contentAdvance > 0)
            {
                var point = new PlayedAudioClock(pts, native.ObservedAtUs, epoch);
                var ordered = (timestamp is null || point.ObservedAtUs > timestamp) &&
                    (clock is null || changedRegion || point.PtsUs > clock.Raw.PtsUs ||
                        deviceFrameTiming && point.PtsUs == clock.Raw.PtsUs && clock.Native is { } lastNative &&
                        native.Frames > lastNative.Frames) &&
                    (!deviceFrameTiming || clock?.Native is not { } previous || changedRegion || native.Frames > previous.Frames);
                if (ordered && point.ObservedAtUs >= 0 && point.ObservedAtUs <= nowUs)
                {
                    timestamp = point.ObservedAtUs;
                    next = AudioLedVideoTiming.FreshObservation(point, nowUs)
                        ? AudioLedVideoClock.Confirm(clock, point, continuity, nowUs,
                            deviceFrameTiming ? native : null, bracket)
                        : AudioLedVideoClock.Unconfirmed(point, continuity, deviceFrameTiming ? native : null);
                    reason = AudioClockTestReason.Published;
                }
                else
                {
                    next = clock?.Invalidate();
                    reason = AudioClockTestReason.InvalidNativeProgress;
                }
            }
            else
            {
                reason = gap || changedRegion ? AudioClockTestReason.NoMappedPts :
                    native is null ? AudioClockTestReason.NoNativeObservation :
                    contentAdvance <= 0 ? AudioClockTestReason.NoNewSourceFrames : AudioClockTestReason.NoMappedPts;
                next = gap || changedRegion ? null :
                    native is null || mappedSourcePtsUs is null || continuity is null ? clock?.Invalidate() : clock;
                if ((gap || changedRegion) && native is { ObservedAtUs: >= 0 } fence && fence.ObservedAtUs <= nowUs &&
                    (timestamp is null || fence.ObservedAtUs > timestamp))
                    timestamp = fence.ObservedAtUs;
            }
            if ((ReferenceEquals(next, clock) && timestamp == current.NativeTimestamp) ||
                ReferenceEquals(Interlocked.CompareExchange(ref state, current with { Clock = next, NativeTimestamp = timestamp },
                    current), current))
                return reason;
        }
    }

    public bool RevokeClock(AudioClockEpoch epoch)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (!ReferenceEquals(current.AudioEpoch, epoch) || current.Stopped) return false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, current with { Clock = null }, current), current))
                return true;
        }
    }

    public bool BeginVideoOwner(object owner, long? expectedRevision = null)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Stopped || expectedRevision is { } revision && revision != current.VideoRevision) return false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, current with { VideoOwner = owner }, current), current))
                return true;
        }
    }

    public long FenceVideo()
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            var next = current with { VideoOwner = null, VideoRevision = checked(current.VideoRevision + 1) };
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return next.VideoRevision;
        }
    }
    public void Stop() => Update(current => new(Stopped: true));

    // This CAS, clock publication and retirement share one ordering. No permission survives a retry.
    public bool TryAdmit(object owner, long ptsUs, bool protectedPicture, Func<long> nowUs) =>
        TryAdmit(owner, ptsUs, protectedPicture, nowUs, out _);

    // The owner transaction must see both ordinary pictures due before the mailbox may discard either.
    public bool TryAuthorizeCatchup(object owner, long heldPtsUs, long? successorPtsUs, Func<long> nowUs) =>
        TryAdmitPicture(owner, Math.Max(heldPtsUs, successorPtsUs ?? heldPtsUs),
            protectedPicture: false, nowUs, out _, out _);

    public bool TryAdmit(object owner, long ptsUs, bool protectedPicture, Func<long> nowUs,
        out AudioClockEpoch? admittedAudioEpoch) =>
        TryAdmit(owner, ptsUs, protectedPicture, nowUs, out admittedAudioEpoch, out _);

    public bool TryAdmit(object owner, long ptsUs, bool protectedPicture, Func<long> nowUs,
        out AudioClockEpoch? admittedAudioEpoch, out AudioClockEpoch? frameAheadEpoch)
    {
        var admitted = TryAdmitPicture(owner, ptsUs, protectedPicture, nowUs, out var clock, out var ahead);
        admittedAudioEpoch = clock?.Raw.Epoch;
        frameAheadEpoch = ahead?.Raw.Epoch;
        return admitted;
    }

    public bool TryAdmitPicture(object owner, long ptsUs, bool protectedPicture, Func<long> nowUs,
        out AudioLedVideoClock? admittedClock, out AudioLedVideoClock? frameAhead)
    {
        admittedClock = null;
        frameAhead = null;
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Stopped || !ReferenceEquals(current.VideoOwner, owner)) return false;
            if (!protectedPicture)
            {
                if (current.Clock is not { } clock || !ReferenceEquals(clock.Raw.Epoch, current.AudioEpoch)) return false;
                var position = clock.Position(nowUs());
                if (position is null || ptsUs > position.Value)
                {
                    if (position is not null) frameAhead = clock;
                    return false;
                }
            }
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, current with { }, current), current))
            {
                // Sample the same immutable bracket again after the owner transaction:
                // retirement after this CAS cannot revoke an already admitted-first picture.
                var accepted = protectedPicture ||
                    current.Clock?.Position(nowUs(), checkEpoch: false) is { } confirmed && ptsUs <= confirmed;
                if (accepted && !protectedPicture) admittedClock = current.Clock;
                return accepted;
            }
        }
    }

    private void Update(Func<State, State> update)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            var next = update(current);
            if (ReferenceEquals(next, current) ||
                ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return;
        }
    }
}

public static class AudioLedVideoTiming
{
    public const long MaximumAgeUs = 100_000;

    public static bool FreshObservation(PlayedAudioClock? clock, long nowUs) =>
        clock is not null && nowUs >= clock.ObservedAtUs &&
        nowUs - clock.ObservedAtUs <= MaximumAgeUs;

    public static bool Usable(PlayedAudioClock? clock, long nowUs) =>
        clock is not null && clock.Epoch.Active && FreshObservation(clock, nowUs);

    public static bool Due(long ptsUs, bool protectedPicture, PlayedAudioClock? clock, long nowUs) =>
        protectedPicture || Usable(clock, nowUs) && ptsUs <= clock!.PtsUs;

    public static AudioClockEpoch? FrameAheadEpoch(long ptsUs, PlayedAudioClock? clock, long nowUs) =>
        clock is not null && ptsUs > clock.PtsUs && Usable(clock, nowUs) ? clock.Epoch : null;
}
