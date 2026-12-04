using System.Threading.Channels;

namespace RedrainCast.Protocol;

public enum DirectTelemetryStage
{
    HelloOffer = 1, HelloAck = 2, SessionRequest = 3, SessionAccept = 4, Status = 5, Terminal = 6
}

public enum DirectTelemetryDirection { Outbound = 1, Inbound = 2 }

/// <summary>Local write completion is not peer receipt; consumption requires an actual state commit.</summary>
public enum DirectTelemetryPhase { WriteCompleted = 1, ReadCompleted = 2, Validated = 3, Consumed = 4 }

public enum DirectTelemetryProvenance { UninspectedWire = 0, ReceivedValidated = 1, LocalGeneratedValidated = 2 }

public enum DirectTelemetryCapabilityOutcome
{
    Unknown = 0, Absent = 1, Supported = 2, UnsupportedVersion = 3, UnsupportedParameters = 4, Invalid = 5
}

public enum DirectTelemetryFieldState { Unobserved = 0, Absent = 1, Null = 2, Value = 3, Invalid = 4 }

public enum DirectTelemetryJsonKind
{
    Unobserved = 0, Missing = 1, Null = 2, Object = 3, Array = 4, String = 5, Number = 6, Boolean = 7
}

public enum DirectTelemetryControlType
{
    Hello = 1, SessionRequest = 2, SessionAccept = 3, Status = 4, Stop = 5, SessionEnd = 6, Error = 7, Reject = 8
}

public enum DirectTelemetryValidation { Uninspected = 0, Valid = 1, Invalid = 2 }

public enum DirectTelemetryIssue
{
    None = 0, JsonEncoding = 1, JsonShape = 2, DuplicateName = 3, Nesting = 4, ByteLimit = 5,
    CapabilityShape = 6, CapabilityInteger = 7, CapabilityFields = 8, Unnegotiated = 9,
    Sequence = 10, TerminalFields = 11, OtherProtocolRejection = 12
}

public readonly record struct DirectTelemetryField<T>(
    DirectTelemetryFieldState State, DirectTelemetryJsonKind JsonKind, T? Value) where T : struct;

/// <summary>Missing means observed absence. Selected null is unobserved/not applicable, not false.</summary>
public readonly record struct DirectTelemetryCapabilitySnapshot(
    DirectTelemetryCapabilityOutcome Outcome,
    DirectTelemetryField<int> Version,
    DirectTelemetryField<int> IntervalMs,
    DirectTelemetryField<int> MaxBatchBytes,
    DirectTelemetryJsonKind ContainerKind,
    bool? Selected);

/// <summary>Numeric projection of an already validated batch, without row contents.</summary>
public readonly record struct DirectTelemetryStatusSnapshot(
    int Version, long Sequence, long AtNs, bool Final,
    long Dropped, long Coalesced, long Omitted, long Unsent,
    int CurrentRows, int EventsRows, bool HasFirstPressure, bool HasFirstFailure);

public readonly record struct DirectTelemetryTerminalSnapshot(
    DirectTelemetryField<long> FinalSequence,
    DirectTelemetryField<bool> CleanupSucceeded,
    DirectTelemetryField<TelemetryFinalSkipReason> FinalSkipReason);

/// <summary>
/// Safe local evidence only. Ordinals are unique within one per-cast observer, not wire identifiers.
/// Local timestamps and queue order do not establish cross-producer or cross-process causality.
/// </summary>
public readonly record struct DirectTelemetryObservation(
    TelemetryEndpoint LocalEndpoint,
    long ConnectionOrdinal,
    long LocalAtNs,
    DirectTelemetryStage Stage,
    DirectTelemetryDirection Direction,
    DirectTelemetryPhase Phase,
    DirectTelemetryProvenance Provenance,
    DirectTelemetryControlType ControlType,
    DirectTelemetryValidation Validation,
    DirectTelemetryIssue Issue,
    DirectTelemetryCapabilitySnapshot? Capability = null,
    DirectTelemetryStatusSnapshot? Status = null,
    DirectTelemetryTerminalSnapshot? Terminal = null);

/// <summary>
/// Opt-in per-cast observation queue; callers keep a null reference when disabled.
/// No waits for capacity, callbacks, parsing, clock reads, I/O or peer-receipt inference.
/// </summary>
public sealed class DirectTelemetryObserver
{
    public const int Capacity = 256;

    private readonly Channel<DirectTelemetryObservation> queue = Channel.CreateBounded<DirectTelemetryObservation>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    private long droppedCount;
    private long rejectedAfterRetireCount;
    private long invalidObservationCount;
    private int retired;
    private int countSaturated;

    /// <summary>Total rejected attempts, including full, invalid and retired attempts. Never sum with subsets.</summary>
    public long DroppedCount => Interlocked.Read(ref droppedCount);

    /// <summary>Subset of drops whose TryWrite entry observed retirement; racing earlier attempts need not appear.</summary>
    public long RejectedAfterRetireCount => Interlocked.Read(ref rejectedAfterRetireCount);

    /// <summary>Subset of drops rejected for invalid typed projections, before attempting queue admission.</summary>
    public long InvalidObservationCount => Interlocked.Read(ref invalidObservationCount);

    /// <summary>Latched if an increment would exceed int64 maximum; counts then cease to be exact.</summary>
    public bool CountSaturated => Volatile.Read(ref countSaturated) != 0;

    /// <summary>
    /// Stable sealed-and-drained queue state, NOT a producer fence or stable final counters.
    /// Join all actual observer-invoking producers before sealing final evidence; missing proof means incomplete.
    /// Any dropped/invalid observation or saturated count also makes that evidence incomplete.
    /// </summary>
    public bool RetiredAndDrained => Volatile.Read(ref retired) != 0 && queue.Reader.Completion.IsCompleted;

    public bool TryWrite(in DirectTelemetryObservation observation)
    {
        if (Volatile.Read(ref retired) != 0)
        {
            Increment(ref droppedCount);
            Increment(ref rejectedAfterRetireCount);
            return false;
        }
        if (!Valid(observation))
        {
            Increment(ref droppedCount);
            Increment(ref invalidObservationCount);
            return false;
        }
        if (queue.Writer.TryWrite(observation)) return true;
        Increment(ref droppedCount);
        return false;
    }

    public bool TryRead(out DirectTelemetryObservation observation) => queue.Reader.TryRead(out observation);

    public void Retire()
    {
        queue.Writer.TryComplete();
        Volatile.Write(ref retired, 1);
    }

    private void Increment(ref long counter)
    {
        while (true)
        {
            var value = Interlocked.Read(ref counter);
            if (value == long.MaxValue)
            {
                Volatile.Write(ref countSaturated, 1);
                return;
            }
            if (Interlocked.CompareExchange(ref counter, value + 1, value) == value) return;
        }
    }

    private static bool Valid(in DirectTelemetryObservation value)
    {
        if (value.LocalEndpoint is not (TelemetryEndpoint.Sender or TelemetryEndpoint.Receiver) ||
            value.ConnectionOrdinal <= 0 || value.LocalAtNs < 0 ||
            !Enum.IsDefined(value.Stage) || !Enum.IsDefined(value.Direction) ||
            !Enum.IsDefined(value.Phase) || !Enum.IsDefined(value.Provenance) ||
            !Enum.IsDefined(value.ControlType) || !Enum.IsDefined(value.Validation) ||
            !Enum.IsDefined(value.Issue) || !MatchingStage(value.Stage, value.ControlType))
            return false;

        var hasPayload = value.Capability.HasValue || value.Status.HasValue || value.Terminal.HasValue;
        if (value.Phase == DirectTelemetryPhase.ReadCompleted)
            return value.Direction == DirectTelemetryDirection.Inbound &&
                value.Provenance == DirectTelemetryProvenance.UninspectedWire &&
                value.Validation == DirectTelemetryValidation.Uninspected &&
                value.Issue == DirectTelemetryIssue.None && !hasPayload;
        if (value.Phase == DirectTelemetryPhase.WriteCompleted &&
            value.Direction != DirectTelemetryDirection.Outbound)
            return false;
        if (value.Validation == DirectTelemetryValidation.Invalid)
            return value.Phase == DirectTelemetryPhase.Validated &&
                value.Issue != DirectTelemetryIssue.None && !hasPayload;
        if (value.Issue != DirectTelemetryIssue.None) return false;
        if (value.Provenance == DirectTelemetryProvenance.UninspectedWire)
            return value.Phase == DirectTelemetryPhase.WriteCompleted &&
                value.Validation == DirectTelemetryValidation.Uninspected && !hasPayload;
        if (value.Validation != DirectTelemetryValidation.Valid ||
            (value.Provenance == DirectTelemetryProvenance.ReceivedValidated) !=
            (value.Direction == DirectTelemetryDirection.Inbound))
            return false;
        if (value.Capability is { } capability &&
            (value.Stage is not (DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck or
                DirectTelemetryStage.SessionRequest or DirectTelemetryStage.SessionAccept) || !Valid(capability)))
            return false;
        if (value.Status is { } status && (value.Stage != DirectTelemetryStage.Status || !Valid(status)))
            return false;
        if (value.Terminal is { } terminal && (value.Stage != DirectTelemetryStage.Terminal || !Valid(terminal)))
            return false;
        return true;
    }

    private static bool MatchingStage(DirectTelemetryStage stage, DirectTelemetryControlType type) => stage switch
    {
        DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck => type == DirectTelemetryControlType.Hello,
        DirectTelemetryStage.SessionRequest => type == DirectTelemetryControlType.SessionRequest,
        DirectTelemetryStage.SessionAccept => type == DirectTelemetryControlType.SessionAccept,
        DirectTelemetryStage.Status => type == DirectTelemetryControlType.Status,
        DirectTelemetryStage.Terminal => type is DirectTelemetryControlType.Stop or DirectTelemetryControlType.SessionEnd
            or DirectTelemetryControlType.Error or DirectTelemetryControlType.Reject,
        _ => false
    };

    private static bool Valid(DirectTelemetryCapabilitySnapshot value)
    {
        if (!Enum.IsDefined(value.Outcome) || !Enum.IsDefined(value.ContainerKind) ||
            !Valid(value.Version, DirectTelemetryJsonKind.Number) ||
            !Valid(value.IntervalMs, DirectTelemetryJsonKind.Number) ||
            !Valid(value.MaxBatchBytes, DirectTelemetryJsonKind.Number) ||
            value.Version.Value is <= 0 || value.IntervalMs.Value is <= 0 || value.MaxBatchBytes.Value is <= 0)
            return false;
        var noFields = value.Version == default && value.IntervalMs == default && value.MaxBatchBytes == default;
        return value.Outcome switch
        {
            DirectTelemetryCapabilityOutcome.Unknown =>
                value.ContainerKind == DirectTelemetryJsonKind.Unobserved && noFields && value.Selected is null,
            DirectTelemetryCapabilityOutcome.Absent =>
                value.ContainerKind == DirectTelemetryJsonKind.Missing && noFields && value.Selected != true,
            DirectTelemetryCapabilityOutcome.Supported =>
                value.ContainerKind == DirectTelemetryJsonKind.Object &&
                value.Version.Value == SessionTelemetryV2.Version &&
                value.IntervalMs.Value == SessionTelemetryV2.IntervalMs &&
                value.MaxBatchBytes.Value == SessionTelemetryV2.MaximumBatchBytes,
            DirectTelemetryCapabilityOutcome.UnsupportedVersion =>
                value.ContainerKind == DirectTelemetryJsonKind.Object && value.Version.Value.HasValue &&
                value.Version.Value != SessionTelemetryV2.Version && value.Selected != true,
            DirectTelemetryCapabilityOutcome.UnsupportedParameters =>
                value.ContainerKind == DirectTelemetryJsonKind.Object &&
                value.Version.Value == SessionTelemetryV2.Version && value.Selected != true &&
                value.IntervalMs.Value.HasValue && value.MaxBatchBytes.Value.HasValue &&
                (value.IntervalMs.Value != SessionTelemetryV2.IntervalMs ||
                    value.MaxBatchBytes.Value != SessionTelemetryV2.MaximumBatchBytes),
            DirectTelemetryCapabilityOutcome.Invalid =>
                value.ContainerKind is not (DirectTelemetryJsonKind.Unobserved or DirectTelemetryJsonKind.Missing) &&
                value.Selected != true,
            _ => false
        };
    }

    private static bool Valid(DirectTelemetryStatusSnapshot value) =>
        value.Version == SessionTelemetryV2.Version && value.Sequence > 0 && value.AtNs >= 0 &&
        value.Dropped >= 0 && value.Coalesced >= 0 && value.Omitted >= 0 && value.Unsent >= 0 &&
        value.CurrentRows is >= 0 and <= SessionTelemetryV2.MaximumRows &&
        value.EventsRows is >= 0 and <= SessionTelemetryV2.MaximumRows;

    private static bool Valid(DirectTelemetryTerminalSnapshot value) =>
        Valid(value.FinalSequence, DirectTelemetryJsonKind.String) &&
        Valid(value.CleanupSucceeded, DirectTelemetryJsonKind.Boolean) &&
        Valid(value.FinalSkipReason, DirectTelemetryJsonKind.String) &&
        value.FinalSequence.Value is not <= 0 &&
        (value.FinalSkipReason.Value is not { } reason || Enum.IsDefined(reason)) &&
        !(value.FinalSequence.Value.HasValue && value.FinalSkipReason.Value.HasValue);

    private static bool Valid<T>(DirectTelemetryField<T> field, DirectTelemetryJsonKind valueKind) where T : struct
    {
        if (!Enum.IsDefined(field.State) || !Enum.IsDefined(field.JsonKind)) return false;
        return field.State switch
        {
            DirectTelemetryFieldState.Unobserved => field.JsonKind == DirectTelemetryJsonKind.Unobserved && !field.Value.HasValue,
            DirectTelemetryFieldState.Absent => field.JsonKind == DirectTelemetryJsonKind.Missing && !field.Value.HasValue,
            DirectTelemetryFieldState.Null => field.JsonKind == DirectTelemetryJsonKind.Null && !field.Value.HasValue,
            DirectTelemetryFieldState.Value => field.JsonKind == valueKind && field.Value.HasValue,
            DirectTelemetryFieldState.Invalid =>
                field.JsonKind is not (DirectTelemetryJsonKind.Unobserved or DirectTelemetryJsonKind.Missing) &&
                !field.Value.HasValue,
            _ => false
        };
    }
}
