using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

/// <summary>Telemetry-only diagnostic v2 control. It does not advertise paired capture.</summary>
public sealed class LiveTelemetryControl
{
    private readonly LiveTelemetryRegistry registry;
    private readonly string clockId;
    private readonly string access;
    private readonly Func<long> clock;
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    private readonly Queue<(long At, int Bytes)> delivered = new();
    private LiveTelemetryRegistry.Session? pinned;
    private long budgetAt;
    private double tokens = 20;
    private int deliveredBytes;
    public bool Ready { get; private set; }
    public bool Closing { get; private set; }
    public bool RequiresCurrentDelivery { get; private set; }

    public LiveTelemetryControl(LiveTelemetryRegistry registry, string clockId, Func<long> monotonicNanoseconds,
        string access = "lan")
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        if (access is not ("lan" or "loopback")) throw new ArgumentOutOfRangeException(nameof(access));
        this.registry = registry;
        this.clockId = clockId;
        this.access = access;
        clock = monotonicNanoseconds;
        budgetAt = clock();
        if (budgetAt < 0) throw new ArgumentOutOfRangeException(nameof(monotonicNanoseconds));
    }

    public bool DeliveryCurrent => pinned is null || pinned.Current;
    internal LiveTelemetryRegistry.Session? DeliverySession => RequiresCurrentDelivery ? pinned : null;

    public byte[] Handle(ReadOnlySpan<byte> payload)
    {
        if (Closing) throw new InvalidOperationException("The diagnostic connection is closed.");
        RequiresCurrentDelivery = false;
        var request = LiveDiagnosticControlJson.Parse(payload, LiveDiagnosticControl.MaximumLineBytes, 8);
        string? id = null, op = null, error = null;
        JsonObject? result = null;
        var now = clock();
        if (now < budgetAt) { Closing = true; throw new InvalidOperationException("Diagnostic clock moved backwards."); }
        try
        {
            if (request.TryGetProperty("id", out var identifier) && identifier.ValueKind == JsonValueKind.String &&
                identifier.GetString() is { Length: > 0 and <= 64 } text &&
                text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) id = text;
            if (request.TryGetProperty("op", out var operation) && operation.ValueKind == JsonValueKind.String &&
                operation.GetString() is { Length: > 0 and <= 64 } name) op = name;
            LiveDiagnosticValidation.Fields(request, "v", "id", "op", "args");
            if (!request.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number ||
                version.GetRawText() != "2") { Closing = true; throw new ControlError("UNSUPPORTED_VERSION"); }
            if (id is null || op is null) throw new ControlError("INVALID_ARGUMENT");
            var args = request.GetProperty("args");
            if (args.ValueKind != JsonValueKind.Object) throw new ControlError("INVALID_ARGUMENT");
            tokens = Math.Min(20, tokens + (now - budgetAt) * (20.0 / 1_000_000_000));
            budgetAt = now;
            if (tokens < 1) throw new ControlError("RATE_LIMITED");
            tokens--;
            if (!ids.Add(id)) throw new ControlError("DUPLICATE_ID");
            if (ids.Count > 4096) { Closing = true; throw new ControlError("RATE_LIMITED"); }
            if (!Ready && op != "HELLO") { Closing = true; throw new ControlError("HELLO_REQUIRED"); }
            switch (op)
            {
                case "HELLO":
                    LiveDiagnosticValidation.Fields(args);
                    if (Ready) throw new ControlError("INVALID_ARGUMENT");
                    Ready = true;
                    result = JsonData.Object(("access", access), ("clockId", clockId),
                        ("connectionId", Guid.NewGuid().ToString("N")), ("liveTelemetry", 1));
                    break;
                case "LIVE_INSPECT":
                    LiveDiagnosticValidation.Fields(args);
                    pinned = registry.Current ?? throw new ControlError("SESSION_ENDED");
                    result = JsonData.Object(("session", Decimal(pinned.Id)),
                        ("receiver", pinned.ReceiverSupported ? "available" : "unsupported"), ("delivery", "latest"),
                        ("coverage", JsonData.Object(("telemetry", true), ("liveSummaryV1", false),
                            ("cumulativeAudio", false), ("cumulativeVideo", false), ("diagnosticLogs", false))));
                    break;
                case "LIVE_FETCH":
                    LiveDiagnosticValidation.Fields(args, "session", "role", "afterSeq");
                    if (pinned is null || !pinned.Current || DecimalField(args, "session") != pinned.Id)
                        throw new ControlError("SESSION_ENDED");
                    var role = LiveDiagnosticValidation.Text(args, "role");
                    if (role is not ("sender" or "receiver")) throw new ControlError("INVALID_ARGUMENT");
                    var after = DecimalField(args, "afterSeq");
                    var fromReceiver = role == "receiver";
                    var snapshot = pinned.Latest(fromReceiver, after);
                    if (!pinned.Current) throw new ControlError("SESSION_ENDED");
                    var status = fromReceiver && !pinned.ReceiverSupported ? "unsupported" :
                        snapshot is null ? "pending" : "available";
                    result = JsonData.Object(("session", Decimal(pinned.Id)), ("role", role), ("status", status),
                        ("batch", snapshot is null ? null : JsonNode.Parse(snapshot.CopyPayload())),
                        ("arrivalNs", snapshot is null ? null : Decimal(snapshot.ArrivalNs)),
                        ("sequenceGap", snapshot is null || after == 0 ? null : Decimal(snapshot.Sequence - after - 1)),
                        ("stagingDropped", snapshot is null ? null : "0"));
                    break;
                case "PING":
                    LiveDiagnosticValidation.Fields(args);
                    result = JsonData.Object(("alive", true));
                    break;
                default: throw new ControlError("UNKNOWN_OPERATION");
            }
        }
        catch (ControlError failure) { error = failure.Code; }
        catch (Exception failure) when (failure is FormatException or ArgumentException or KeyNotFoundException)
        {
            error = "INVALID_ARGUMENT";
        }
        RequiresCurrentDelivery = error is null && op is ("LIVE_INSPECT" or "LIVE_FETCH");
        var response = JsonData.Object(("v", 2), ("id", id),
            ("op", op is "HELLO" or "LIVE_INSPECT" or "LIVE_FETCH" or "PING" ? op : null),
            ("ok", error is null));
        if (error is null) response["result"] = result;
        else response["error"] = JsonData.Object(("code", error), ("message", error));
        var bytes = JsonData.Bytes(response);
        if (bytes.Length + 1 > LiveDiagnosticControl.MaximumLineBytes)
        {
            Closing = true;
            throw new IOException("Diagnostic response exceeded its bound.");
        }
        while (delivered.TryPeek(out var first) && now - first.At >= 1_000_000_000)
        {
            delivered.Dequeue();
            deliveredBytes -= first.Bytes;
        }
        if (delivered.Count >= 256 || deliveredBytes > 128 * 1024 - bytes.Length - 1)
        {
            Closing = true;
            throw new IOException("Diagnostic delivery budget exhausted.");
        }
        delivered.Enqueue((now, bytes.Length + 1));
        deliveredBytes += bytes.Length + 1;
        var line = new byte[bytes.Length + 1];
        bytes.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        return line;
    }

    private static long DecimalField(JsonElement value, string name)
    {
        var text = LiveDiagnosticValidation.Text(value, name);
        if (text.Length == 0 || text.Length > 19 || text.Length > 1 && text[0] == '0' ||
            text.Any(c => c is < '0' or > '9') ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new FormatException("Invalid decimal.");
        return number;
    }

    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);
    private sealed class ControlError(string code) : Exception { public string Code { get; } = code; }
}
