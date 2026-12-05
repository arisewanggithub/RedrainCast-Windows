using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public enum TelemetryLocalFailure { None, Startup, Capture, Receiver, Watchdog, Cleanup }

/// <summary>Immutable bounded encoded revision, safe to hand to a serial storage worker.</summary>
public sealed class TelemetryReportSnapshot
{
    private readonly byte[] payload;
    internal TelemetryReportSnapshot(Guid reportId, int revision, byte[] payload)
    {
        ReportId = reportId;
        Revision = revision;
        this.payload = payload;
    }

    public Guid ReportId { get; }
    public int Revision { get; }
    public bool Final => Revision == 2;
    public byte[] CopyPayload() => payload.ToArray();
    internal ReadOnlySpan<byte> Payload => payload;
}

/// <summary>
/// Single owner; no disk I/O on admission. Receiver metadata requires negotiation; local
/// sender metadata does not. Wire framing and session ownership remain the caller's responsibility.
/// </summary>
public sealed class ReceiverTelemetryIntake
{
    public const int RollingMaximumBytes = 480 * 1024;
    public const int MaximumRetainedBytes = 2 * (3 * RollingMaximumBytes + SessionTelemetryV2.MaximumBatchBytes);
    public const long WindowNs = 60_000_000_000;
    public const long PostTriggerWindowNs = 10_000_000_000;
    private sealed class Block(long sequence, long arrivalNs, byte[] payload)
    {
        public long Sequence { get; } = sequence;
        public long ArrivalNs { get; } = arrivalNs;
        public byte[] Payload { get; } = payload;
        public bool Pinned { get; set; }
    }
    private TelemetryEvidenceTracker evidence;
    private readonly ReceiverTelemetryIntake? sender;
    private readonly Queue<Block> blocks = new();
    private readonly List<Block> frozen = [];
    private readonly long session;
    private int retainedBytes;
    private int rollingBytes;
    private int postTriggerBytes;
    private long lastArrivalNs;
    private long truncated;
    private long triggerNs;
    private Block? finalBlock;
    private bool triggered;
    private bool finished;
    private long localPressureCount;
    private readonly Guid reportId = Guid.NewGuid();
    private bool initialSubmitted;
    private bool windowSubmitted;
    private TelemetryLocalFailure failure;
    private TelemetryRow? firstPressure;
    private TelemetryRow? firstFailure;

    public ReceiverTelemetryIntake(long session, bool negotiated)
        : this(session, negotiated, TelemetryEndpoint.Receiver) { }

    private ReceiverTelemetryIntake(long session, bool negotiated, TelemetryEndpoint endpoint)
    {
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        this.session = session;
        evidence = new(endpoint, negotiated);
        if (endpoint == TelemetryEndpoint.Receiver)
            sender = new(session, true, TelemetryEndpoint.Sender);
    }

    public int RetainedBytes => retainedBytes + (sender?.RetainedBytes ?? 0);
    public int RetainedPublications => frozen.Count + blocks.Count(block => !block.Pinned) +
        (finalBlock is null ? 0 : 1) + (sender?.RetainedPublications ?? 0);
    public TelemetryIncompleteReason IncompleteReasons => evidence.IncompleteReasons;
    public TelemetryIncompleteReason SenderIncompleteReasons => sender!.evidence.IncompleteReasons;

    internal void EnableReceiverTelemetry()
    {
        if (sender is null || finished || evidence.ControlLost ||
            evidence.IncompleteReasons != TelemetryIncompleteReason.Unsupported)
            throw new InvalidOperationException("Receiver telemetry negotiation is no longer available.");
        evidence = new(TelemetryEndpoint.Receiver, true);
    }

    public void AcceptStatus(Message message, long arrivalNs)
    {
        CheckArrival(arrivalNs);
        if (message.Type != MessageType.Status || message.Session != session ||
            message.Track != 0 || message.Generation != 0 || message.PtsUs != -1 || message.Flags != 0)
            throw new FormatException("Invalid receiver telemetry control envelope.");
        AcceptPayload(message.Payload, arrivalNs);
    }

    public void AcceptSenderStatus(byte[] payload, long arrivalNs)
    {
        ArgumentNullException.ThrowIfNull(payload);
        CheckArrival(arrivalNs);
        sender!.AcceptPayload(payload, arrivalNs);
        lastArrivalNs = arrivalNs;
        Evict(arrivalNs);
        if (!triggered && sender.triggered) Trigger(arrivalNs);
    }

    /// <summary>Local final reference and cleanup outcome, supplied after actual sender cleanup.</summary>
    public void AcceptSenderTerminal(JsonElement terminal, long arrivalNs)
    {
        CheckArrival(arrivalNs);
        sender!.CheckArrival(arrivalNs);
        sender.evidence.AcceptTerminal(terminal);
        sender.lastArrivalNs = arrivalNs;
        lastArrivalNs = arrivalNs;
        Evict(arrivalNs);
        if (!triggered && sender.evidence.Terminal?.CleanupSucceeded == false) Trigger(arrivalNs);
    }

    private void AcceptPayload(byte[] payload, long arrivalNs)
    {
        CheckArrival(arrivalNs);
        var batch = evidence.Accept(payload);
        var block = new Block(batch.Sequence, arrivalNs, payload.ToArray());
        if (batch.Final) finalBlock = block;
        else
        {
            blocks.Enqueue(block);
            rollingBytes += block.Payload.Length;
        }
        retainedBytes += block.Payload.Length;
        firstPressure ??= batch.FirstPressure;
        firstFailure ??= batch.FirstFailure;
        lastArrivalNs = arrivalNs;
        Evict(arrivalNs);
        if (!triggered && (batch.FirstPressure is not null || batch.FirstFailure is not null))
            Trigger(arrivalNs);
        else if (triggered && !windowSubmitted && !batch.Final && arrivalNs - triggerNs <= PostTriggerWindowNs &&
            postTriggerBytes <= RollingMaximumBytes - block.Payload.Length)
        {
            Pin(block);
            postTriggerBytes += block.Payload.Length;
        }
    }

    public void AcceptTerminal(Message message, long arrivalNs)
    {
        CheckArrival(arrivalNs);
        if (message.Type is not (MessageType.Stop or MessageType.SessionEnd or MessageType.Error) ||
            message.Session != session || message.Track != 0 || message.Generation != 0 ||
            message.PtsUs != -1 || message.Flags != 0)
            throw new FormatException("Invalid receiver telemetry terminal envelope.");
        // The caller's admitted Wire validates terminal control JSON before dispatch.
        evidence.AcceptTerminal(message.Json());
        lastArrivalNs = arrivalNs;
        Evict(arrivalNs);
        if (!triggered && (message.Type == MessageType.Error || evidence.Terminal?.CleanupSucceeded == false))
            Trigger(arrivalNs);
    }

    public void MarkControlLost(long nowNs)
    {
        CheckArrival(nowNs);
        evidence.MarkControlLost();
        lastArrivalNs = nowNs;
        Evict(nowNs);
        if (!triggered) Trigger(nowNs);
    }

    public void MarkLocalFailure(TelemetryLocalFailure cause, long nowNs)
    {
        CheckArrival(nowNs);
        if (!Enum.IsDefined(cause) || cause == TelemetryLocalFailure.None)
            throw new ArgumentOutOfRangeException(nameof(cause));
        if (failure == TelemetryLocalFailure.None) failure = cause;
        lastArrivalNs = nowNs;
        Evict(nowNs);
        if (!triggered) Trigger(nowNs);
    }

    public void MarkLocalPressure(long nowNs) => MarkLocalPressure(nowNs, 1);

    public void MarkLocalPressure(long nowNs, long count)
    {
        CheckArrival(nowNs);
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        localPressureCount = checked(localPressureCount + count);
        lastArrivalNs = nowNs;
        Evict(nowNs);
        if (!triggered) Trigger(nowNs);
    }

    /// <summary>
    /// Seals a final local report once. A clean cast without observed pressure/failure returns
    /// null deliberately. Report finality is not receiver-evidence completeness.
    /// </summary>
    public byte[]? Finish(long nowNs) => FinishSnapshot(nowNs)?.CopyPayload();

    /// <summary>
    /// Returns initial and post-window revisions once each. Call immediately after admission
    /// and periodically on the intake owner; this never seals producer admission.
    /// </summary>
    public TelemetryReportSnapshot? TakePendingSnapshot(long nowNs)
    {
        CheckArrival(nowNs);
        Evict(nowNs);
        sender?.Evict(nowNs);
        lastArrivalNs = nowNs;
        if (!triggered) return null;
        var revision = !initialSubmitted ? 0 :
            !windowSubmitted && nowNs - triggerNs >= PostTriggerWindowNs ? 1 : -1;
        if (revision < 0) return null;
        var snapshot = EncodeSnapshot(revision, revision == 1);
        if (revision == 0) initialSubmitted = true;
        else
        {
            windowSubmitted = true;
            if (sender is not null) sender.windowSubmitted = true;
        }
        return snapshot;
    }

    public TelemetryReportSnapshot? FinishSnapshot(long nowNs)
    {
        CheckArrival(nowNs);
        Evict(nowNs);
        sender?.Evict(nowNs);
        finished = true;
        if (sender is not null) sender.finished = true;
        if (!triggered) return null;
        return EncodeSnapshot(2, nowNs - triggerNs >= PostTriggerWindowNs);
    }

    private TelemetryReportSnapshot EncodeSnapshot(int revision, bool windowClosed)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 2);
            writer.WriteNumber("revision", revision);
            writer.WriteBoolean("final", revision == 2);
            writer.WriteBoolean("windowClosed", windowClosed);
            writer.WriteNumber("localFailure", (int)failure);
            writer.WriteBoolean("localPressure", localPressureCount > 0);
            writer.WriteString("localPressureCount", Decimal(localPressureCount));
            writer.WriteBoolean("receiverComplete", evidence.Complete);
            writer.WriteNumber("receiverIncompleteReasons", (int)evidence.IncompleteReasons);
            writer.WriteString("missingPublications", Decimal(evidence.MissingPublications));
            writer.WriteString("retentionOmitted", Decimal(truncated));
            WriteAnchor(writer, "firstPressure", firstPressure);
            WriteAnchor(writer, "firstFailure", firstFailure);
            WriteOptional(writer, "finalSequence", evidence.FinalSequence);
            WriteOptional(writer, "terminalSequence", evidence.Terminal?.FinalSequence);
            if (evidence.Terminal?.CleanupSucceeded is { } cleanup)
                writer.WriteBoolean("cleanupSucceeded", cleanup);
            else writer.WriteNull("cleanupSucceeded");
            if (evidence.Terminal?.FinalSkipReason is { } skip)
                writer.WriteNumber("finalSkipReason", (int)skip);
            else writer.WriteNull("finalSkipReason");
            var receiverBlocks = SelectReportBlocks(out var receiverOmitted);
            writer.WriteString("reportOmitted", Decimal(receiverOmitted));
            writer.WriteStartArray("receiver");
            foreach (var block in receiverBlocks) WriteBlock(writer, block);
            writer.WriteEndArray();
            if (sender is { } local)
            {
                writer.WriteBoolean("senderComplete", local.evidence.Complete);
                writer.WriteNumber("senderIncompleteReasons", (int)local.evidence.IncompleteReasons);
                writer.WriteString("senderMissingPublications", Decimal(local.evidence.MissingPublications));
                writer.WriteString("senderRetentionOmitted", Decimal(local.truncated));
                WriteAnchor(writer, "senderFirstPressure", local.firstPressure);
                WriteAnchor(writer, "senderFirstFailure", local.firstFailure);
                WriteOptional(writer, "senderFinalSequence", local.evidence.FinalSequence);
                WriteOptional(writer, "senderTerminalSequence", local.evidence.Terminal?.FinalSequence);
                if (local.evidence.Terminal?.CleanupSucceeded is { } localCleanup)
                    writer.WriteBoolean("senderCleanupSucceeded", localCleanup);
                else writer.WriteNull("senderCleanupSucceeded");
                if (local.evidence.Terminal?.FinalSkipReason is { } localSkip)
                    writer.WriteNumber("senderFinalSkipReason", (int)localSkip);
                else writer.WriteNull("senderFinalSkipReason");
                var senderBlocks = local.SelectReportBlocks(out var senderOmitted);
                writer.WriteString("senderReportOmitted", Decimal(senderOmitted));
                writer.WriteStartArray("sender");
                foreach (var block in senderBlocks) WriteBlock(writer, block);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        var report = stream.ToArray();
        if (report.Length > TelemetryFailureReportStore.MaximumReportBytes)
            throw new InvalidOperationException("Telemetry report exceeded its byte bound.");
        return new(reportId, revision, report);
    }

    private static void WriteBlock(Utf8JsonWriter writer, Block block)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(Decimal(block.ArrivalNs));
        writer.WriteRawValue(block.Payload);
        writer.WriteEndArray();
    }

    private void Evict(long nowNs)
    {
        while (blocks.TryPeek(out var block) &&
            (rollingBytes > RollingMaximumBytes ||
                nowNs - block.ArrivalNs > WindowNs))
        {
            blocks.Dequeue();
            rollingBytes -= block.Payload.Length;
            if (!block.Pinned)
            {
                retainedBytes -= block.Payload.Length;
                truncated++;
            }
        }
    }

    private void Trigger(long nowNs)
    {
        if (triggered) return;
        triggered = true;
        triggerNs = nowNs;
        foreach (var block in blocks) Pin(block);
        sender?.Evict(nowNs);
        sender?.Trigger(nowNs);
    }

    private IReadOnlyList<Block> SelectReportBlocks(out long omitted)
    {
        var candidates = frozen.Concat(blocks.Where(block => !block.Pinned)).ToList();
        if (finalBlock is not null) candidates.Add(finalBlock);
        var selected = new HashSet<Block>();
        var available = (TelemetryFailureReportStore.MaximumReportBytes - 64 * 1024) / 2;
        void Select(Block block)
        {
            if (selected.Contains(block)) return;
            var size = block.Payload.Length + Decimal(block.ArrivalNs).Length + 6;
            if (size > available) return;
            available -= size;
            selected.Add(block);
        }
        if (finalBlock is not null) Select(finalBlock);
        if (frozen.Count > 0) Select(frozen[0]);
        foreach (var block in candidates.OrderByDescending(block => block.Sequence)) Select(block);
        omitted = candidates.Count - selected.Count;
        return selected.OrderBy(block => block.Sequence).ToArray();
    }

    private void Pin(Block block)
    {
        if (block.Pinned) return;
        block.Pinned = true;
        frozen.Add(block);
    }

    private void CheckArrival(long arrivalNs)
    {
        CheckActive();
        if (arrivalNs < lastArrivalNs || arrivalNs < 0) throw new ArgumentOutOfRangeException(nameof(arrivalNs));
    }

    private void CheckActive()
    {
        if (finished) throw new InvalidOperationException("Telemetry intake is sealed.");
    }

    private static string Decimal(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static void WriteOptional(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number) writer.WriteString(name, Decimal(number));
        else writer.WriteNull(name);
    }

    private static void WriteAnchor(Utf8JsonWriter writer, string name, TelemetryRow? row)
    {
        writer.WritePropertyName(name);
        if (row is null) { writer.WriteNullValue(); return; }
        writer.WriteStartArray();
        writer.WriteNumberValue(row.Kind);
        writer.WriteNumberValue(row.Stage);
        writer.WriteNumberValue(row.Track);
        writer.WriteNumberValue(row.Generation);
        writer.WriteStringValue(Decimal(row.AtNs));
        writer.WriteStringValue(Decimal(row.Value));
        writer.WriteStartArray();
        foreach (var value in row.Details) writer.WriteStringValue(Decimal(value));
        writer.WriteEndArray();
        writer.WriteEndArray();
    }
}
