using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

/// <summary>
/// Optional attachment for queues, recovery wrappers and installed playback. Attach before
/// starting workers and forward the same sink to replacements. Emit immutable observations
/// after releasing media monitors; callbacks only admit bounded numeric metadata.
/// </summary>
public interface IReceiverTelemetryPlayback
{
    void AttachTelemetry(IReceiverMediaTelemetrySink sink);
}

public interface IReceiverTelemetryCausalPlayback
{
    void FreezeCausal(uint generation, uint triggerTrack, long atNs);
}

public interface IReceiverMediaTelemetrySink
{
    bool QueueMutation(ReceiverTelemetryQueueMutation mutation);
    bool Checkpoint(ReceiverTelemetryCheckpoint checkpoint);
    bool FreezeCausal(uint generation, uint triggerTrack, long atNs);
    bool RecoveryOperation(uint track, uint generation, long operationId,
        ReceiverTelemetryRecoveryPoint point, ReceiverTelemetryOperationOutcome outcome, long atNs);
    void ResourceRetirementFailed(uint track, uint generation, long atNs,
        ReceiverTelemetryRetirementResource resource = ReceiverTelemetryRetirementResource.Player);
}

public enum ReceiverTelemetryQueueChange { Admitted, Taken, Completed, Held, Released, Discarded, Disposed, Rejected }
public enum ReceiverTelemetryQueueLimit { Bytes, Entries, Span }
public enum ReceiverTelemetryRecoveryPoint { Retire = 11, Construct = 12 }
public enum ReceiverTelemetryOperationOutcome { Begin, Complete, Failed, Cancelled }
public enum ReceiverTelemetryRetirementResource { Player, Output, Decoder, Clock }
public enum ReceiverTelemetryMappingReason
{
    VideoAnchor, Prepare, RecoveryBegin, RecoveryEnd, VideoRelease, AudioAttach, Packet, Detach, Anchor
}
public enum ReceiverTelemetryOutputBoundary
{
    CallBegin, CallEnd, CallFailed, PositionEnter, PositionLocked, TimestampBegin,
    TimestampEnd, HeadBegin, HeadEnd, UnderrunBegin, UnderrunEnd
}

/// <summary>
/// Revision is monotonic per queue/track, including rejection and disposal. Waiting and
/// owned counts describe encoded packets only; owned includes waiting packets and excludes
/// duplicate held/in-flight references. Decoded retention and reservations are charged separately.
/// Min/max/oldest use -1 when empty. Attempted fields use -1 on non-admission changes.
/// Capture the entire record under the queue monitor, emit after all enclosing media locks.
/// </summary>
public sealed record ReceiverTelemetryQueueMutation(
    long Revision, ReceiverTelemetryQueueChange Change, uint Track, uint Generation, long AtNs,
    int WaitingPackets, long WaitingBytes, long WaitingMinimumPtsUs, long WaitingMaximumPtsUs,
    long OldestAtNs, int OwnedPackets, long OwnedBytes, int MaximumPackets, long MaximumBytes,
    long MaximumSpanUs, long RetainedDecodedBytes = 0, long ReservedDecodedBytes = 0,
    long IncomingPtsUs = -1, long IncomingBytes = -1, long AttemptedBytes = -1,
    long AttemptedSpanUs = -1, ReceiverTelemetryQueueLimit? Rejection = null);

/// <summary>
/// Exact Android v2 causal layouts. All times are local monotonic nanoseconds, PTS/delays
/// are microseconds. Callers supply cached primitive values, never query resources to fill
/// a checkpoint. Unknown fields are -1, except signed delays/offsets (int64-min) and IDs (0).
/// </summary>
public sealed class ReceiverTelemetryCheckpoint
{
    internal TelemetryRow Row { get; }
    private ReceiverTelemetryCheckpoint(int stage, uint generation, long atNs, params long[] details)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(generation, (uint)int.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegative(atNs);
        Row = new(11, stage, 2, (int)generation, atNs, 0, Array.AsReadOnly(details));
    }

    public static ReceiverTelemetryCheckpoint Build(uint generation, long atNs, long versionCode)
        => new(0, generation, atNs, versionCode, -1, 1);

    public static ReceiverTelemetryCheckpoint Worker(uint generation, long atNs,
        long phase, long phaseBeginNs, long stepBeginNs, long stepEndNs, long lastDequeueNs,
        long lastDequeuePtsUs, long firstSlowBeginNs, long firstSlowEndNs, long firstSlowWallNs,
        long firstSlowCpuNs, long firstSlowKind, long maxSlowBeginNs, long maxSlowEndNs,
        long maxSlowWallNs, long maxSlowCpuNs, long maxSlowKind, long slowIntervals)
        => new(1, generation, atNs, phase, phaseBeginNs, stepBeginNs, stepEndNs, lastDequeueNs,
            lastDequeuePtsUs, firstSlowBeginNs, firstSlowEndNs, firstSlowWallNs, firstSlowCpuNs,
            firstSlowKind, maxSlowBeginNs, maxSlowEndNs, maxSlowWallNs, maxSlowCpuNs, maxSlowKind, slowIntervals);

    public static ReceiverTelemetryCheckpoint Service(uint generation, long atNs,
        long windowBeginNs, long steps, long slowStepsGe5ms, long maxRefillGapNs,
        long gapPreviousPaddingUs, long gapPcmFrames, long gapArrivalAgeUs, long minimumPaddingUs,
        long minimumPaddingPcmFrames, long zeroWrites, long silenceFrames, long silenceEpisodes,
        long starvationSamples, long queuedStarvationSamples, long totalUnderruns,
        long windowUnderruns, long firstAnomalyNs, long counterResets)
        => new(2, generation, atNs, windowBeginNs, steps, slowStepsGe5ms, maxRefillGapNs,
            gapPreviousPaddingUs, gapPcmFrames, gapArrivalAgeUs, minimumPaddingUs, minimumPaddingPcmFrames,
            zeroWrites, silenceFrames, silenceEpisodes, starvationSamples, queuedStarvationSamples,
            totalUnderruns, windowUnderruns, firstAnomalyNs, counterResets);

    public static ReceiverTelemetryCheckpoint Output(uint generation, long atNs,
        ReceiverTelemetryOutputBoundary boundary, long operationId, long point, long callBeginNs,
        long lastCompleteNs, long lastDurationNs, long maxDurationNs, long zeroWrites, long partialWrites,
        long firstZeroNs, long firstPartialNs, long outputObservedNs, long submittedFrames,
        long consumedFrames, long presentedFrames, long timestampAgeUs, long clockSource,
        long underruns, long lastOutputProgressNs, long lastCompletePoint)
        => new(3, generation, atNs, (long)boundary, operationId, point, callBeginNs, lastCompleteNs,
            lastDurationNs, maxDurationNs, zeroWrites, partialWrites, firstZeroNs, firstPartialNs,
            outputObservedNs, submittedFrames, consumedFrames, presentedFrames, timestampAgeUs,
            clockSource, underruns, lastOutputProgressNs, lastCompletePoint);

    public static ReceiverTelemetryCheckpoint Input(uint generation, long atNs,
        long lastArrivalNs, long lastArrivalPtsUs, long lastArrivalDeltaNs, long lastPtsDeltaUs,
        long expectedPacketUs, long firstDiscontinuityNs, long firstDiscontinuityStepUs,
        long maxPtsStepUs, long maxArrivalGapNs, long burstPackets, long arrivals,
        long lastAdmitNs, long lastAdmitPtsUs, long lastDequeueNs, long lastDequeuePtsUs)
        => new(4, generation, atNs, lastArrivalNs, lastArrivalPtsUs, lastArrivalDeltaNs, lastPtsDeltaUs,
            expectedPacketUs, firstDiscontinuityNs, firstDiscontinuityStepUs, maxPtsStepUs,
            maxArrivalGapNs, burstPackets, arrivals, lastAdmitNs, lastAdmitPtsUs, lastDequeueNs, lastDequeuePtsUs);

    public static ReceiverTelemetryCheckpoint Mapping(uint generation, long atNs,
        ReceiverTelemetryMappingReason reason, long oldRevision, long newRevision, long oldBasePtsUs,
        long oldBaseNs, long newBasePtsUs, long newBaseNs, long oldMode, long newMode,
        long oldPositionFloorUs, long newPositionFloorUs, long audioObservationPtsUs,
        long audioObservationNs, long flags, long audioObservationSequence, long oldAudioObservationPtsUs,
        long oldAudioObservationNs, long packetBeforeOffsetUs, long packetAfterOffsetUs, long packetCorrectionSequence)
        => new(5, generation, atNs, (long)reason, oldRevision, newRevision, oldBasePtsUs, oldBaseNs,
            newBasePtsUs, newBaseNs, oldMode, newMode, oldPositionFloorUs, newPositionFloorUs,
            audioObservationPtsUs, audioObservationNs, flags, audioObservationSequence,
            oldAudioObservationPtsUs, oldAudioObservationNs, packetBeforeOffsetUs, packetAfterOffsetUs,
            packetCorrectionSequence);

    public static ReceiverTelemetryCheckpoint Start(uint generation, long atNs,
        long operationId, long decision, long mode, long targetPtsUs, long positionUs,
        long delayUs, long revision, long flags, long waitedUs, long releasedVideoPtsUs,
        long rawPtsUs, long effectiveTrimCutoffUs, long trimReason)
        => new(6, generation, atNs, operationId, decision, mode, targetPtsUs, positionUs,
            delayUs, revision, flags, waitedUs, releasedVideoPtsUs, rawPtsUs, effectiveTrimCutoffUs, trimReason);

    public static ReceiverTelemetryCheckpoint Trim(uint generation, long atNs,
        long reason, long rawPtsUs, long trimmedPtsUs, long cutoffUs, long clockPositionUs,
        long rawFrames, long trimmedFrames)
        => new(7, generation, atNs, reason, rawPtsUs, trimmedPtsUs, cutoffUs, clockPositionUs, rawFrames, trimmedFrames);
}
