using System.Text;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

internal sealed record ReceiverLiveDiagnosticRequest(string Run, string RequestId, long After,
    long? Sequence, int Offset, JsonElement? SetMode);

internal static class ReceiverLiveDiagnosticProtocol
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ReceiverLiveDiagnosticRequest ParseRequest(ReadOnlySpan<byte> payload)
    {
        JsonObject.Require(payload.Length is > 0 and <= 8192, "Invalid live diagnostic request size.");
        int characters;
        try { characters = Utf8.GetCharCount(payload); }
        catch (DecoderFallbackException error) { throw new ProtocolException(error.Message); }
        JsonObject.Require(characters <= 2048, "Live diagnostic request exceeds 2048 characters.");
        var value = JsonObject.Parse(payload);
        var hasMode = value.TryGetProperty("setMode", out var mode);
        var fields = new HashSet<string>(StringComparer.Ordinal)
            { "state", "message", "run", "requestId", "after", "sequence", "offset" };
        if (hasMode) fields.Add("setMode");
        JsonObject.Require(fields.SetEquals(value.EnumerateObject().Select(property => property.Name)),
            "Invalid live diagnostic request fields.");
        JsonObject.Require(JsonObject.Text(value, "state") == "live-diagnostic-request" &&
            JsonObject.Text(value, "message") == "metadata", "Invalid live diagnostic request identity.");
        var run = JsonObject.Text(value, "run", 32);
        JsonObject.Require(run.Length == 32 && run.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'),
            "Invalid live diagnostic run.");
        var id = JsonObject.Text(value, "requestId", 64);
        JsonObject.Require(id.Length > 0 && id.All(character =>
            character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'),
            "Invalid live diagnostic request ID.");
        long after;
        long? sequence;
        try
        {
            after = DiagnosticProxyWire.ParseDecimal(value.GetProperty("after"));
            var selected = value.GetProperty("sequence");
            sequence = selected.ValueKind == JsonValueKind.Null ? null : DiagnosticProxyWire.ParseDecimal(selected);
        }
        catch (FormatException error) { throw new ProtocolException(error.Message); }
        JsonObject.Require(sequence is null || sequence > after, "Invalid live diagnostic continuation sequence.");
        var offset = JsonObject.Member(value, "offset", JsonValueKind.Number).GetInt32();
        JsonObject.Require(offset is >= 0 and < 12000 && (sequence is not null || offset == 0),
            "Invalid live diagnostic continuation offset.");
        JsonObject.Require(!hasMode || mode.ValueKind == JsonValueKind.Object, "Invalid live diagnostic mode.");
        return new(run, id, after, sequence, offset, hasMode ? mode.Clone() : null);
    }
}
