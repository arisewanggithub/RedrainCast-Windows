using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

/// <summary>One serialized control reader. No authentication is provided by HELLO.</summary>
public sealed class LiveDiagnosticControl : IDisposable
{
    public const int MaximumLineBytes = 16_384;
    private sealed record Delivery(long At, int Records, int Bytes);
    private static readonly HashSet<string> operations =
        ["HELLO", "START", "STATUS", "CONNECTIONS", "CLOCK", "FETCH", "END", "CLEAR", "PING"];
    private readonly LiveDiagnosticCollector collector;
    private readonly Func<long> clock;
    private readonly LiveDiagnosticCollector.ConnectionPermit permission;
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    private readonly Queue<Delivery> delivery = new();
    private readonly string connectionId = Guid.NewGuid().ToString("N");
    private LiveDiagnosticCollector.Owner? owner;
    private long budgetAt;
    private double tokens = 20;
    private int deliveredRecords;
    private int deliveredBytes;
    private bool disposed;

    public bool Closing { get; private set; }
    public bool Ready => owner is not null && !disposed;

    public LiveDiagnosticControl(LiveDiagnosticCollector collector, Func<long> monotonicNanoseconds)
        : this(collector, monotonicNanoseconds,
            (collector ?? throw new ArgumentNullException(nameof(collector))).CaptureConnectionPermit())
    {
    }

    internal LiveDiagnosticControl(LiveDiagnosticCollector collector, Func<long> monotonicNanoseconds,
        LiveDiagnosticCollector.ConnectionPermit permission)
    {
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        this.collector = collector;
        this.permission = permission;
        clock = monotonicNanoseconds;
        budgetAt = clock();
        if (budgetAt < 0) throw new ArgumentOutOfRangeException(nameof(monotonicNanoseconds));
    }

    public byte[] Handle(ReadOnlySpan<byte> payload)
    {
        try { return HandleAuthorized(payload).Payload; }
        catch (LiveDiagnosticCollector.AuthorizationException)
        {
            return Encode(JsonData.Object(("v", 2), ("id", null), ("op", null), ("ok", false),
                ("error", Error("CONSENT_REQUIRED"))));
        }
    }

    internal LiveDiagnosticCollector.Owner? CurrentOwner => owner;
    internal bool IsBoundTo(LiveDiagnosticCollector source, LiveDiagnosticCollector.ConnectionPermit token) =>
        ReferenceEquals(collector, source) && ReferenceEquals(permission, token);

    internal LiveDiagnosticCollector.AuthorizedResponse HandleAuthorized(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Closing) throw new InvalidOperationException("Diagnostic control connection is closed.");
        JsonElement request;
        try { request = LiveDiagnosticControlJson.Parse(payload, MaximumLineBytes, 8); }
        catch (FormatException) { Closing = true; throw; }
        var now = Now();
        try { return collector.ExecuteControl(permission, this, request, now); }
        catch (LiveDiagnosticCollector.AuthorizationException) { Closing = true; throw; }
    }

    internal byte[] HandleCore(JsonElement request, long now)
    {
        string? id = null;
        string? op = null;
        JsonObject? result = null;
        string? code = null;
        try
        {
            if (request.TryGetProperty("id", out var identifier) && identifier.ValueKind == JsonValueKind.String &&
                identifier.GetString() is { Length: > 0 and <= 64 } text &&
                text.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')) id = text;
            if (request.TryGetProperty("op", out var operation) && operation.ValueKind == JsonValueKind.String &&
                operation.GetString() is { Length: > 0 and <= 64 } name) op = name;
            LiveDiagnosticValidation.Fields(request, "v", "id", "op", "args");
            if (Integer(request, "v") != 2) { Closing = true; throw new ControlError("UNSUPPORTED_VERSION"); }
            if (id is null || op is null) throw new ControlError("INVALID_ARGUMENT");
            var args = request.GetProperty("args");
            if (args.ValueKind != JsonValueKind.Object) throw new ControlError("INVALID_ARGUMENT");
            tokens = Math.Min(20, tokens + (now - budgetAt) * (20.0 / 1_000_000_000));
            budgetAt = now;
            if (tokens < 1) throw new ControlError("RATE_LIMITED");
            tokens--;
            if (ids.Contains(id)) throw new ControlError("DUPLICATE_ID");
            if (ids.Count >= 4096) { Closing = true; throw new ControlError("RATE_LIMITED"); }
            ids.Add(id);
            if (owner is null && op != "HELLO") { Closing = true; throw new ControlError("HELLO_REQUIRED"); }
            // Effects require enough delivery capacity for any bounded outcome before committing.
            if (op is "HELLO" or "START" or "END" or "CLEAR" &&
                !Fits(now, 1, MaximumLineBytes, reserve: true)) throw new ControlError("RATE_LIMITED");
            switch (op)
            {
                case "HELLO":
                    LiveDiagnosticValidation.Fields(args);
                    if (owner is not null) throw new ControlError("INVALID_ARGUMENT");
                    try { owner = collector.AcquireCollector(); }
                    catch (InvalidOperationException) { Closing = true; throw new ControlError("BUSY"); }
                    result = collector.ControlCapabilities(owner);
                    result["connectionId"] = connectionId;
                    break;
                case "START":
                    LiveDiagnosticValidation.Fields(args, "target", "senderFlags", "receiverFlags", "durationMs", "samplePeriodMs");
                    var target = args.GetProperty("target");
                    LiveDiagnosticValidation.Fields(target, "nextSession");
                    if (!LiveDiagnosticValidation.Boolean(target, "nextSession")) throw new ControlError("INVALID_ARGUMENT");
                    var senderFlags = Flags(args, "senderFlags");
                    var receiverFlags = Flags(args, "receiverFlags");
                    var capabilities = collector.ControlCapabilities(owner!);
                    if (!Supported(capabilities, "senderFlags", senderFlags) || !Supported(capabilities, "receiverFlags", receiverFlags))
                        throw new ControlError("UNSUPPORTED_FLAG");
                    var pairId = collector.ArmNextCast(owner!, senderFlags, receiverFlags,
                        Integer(args, "durationMs"), Integer(args, "samplePeriodMs"));
                    result = collector.Status(owner!, pairId);
                    break;
                case "STATUS":
                    if (args.EnumerateObject().Any())
                    {
                        LiveDiagnosticValidation.Fields(args, "pairId");
                        result = collector.Status(owner!, LiveDiagnosticValidation.Text(args, "pairId"));
                    }
                    else result = collector.Status(owner!);
                    break;
                case "FETCH":
                    LiveDiagnosticValidation.Fields(args, "pairId", "afterSenderSeq", "afterReceiverSeq", "limit");
                    var pair = LiveDiagnosticValidation.Text(args, "pairId");
                    var senderAfter = LiveDiagnosticValidation.Number(args, "afterSenderSeq");
                    var receiverAfter = LiveDiagnosticValidation.Number(args, "afterReceiverSeq");
                    var limit = Integer(args, "limit");
                    if (limit is < 1 or > 32) throw new ControlError("INVALID_ARGUMENT");
                    collector.DrainRetained(owner!, pair);
                    result = collector.Fetch(owner!, pair, senderAfter, receiverAfter, limit);
                    break;
                case "END":
                    LiveDiagnosticValidation.Fields(args, "pairId");
                    var endPair = LiveDiagnosticValidation.Text(args, "pairId");
                    collector.End(owner!, endPair);
                    result = collector.Status(owner!, endPair);
                    break;
                case "CLEAR":
                    LiveDiagnosticValidation.Fields(args, "pairId");
                    collector.Clear(owner!, LiveDiagnosticValidation.Text(args, "pairId"));
                    result = JsonData.Object(("cleared", true));
                    break;
                case "CLOCK":
                    var role = LiveDiagnosticValidation.Text(args, "role");
                    if (role == "receiver")
                    {
                        LiveDiagnosticValidation.Fields(args, "role", "pairId", "clientSendNs");
                        _ = LiveDiagnosticValidation.Text(args, "pairId");
                        _ = LiveDiagnosticValidation.Number(args, "clientSendNs");
                        throw new ControlError("CLOCK_UNAVAILABLE");
                    }
                    LiveDiagnosticValidation.Fields(args, "role", "clientSendNs");
                    if (role != "sender") throw new ControlError("INVALID_ARGUMENT");
                    result = collector.SampleSenderClock(owner!, LiveDiagnosticValidation.Number(args, "clientSendNs"), now);
                    break;
                case "CONNECTIONS":
                    LiveDiagnosticValidation.Fields(args);
                    throw new ControlError("UNSUPPORTED_OPERATION");
                case "PING":
                    LiveDiagnosticValidation.Fields(args);
                    result = JsonData.Object(("alive", true));
                    break;
                default:
                    throw new ControlError("UNKNOWN_OPERATION");
            }
        }
        catch (ControlError error) { code = error.Code; }
        catch (Exception error) when (error is FormatException or ArgumentException or KeyNotFoundException)
        {
            code = "INVALID_ARGUMENT";
        }
        catch (InvalidOperationException)
        {
            code = "STATE_UNAVAILABLE";
        }
        var response = JsonData.Object(("v", 2), ("id", id),
            ("op", op is not null && operations.Contains(op) ? op : null), ("ok", code is null));
        if (code is null) response["result"] = result;
        else response["error"] = Error(code);
        var output = Encode(response);
        var records = code is null && op == "FETCH" ? Math.Max(1, result!["records"]!.AsArray().Count) : 1;
        if (output.Length > MaximumLineBytes || !Fits(now, records, output.Length, reserve: code is null))
        {
            response.Remove("result");
            response["ok"] = false;
            response["error"] = Error(output.Length > MaximumLineBytes ? "RECORD_TOO_LARGE" : "RATE_LIMITED");
            output = Encode(response);
            records = 1;
            if (!Fits(now, records, output.Length, reserve: false))
            {
                Closing = true;
                throw new IOException("Diagnostic delivery budget exhausted.");
            }
        }
        delivery.Enqueue(new(now, records, output.Length));
        deliveredRecords += records;
        deliveredBytes += output.Length;
        return output;
    }

    private long Now()
    {
        var now = clock();
        if (now < budgetAt || now < 0)
        {
            Closing = true;
            collector.RevokeLocalConsent(permission);
            throw new InvalidOperationException("Diagnostic clock moved backwards.");
        }
        return now;
    }

    private bool Fits(long now, int records, int bytes, bool reserve)
    {
        while (delivery.TryPeek(out var first) && now - first.At >= 1_000_000_000)
        {
            delivery.Dequeue();
            deliveredRecords -= first.Records;
            deliveredBytes -= first.Bytes;
        }
        return records <= 256 - (reserve ? 1 : 0) - deliveredRecords &&
            bytes <= 128 * 1024 - (reserve ? 512 : 0) - deliveredBytes;
    }

    private static JsonObject Error(string code) => JsonData.Object(("code", code), ("message", code));
    private static byte[] Encode(JsonObject value)
    {
        var payload = JsonData.Bytes(value);
        var line = new byte[payload.Length + 1];
        payload.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        return line;
    }

    private static int Integer(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number ||
            field.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0 || !field.TryGetInt32(out var number))
            throw new FormatException("Invalid diagnostic integer.");
        return number;
    }

    private static string[] Flags(JsonElement args, string name)
    {
        var value = args.GetProperty(name);
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 16)
            throw new FormatException("Invalid diagnostic flag list.");
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flag in value.EnumerateArray())
        {
            if (flag.ValueKind != JsonValueKind.String || flag.GetString() is not { Length: > 0 and <= 64 } text ||
                !result.Add(text)) throw new FormatException("Invalid diagnostic flag list.");
        }
        return result.ToArray();
    }

    private static bool Supported(JsonObject capabilities, string name, string[] requested) =>
        requested.All(flag => capabilities[name]!.AsArray().Any(value => value!.GetValue<string>() == flag));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Closing = true;
        if (owner is { } current) collector.DisconnectCollector(current);
        owner = null;
    }

    private sealed class ControlError(string code) : Exception
    {
        public string Code { get; } = code;
    }
}

internal static class LiveDiagnosticControlJson
{
    private static readonly UTF8Encoding utf8 = new(false, true);

    public static JsonElement Parse(ReadOnlySpan<byte> bytes, int maximumBytes, int maximumDepth)
    {
        if (bytes.Length is < 1 || bytes.Length > maximumBytes) throw new FormatException("Invalid diagnostic JSON size.");
        try
        {
            using var document = JsonDocument.Parse(utf8.GetString(bytes), new JsonDocumentOptions { MaxDepth = maximumDepth + 1 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException("Diagnostic object required.");
            Visit(document.RootElement, 0, maximumDepth);
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new FormatException("Invalid diagnostic JSON.");
        }
    }

    private static void Visit(JsonElement value, int depth, int maximumDepth)
    {
        if (depth > maximumDepth) throw new FormatException("Diagnostic JSON depth exceeded.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new FormatException("Duplicate diagnostic field.");
                    Unicode(property.Name);
                    Visit(property.Value, depth + 1, maximumDepth);
                }
                break;
            case JsonValueKind.Array:
                foreach (var element in value.EnumerateArray()) Visit(element, depth + 1, maximumDepth);
                break;
            case JsonValueKind.String:
                Unicode(value.GetString()!);
                break;
            case JsonValueKind.Number:
                if (value.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0 || !value.TryGetInt32(out _))
                    throw new FormatException("Diagnostic integer required.");
                break;
        }
    }

    private static void Unicode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (++index == value.Length || !char.IsLowSurrogate(value[index]))
                    throw new FormatException("Invalid diagnostic Unicode.");
            }
            else if (char.IsLowSurrogate(value[index])) throw new FormatException("Invalid diagnostic Unicode.");
        }
    }
}
