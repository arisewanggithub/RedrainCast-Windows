using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedrainCast.Protocol;

public enum TelemetryEndpoint { Sender, Receiver }

public sealed record TelemetryRow(int Kind, int Stage, int Track, int Generation,
    long AtNs, long Value, IReadOnlyList<long> Details);

public sealed record TelemetryBatch(long Sequence, long AtNs, bool Final,
    IReadOnlyList<TelemetryRow> Current, IReadOnlyList<TelemetryRow> Events,
    TelemetryRow? FirstPressure, TelemetryRow? FirstFailure,
    long Dropped, long Coalesced, long Omitted, long Unsent);

/// <summary>
/// Android sessionTelemetry v2 metadata contract. This does not advertise
/// support: publication, consumption, final handling and storage must be integrated first.
/// </summary>
public static class SessionTelemetryV2
{
    public const int Version = 2;
    public const int IntervalMs = 1000;
    public const int MaximumBatchBytes = 8192;
    public const int MaximumRowBytes = 512;
    public const int MaximumRows = 64;
    public const int MaximumDetails = 20;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] BatchFields =
    [
        "state", "message", "version", "seq", "atNs", "final", "current", "events",
        "firstPressure", "firstFailure", "dropped", "coalesced", "omitted", "unsent"
    ];
    private static readonly int[] CausalDetailCounts = [3, 17, 18, 20, 15, 20, 13, 7, 5];

    public static JsonObject Capability() =>
        JsonData.Object(("version", Version), ("intervalMs", IntervalMs), ("maxBatchBytes", MaximumBatchBytes));

    public static bool Negotiated(JsonElement hello)
    {
        ProtocolJson.Validate(hello, 32);
        Require(hello.ValueKind == JsonValueKind.Object, "Telemetry handshake must be an object.");
        if (!hello.TryGetProperty("sessionTelemetry", out var capability)) return false;
        Require(capability.ValueKind == JsonValueKind.Object &&
            capability.TryGetProperty("version", out _), "Invalid telemetry capability.");
        ProtocolJson.Validate(capability, 16);
        var version = Integer(capability.GetProperty("version"));
        Require(version > 0, "Invalid telemetry capability version.");
        if (version != Version) return false;
        Fields(capability, ["version", "intervalMs", "maxBatchBytes"]);
        var interval = Integer(capability.GetProperty("intervalMs"));
        var bytes = Integer(capability.GetProperty("maxBatchBytes"));
        Require(version > 0 && interval > 0 && bytes > 0, "Invalid telemetry capability values.");
        return version == Version && interval == IntervalMs && bytes == MaximumBatchBytes;
    }

    public static TelemetryBatch Parse(ReadOnlySpan<byte> payload, TelemetryEndpoint endpoint, bool negotiated)
    {
        Require(negotiated, "Unnegotiated session telemetry.");
        Require(endpoint is TelemetryEndpoint.Sender or TelemetryEndpoint.Receiver, "Invalid telemetry endpoint.");
        var root = ProtocolJson.Parse(payload, MaximumBatchBytes, 16);
        Fields(root, BatchFields);
        Require(root.GetProperty("state").ValueKind == JsonValueKind.String &&
            root.GetProperty("state").GetString() == "session-telemetry" &&
            root.GetProperty("message").ValueKind == JsonValueKind.String &&
            root.GetProperty("message").GetString() == "metadata" &&
            Integer(root.GetProperty("version")) == Version, "Invalid telemetry batch identity.");
        var final = root.GetProperty("final");
        Require(final.ValueKind is JsonValueKind.True or JsonValueKind.False, "Invalid telemetry final flag.");
        var sequence = Nonnegative(root.GetProperty("seq"));
        Require(sequence > 0, "Invalid telemetry sequence.");
        return new(sequence, Nonnegative(root.GetProperty("atNs")), final.GetBoolean(),
            Rows(root.GetProperty("current"), endpoint, false), Rows(root.GetProperty("events"), endpoint, true),
            Anchor(root.GetProperty("firstPressure"), endpoint, true),
            Anchor(root.GetProperty("firstFailure"), endpoint, false),
            Nonnegative(root.GetProperty("dropped")), Nonnegative(root.GetProperty("coalesced")),
            Nonnegative(root.GetProperty("omitted")), Nonnegative(root.GetProperty("unsent")));
    }

    public static byte[] Serialize(TelemetryBatch batch, TelemetryEndpoint endpoint, bool negotiated)
    {
        ArgumentNullException.ThrowIfNull(batch);
        Require(negotiated, "Unnegotiated session telemetry.");
        Require(batch.Current is not null && batch.Events is not null &&
            batch.Current.Count <= MaximumRows && batch.Events.Count <= MaximumRows, "Invalid telemetry row counts.");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("state", "session-telemetry");
            writer.WriteString("message", "metadata");
            writer.WriteNumber("version", Version);
            writer.WriteString("seq", Decimal(batch.Sequence));
            writer.WriteString("atNs", Decimal(batch.AtNs));
            writer.WriteBoolean("final", batch.Final);
            WriteRows(writer, "current", batch.Current);
            WriteRows(writer, "events", batch.Events);
            writer.WritePropertyName("firstPressure");
            WriteRow(writer, batch.FirstPressure);
            writer.WritePropertyName("firstFailure");
            WriteRow(writer, batch.FirstFailure);
            writer.WriteString("dropped", Decimal(batch.Dropped));
            writer.WriteString("coalesced", Decimal(batch.Coalesced));
            writer.WriteString("omitted", Decimal(batch.Omitted));
            writer.WriteString("unsent", Decimal(batch.Unsent));
            writer.WriteEndObject();
        }
        var payload = stream.ToArray();
        // One validator governs both ingress and output, including role-specific anchors.
        Parse(payload, endpoint, negotiated);
        return payload;
    }

    private static void WriteRows(Utf8JsonWriter writer, string name, IReadOnlyList<TelemetryRow> rows)
    {
        writer.WriteStartArray(name);
        foreach (var row in rows)
        {
            Require(row is not null, "Null telemetry row.");
            WriteRow(writer, row);
        }
        writer.WriteEndArray();
    }

    private static void WriteRow(Utf8JsonWriter writer, TelemetryRow? row)
    {
        if (row is null) { writer.WriteNullValue(); return; }
        Require(row.Details is not null && row.Details.Count <= MaximumDetails, "Invalid telemetry details.");
        writer.WriteStartArray();
        writer.WriteNumberValue(row.Kind);
        writer.WriteNumberValue(row.Stage);
        writer.WriteNumberValue(row.Track);
        writer.WriteNumberValue(row.Generation);
        writer.WriteStringValue(Decimal(row.AtNs));
        writer.WriteStringValue(Decimal(row.Value));
        writer.WriteStartArray();
        foreach (var detail in row.Details) writer.WriteStringValue(Decimal(detail));
        writer.WriteEndArray();
        writer.WriteEndArray();
    }

    private static IReadOnlyList<TelemetryRow> Rows(JsonElement value, TelemetryEndpoint endpoint, bool events)
    {
        Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= MaximumRows,
            "Invalid telemetry row array.");
        var rows = new List<TelemetryRow>();
        foreach (var element in value.EnumerateArray())
        {
            var row = Row(element);
            if (row.Kind == 11)
            {
                Require(events && endpoint == TelemetryEndpoint.Receiver && row.Track == 2 &&
                    row.Value is >= 0 and <= 4 &&
                    (row.Value != 4 || row.Stage == 6) &&
                    (row.Value != 2 || row.Stage is 5 or 6) &&
                    (row.Value == 3) == (row.Stage == 8) &&
                    row.Details.Count == CausalDetailCounts[row.Stage], "Invalid causal telemetry provenance/layout.");
                if (row.Stage == 0) Require(row.Details[2] == 1, "Unsupported causal layout.");
                if (row.Stage == 8) Require(row.Details[0] == 1, "Unsupported causal layout.");
            }
            rows.Add(row);
        }
        return rows.AsReadOnly();
    }

    private static TelemetryRow Row(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 7 &&
            Utf8.GetByteCount(value.GetRawText()) <= MaximumRowBytes, "Invalid telemetry row shape/size.");
        var kind = Integer(value[0]);
        var stage = Integer(value[1]);
        var track = Integer(value[2]);
        var generation = Integer(value[3]);
        var stages = kind switch { 0 => 16, >= 1 and <= 9 => 17, 10 => 32, 11 => 9, _ => 0 };
        Require(stage >= 0 && stage < stages && track is >= 0 and <= 2 && generation >= 0,
            "Invalid telemetry vocabulary.");
        var details = value[6];
        Require(details.ValueKind == JsonValueKind.Array && details.GetArrayLength() <= MaximumDetails,
            "Invalid telemetry detail count.");
        return new(kind, stage, track, generation, Nonnegative(value[4]), Number(value[5]),
            Array.AsReadOnly(details.EnumerateArray().Select(Number).ToArray()));
    }

    private static TelemetryRow? Anchor(JsonElement value, TelemetryEndpoint endpoint, bool pressure)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var row = Row(value);
        var details = row.Details;
        var generic = row.Kind is >= 1 and <= 8 &&
            !(endpoint == TelemetryEndpoint.Sender && row.Kind == 6) &&
            !(endpoint == TelemetryEndpoint.Receiver && row.Kind == 3) &&
            (row.Kind is not (3 or 4 or 5 or 6) || row.Track == 2) &&
            (row.Kind != 7 || row.Track == 1) &&
            details.Count == 5 && details[2] is >= 0 and < 14 && details[3] is >= 0 and < 13;
        var structured = pressure
            ? row.Kind == 2 && row.Track is 1 or 2 &&
                (endpoint == TelemetryEndpoint.Sender
                    ? details.Count == 19 && details[0] is >= 0 and < 5
                    : details.Count == 9 && details[0] is >= 0 and < 3)
            : row.Kind switch
            {
                1 => row.Value is >= 0 and < 11 && (endpoint == TelemetryEndpoint.Sender
                    ? details.Count == 2 && details[0] is >= 0 and < 8 && details[1] is >= 0 and < 6
                    : details.Count == 1 && details[0] is >= 0 and < 6),
                2 => row.Track is 1 or 2 && details.Count == (endpoint == TelemetryEndpoint.Sender ? 9 : 12),
                _ => false
            };
        Require(row.Stage == (pressure ? 8 : 5) &&
            (structured || generic && (pressure || row.Kind is 1 or 2)), "Invalid telemetry anchor.");
        return row;
    }

    internal static long Number(JsonElement value)
        => ProtocolJson.Decimal(value, signed: true);

    internal static long Nonnegative(JsonElement value)
    {
        var result = Number(value);
        Require(result >= 0, "Negative telemetry counter/timestamp.");
        return result;
    }

    private static int Integer(JsonElement value)
        => ProtocolJson.Integer(value);

    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Fields(JsonElement value, string[] fields)
        => ProtocolJson.Fields(value, fields);

    internal static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new FormatException(message);
    }
}
