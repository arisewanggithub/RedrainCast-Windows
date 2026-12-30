using System.Diagnostics;
using System.Threading.Channels;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

public enum ReceiverClockTestEventKind { Negotiated, ClockState, LaneAdmitted, PublishedVideoComplete, ClockEvidence, AudioLedPresentation }

[Flags]
public enum NativeClockTestIssue { None = 0, NotStarted = 1, MissingTimestamp = 2, FutureTimestamp = 4, StaleTimestamp = 8, PositionStalled = 16, UnreliablePosition = 32 }
public enum NativeAudioMappingRegion { NotObserved, NoSourceSpans, BeforeFirstSource, AtSourceStart, InsideSource, BetweenSourceSpans, AfterLastSource, BeyondSubmitted, PositionRegressed }
public enum AudioClockTestReason { Published, NotCurrentOutput, RetiredEpoch, TimingUnavailable, NoNativeObservation, NoNewSourceFrames, NoMappedPts, InvalidNativeProgress }
public enum VideoClockTestReason { ProtectedBypass, NoPublication, RetiredEpoch, FutureObservation, StaleObservation, FrameAhead, DueAtDecision, NoConfirmedBracket }
public sealed record NativeClockTestObservation(NativeAudioClock? Clock, NativeClockTestIssue Issues,
    long? TimestampAgeUs, long ProgressGapMs);
public sealed record NativeAudioClockSnapshot(NativeAudioClock? Clock, NativeClockTestObservation? Evidence = null);
public sealed record AudioClockTestEvidence(long AtMilliseconds, AudioClockTestReason Reason,
    NativeAudioMappingRegion Region, NativeClockTestIssue? NativeIssues, bool? NativeSampleMatches,
    long? NativeAgeUs, long? NativeProgressGapMs, long? PublishedAgeUs, long? NativeAdvanceFrames,
    long ContentAdvanceFrames, bool EpochActive, long? OutputLoopGapMs);
public sealed record VideoClockTestEvidence(long AtMilliseconds, VideoClockTestReason Reason,
    long? PublishedAgeUs, long? VideoLeadUs, bool Due);
public sealed record ClockTestReasonCount(string Reason, long Count);
public sealed record ClockTestEvidence(AudioClockTestEvidence? Audio, VideoClockTestEvidence? Video,
    ClockTestReasonCount[] AudioCounts, ClockTestReasonCount[] VideoCounts,
    ClockTestReasonCount[] NativeCounts, ClockTestReasonCount[] RegionCounts);

public sealed record ReceiverClockTestEvent(ReceiverClockTestEventKind Kind, long ElapsedMilliseconds,
    string? Profile = null, int? SelectedVersion = null, int? VideoClockVersion = null,
    int? EstimatedVersion = null, int? RecoveryVersion = null, VideoClockStatus? ClockState = null,
    uint? Track = null, uint? Generation = null, int? Incarnation = null,
    ClockTestEvidence? Evidence = null, string? AudioCodec = null, int? WindowsEstimatedVersion = null);

// Isolated tests only. Producers never wait, invoke callbacks, serialize, or write files.
public sealed class ReceiverClockTestDiagnostics
{
    public const int Capacity = 256;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Channel<ReceiverClockTestEvent> events = Channel.CreateBounded<ReceiverClockTestEvent>(
        new BoundedChannelOptions(Capacity) { AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait });
    private long dropped;
    private int audioLedPresentationObserved;
    private int previousClockState = -1;
    private long nextEvidenceAt;
    private AudioClockTestEvidence? audioEvidence;
    private VideoClockTestEvidence? videoEvidence;
    private readonly long[] audioCounts = new long[Enum.GetValues<AudioClockTestReason>().Length];
    private readonly long[] videoCounts = new long[Enum.GetValues<VideoClockTestReason>().Length];
    private readonly long[] nativeCounts = new long[Enum.GetValues<NativeClockTestIssue>().Length];
    private readonly long[] regionCounts = new long[Enum.GetValues<NativeAudioMappingRegion>().Length];
    public long Dropped => Interlocked.Read(ref dropped);
    public bool AudioLedPresentationObserved => Volatile.Read(ref audioLedPresentationObserved) != 0;
    public IAsyncEnumerable<ReceiverClockTestEvent> ReadAllAsync() => events.Reader.ReadAllAsync();
    public bool TryRead(out ReceiverClockTestEvent? observation) => events.Reader.TryRead(out observation);
    public void Complete() => events.Writer.TryComplete();

    public static bool Passed(string? failure, int negotiations, int proofs, string? profile, bool presentedAudioLed, long dropped) =>
        failure is null && negotiations == 1 && proofs > 0 && dropped == 0 &&
        (profile is not (VideoClockProtocol.EstimatedProfile or VideoClockProtocol.WindowsEstimatedProfile) || presentedAudioLed);

    internal void Negotiated(CastRequest request, bool videoClock, bool estimated, bool recovery, bool windowsEstimated = false) =>
        Record(new(ReceiverClockTestEventKind.Negotiated, Elapsed,
            request.WindowsEstimatedAudioLed ? VideoClockProtocol.WindowsEstimatedProfile :
            request.EstimatedAudioLed ? VideoClockProtocol.EstimatedProfile :
                request.IndependentVideoClock ? "independent" : "not-selected",
            request.HasVideo && request.HasAudio ? TrackNegotiation.Version : null,
            videoClock ? TrackNegotiation.Version : null, estimated ? VideoClockProtocol.EstimatedVersion : null,
            recovery ? StreamRecovery.Version : null, AudioCodec: request.AudioCodec,
            WindowsEstimatedVersion: windowsEstimated ? VideoClockProtocol.WindowsEstimatedVersion : null));

    public void ObserveClock(VideoClockStatus state)
    {
        if (Interlocked.Exchange(ref previousClockState, (int)state) != (int)state)
            Record(new(ReceiverClockTestEventKind.ClockState, Elapsed, ClockState: state, Evidence: Evidence()));
    }

    public void ObserveAudioLedPresentation(AudioVideoAdmission admission, object owner, AudioClockEpoch epoch,
        ConfirmedAudioRegion? continuity = null)
    {
        // This metadata CAS orders evidence against retirement; it does not authorize a picture.
        if (AudioLedPresentationObserved || !admission.TryObservePresentation(owner, epoch, continuity)) return;
        if (Interlocked.CompareExchange(ref audioLedPresentationObserved, 1, 0) == 0)
            Record(new(ReceiverClockTestEventKind.AudioLedPresentation, Elapsed, Track: 1));
    }

    public void ObserveAudio(AudioClockTestReason reason, NativeAudioMappingRegion region,
        NativeAudioClockSnapshot? snapshot, PlayedAudioClock? published,
        long nowUs, long? nativeAdvanceFrames, long contentAdvanceFrames, bool epochActive,
        long? outputLoopGapMs = null)
    {
        Interlocked.Increment(ref audioCounts[(int)reason]);
        var native = snapshot?.Evidence;
        var matches = native is null ? (bool?)null : ReferenceEquals(native.Clock, snapshot?.Clock);
        Interlocked.Increment(ref regionCounts[(int)region]);
        if (matches == true)
        {
            var issues = Enum.GetValues<NativeClockTestIssue>();
            for (var index = 0; index < issues.Length; index++)
                if (native!.Issues == issues[index] || issues[index] != NativeClockTestIssue.None &&
                    (native.Issues & issues[index]) != 0)
                    Interlocked.Increment(ref nativeCounts[index]);
        }
        Volatile.Write(ref audioEvidence, new(Elapsed, reason, region,
            matches == true ? native!.Issues : null, matches,
            matches == true ? native!.TimestampAgeUs : null, matches == true ? native!.ProgressGapMs : null,
            published is null ? null : Relative(nowUs, published.ObservedAtUs),
            nativeAdvanceFrames, contentAdvanceFrames, epochActive, outputLoopGapMs));
    }

    public void ObserveVideo(long ptsUs, bool protectedPicture, PlayedAudioClock? clock, long nowUs,
        bool? dueAtDecision = null, long? positionAtDecision = null)
    {
        var reason = protectedPicture ? VideoClockTestReason.ProtectedBypass :
            clock is null ? VideoClockTestReason.NoPublication :
            !clock.Epoch.Active ? VideoClockTestReason.RetiredEpoch :
            nowUs < clock.ObservedAtUs ? VideoClockTestReason.FutureObservation :
            nowUs - clock.ObservedAtUs > AudioLedVideoTiming.MaximumAgeUs ? VideoClockTestReason.StaleObservation :
            dueAtDecision == false && positionAtDecision is null ? VideoClockTestReason.NoConfirmedBracket :
            ptsUs > (positionAtDecision ?? clock.PtsUs) ? VideoClockTestReason.FrameAhead : VideoClockTestReason.DueAtDecision;
        Interlocked.Increment(ref videoCounts[(int)reason]);
        Volatile.Write(ref videoEvidence, new(ElapsedAt(nowUs), reason,
            clock is null ? null : Relative(nowUs, clock.ObservedAtUs),
            clock is null || reason == VideoClockTestReason.NoConfirmedBracket ? null :
                Relative(ptsUs, positionAtDecision ?? clock.PtsUs),
            dueAtDecision ?? AudioLedVideoTiming.Due(ptsUs, protectedPicture, clock, nowUs)));
    }

    public void SampleEvidence(bool force = false)
    {
        if (Volatile.Read(ref audioEvidence) is null && Volatile.Read(ref videoEvidence) is null) return;
        var at = Elapsed;
        if (!force && at < Interlocked.Read(ref nextEvidenceAt)) return;
        Interlocked.Exchange(ref nextEvidenceAt, at + 1000);
        Record(new(ReceiverClockTestEventKind.ClockEvidence, at, Evidence: Evidence()));
    }

    public static NativeClockTestIssue NativeIssues(ulong timestamp100ns, ulong now100ns, long progressGapMs, bool accurate = true) =>
        (timestamp100ns == 0 ? NativeClockTestIssue.MissingTimestamp :
            timestamp100ns > now100ns ? NativeClockTestIssue.FutureTimestamp :
            now100ns - timestamp100ns > 1_000_000 ? NativeClockTestIssue.StaleTimestamp : NativeClockTestIssue.None) |
        (progressGapMs > 100 ? NativeClockTestIssue.PositionStalled : NativeClockTestIssue.None) |
        (accurate ? NativeClockTestIssue.None : NativeClockTestIssue.UnreliablePosition);

    public static long Relative(long value, long origin) =>
        (long)Int128.Clamp((Int128)value - origin, -60_000_000, 60_000_000);

    private ClockTestEvidence Evidence() => new(Volatile.Read(ref audioEvidence), Volatile.Read(ref videoEvidence),
        Enum.GetValues<AudioClockTestReason>().Select(reason =>
            new ClockTestReasonCount(reason.ToString(), Interlocked.Read(ref audioCounts[(int)reason]))).ToArray(),
        Enum.GetValues<VideoClockTestReason>().Select(reason =>
            new ClockTestReasonCount(reason.ToString(), Interlocked.Read(ref videoCounts[(int)reason]))).ToArray(),
        Enum.GetValues<NativeClockTestIssue>().Select((reason, index) =>
            new ClockTestReasonCount(reason.ToString(), Interlocked.Read(ref nativeCounts[index]))).ToArray(),
        Enum.GetValues<NativeAudioMappingRegion>().Select(reason =>
            new ClockTestReasonCount(reason.ToString(), Interlocked.Read(ref regionCounts[(int)reason]))).ToArray());

    internal void LaneAdmitted(uint track, int incarnation) =>
        Record(new(ReceiverClockTestEventKind.LaneAdmitted, Elapsed, Track: track, Incarnation: incarnation));

    internal void PublishedVideoComplete(uint generation, int incarnation) =>
        Record(new(ReceiverClockTestEventKind.PublishedVideoComplete, Elapsed,
            Track: 1, Generation: generation, Incarnation: incarnation));

    private long Elapsed => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    private long ElapsedAt(long nowUs) =>
        (long)Int128.Max(0, ((Int128)nowUs - (Int128)started * 1_000_000 / Stopwatch.Frequency) / 1000);
    private void Record(ReceiverClockTestEvent observation)
    {
        if (!events.Writer.TryWrite(observation)) Interlocked.Increment(ref dropped);
    }
}
