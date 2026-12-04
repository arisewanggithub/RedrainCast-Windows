using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;

return await Harness.RunAsync(args);

internal static class Harness
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Channel<string> Output = Channel.CreateBounded<string>(256);
    private static readonly object DirectGate = new();
    private static readonly Dictionary<long, SenderHandshakeStages> SenderStages = new();
    private static readonly List<DirectTelemetryObservation> SenderIntakeItems = new();
    private static readonly Stream Input = Console.OpenStandardInput();
    private static CancellationTokenSource? abort;
    private static string runId = "", scenario = "";
    private static int outputFailed, outputEvents, accepted, stopped, cancelled, sessionEndSent, directObserverFailed;
    private static int senderStarted, senderReturned, videoDisposed, audioDisposed, receiverStarted, receiverDisposed, sourceTracks, outputTracks;
    private static bool senderIntakeEnabled;

    private sealed class SenderHandshakeStages
    {
        public int Offer, AckRead, AckValidated, Request, AcceptRead, AcceptValidated;
        public int Step;
        public bool Invalid, Broken;
        public bool? Selected;
        public void Advance(int expected)
        {
            if (Step != expected) Broken = true;
            else Step++;
        }
        public bool Complete => Offer == 1 && AckRead == 1 && AckValidated == 1 &&
            Request == 1 && AcceptRead == 1 && AcceptValidated == 1 && Step == 6 && !Invalid && !Broken;
        public bool Duplicate => Offer > 1 || AckRead > 1 || AckValidated > 1 ||
            Request > 1 || AcceptRead > 1 || AcceptValidated > 1;
    }

    public static void Emit(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, JsonOptions)!.AsObject();
        node["runId"] = runId;
        node["scenario"] = scenario;
        var eventName = node["event"]?.GetValue<string>();
        if (eventName == "telemetryHandshake")
        {
            var supported = node["present"]!.GetValue<bool>();
            var stage = node["stage"]!.GetValue<string>();
            node["observation"] = "forwarded";
            node["direction"] = stage is "helloOffer" or "sessionRequest" ? "senderToReceiver" : "receiverToSender";
            node["supported"] = supported;
        }
        else if (eventName is "telemetryBatch" or "telemetryTerminal")
        {
            node["observation"] = "forwarded";
            node["direction"] = "receiverToSender";
            if (eventName == "telemetryBatch") node["version"] = SessionTelemetryV2.Version;
        }
        var line = node.ToJsonString();
        var terminal = eventName == "result";
        if ((!terminal && Interlocked.Increment(ref outputEvents) > 4096) ||
            Encoding.UTF8.GetByteCount(line) > 4096 || !Output.Writer.TryWrite(line))
        {
            Interlocked.Exchange(ref outputFailed, 1);
            abort?.Cancel();
        }
    }

    private static string EnumName<T>(T value) where T : struct, Enum =>
        char.ToLowerInvariant(value.ToString()[0]) + value.ToString()[1..];

    private static void DrainDirect(DirectTelemetryObserver observer)
    {
        lock (DirectGate)
        {
            while (observer.TryRead(out var item))
            {
                if (senderIntakeEnabled && item.Stage is DirectTelemetryStage.Status or DirectTelemetryStage.Terminal)
                {
                    if (!ValidSenderLocalIntake(item) || SenderIntakeItems.Count >= DirectTelemetryObserver.Capacity)
                    {
                        Interlocked.Exchange(ref directObserverFailed, 1);
                        abort?.Cancel();
                        continue;
                    }
                    SenderIntakeItems.Add(item);
                    Emit(SenderLocalIntake(item));
                    continue;
                }
                if (item.Direction == DirectTelemetryDirection.Inbound)
                {
                    if (!ValidSenderInbound(item))
                    {
                        Interlocked.Exchange(ref directObserverFailed, 1);
                        abort?.Cancel();
                        continue;
                    }
                    var stages = GetSenderStages(item.ConnectionOrdinal);
                    if (item.Stage == DirectTelemetryStage.HelloAck)
                    {
                        if (item.Phase == DirectTelemetryPhase.ReadCompleted) { stages.AckRead++; stages.Advance(1); }
                        else { stages.AckValidated++; stages.Advance(2); }
                    }
                    else
                    {
                        if (item.Phase == DirectTelemetryPhase.ReadCompleted) { stages.AcceptRead++; stages.Advance(4); }
                        else { stages.AcceptValidated++; stages.Advance(5); }
                    }
                    if (item.Validation == DirectTelemetryValidation.Invalid) stages.Invalid = true;
                    if (item.Stage == DirectTelemetryStage.SessionAccept && item.Phase == DirectTelemetryPhase.Validated &&
                        item.Validation == DirectTelemetryValidation.Valid)
                        stages.Selected = item.Capability?.Selected;
                    object? payload = null;
                    if (item.Capability is { } snapshot)
                        payload = new { outcome = EnumName(snapshot.Outcome), containerKind = EnumName(snapshot.ContainerKind),
                            snapshot.Selected, version = ReceiverField(snapshot.Version), intervalMs = ReceiverField(snapshot.IntervalMs),
                            maxBatchBytes = ReceiverField(snapshot.MaxBatchBytes) };
                    Emit(new { @event = "directSenderHandshake", schema = "redraincast.direct-sender-handshake.v1",
                        localEndpoint = "sender", direction = "receiverToSender", stage = EnumName(item.Stage),
                        phase = EnumName(item.Phase), provenance = EnumName(item.Provenance),
                        controlType = EnumName(item.ControlType), validation = EnumName(item.Validation),
                        issue = EnumName(item.Issue), connectionOrdinal = item.ConnectionOrdinal,
                        localAtNs = item.LocalAtNs.ToString(CultureInfo.InvariantCulture), capability = payload });
                    continue;
                }
                if (item.LocalEndpoint != TelemetryEndpoint.Sender ||
                    item.Direction != DirectTelemetryDirection.Outbound ||
                    item.Phase != DirectTelemetryPhase.WriteCompleted ||
                    item.Provenance != DirectTelemetryProvenance.LocalGeneratedValidated ||
                    item.Validation != DirectTelemetryValidation.Valid ||
                    item.Stage is not (DirectTelemetryStage.HelloOffer or DirectTelemetryStage.SessionRequest) ||
                    item.ControlType != (item.Stage == DirectTelemetryStage.HelloOffer
                        ? DirectTelemetryControlType.Hello : DirectTelemetryControlType.SessionRequest) ||
                    item.ConnectionOrdinal <= 0 || item.LocalAtNs < 0 ||
                    item.Issue != DirectTelemetryIssue.None || item.Status is not null || item.Terminal is not null ||
                    item.Capability is not { } capability ||
                    capability.ContainerKind == DirectTelemetryJsonKind.Unobserved ||
                    capability.Outcome is DirectTelemetryCapabilityOutcome.Unknown or DirectTelemetryCapabilityOutcome.Invalid)
                {
                    Interlocked.Exchange(ref directObserverFailed, 1);
                    abort?.Cancel();
                    continue;
                }
                var writes = GetSenderStages(item.ConnectionOrdinal);
                if (item.Stage == DirectTelemetryStage.HelloOffer) { writes.Offer++; writes.Advance(0); }
                else { writes.Request++; writes.Advance(3); }
                Emit(new { @event = "directTelemetry", stage = EnumName(item.Stage),
                    direction = "senderToReceiver", phase = "writeCompleted",
                    provenance = "localGeneratedValidated", connectionOrdinal = item.ConnectionOrdinal,
                    localAtNs = item.LocalAtNs.ToString(CultureInfo.InvariantCulture),
                    fieldPresence = capability.ContainerKind == DirectTelemetryJsonKind.Missing ? "absent" : "present",
                    fieldType = EnumName(capability.ContainerKind), outcome = EnumName(capability.Outcome),
                    selected = capability.Selected,
                    versionState = EnumName(capability.Version.State), version = capability.Version.Value,
                    intervalMsState = EnumName(capability.IntervalMs.State), intervalMs = capability.IntervalMs.Value,
                    maxBatchBytesState = EnumName(capability.MaxBatchBytes.State), maxBatchBytes = capability.MaxBatchBytes.Value });
            }
        }
    }

    private static SenderHandshakeStages GetSenderStages(long ordinal)
    {
        if (!SenderStages.TryGetValue(ordinal, out var stages))
            SenderStages.Add(ordinal, stages = new SenderHandshakeStages());
        return stages;
    }

    private static bool ValidSenderField(DirectTelemetryField<int> field) => field.State switch
    {
        DirectTelemetryFieldState.Unobserved =>
            field.JsonKind == DirectTelemetryJsonKind.Unobserved && field.Value is null,
        DirectTelemetryFieldState.Absent =>
            field.JsonKind == DirectTelemetryJsonKind.Missing && field.Value is null,
        DirectTelemetryFieldState.Null =>
            field.JsonKind == DirectTelemetryJsonKind.Null && field.Value is null,
        DirectTelemetryFieldState.Value =>
            field.JsonKind == DirectTelemetryJsonKind.Number && field.Value is > 0,
        DirectTelemetryFieldState.Invalid =>
            field.JsonKind is DirectTelemetryJsonKind.Object or DirectTelemetryJsonKind.Array or
                DirectTelemetryJsonKind.String or DirectTelemetryJsonKind.Number or DirectTelemetryJsonKind.Boolean &&
            field.Value is null,
        _ => false
    };

    private static bool ValidSenderCapability(DirectTelemetryCapabilitySnapshot capability, bool acknowledgement)
    {
        if (!ValidSenderField(capability.Version) || !ValidSenderField(capability.IntervalMs) ||
            !ValidSenderField(capability.MaxBatchBytes)) return false;
        bool unobserved = capability.Version.State == DirectTelemetryFieldState.Unobserved &&
            capability.IntervalMs.State == DirectTelemetryFieldState.Unobserved &&
            capability.MaxBatchBytes.State == DirectTelemetryFieldState.Unobserved;
        return capability.Outcome switch
        {
            DirectTelemetryCapabilityOutcome.Absent =>
                capability.ContainerKind == DirectTelemetryJsonKind.Missing && unobserved &&
                (acknowledgement ? capability.Selected is null : capability.Selected == false),
            DirectTelemetryCapabilityOutcome.Supported =>
                capability.ContainerKind == DirectTelemetryJsonKind.Object &&
                capability.Version.Value == SessionTelemetryV2.Version &&
                capability.IntervalMs.Value == SessionTelemetryV2.IntervalMs &&
                capability.MaxBatchBytes.Value == SessionTelemetryV2.MaximumBatchBytes &&
                (acknowledgement ? capability.Selected is null : capability.Selected == true),
            DirectTelemetryCapabilityOutcome.UnsupportedVersion =>
                capability.ContainerKind == DirectTelemetryJsonKind.Object && capability.Version.Value is > 0 &&
                capability.Version.Value != SessionTelemetryV2.Version &&
                capability.IntervalMs.State != DirectTelemetryFieldState.Unobserved &&
                capability.MaxBatchBytes.State != DirectTelemetryFieldState.Unobserved && capability.Selected is null,
            DirectTelemetryCapabilityOutcome.UnsupportedParameters =>
                capability.ContainerKind == DirectTelemetryJsonKind.Object &&
                capability.Version.Value == SessionTelemetryV2.Version &&
                capability.IntervalMs.Value is > 0 && capability.MaxBatchBytes.Value is > 0 &&
                (capability.IntervalMs.Value != SessionTelemetryV2.IntervalMs ||
                 capability.MaxBatchBytes.Value != SessionTelemetryV2.MaximumBatchBytes) && capability.Selected is null,
            _ => false
        };
    }

    private static bool ValidSenderInbound(DirectTelemetryObservation item)
    {
        if (item.LocalEndpoint != TelemetryEndpoint.Sender ||
            item.Direction != DirectTelemetryDirection.Inbound || item.ConnectionOrdinal <= 0 ||
            item.LocalAtNs < 0 || item.Status is not null || item.Terminal is not null ||
            !(item.Stage == DirectTelemetryStage.HelloAck && item.ControlType == DirectTelemetryControlType.Hello ||
              item.Stage == DirectTelemetryStage.SessionAccept && item.ControlType == DirectTelemetryControlType.SessionAccept))
            return false;
        if (item.Phase == DirectTelemetryPhase.ReadCompleted)
            return item.Provenance == DirectTelemetryProvenance.UninspectedWire &&
                item.Validation == DirectTelemetryValidation.Uninspected && item.Issue == DirectTelemetryIssue.None &&
                item.Capability is null;
        if (item.Phase != DirectTelemetryPhase.Validated ||
            item.Provenance != DirectTelemetryProvenance.ReceivedValidated) return false;
        if (item.Validation == DirectTelemetryValidation.Invalid)
            return item.Issue == DirectTelemetryIssue.OtherProtocolRejection && item.Capability is null;
        return item.Validation == DirectTelemetryValidation.Valid && item.Issue == DirectTelemetryIssue.None &&
            item.Capability is { } capability &&
            ValidSenderCapability(capability, item.Stage == DirectTelemetryStage.HelloAck);
    }

    private static void FinishDirect(DirectTelemetryObserver observer)
    {
        lock (DirectGate)
        {
            observer.Retire();
            DrainDirect(observer);
            var complete = observer.RetiredAndDrained && observer.DroppedCount == 0 &&
                observer.InvalidObservationCount == 0 && observer.RejectedAfterRetireCount == 0 &&
                !observer.CountSaturated && Volatile.Read(ref directObserverFailed) == 0 &&
                Volatile.Read(ref outputFailed) == 0;
            if (!complete) Interlocked.Exchange(ref directObserverFailed, 1);
            Emit(new { @event = "directTelemetryEvidence", scope = "senderControlWrites",
                producerFence = "senderRunCompleted", retiredAndDrained = observer.RetiredAndDrained,
                droppedCount = observer.DroppedCount.ToString(CultureInfo.InvariantCulture),
                invalidObservationCount = observer.InvalidObservationCount.ToString(CultureInfo.InvariantCulture),
                rejectedAfterRetireCount = observer.RejectedAfterRetireCount.ToString(CultureInfo.InvariantCulture),
                observer.CountSaturated, complete });
            var completeConnections = SenderStages.Where(pair => pair.Value.Complete).Select(pair => pair.Key).ToArray();
            var handshakeComplete = complete && completeConnections.Length == 1 &&
                SenderStages.Values.All(stages => !stages.Duplicate && !stages.Invalid && !stages.Broken);
            if (!handshakeComplete && (Volatile.Read(ref cancelled) == 0 ||
                SenderStages.Values.Any(stages => stages.Duplicate || stages.Invalid || stages.Broken)))
                Interlocked.Exchange(ref directObserverFailed, 1);
            Emit(new { @event = "directSenderHandshakeEvidence", schema = "redraincast.direct-sender-handshake.v1",
                scope = "senderControlHandshake", producerFence = "senderRunCompleted",
                retiredAndDrained = observer.RetiredAndDrained,
                droppedCount = observer.DroppedCount.ToString(CultureInfo.InvariantCulture),
                invalidObservationCount = observer.InvalidObservationCount.ToString(CultureInfo.InvariantCulture),
                rejectedAfterRetireCount = observer.RejectedAfterRetireCount.ToString(CultureInfo.InvariantCulture),
                observer.CountSaturated, complete = handshakeComplete });
        }
    }

    private static object ReceiverField(DirectTelemetryField<int> field) =>
        new { state = EnumName(field.State), kind = EnumName(field.JsonKind), value = field.Value };

    private static bool ValidSenderLocalIntake(DirectTelemetryObservation item) =>
        item.LocalEndpoint == TelemetryEndpoint.Sender && item.Direction == DirectTelemetryDirection.Inbound &&
        item.Phase == DirectTelemetryPhase.Consumed && item.Provenance == DirectTelemetryProvenance.ReceivedValidated &&
        ValidTelemetrySnapshot(item);

    private static object SenderLocalIntake(DirectTelemetryObservation item)
    {
        if (!ValidSenderLocalIntake(item)) throw new InvalidDataException("Invalid sender local intake observation.");
        return new { @event = "directSenderLocalIntake", schema = "redraincast.direct-sender-local-intake.v1",
            localEndpoint = "sender", direction = "receiverToSender", stage = EnumName(item.Stage),
            phase = "consumed", provenance = "receivedValidated", controlType = EnumName(item.ControlType),
            validation = "valid", issue = "none", connectionOrdinal = item.ConnectionOrdinal,
            localAtNs = item.LocalAtNs.ToString(CultureInfo.InvariantCulture),
            status = StatusSnapshot(item.Status), terminal = TerminalSnapshot(item.Terminal) };
    }

    private static bool SenderIntakeStagesComplete(IReadOnlyList<DirectTelemetryObservation> items,
        long ordinal, bool selected)
    {
        if (ordinal <= 0 || items.Any(item => !ValidSenderLocalIntake(item) || item.ConnectionOrdinal != ordinal))
            return false;
        if (!selected) return items.Count == 0;
        return TelemetryStopStagesComplete(items);
    }

    private static bool SenderIntakeFenceComplete(Task readerSettlement, bool producerCompleted, bool failed) =>
        readerSettlement.IsCompletedSuccessfully && producerCompleted && !failed;

    private static object SenderIntakeEvidence(DirectTelemetryObserver observer, long ordinal, Task readerSettlement,
        bool producerCompleted, bool failed, bool expectedStagesComplete, bool processIntegrity)
    {
        var complete = SenderIntakeFenceComplete(readerSettlement, producerCompleted, failed) &&
            ordinal > 0 && observer.RetiredAndDrained && observer.DroppedCount == 0 &&
            observer.InvalidObservationCount == 0 && observer.RejectedAfterRetireCount == 0 &&
            !observer.CountSaturated && expectedStagesComplete && processIntegrity;
        return new { @event = "directSenderLocalIntakeEvidence", schema = "redraincast.direct-sender-local-intake.v1",
            scope = "senderLocalTelemetryIntake", producerFence = "senderIntakeReaderSettlementAndProducerSeal",
            observerEnabled = true, connectionOrdinal = ordinal > 0 ? (long?)ordinal : null,
            readerSettlementSucceeded = readerSettlement.IsCompletedSuccessfully,
            producerCompleted, failed, retiredAndDrained = observer.RetiredAndDrained,
            droppedCount = observer.DroppedCount.ToString(CultureInfo.InvariantCulture),
            invalidObservationCount = observer.InvalidObservationCount.ToString(CultureInfo.InvariantCulture),
            rejectedAfterRetireCount = observer.RejectedAfterRetireCount.ToString(CultureInfo.InvariantCulture),
            observer.CountSaturated, expectedStagesComplete, complete };
    }

    private static void FinishSenderIntake(DirectTelemetryObserver observer, SenderPostAdmissionObservation intake)
    {
        lock (DirectGate)
        {
            // A returned seal budget is not settlement of the actual reader.
            if (intake.ConnectionOrdinal == 0 || intake.ReaderSettlement.IsCompleted) FinishDirect(observer);
            else DrainDirect(observer);
            var ordinal = intake.ConnectionOrdinal;
            var bound = SenderStages.Count == 1 && SenderStages.TryGetValue(ordinal, out var stages) &&
                stages.Complete && stages.Selected is not null;
            var expected = bound && SenderIntakeStagesComplete(SenderIntakeItems, ordinal,
                SenderStages[ordinal].Selected == true);
            var integrity = Volatile.Read(ref directObserverFailed) == 0 && Volatile.Read(ref outputFailed) == 0 &&
                Volatile.Read(ref senderReturned) != 0 && Volatile.Read(ref stopped) != 0 &&
                Volatile.Read(ref cancelled) == 0 && Volatile.Read(ref accepted) != 0 &&
                Volatile.Read(ref sourceTracks) == 6 && Volatile.Read(ref videoDisposed) != 0 &&
                Volatile.Read(ref audioDisposed) != 0;
            var evidence = JsonSerializer.SerializeToElement(SenderIntakeEvidence(observer, ordinal, intake.ReaderSettlement,
                intake.ProducerCompleted, intake.Failed, expected, integrity), JsonOptions);
            if (!evidence.GetProperty("complete").GetBoolean() &&
                (Volatile.Read(ref cancelled) == 0 || intake.ConnectionOrdinal != 0 && intake.Failed))
                Interlocked.Exchange(ref directObserverFailed, 1);
            Emit(evidence);
        }
    }

    private static bool ValidReceiverCapability(DirectTelemetryCapabilitySnapshot capability)
    {
        static bool Unobserved(DirectTelemetryField<int> field) =>
            field.State == DirectTelemetryFieldState.Unobserved &&
            field.JsonKind == DirectTelemetryJsonKind.Unobserved && field.Value is null;
        static bool Integer(DirectTelemetryField<int> field) =>
            field.State == DirectTelemetryFieldState.Value &&
            field.JsonKind == DirectTelemetryJsonKind.Number && field.Value is > 0;
        return capability.Outcome switch
        {
            DirectTelemetryCapabilityOutcome.Absent =>
                capability.ContainerKind == DirectTelemetryJsonKind.Missing &&
                Unobserved(capability.Version) && Unobserved(capability.IntervalMs) &&
                Unobserved(capability.MaxBatchBytes) && capability.Selected != true,
            DirectTelemetryCapabilityOutcome.Supported =>
                capability.ContainerKind == DirectTelemetryJsonKind.Object &&
                Integer(capability.Version) && capability.Version.Value == SessionTelemetryV2.Version &&
                Integer(capability.IntervalMs) && capability.IntervalMs.Value == SessionTelemetryV2.IntervalMs &&
                Integer(capability.MaxBatchBytes) && capability.MaxBatchBytes.Value == SessionTelemetryV2.MaximumBatchBytes,
            DirectTelemetryCapabilityOutcome.UnsupportedVersion =>
                capability.ContainerKind == DirectTelemetryJsonKind.Object &&
                Integer(capability.Version) && capability.Version.Value != SessionTelemetryV2.Version &&
                Unobserved(capability.IntervalMs) && Unobserved(capability.MaxBatchBytes) && capability.Selected != true,
            DirectTelemetryCapabilityOutcome.UnsupportedParameters =>
                capability.ContainerKind == DirectTelemetryJsonKind.Object &&
                Integer(capability.Version) && capability.Version.Value == SessionTelemetryV2.Version &&
                Integer(capability.IntervalMs) && Integer(capability.MaxBatchBytes) &&
                (capability.IntervalMs.Value != SessionTelemetryV2.IntervalMs ||
                 capability.MaxBatchBytes.Value != SessionTelemetryV2.MaximumBatchBytes) && capability.Selected != true,
            _ => false
        };
    }

    private static bool ValidReceiverObservation(DirectTelemetryObservation item)
    {
        if (item.LocalEndpoint != TelemetryEndpoint.Receiver || item.ConnectionOrdinal <= 0 ||
            item.LocalAtNs < 0 || item.Status is not null || item.Terminal is not null)
            return false;
        var inbound = item.Direction == DirectTelemetryDirection.Inbound;
        var setupInput = item.Stage == DirectTelemetryStage.HelloOffer && item.ControlType == DirectTelemetryControlType.Hello ||
            item.Stage == DirectTelemetryStage.SessionRequest && item.ControlType == DirectTelemetryControlType.SessionRequest;
        if (inbound && setupInput && item.Phase == DirectTelemetryPhase.ReadCompleted)
            return item.Provenance == DirectTelemetryProvenance.UninspectedWire &&
                item.Validation == DirectTelemetryValidation.Uninspected && item.Issue == DirectTelemetryIssue.None &&
                item.Capability is null;
        if (inbound && setupInput && item.Phase == DirectTelemetryPhase.Validated &&
            item.Validation == DirectTelemetryValidation.Invalid)
            return item.Provenance == DirectTelemetryProvenance.ReceivedValidated &&
                item.Issue is DirectTelemetryIssue.Unnegotiated or DirectTelemetryIssue.OtherProtocolRejection &&
                (item.Issue != DirectTelemetryIssue.Unnegotiated || item.Stage == DirectTelemetryStage.SessionRequest) &&
                item.Capability is null;
        if (item.Direction == DirectTelemetryDirection.Outbound && item.Stage == DirectTelemetryStage.Terminal &&
            item.ControlType == DirectTelemetryControlType.Reject && item.Phase == DirectTelemetryPhase.WriteCompleted)
            return item.Provenance == DirectTelemetryProvenance.LocalGeneratedValidated &&
                item.Validation == DirectTelemetryValidation.Valid && item.Issue == DirectTelemetryIssue.None &&
                item.Capability is null;
        var inboundValid = inbound && setupInput &&
            (item.Phase == DirectTelemetryPhase.Validated ||
             item.Stage == DirectTelemetryStage.SessionRequest && item.Phase == DirectTelemetryPhase.Consumed) &&
            item.Provenance == DirectTelemetryProvenance.ReceivedValidated;
        var outboundValid = item.Direction == DirectTelemetryDirection.Outbound &&
            item.Phase == DirectTelemetryPhase.WriteCompleted &&
            item.Provenance == DirectTelemetryProvenance.LocalGeneratedValidated &&
            (item.Stage == DirectTelemetryStage.HelloAck && item.ControlType == DirectTelemetryControlType.Hello ||
             item.Stage == DirectTelemetryStage.SessionAccept && item.ControlType == DirectTelemetryControlType.SessionAccept);
        if ((!inboundValid && !outboundValid) || item.Validation != DirectTelemetryValidation.Valid ||
            item.Issue != DirectTelemetryIssue.None || item.Capability is not { } capability ||
            !ValidReceiverCapability(capability))
            return false;
        return item.Stage is DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck
            ? capability.Selected is null
            : capability.Selected is not null &&
              capability.Selected.Value == (capability.Outcome == DirectTelemetryCapabilityOutcome.Supported);
    }

    private static bool ValidReceiverControlWrite(DirectTelemetryObservation item) =>
        item.LocalEndpoint == TelemetryEndpoint.Receiver && item.Direction == DirectTelemetryDirection.Outbound &&
        item.Phase == DirectTelemetryPhase.WriteCompleted &&
        item.Provenance == DirectTelemetryProvenance.LocalGeneratedValidated && ValidTelemetrySnapshot(item);

    private static bool ValidTelemetrySnapshot(DirectTelemetryObservation item)
    {
        if (item.ConnectionOrdinal <= 0 || item.LocalAtNs < 0 ||
            item.Validation != DirectTelemetryValidation.Valid || item.Issue != DirectTelemetryIssue.None ||
            item.Capability is not null)
            return false;
        if (item.Stage == DirectTelemetryStage.Status && item.ControlType == DirectTelemetryControlType.Status &&
            item.Status is { } status && item.Terminal is null)
            return status.Version == SessionTelemetryV2.Version && status.Sequence > 0 && status.AtNs >= 0 &&
                status.Dropped >= 0 && status.Coalesced >= 0 && status.Omitted >= 0 && status.Unsent >= 0 &&
                status.CurrentRows is >= 0 and <= SessionTelemetryV2.MaximumRows &&
                status.EventsRows is >= 0 and <= SessionTelemetryV2.MaximumRows;
        if (item.Stage != DirectTelemetryStage.Terminal ||
            item.ControlType is not (DirectTelemetryControlType.Stop or DirectTelemetryControlType.SessionEnd or
                DirectTelemetryControlType.Error) || item.Status is not null || item.Terminal is not { } terminal)
            return false;
        static bool Field<T>(DirectTelemetryField<T> field, DirectTelemetryJsonKind kind, bool allowNull = false)
            where T : struct => field.State switch
            {
                DirectTelemetryFieldState.Absent => field.JsonKind == DirectTelemetryJsonKind.Missing && field.Value is null,
                DirectTelemetryFieldState.Null => allowNull && field.JsonKind == DirectTelemetryJsonKind.Null && field.Value is null,
                DirectTelemetryFieldState.Value => field.JsonKind == kind && field.Value is not null,
                _ => false
            };
        return Field(terminal.FinalSequence, DirectTelemetryJsonKind.String, true) &&
            terminal.FinalSequence.Value is not <= 0 &&
            Field(terminal.CleanupSucceeded, DirectTelemetryJsonKind.Boolean) &&
            Field(terminal.FinalSkipReason, DirectTelemetryJsonKind.String) &&
            (terminal.FinalSkipReason.Value is not { } reason || Enum.IsDefined(reason)) &&
            !(terminal.FinalSequence.Value.HasValue && terminal.FinalSkipReason.Value.HasValue);
    }

    private static object? StatusSnapshot(DirectTelemetryStatusSnapshot? status) =>
        status is { } batch
            ? new { batch.Version, batch.Sequence, batch.AtNs, batch.Final, batch.Dropped, batch.Coalesced,
                batch.Omitted, batch.Unsent, batch.CurrentRows, batch.EventsRows,
                batch.HasFirstPressure, batch.HasFirstFailure } : null;

    private static object? TerminalSnapshot(DirectTelemetryTerminalSnapshot? terminal) =>
        terminal is { } end
            ? new
            {
                finalSequence = new { state = EnumName(end.FinalSequence.State), kind = EnumName(end.FinalSequence.JsonKind),
                    value = end.FinalSequence.Value?.ToString(CultureInfo.InvariantCulture) },
                cleanupSucceeded = new { state = EnumName(end.CleanupSucceeded.State),
                    kind = EnumName(end.CleanupSucceeded.JsonKind), value = end.CleanupSucceeded.Value },
                finalSkipReason = new { state = EnumName(end.FinalSkipReason.State), kind = EnumName(end.FinalSkipReason.JsonKind),
                    value = end.FinalSkipReason.Value is { } reason ? EnumName(reason) : null }
            } : null;

    private static object ReceiverControlWrite(DirectTelemetryObservation item)
    {
        if (!ValidReceiverControlWrite(item)) throw new InvalidDataException("Invalid receiver control observation.");
        return new { @event = "directReceiverControlWrite", schema = "redraincast.direct-receiver-control-write.v1",
            localEndpoint = "receiver", direction = "receiverToSender", stage = EnumName(item.Stage),
            phase = "writeCompleted", provenance = "localGeneratedValidated", controlType = EnumName(item.ControlType),
            validation = "valid", issue = "none", connectionOrdinal = item.ConnectionOrdinal,
            localAtNs = item.LocalAtNs.ToString(CultureInfo.InvariantCulture),
            status = StatusSnapshot(item.Status), terminal = TerminalSnapshot(item.Terminal) };
    }

    private static bool ReceiverControlStagesComplete(IReadOnlyList<DirectTelemetryObservation> items)
    {
        var groups = items.GroupBy(item => item.ConnectionOrdinal).ToArray();
        if (groups.Length != 1) return false;
        var setup = items.Where(ValidReceiverObservation).ToArray();
        var expected = new[]
        {
            (DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.ReadCompleted),
            (DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.Validated),
            (DirectTelemetryStage.HelloAck, DirectTelemetryPhase.WriteCompleted),
            (DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.ReadCompleted),
            (DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Validated),
            (DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Consumed),
            (DirectTelemetryStage.SessionAccept, DirectTelemetryPhase.WriteCompleted)
        };
        if (!setup.Select(item => (item.Stage, item.Phase)).SequenceEqual(expected) ||
            !items.Take(expected.Length).SequenceEqual(setup) ||
            setup.Any(item => item.Validation == DirectTelemetryValidation.Invalid))
            return false;
        var selected = setup[^1].Capability!.Value.Selected == true;
        if ((setup[2].Capability!.Value.Outcome == DirectTelemetryCapabilityOutcome.Supported) != selected ||
            setup[4].Capability!.Value.Selected != selected || setup[5].Capability!.Value.Selected != selected)
            return false;
        var writes = items.Where(item => !ValidReceiverObservation(item)).ToArray();
        if (writes.Any(item => !ValidReceiverControlWrite(item))) return false;
        if (!selected) return writes.Length == 0;
        return TelemetryStopStagesComplete(writes);
    }

    private static bool TelemetryStopStagesComplete(IReadOnlyList<DirectTelemetryObservation> writes)
    {
        if (writes.Count < 2 || writes[^1].ControlType != DirectTelemetryControlType.SessionEnd ||
            writes[^1].Terminal is not { } terminal)
            return false;
        var batches = writes.Take(writes.Count - 1).ToArray();
        for (var index = 0; index < batches.Length; index++)
            if (batches[index].Status is not { } batch || batch.Sequence != index + 1L ||
                batch.Final != (index == batches.Length - 1))
                return false;
        return terminal.FinalSequence.State == DirectTelemetryFieldState.Value &&
            terminal.FinalSequence.Value == batches[^1].Status!.Value.Sequence &&
            terminal.CleanupSucceeded.State == DirectTelemetryFieldState.Value &&
            terminal.CleanupSucceeded.Value == true &&
            terminal.FinalSkipReason.State == DirectTelemetryFieldState.Absent;
    }

    private static object ReceiverControlWriteEvidence(DirectTelemetryObserver observer, bool producerJoined,
        bool producerFailed, bool expectedStagesComplete, bool processIntegrity)
    {
        var complete = producerJoined && !producerFailed && observer.RetiredAndDrained &&
            observer.DroppedCount == 0 && observer.InvalidObservationCount == 0 &&
            observer.RejectedAfterRetireCount == 0 && !observer.CountSaturated &&
            expectedStagesComplete && processIntegrity;
        return new { @event = "directReceiverControlWriteEvidence", schema = "redraincast.direct-receiver-control-write.v1",
            scope = "receiverControlWrites", producerFence = "receiverControlWriteObservationCompletion",
            observerEnabled = true, producerJoined, retiredAndDrained = observer.RetiredAndDrained,
            controlWriteObservationFailed = producerFailed,
            droppedCount = observer.DroppedCount.ToString(CultureInfo.InvariantCulture),
            invalidObservationCount = observer.InvalidObservationCount.ToString(CultureInfo.InvariantCulture),
            rejectedAfterRetireCount = observer.RejectedAfterRetireCount.ToString(CultureInfo.InvariantCulture),
            observer.CountSaturated, expectedStagesComplete, complete };
    }

    private static void FinishReceiverDirect(DirectTelemetryObserver observer, ReceiverServer receiver, bool producerJoined)
    {
        // A timed-out actual write may still invoke its callback; never retire that live producer.
        if (producerJoined) observer.Retire();
        var items = new List<DirectTelemetryObservation>();
        while (observer.TryRead(out var item))
        {
            items.Add(item);
            if (ValidReceiverControlWrite(item))
            {
                Emit(ReceiverControlWrite(item));
                continue;
            }
            if (!ValidReceiverObservation(item))
            {
                Interlocked.Exchange(ref directObserverFailed, 1);
                continue;
            }
            object? capability = null;
            if (item.Capability is { } snapshot)
                capability = new { outcome = EnumName(snapshot.Outcome), containerKind = EnumName(snapshot.ContainerKind),
                    snapshot.Selected, version = ReceiverField(snapshot.Version), intervalMs = ReceiverField(snapshot.IntervalMs),
                    maxBatchBytes = ReceiverField(snapshot.MaxBatchBytes) };
            Emit(new { @event = "directReceiverHandshake", schema = "redraincast.direct-receiver-handshake.v1",
                localEndpoint = "receiver",
                direction = item.Direction == DirectTelemetryDirection.Inbound ? "senderToReceiver" : "receiverToSender",
                stage = EnumName(item.Stage), phase = EnumName(item.Phase), provenance = EnumName(item.Provenance),
                controlType = EnumName(item.ControlType), validation = EnumName(item.Validation), issue = EnumName(item.Issue),
                connectionOrdinal = item.ConnectionOrdinal, localAtNs = item.LocalAtNs.ToString(CultureInfo.InvariantCulture),
                capability });
        }
        var complete = producerJoined && observer.RetiredAndDrained && !receiver.HandshakeObservationFailed &&
            observer.DroppedCount == 0 && observer.InvalidObservationCount == 0 &&
            observer.RejectedAfterRetireCount == 0 && !observer.CountSaturated &&
            Volatile.Read(ref directObserverFailed) == 0 && Volatile.Read(ref outputFailed) == 0;
        if (!complete) Interlocked.Exchange(ref directObserverFailed, 1);
        Emit(new { @event = "directReceiverHandshakeEvidence", schema = "redraincast.direct-receiver-handshake.v1",
            scope = "receiverControlHandshake", producerFence = "receiverHandshakeObservationCompletion",
            retiredAndDrained = observer.RetiredAndDrained, handshakeObservationFailed = receiver.HandshakeObservationFailed,
            droppedCount = observer.DroppedCount.ToString(CultureInfo.InvariantCulture),
            invalidObservationCount = observer.InvalidObservationCount.ToString(CultureInfo.InvariantCulture),
            rejectedAfterRetireCount = observer.RejectedAfterRetireCount.ToString(CultureInfo.InvariantCulture),
            observer.CountSaturated, complete });
        var expectedStagesComplete = ReceiverControlStagesComplete(items);
        var controlComplete = complete && !receiver.ControlWriteObservationFailed && expectedStagesComplete &&
            Volatile.Read(ref sessionEndSent) != 0 && Volatile.Read(ref stopped) != 0 &&
            Volatile.Read(ref cancelled) == 0 && Volatile.Read(ref receiverDisposed) != 0 &&
            Volatile.Read(ref outputTracks) == 6;
        if (!producerJoined || receiver.ControlWriteObservationFailed ||
            Volatile.Read(ref stopped) != 0 && !controlComplete)
            Interlocked.Exchange(ref directObserverFailed, 1);
        Emit(ReceiverControlWriteEvidence(observer, producerJoined, receiver.ControlWriteObservationFailed,
            expectedStagesComplete, controlComplete));
    }

    public static async Task<int> RunAsync(string[] args)
    {
        using var hardDeadline = new Timer(_ => Environment.Exit(1), null, TimeSpan.FromSeconds(75), Timeout.InfiniteTimeSpan);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        abort = stop;
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var line in Output.Reader.ReadAllAsync())
                    await Console.Out.WriteLineAsync(line);
            }
            catch { Interlocked.Exchange(ref outputFailed, 1); stop.Cancel(); }
        });
        var playback = new ModeledPlayback();
        var ok = false;
        var receiverRole = false;
        var senderRole = false;
        string? failure = null;
        try
        {
            receiverRole = args.Length == 3 && args[0] == "receiver";
            senderRole = args.Length is 4 or 5 && args[0] == "sender";
            if (!receiverRole && !senderRole) throw new ArgumentException();
            senderIntakeEnabled = senderRole && args.Length == 5;
            if (senderIntakeEnabled && args[4] != "--observe-intake") throw new ArgumentException();
            var requestedRunId = args[receiverRole ? 1 : 2];
            var requestedScenario = args[receiverRole ? 2 : 3];
            if (!Regex.IsMatch(requestedRunId, @"\A[A-Za-z0-9_-]{1,64}\z") ||
                requestedScenario is not ("dual-track" or "telemetry-supported" or "telemetry-fallback" or
                    "telemetry-fault-strip-offer" or "telemetry-no-ack"))
                throw new ArgumentException();
            runId = requestedRunId;
            scenario = requestedScenario;
            if (senderIntakeEnabled && scenario is not ("dual-track" or "telemetry-supported" or "telemetry-fallback"))
                throw new ArgumentException();
            var runtime = RuntimeEvidence.Capture();
            if (receiverRole)
            {
                var observer = scenario is "telemetry-supported" or "telemetry-fallback"
                    ? new DirectTelemetryObserver() : null;
                var receiver = new ReceiverServer("V4 modeled harness", playback,
                    notice =>
                    {
                        if (notice.State == "Disconnected" && notice.Detail == "Sender stopped the cast.")
                        {
                            Interlocked.Exchange(ref sessionEndSent, 1);
                            Emit(new { @event = "sessionEndSent" });
                        }
                        if (notice.State == "Listening" && notice.Detail == "Cast resources released; ready for a new sender.")
                            Emit(new { @event = "sessionRetired" });
                    }, 0, IPAddress.Loopback, enableSessionTelemetry: scenario != "telemetry-fallback",
                    directTelemetryObserver: observer);
                Interlocked.Exchange(ref receiverStarted, 1);
                try
                {
                    receiver.Start(false);
                    await using var proxy = scenario is not ("telemetry-fault-strip-offer" or "telemetry-no-ack") ? null :
                        new TelemetryProxy(receiver.Port, scenario == "telemetry-fault-strip-offer", scenario == "telemetry-no-ack");
                    Emit(new { @event = "ready", role = "receiver", modeled = true, bindAddress = "127.0.0.1",
                        port = proxy?.Port ?? receiver.Port, protocol = RedrainCast.Receive.Core.Wire.Version, runtime.RuntimeVersion,
                        runtime.ProcessArchitecture, runtime.RuntimeDirectory, runtime.HostfxrPath });
                    await ReadCommands(stop, playback, () => !receiver.IsBusy);
                }
                finally
                {
                    try
                    {
                        await receiver.DisposeAsync();
                        Interlocked.Exchange(ref receiverDisposed, 1);
                        if (observer is not null)
                        {
                            var joined = false;
                            try
                            {
                                await receiver.ControlWriteObservationCompletion.WaitAsync(limit.Token);
                                joined = true;
                            }
                            finally { FinishReceiverDirect(observer, receiver, joined); }
                        }
                    }
                    catch
                    {
                        if (observer is not null) Interlocked.Exchange(ref directObserverFailed, 1);
                        throw;
                    }
                }
            }
            else if (senderRole &&
                     int.TryParse(args[1], out var port) && port is > 0 and <= 65535)
            {
                var noOffer = scenario is "dual-track" or "telemetry-fallback";
                var direct = noOffer || scenario == "telemetry-supported";
                await using var proxy = direct ? null : new TelemetryProxy(port, false, false);
                var observer = direct ? new DirectTelemetryObserver() : null;
                var intake = senderIntakeEnabled ? new SenderPostAdmissionObservation(observer!) : null;
                var reportDirectory = Path.Combine("artifacts", "v3-harness-reports", Guid.NewGuid().ToString("N"));
                var reports = noOffer ? null :
                    new TelemetryReportWorker(new TelemetryFailureReportStore(reportDirectory));
                try
                {
                var sender = new SenderSession(reports) { ControlObserver = observer, IntakeObservation = intake };
                if (intake is not null)
                    Emit(new { @event = "directSenderLocalIntakeConfiguration", schema = "redraincast.direct-sender-local-intake.v1",
                        enabled = true, sinkBinding = "sameObserverAsControlObserver" });
                Emit(new { @event = "ready", role = "sender", modeled = true, connectAddress = "127.0.0.1",
                    protocol = RedrainCast.Receive.Core.Wire.Version, runtime.RuntimeVersion, runtime.ProcessArchitecture, runtime.RuntimeDirectory,
                    runtime.HostfxrPath, telemetryWorkerEnabled = reports is not null });
                Interlocked.Exchange(ref senderStarted, 1);
                var run = sender.RunAsync(new(IPAddress.Loopback, proxy?.Port ?? port, "V4 modeled harness", false),
                    new(MaxSize: 640, MaxFps: 60, EnableAudio: true, AudioCodec: "raw"), new ModeledVideo(),
                    state =>
                    {
                        if (observer is not null) DrainDirect(observer);
                        State(state);
                    }, stop.Token, new ModeledAudio());
                var commands = ReadCommands(stop, null, null);
                try
                {
                    var completed = await Task.WhenAny(run, commands);
                    if (completed == commands) await commands;
                    await run;
                    Interlocked.Exchange(ref senderReturned, 1);
                }
                catch
                {
                    stop.Cancel();
                    try { await run; Interlocked.Exchange(ref senderReturned, 1); } catch { }
                    throw;
                }
                finally
                {
                    if (observer is not null)
                    {
                        if (run.IsCompleted && intake is not null)
                        {
                            try
                            {
                                if (intake.ConnectionOrdinal != 0)
                                    await intake.ReaderSettlement.WaitAsync(limit.Token);
                            }
                            finally { FinishSenderIntake(observer, intake); }
                        }
                        else if (run.IsCompleted) FinishDirect(observer);
                        else Interlocked.Exchange(ref directObserverFailed, 1);
                    }
                }
                }
                finally
                {
                    if (reports is not null) await reports.DisposeAsync();
                    if (Directory.Exists(reportDirectory)) Directory.Delete(reportDirectory, recursive: true);
                }
            }
            else throw new ArgumentException();

            if (limit.IsCancellationRequested) throw new TimeoutException("Harness exceeded 60 seconds.");
            if (Volatile.Read(ref cancelled) == 0 && (Volatile.Read(ref stopped) == 0 ||
                (senderRole && (Volatile.Read(ref accepted) == 0 || Volatile.Read(ref sourceTracks) != 6)) ||
                (receiverRole && (Volatile.Read(ref sessionEndSent) == 0 || Volatile.Read(ref outputTracks) != 6))))
                throw new InvalidOperationException();
            ok = Volatile.Read(ref cancelled) == 0;
        }
        catch (Exception error)
        {
            if (!(error is OperationCanceledException && Volatile.Read(ref cancelled) != 0 &&
                  !limit.IsCancellationRequested && Volatile.Read(ref outputFailed) == 0))
                failure = limit.IsCancellationRequested ? "timeout" :
                    Volatile.Read(ref outputFailed) != 0 ? "output" : error.GetType().Name;
        }
        finally { stop.Cancel(); }
        if (Volatile.Read(ref outputFailed) != 0) { ok = false; failure = "output"; }
        if (Volatile.Read(ref directObserverFailed) != 0) { ok = false; failure ??= "direct-observer"; }
        var resourcesDisposed = (Volatile.Read(ref senderStarted) == 0 ||
                       Volatile.Read(ref videoDisposed) != 0 && Volatile.Read(ref audioDisposed) != 0) &&
                      (Volatile.Read(ref receiverStarted) == 0 ||
                       Volatile.Read(ref receiverDisposed) != 0 && (!playback.Opened || playback.Disposed));
        var cleanup = !resourcesDisposed ? "incomplete" :
            Volatile.Read(ref senderStarted) != 0 && Volatile.Read(ref senderReturned) == 0 ? "unknown" : "complete";
        if (cleanup != "complete") { ok = false; failure ??= "cleanup"; }
        var status = ok ? "pass" : failure is null && Volatile.Read(ref cancelled) != 0 ? "cancelled" : "fail";
        var completeness = status == "pass" ? (senderRole ? "partial" : "complete") : "incomplete";
        Emit(new { @event = "result", status, completeness, cleanup, error = failure });
        Output.Writer.TryComplete();
        try { await writer.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { return 1; }
        return ok && Volatile.Read(ref outputFailed) == 0 ? 0 : 1;
    }

    private static void State(string state)
    {
        if (state == "Initializing capture")
        {
            Interlocked.Exchange(ref accepted, 1);
            Emit(new { @event = "sessionAccepted" });
        }
        else if (state == "Streaming" || state == "Stopping") Emit(new { @event = "state", state });
        else
        {
            var complete = Regex.Match(state, @"\ARecovery COMPLETE: track=([12]), generation=([0-9]+), ptsUs=([0-9]+)\z");
            var key = Regex.Match(state, @"\ARecovery decoded KEY: generation=([0-9]+), keyPtsUs=([0-9]+), sourceAgeUs=-?[0-9]+, track=1\z");
            if (complete.Success)
                Emit(new { @event = "recoveryComplete", track = int.Parse(complete.Groups[1].Value, CultureInfo.InvariantCulture),
                    generation = uint.Parse(complete.Groups[2].Value, CultureInfo.InvariantCulture), ptsUs = complete.Groups[3].Value });
            else if (key.Success)
                Emit(new { @event = "recoveryKeyDecoded", track = 1,
                    generation = uint.Parse(key.Groups[1].Value, CultureInfo.InvariantCulture), ptsUs = key.Groups[2].Value });
        }
    }

    private static async Task ReadCommands(CancellationTokenSource stop, ModeledPlayback? playback, Func<bool>? canStop)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (!stop.IsCancellationRequested)
        {
            var line = await ReadLine(stop.Token);
            if (line is null) throw new EndOfStreamException();
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException();
            var properties = root.EnumerateObject().Select(p => p.Name).ToArray();
            if (properties.Length != properties.Distinct(StringComparer.Ordinal).Count() ||
                properties.Any(p => p is not ("command" or "id" or "track"))) throw new ArgumentException();
            var id = root.GetProperty("id").GetString();
            if (id is null || !Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,64}\z") || ids.Count >= 1024 || !ids.Add(id))
                throw new ArgumentException();
            var command = root.GetProperty("command").GetString();
            if (command == "cancel" && properties.Length == 2)
            {
                Emit(new { @event = "ack", id, command });
                Interlocked.Exchange(ref cancelled, 1);
                stop.Cancel();
                return;
            }
            if (command == "stop" && properties.Length == 2 && (canStop is null || canStop()))
            {
                Emit(new { @event = "ack", id, command });
                Interlocked.Exchange(ref stopped, 1);
                stop.Cancel();
                return;
            }
            if (command == "fail" && playback is not null &&
                properties.Length == 3 && root.TryGetProperty("track", out var track) && track.TryGetInt32(out var trackId) && trackId is 1 or 2)
            {
                playback.FailNext(trackId, id);
                continue;
            }
            if (command == "release" && playback is not null &&
                properties.Length == 3 && root.TryGetProperty("track", out var releasedTrack) &&
                releasedTrack.TryGetInt32(out var releasedId) && releasedId is 1 or 2 &&
                playback.Release(releasedId, id))
            {
                continue;
            }
            throw new ArgumentException();
        }
    }

    private static async Task<string?> ReadLine(CancellationToken token)
    {
        var one = new byte[1];
        var bytes = new byte[4096];
        var length = 0;
        while (true)
        {
            if (await Input.ReadAsync(one.AsMemory(), token) == 0)
                return length == 0 ? null : throw new EndOfStreamException();
            if (one[0] == '\n')
            {
                if (length > 0 && bytes[length - 1] == '\r') length--;
                return new UTF8Encoding(false, true).GetString(bytes, 0, length);
            }
            if (length == bytes.Length) throw new InvalidDataException();
            bytes[length++] = one[0];
        }
    }

    public static long NowUs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    public static void PacketEvent(string kind, Packet packet, int incarnation) => Emit(new
    {
        @event = kind, packet.Session, packet.Track, packet.Generation, incarnation, ptsUs = Timestamp(packet.PtsUs), packet.Flags,
        payloadLength = packet.Payload.Length, payloadSha256 = Convert.ToHexString(SHA256.HashData(packet.Payload)).ToLowerInvariant()
    });
    public static string Timestamp(long value) => value.ToString(CultureInfo.InvariantCulture);
    public static void MarkSource(int track) => Interlocked.Or(ref sourceTracks, 1 << track);
    public static void MarkOutput(int track) => Interlocked.Or(ref outputTracks, 1 << track);
    public static void SourceDisposed(int track)
    {
        if (track == 1) Interlocked.Exchange(ref videoDisposed, 1);
        else Interlocked.Exchange(ref audioDisposed, 1);
        Emit(new { @event = "sourceDisposed", track });
    }
}

internal sealed class RuntimeEvidenceUnavailableException : Exception { }

internal sealed record RuntimeEvidence(string RuntimeVersion, string ProcessArchitecture,
    string RuntimeDirectory, string HostfxrPath)
{
    public static RuntimeEvidence Capture()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("REDRAINCAST_TEST_FORCE_HOSTFXR_UNAVAILABLE") == "1")
            throw new RuntimeEvidenceUnavailableException();
        try
        {
            var version = Environment.Version.ToString();
            var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            var directory = RuntimeEnvironment.GetRuntimeDirectory();
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(architecture) ||
                string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                throw new RuntimeEvidenceUnavailableException();
            if (!GetModuleHandleEx(0, "hostfxr.dll", out var handle) || handle == IntPtr.Zero)
                throw new RuntimeEvidenceUnavailableException();
            try
            {
                var buffer = new StringBuilder(32768);
                var length = GetModuleFileName(handle, buffer, buffer.Capacity);
                if (length <= 0 || length >= buffer.Capacity) throw new RuntimeEvidenceUnavailableException();
                var path = buffer.ToString();
                if (!Path.IsPathFullyQualified(path) ||
                    !string.Equals(Path.GetFileName(path), "hostfxr.dll", StringComparison.OrdinalIgnoreCase))
                    throw new RuntimeEvidenceUnavailableException();
                using var process = Process.GetCurrentProcess();
                var modules = process.Modules.Cast<ProcessModule>()
                    .Where(module => string.Equals(module.ModuleName, "hostfxr.dll", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (modules.Length != 1 || modules[0].BaseAddress != handle ||
                    !string.Equals(Path.GetFullPath(modules[0].FileName), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    throw new RuntimeEvidenceUnavailableException();
                using var readable = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return new(version, architecture, directory, path);
            }
            finally
            {
                if (!FreeLibrary(handle)) throw new RuntimeEvidenceUnavailableException();
            }
        }
        catch (RuntimeEvidenceUnavailableException) { throw; }
        catch (Exception) { throw new RuntimeEvidenceUnavailableException(); }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, string moduleName, out IntPtr module);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern int GetModuleFileName(IntPtr module, StringBuilder path, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
}

internal sealed class ModeledPlayback : IPlaybackFactory, IStreamRecoveryPlayback, IVideoPlaybackProgress
{
    private readonly object faultGate = new();
    private int failVideo, failAudio, everVideo, videoHeld, audioHeld, videoIncarnation, audioIncarnation;
    private TaskCompletionSource? videoHold, audioHold;
    private long key = -1, decodedKey = -1, presentedKey = -1, cutoff = -1, firstAudio = -1, presentedAudio = -1, position = -1;
    public string Description => "Synthetic modeled output, not native playback";
    public bool SupportsVideoRotation => true;
    public bool SupportsStreamRecovery => true;
    public bool SupportsIndependentVideoClock => true;
    public ReceiverOptionCapabilities ReceiverOptions => ReceiverOptionCapabilities.Implemented;
    public long? DecodedRecoveryKeyPtsUs => Value(Interlocked.Read(ref decodedKey));
    public long? FirstRecoverySourceAudioPtsUs => Value(Interlocked.Read(ref firstAudio));
    public long? PresentedRecoveryKeyPtsUs => Value(Interlocked.Read(ref presentedKey));
    public long? PresentedRecoverySourceAudioPtsUs => Value(Interlocked.Read(ref presentedAudio));
    public long? AudioRecoveryPositionUs => SourcePositionUs;
    public long? SourcePositionUs => Value(Interlocked.Read(ref position));
    public bool HasPresentedVideo => PresentedRecoveryKeyPtsUs is not null;
    public bool HasEverPresentedVideo => Volatile.Read(ref everVideo) != 0;
    public bool Opened { get; private set; }
    public bool Disposed { get; private set; }

    public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token)
    {
        Opened = true;
        Harness.Emit(new { @event = "open", request.VideoCodec, request.AudioCodec, request.Tracks });
        return ValueTask.FromResult<IPlayback>(this);
    }

    public async ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token)
    {
        var incarnation = JsonObject.Number(configuration.Object(), "incarnation");
        if (incarnation <= 0) throw new InvalidOperationException("Invalid modeled lane incarnation.");
        if (configuration.Track == 1) Volatile.Write(ref videoIncarnation, incarnation);
        else Volatile.Write(ref audioIncarnation, incarnation);
        if (configuration.Track == 1) { Interlocked.Exchange(ref decodedKey, -1); Interlocked.Exchange(ref presentedKey, -1); }
        else { Interlocked.Exchange(ref firstAudio, -1); Interlocked.Exchange(ref presentedAudio, -1); }
        Harness.PacketEvent("config", configuration, incarnation);
        var hold = configuration.Track == 1 ? Volatile.Read(ref videoHold) : Volatile.Read(ref audioHold);
        if (midstream && hold is not null)
        {
            if (configuration.Track == 1) Volatile.Write(ref videoHeld, 1);
            else Volatile.Write(ref audioHeld, 1);
            Harness.Emit(new { @event = "recoveryHeld", track = configuration.Track, configuration.Generation, incarnation });
            await hold.Task.WaitAsync(token);
        }
    }
    public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
    public ValueTask ConfigureAsync(Packet configuration, CancellationToken token) => ValueTask.CompletedTask;
    public void SetRecoveryKey(long pts)
    {
        if (Interlocked.Exchange(ref key, pts) != pts)
        {
            Interlocked.Exchange(ref decodedKey, -1);
            Interlocked.Exchange(ref presentedKey, -1);
        }
    }
    public ValueTask RetireRecoveryTrackAsync(uint track)
    {
        if (track is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(track));
        // The core joins the track's modeled operations before calling this.
        if (track == 1)
        {
            Interlocked.Exchange(ref decodedKey, -1);
            Interlocked.Exchange(ref presentedKey, -1);
            Interlocked.Exchange(ref key, -1);
        }
        else
        {
            Interlocked.Exchange(ref firstAudio, -1);
            Interlocked.Exchange(ref presentedAudio, -1);
            Interlocked.Exchange(ref position, -1);
            Interlocked.Exchange(ref cutoff, -1);
        }
        return ValueTask.CompletedTask;
    }
    public void SetAudioRecoveryCutoff(long pts) => Interlocked.Exchange(ref cutoff, pts);
    public void FailNext(int track, string id)
    {
        lock (faultGate)
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (track == 1)
            {
                if (Interlocked.CompareExchange(ref videoHold, hold, null) is not null) throw new InvalidOperationException();
                Harness.Emit(new { @event = "armed", id, track });
                Interlocked.Exchange(ref failVideo, 1);
            }
            else
            {
                if (Interlocked.CompareExchange(ref audioHold, hold, null) is not null) throw new InvalidOperationException();
                Harness.Emit(new { @event = "armed", id, track });
                Interlocked.Exchange(ref failAudio, 1);
            }
        }
    }
    public bool Release(int track, string id)
    {
        lock (faultGate)
        {
            if (track == 1 ? Interlocked.Exchange(ref videoHeld, 0) == 0 : Interlocked.Exchange(ref audioHeld, 0) == 0)
                return false;
            var hold = track == 1 ? Interlocked.Exchange(ref videoHold, null) : Interlocked.Exchange(ref audioHold, null);
            if (hold is null) return false;
            Harness.Emit(new { @event = "ack", id, command = "release", track });
            return hold.TrySetResult();
        }
    }

    public ValueTask PresentAsync(Packet packet, CancellationToken token)
    {
        var incarnation = packet.Track == 1 ? Volatile.Read(ref videoIncarnation) : Volatile.Read(ref audioIncarnation);
        if (packet.Track == 1 && Interlocked.Exchange(ref failVideo, 0) != 0 ||
            packet.Track == 2 && Interlocked.Exchange(ref failAudio, 0) != 0)
        {
            Harness.PacketEvent("injectedFailure", packet, incarnation);
            throw new InvalidOperationException("Injected modeled playback failure");
        }
        Harness.PacketEvent("packet", packet, incarnation);
        Harness.MarkOutput((int)packet.Track);
        if (packet.Track == 1 && (packet.Flags & 1) != 0)
        {
            Interlocked.Exchange(ref decodedKey, Interlocked.Read(ref key));
            Interlocked.Exchange(ref presentedKey, Interlocked.Read(ref key));
            Volatile.Write(ref everVideo, 1);
        }
        else if (packet.Track == 2)
        {
            var frames = packet.Payload.Length / 4;
            var currentCutoff = Interlocked.Read(ref cutoff);
            var skip = currentCutoff < 0 ? 0 : RecoveryAudio.Skip(packet.PtsUs, currentCutoff, frames);
            if (skip < frames)
            {
                var pts = packet.PtsUs + skip * 1_000_000L / 48000;
                Interlocked.Exchange(ref position, pts);
                Interlocked.CompareExchange(ref firstAudio, pts, -1);
                Interlocked.CompareExchange(ref presentedAudio, pts, -1);
            }
        }
        return ValueTask.CompletedTask;
    }
    public ValueTask DisposeAsync() { Disposed = true; Harness.Emit(new { @event = "playbackDisposed" }); return ValueTask.CompletedTask; }
    private static long? Value(long value) => value >= 0 ? value : null;
}

internal sealed class ModeledVideo : IRecoverableVideoSource
{
    private static readonly byte[] Configuration = Convert.FromHexString("000000016742001EF40501ED000000016880");
    private static readonly byte[] Key = Convert.FromHexString("000000016588");
    private static readonly byte[] Delta = Convert.FromHexString("0000000141C0");
    private readonly Channel<bool> keys = Channel.CreateUnbounded<bool>();
    public string EncoderName => "Synthetic modeled H.264";
    public int Width => 640;
    public int Height => 480;
    public bool SupportsStreamRecovery => true;
    public ValueTask RequestKeyFrameAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        keys.Writer.TryWrite(true);
        return ValueTask.CompletedTask;
    }
    public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
    {
        keys.Writer.TryWrite(true);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await timer.WaitForNextTickAsync(token))
        {
            var bytes = keys.Reader.TryRead(out _) ? Key : Delta;
            var pts = Harness.NowUs();
            Harness.MarkSource(1);
            Harness.Emit(new { @event = "source", track = 1, ptsUs = Harness.Timestamp(pts), payloadLength = bytes.Length, payloadSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() });
            yield return new(bytes, pts, Configuration);
        }
    }
    public ValueTask DisposeAsync() { Harness.SourceDisposed(1); return ValueTask.CompletedTask; }
}

internal sealed class ModeledAudio : IAudioSource
{
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly byte[] Pcm = Enumerable.Range(0, 960 * 4).Select(i => (byte)(i % 251 + 1)).ToArray();
    public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(
        ("codec", "raw"), ("sampleRate", 48000), ("channels", 2),
        ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
    public void BeginTransmission() => started.TrySetResult();
    public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
    {
        await started.Task.WaitAsync(token);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync(token))
        {
            var pts = Harness.NowUs();
            Harness.MarkSource(2);
            Harness.Emit(new { @event = "source", track = 2, ptsUs = Harness.Timestamp(pts), payloadLength = Pcm.Length, payloadSha256 = Convert.ToHexString(SHA256.HashData(Pcm)).ToLowerInvariant() });
            yield return new(Pcm, pts);
        }
    }
    public ValueTask DisposeAsync() { Harness.SourceDisposed(2); return ValueTask.CompletedTask; }
}
