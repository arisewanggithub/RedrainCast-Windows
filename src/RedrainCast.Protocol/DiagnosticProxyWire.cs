using System.Buffers.Binary;
using System.Text.Json;
using static RedrainCast.Protocol.ProtocolJson;

namespace RedrainCast.Protocol;

/// <summary>Provisional PR 37 DiagnosticProxyWire.kt framing and source checks; not a media or collector connection.</summary>
public static class DiagnosticProxyWire
{
    public const int MaximumFrameBytes = 16_384;
    public const int MaximumSourceBytes = 2048;
    public const int MaximumVideoTimingBytes = 12_000;
    public const int SourceDepth = 7;
    public const int LaneDepth = 8;
    public const int FetchDepth = 11;
    public sealed record Binding(string PairId, long Session, long ArmGeneration, string CaptureId);
    public sealed record ReceivedFrame(JsonElement Value, int Bytes)
    {
        public override string ToString() => $"Diagnostic frame ({Bytes} bytes)";
    }

    public static long ParseDecimal(JsonElement value, bool signed = false) => Decimal(value, signed);
    public static long ParseDecimal(string value, bool signed = false) => Decimal(value, signed);
    public static JsonElement ParseFrame(ReadOnlySpan<byte> payload)
    {
        var frame = Parse(payload, MaximumFrameBytes, LaneDepth);
        ValidateFrame(frame);
        return frame;
    }

    public static byte[] EncodeFrame(JsonElement frame)
    {
        ValidateFrame(frame);
        return Encode(frame, MaximumFrameBytes, LaneDepth);
    }

    private static void ValidateFrame(JsonElement frame)
    {
        Validate(frame, LaneDepth);
        Require(Integer(frame, "v") == DiagnosticProxyProtocol.Version, "Unsupported diagnostic lane version.");
        Require(Text(frame, "type") is "RECORD" or "LOSS" or "CLOCK_REQUEST" or "CLOCK_RESPONSE" or "END" or "ENDED" or "AUDIO_PRESSURE",
            "Invalid diagnostic lane message type.");
    }

    public static void ValidateIdentity(JsonElement frame, Binding binding)
    {
        ValidateFrame(frame);
        Require(Text(frame, "pairId") == binding.PairId && Text(frame, "captureId") == binding.CaptureId &&
            Decimal(Member(frame, "session")) == binding.Session &&
            Decimal(Member(frame, "armGeneration")) == binding.ArmGeneration, "Diagnostic lane identity mismatch.");
    }

    public static async ValueTask<ReceivedFrame?> ReadAsync(Stream input, CancellationToken token = default)
    {
        var header = new byte[4];
        if (await input.ReadAsync(header.AsMemory(0, 1), token) == 0) return null;
        await input.ReadExactlyAsync(header.AsMemory(1), token);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        Require(length is >= 1 and <= MaximumFrameBytes, "Invalid diagnostic frame length.");
        var payload = new byte[(int)length];
        await input.ReadExactlyAsync(payload, token);
        return new(ParseFrame(payload), payload.Length + header.Length);
    }

    public static async ValueTask WriteAsync(Stream output, JsonElement frame, CancellationToken token = default)
    {
        var payload = EncodeFrame(frame);
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)payload.Length);
        await output.WriteAsync(header, token);
        await output.WriteAsync(payload, token);
        await output.FlushAsync(token);
    }

    public static JsonElement ParseSource(ReadOnlySpan<byte> payload) =>
        Parse(payload, MaximumVideoTimingBytes, SourceDepth);

    /// <summary>Checks the source without rebinding or rewriting pre-bind records. Returns its bound session, or null.</summary>
    public static long? ValidateSource(JsonElement record, string role, long? session, string captureId,
        IReadOnlySet<string> selected)
    {
        Validate(record, SourceDepth);
        Require(role is "sender" or "receiver", "Invalid diagnostic source role.");
        if (role == "receiver") DiagnosticProxyProtocol.ValidateSelection(selected);
        var kind = Text(record, "kind", MaximumVideoTimingBytes);
        var data = Object(record, "data");
        var timing = selected.Contains("video.timing") && kind == "VIDEO_PROGRESS" &&
            data.TryGetProperty("metrics", out var metrics) && metrics.ValueKind == JsonValueKind.Object &&
            metrics.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.String &&
            schema.GetString() == "video_frame_timing";
        _ = Encode(record, timing ? MaximumVideoTimingBytes : MaximumSourceBytes, SourceDepth);
        var required = new[] { "captureId", "seq", "monoNs", "kind", "data" };
        var allowed = required.Concat(["role", "session", "track", "generation"]).ToHashSet(StringComparer.Ordinal);
        Require(required.All(name => record.TryGetProperty(name, out _)) &&
            record.EnumerateObject().All(property => allowed.Contains(property.Name)), "Invalid diagnostic source fields.");
        Require(Text(record, "captureId") == captureId, "Diagnostic source capture mismatch.");
        Require(Decimal(Member(record, "seq")) > 0, "Invalid diagnostic source sequence.");
        _ = Decimal(Member(record, "monoNs"));
        if (kind == "AUDIO_TIMING") ValidateAudioTiming(data, role, selected);
        if (kind == "CAPTURE_ENDED")
        {
            var present = data.TryGetProperty("audioTiming", out var summary);
            Require(present == (role == "receiver" && selected.Contains("audio.timing")),
                "Invalid audio timing terminal selection.");
            if (present)
            {
                Fields(summary, "attempted", "dropped", "droppedBeforeSequence", "batchDropped", "producersAtClose", "pendingProducers");
                ValidateAudioLoss(summary);
                _ = Decimal(Member(summary, "producersAtClose"));
                _ = Decimal(Member(summary, "pendingProducers"));
            }
        }
        if (data.TryGetProperty("operationId", out var operation)) _ = Decimal(operation);
        if (data.TryGetProperty("inFlight", out var inFlight))
        {
            Require(inFlight.ValueKind == JsonValueKind.Array, "Invalid diagnostic in-flight operations.");
            foreach (var item in inFlight.EnumerateArray()) _ = Decimal(Member(item, "operationId"));
        }
        if (data.TryGetProperty("metrics", out metrics))
        {
            Require(metrics.ValueKind == JsonValueKind.Object, "Invalid diagnostic metrics.");
            if (metrics.TryGetProperty("slowExampleOperationId", out var example) && example.ValueKind != JsonValueKind.Null)
                _ = Decimal(example);
        }
        var bound = record.TryGetProperty("role", out _) && record.TryGetProperty("session", out _);
        Require(record.TryGetProperty("role", out _) == record.TryGetProperty("session", out _), "Incomplete diagnostic source identity.");
        Require(kind is not ("SESSION_BOUND" or "AUDIO_TIMING") || bound, "Unbound diagnostic source event.");
        if (bound)
            Require(Text(record, "role") == role && session.HasValue &&
                Decimal(Member(record, "session")) == session.Value, "Diagnostic source identity mismatch.");
        Require(record.TryGetProperty("track", out _) == record.TryGetProperty("generation", out _),
            "Incomplete diagnostic track identity.");
        if (record.TryGetProperty("track", out var track))
        {
            _ = Integer(track);
            _ = Integer(record, "generation");
        }
        return bound ? session : null;
    }

    private static long ValidateAudioLoss(JsonElement data)
    {
        var attempted = Decimal(Member(data, "attempted"));
        Require(Decimal(Member(data, "dropped")) <= attempted && Decimal(Member(data, "batchDropped")) <= attempted,
            "Invalid audio timing loss.");
        _ = Decimal(Member(data, "droppedBeforeSequence"));
        return attempted;
    }

    private static void ValidateAudioTiming(JsonElement data, string role, IReadOnlySet<string> selected)
    {
        Require(role == "receiver" && selected.Contains("audio.timing"), "Unselected audio timing.");
        Fields(data, "schema", "events", "attempted", "dropped", "droppedBeforeSequence", "batchDropped");
        var schema = Text(data, "schema");
        Require(schema is "audio_timing_v1" or "audio_timing_v2" or "audio_timing_v3" or "audio_timing_v4",
            "Invalid audio timing schema.");
        var work = schema != "audio_timing_v1";
        var detail = schema is "audio_timing_v3" or "audio_timing_v4";
        var owner = schema == "audio_timing_v4";
        Require((!work || selected.Contains("audio.timing.work")) &&
            (!detail || selected.Contains("audio.timing.detail")) && (!owner || selected.Contains("audio.timing.owner")),
            "Unselected audio timing schema.");
        var maximumType = owner ? 31 : detail ? 29 : work ? 24 : 21;
        var attempted = ValidateAudioLoss(data);
        var events = Member(data, "events");
        Require(events.ValueKind == JsonValueKind.Array && events.GetArrayLength() is >= 1 and <= 8,
            "Invalid audio timing event count.");
        var sequences = new HashSet<long>();
        foreach (var item in events.EnumerateArray())
        {
            Require(item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 7, "Invalid audio timing event.");
            var sequence = Decimal(item[0]);
            Require(sequence > 0 && sequence <= attempted && sequences.Add(sequence), "Invalid audio timing event sequence.");
            _ = Decimal(item[1]);
            Require(Integer(item[2]) > 0, "Invalid audio timing generation.");
            _ = Decimal(item[3]);
            var type = Integer(item[4]);
            Require(type >= 1 && type <= maximumType, "Invalid audio timing event type.");
            var a = Decimal(item[5], true);
            var b = Decimal(item[6], true);
            if (type is >= 22 and <= 24)
                Require(a >= 1 && a <= (detail ? 14 : 12) && b >= -1, "Invalid audio timing work boundary.");
            if (type is 30 or 31) Require(a > 0 && b > 0, "Invalid audio timing owner boundary.");
        }
    }
}
