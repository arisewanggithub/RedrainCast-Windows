using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

internal sealed class DiagnosticSequenceLoss
{
    private long count;
    private long first;
    private long last;
    private bool exact;

    public void Add(long sequence)
    {
        if (count == 0) { first = sequence; exact = true; }
        else if (last == long.MaxValue || sequence != last + 1) exact = false;
        last = sequence;
        count++;
    }

    public JsonObject Json() => JsonData.Object(("count", LiveDiagnosticBuffer.Decimal(count)),
        ("firstSeq", count == 0 ? null : LiveDiagnosticBuffer.Decimal(first)),
        ("lastSeq", count == 0 ? null : LiveDiagnosticBuffer.Decimal(last)), ("exactRange", count > 0 && exact));
}

/// <summary>Called only under the collector gate. No I/O, callbacks, or capacity waits.</summary>
internal sealed class LiveDiagnosticBuffer(string role, string captureId, string clockId,
    IReadOnlySet<string> flags)
{
    internal sealed record Item(long Sequence, byte[] Payload, int StagedBytes, bool Critical)
    {
        public int Bytes => Payload.Length;
    }
    private readonly Queue<Item> staged = new();
    private readonly LinkedList<Item> retained = new();
    private readonly DiagnosticSequenceLoss admissionLoss = new();
    private readonly DiagnosticSequenceLoss forcedLoss = new();
    private readonly DiagnosticSequenceLoss retentionLoss = new();
    private readonly DiagnosticSequenceLoss routineRetentionLoss = new();
    private readonly DiagnosticSequenceLoss criticalRetentionLoss = new();
    private long lastSequence;
    private long committedSequence;
    private long ordinal;
    private long? cutoffOrdinal;
    private long evictions;
    private int stagedBytes;
    private int retainedBytes;
    private int routineBytes;
    private int criticalBytes;
    private int routineCount;
    private int criticalCount;
    private bool finishing;
    private bool finished;
    private bool endConfirmed;
    private JsonObject? terminal;
    private JsonArray? sourceLoss;

    public bool IsFinishing => finishing;
    public bool IsFinished => finished;

    public bool Stage(JsonElement record, long? session, int frameBytes)
    {
        var sourceSession = DiagnosticProxyWire.ValidateSource(record, role, session, captureId, flags);
        if (finishing) throw new InvalidOperationException("Diagnostic source is closed.");
        var sequence = DiagnosticProxyWire.ParseDecimal(record.GetProperty("seq"));
        if (sequence <= lastSequence || ordinal == long.MaxValue ||
            role == "sender" && sequence != lastSequence + 1)
            throw new FormatException("Out-of-order diagnostic source sequence.");
        var data = record.GetProperty("data");
        var kind = record.GetProperty("kind").GetString();
        if (kind == "VIDEO_PROGRESS" && data.TryGetProperty("metrics", out var metrics) &&
            metrics.TryGetProperty("schema", out var schema) &&
            schema.ValueKind == JsonValueKind.String && schema.GetString() == "video_frame_timing")
            throw new FormatException("Extended video timing is not supported by this collector.");
        var stage = data.TryGetProperty("stage", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var critical = kind is "SESSION_BOUND" or "CAPTURE_STARTED" or "CAPTURE_ENDED" or "SESSION" or "RECOVERY" ||
            stage is "failed" or "rejected" or "pressure" or "evicted";
        var envelope = JsonData.Object(("role", role),
            ("session", sourceSession.HasValue ? Decimal(sourceSession.Value) : null),
            ("captureId", captureId), ("clockId", clockId),
            ("record", JsonNode.Parse(record.GetRawText())));
        var payload = JsonData.Bytes(envelope);
        var bytes = payload.Length;
        if (bytes + 2048 > DiagnosticProxyWire.MaximumFrameBytes)
            throw new FormatException("Diagnostic record cannot fit a collector page.");
        var stagedSize = Math.Max(frameBytes, bytes);
        var receiver = role == "receiver";
        var slots = receiver ? 64 : 1024;
        var reserveSlots = receiver ? 8 : 128;
        var capacity = receiver ? 256 * 1024 - 16_388 : 2 * 1024 * 1024;
        var reserveBytes = receiver ? 32 * 1024 : 256 * 1024;
        lastSequence = sequence;
        ordinal++;
        if (staged.Count >= slots - (critical ? 0 : reserveSlots) ||
            stagedSize > capacity - (critical ? 0 : reserveBytes) - stagedBytes)
        {
            admissionLoss.Add(sequence);
            return false;
        }
        staged.Enqueue(new(sequence, payload, stagedSize, critical));
        stagedBytes += stagedSize;
        return true;
    }

    public void Drain(bool discard = false)
    {
        if (discard && !finishing) throw new InvalidOperationException("Discard requires a source cutoff.");
        while (staged.TryDequeue(out var item))
        {
            stagedBytes -= item.StagedBytes;
            if (discard) { forcedLoss.Add(item.Sequence); continue; }
            while (!Fits(item))
            {
                var old = retained.First;
                // Sender routine retention cannot evict its critical reserve.
                if (role == "sender")
                    while (old is not null && old.Value.Critical != item.Critical) old = old.Next;
                if (old is null) throw new InvalidOperationException("Diagnostic retention reserve exceeded.");
                Remove(old);
            }
            retained.AddLast(item);
            retainedBytes += item.Bytes;
            if (item.Critical) { criticalBytes += item.Bytes; criticalCount++; }
            else { routineBytes += item.Bytes; routineCount++; }
        }
        // Includes rejected tickets; retained records and committed publication watermark differ.
        committedSequence = lastSequence;
        if (finishing) finished = true;
    }

    private bool Fits(Item item) => role == "receiver"
        ? retained.Count < 4096 && retainedBytes + item.Bytes <= 2 * 1024 * 1024 - 8192
        : item.Critical
            ? criticalCount < 512 && criticalBytes + item.Bytes <= 512 * 1024
            : routineCount < 3584 && routineBytes + item.Bytes <= 1536 * 1024;

    private void Remove(LinkedListNode<Item> node)
    {
        var item = node.Value;
        retained.Remove(node);
        retainedBytes -= item.Bytes;
        if (item.Critical) { criticalBytes -= item.Bytes; criticalCount--; }
        else { routineBytes -= item.Bytes; routineCount--; }
        retentionLoss.Add(item.Sequence);
        if (role == "sender")
            (item.Critical ? criticalRetentionLoss : routineRetentionLoss).Add(item.Sequence);
        evictions++;
    }

    public void SetSourceLoss(JsonArray loss)
    {
        if (finishing) throw new FormatException("Diagnostic source loss after terminal.");
        sourceLoss = loss;
    }

    public void Close(JsonObject? confirmedTerminal = null)
    {
        if (finishing) throw new FormatException("Duplicate diagnostic source terminal.");
        finishing = true;
        cutoffOrdinal = ordinal;
        endConfirmed = confirmedTerminal is not null;
        terminal = confirmedTerminal;
    }

    public void CloseUnconfirmed()
    {
        if (!finishing) Close();
    }

    public Item[] Candidates(long after, int limit) =>
        retained.Where(item => item.Sequence > after).Take(limit).ToArray();

    public JsonObject Page(long next)
    {
        var result = JsonData.Object(("oldestSeq", Decimal(retained.First?.Value.Sequence ?? 0)),
            ("latestSeq", Decimal(committedSequence)), ("nextAfterSeq", Decimal(next)),
            ("hasMore", retained.Any(item => item.Sequence > next)), ("pendingRecords", staged.Count));
        if (role == "sender")
        {
            result["droppedBeforeRetention"] = null;
            result["evictedAfterRetention"] = Decimal(evictions);
            result["lossWatermarks"] = SenderLossWatermarks();
            result["localIntakeLoss"] = admissionLoss.Json();
        }
        else
        {
            result["sourceLoss"] = sourceLoss?.DeepClone();
            result["intakeLoss"] = admissionLoss.Json();
            result["forcedLoss"] = forcedLoss.Json();
            result["retentionLoss"] = retentionLoss.Json();
            result["state"] = finished ? "finished" : finishing ? "finishing" : "active";
            result["cutoffOrdinal"] = cutoffOrdinal.HasValue ? JsonValue.Create(Decimal(cutoffOrdinal.Value)) : null;
            result["endConfirmed"] = endConfirmed;
            result["terminal"] = terminal is null ? null : JsonData.Object(
                ("reason", terminal["reason"]!.DeepClone()), ("tailTruncated", terminal["tailTruncated"]!.DeepClone()));
        }
        return result;
    }

    private JsonArray SenderLossWatermarks()
    {
        JsonArray UnknownAdmission() => new(null, null, null);
        JsonArray CompactLoss(DiagnosticSequenceLoss loss)
        {
            var value = loss.Json();
            return new(value["count"]!.DeepClone(), value["firstSeq"]?.DeepClone(),
                value["lastSeq"]?.DeepClone(), value["exactRange"]!.DeepClone());
        }
        return new("compact1", Decimal(committedSequence), Decimal(retained.First?.Value.Sequence ?? 0),
            Decimal(retained.Last?.Value.Sequence ?? 0), null,
            new JsonArray(UnknownAdmission(), UnknownAdmission(), UnknownAdmission(), UnknownAdmission(), UnknownAdmission()),
            new JsonArray(CompactLoss(routineRetentionLoss), CompactLoss(criticalRetentionLoss),
                CompactLoss(new DiagnosticSequenceLoss())));
    }

    public static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);
}

internal static class LiveDiagnosticValidation
{
    public static void Fields(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new FormatException("Invalid diagnostic fields.");
        var actual = value.EnumerateObject().Select(property => property.Name).ToArray();
        if (actual.Length != actual.Distinct(StringComparer.Ordinal).Count() ||
            !actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new FormatException("Invalid diagnostic fields.");
    }

    public static string Text(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String ||
            field.GetString() is not { Length: > 0 and <= 64 } text)
            throw new FormatException("Invalid diagnostic text.");
        return text;
    }

    public static bool Boolean(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field) ||
            field.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new FormatException("Invalid diagnostic Boolean.");
        return field.GetBoolean();
    }

    public static long Number(JsonElement value, string name) =>
        DiagnosticProxyWire.ParseDecimal(value.GetProperty(name));

    private static long? Optional(JsonElement value, string name) =>
        value.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Number(value, name);

    public static JsonArray SourceLoss(JsonElement value)
    {
        Fields(value, "schema", "publishedSeq", "oldestRetainedSeq", "latestRetainedSeq", "admission", "retention");
        if (Text(value, "schema") != "loss_watermarks") throw new FormatException("Invalid diagnostic loss schema.");
        var published = Number(value, "publishedSeq");
        var oldest = Number(value, "oldestRetainedSeq");
        var latest = Number(value, "latestRetainedSeq");
        if (latest > published || oldest > latest) throw new FormatException("Invalid diagnostic loss watermark.");
        var admission = value.GetProperty("admission");
        string[] reasons = ["routine_capacity", "critical_capacity", "closed_capture", "expired", "oversized_record"];
        Fields(admission, [.. reasons, "total"]);
        var admissionRows = new JsonArray();
        long sum = 0;
        foreach (var reason in reasons)
        {
            var loss = admission.GetProperty(reason);
            Fields(loss, "count", "firstMonoNs", "lastMonoNs");
            var count = Number(loss, "count");
            var first = Optional(loss, "firstMonoNs");
            var last = Optional(loss, "lastMonoNs");
            Range(count, first, last, false, false);
            if (count > long.MaxValue - sum) throw new FormatException("Diagnostic loss overflow.");
            sum += count;
            admissionRows.Add(new JsonArray(LiveDiagnosticBuffer.Decimal(count),
                first.HasValue ? LiveDiagnosticBuffer.Decimal(first.Value) : null,
                last.HasValue ? LiveDiagnosticBuffer.Decimal(last.Value) : null));
        }
        if (sum != Number(admission, "total")) throw new FormatException("Diagnostic admission loss mismatch.");
        var retention = value.GetProperty("retention");
        Fields(retention, "routine", "critical", "oversized");
        var retentionRows = new JsonArray();
        foreach (var reason in new[] { "routine", "critical", "oversized" })
        {
            var loss = retention.GetProperty(reason);
            Fields(loss, "count", "firstSeq", "lastSeq", "exactRange");
            var count = Number(loss, "count");
            var first = Optional(loss, "firstSeq");
            var last = Optional(loss, "lastSeq");
            var exact = Boolean(loss, "exactRange");
            Range(count, first, last, exact, true);
            retentionRows.Add(new JsonArray(LiveDiagnosticBuffer.Decimal(count),
                first.HasValue ? LiveDiagnosticBuffer.Decimal(first.Value) : null,
                last.HasValue ? LiveDiagnosticBuffer.Decimal(last.Value) : null, exact));
        }
        var compact = new JsonArray("compact1", LiveDiagnosticBuffer.Decimal(published),
            LiveDiagnosticBuffer.Decimal(oldest), LiveDiagnosticBuffer.Decimal(latest),
            LiveDiagnosticBuffer.Decimal(sum), admissionRows, retentionRows);
        if (JsonData.Bytes(JsonData.Object(("loss", compact.DeepClone()))).Length > 4096)
            throw new FormatException("Diagnostic loss exceeds its bound.");
        return compact;
    }

    private static void Range(long count, long? first, long? last, bool exact, bool sequence)
    {
        if (count == 0 ? first.HasValue || last.HasValue || exact
            : !first.HasValue || !last.HasValue || first > last || sequence && first == 0 ||
                exact && last - first != count - 1)
            throw new FormatException("Invalid diagnostic loss range.");
    }

    public static JsonObject Terminal(JsonElement frame, string clockId)
    {
        Fields(frame, "v", "type", "pairId", "session", "armGeneration", "captureId",
            "clockId", "reason", "endedNs", "mediaRetirement", "ownershipCleanup", "tailTruncated",
            "captureEnd", "sourceLoss");
        var reason = Text(frame, "reason");
        var truncated = Boolean(frame, "tailTruncated");
        if (Text(frame, "clockId") != clockId ||
            reason is not ("receiver_retired_stop" or "receiver_retired_fatal") ||
            Text(frame, "mediaRetirement") is not ("succeeded" or "failed") ||
            Text(frame, "ownershipCleanup") != "unknown")
            throw new FormatException("Invalid diagnostic terminal outcome.");
        _ = Number(frame, "endedNs");
        var end = frame.GetProperty("captureEnd");
        Fields(end, "atNs", "reason", "complete", "truncated");
        _ = Number(end, "atNs");
        if (Text(end, "reason") != reason || Boolean(end, "truncated") != truncated ||
            Boolean(end, "complete") == truncated)
            throw new FormatException("Invalid diagnostic capture end.");
        return JsonNode.Parse(frame.GetRawText())!.AsObject();
    }
}
