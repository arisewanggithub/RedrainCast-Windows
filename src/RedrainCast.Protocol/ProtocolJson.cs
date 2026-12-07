using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RedrainCast.Protocol;

internal static class ProtocolJson
{
    private static readonly UTF8Encoding utf8 = new(false, true);

    internal static JsonElement Parse(ReadOnlySpan<byte> bytes, int maximumBytes, int maximumDepth)
    {
        Require(bytes.Length is > 0 && bytes.Length <= maximumBytes, "Invalid diagnostic JSON size.");
        try
        {
            using var document = JsonDocument.Parse(utf8.GetString(bytes),
                new JsonDocumentOptions { MaxDepth = maximumDepth + 1 });
            Validate(document.RootElement, maximumDepth);
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new FormatException("Invalid diagnostic JSON.");
        }
    }

    internal static void Validate(JsonElement value, int maximumDepth)
    {
        Require(value.ValueKind == JsonValueKind.Object, "Diagnostic JSON must be an object.");
        try { Visit(value, 0, maximumDepth); }
        catch (InvalidOperationException) { throw new FormatException("Invalid diagnostic JSON."); }
    }

    private static void Visit(JsonElement value, int depth, int maximumDepth)
    {
        Require(depth <= maximumDepth, "Diagnostic JSON nesting exceeds its limit.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    ValidateString(property.Name);
                    Require(names.Add(property.Name), "Duplicate diagnostic JSON field.");
                    Visit(property.Value, depth + 1, maximumDepth);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) Visit(item, depth + 1, maximumDepth);
                break;
            case JsonValueKind.String:
                ValidateString(value.GetString()!);
                break;
            case JsonValueKind.Number:
                var raw = value.GetRawText();
                Require(raw.IndexOfAny(['.', 'e', 'E']) >= 0
                    ? value.TryGetDouble(out var number) && double.IsFinite(number)
                    : value.TryGetInt32(out _), "Diagnostic JSON number is out of range.");
                break;
            case JsonValueKind.Undefined:
                throw new FormatException("Undefined diagnostic JSON value.");
        }
    }

    private static void ValidateString(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
                Require(++index < value.Length && char.IsLowSurrogate(value[index]), "Invalid diagnostic Unicode.");
            else Require(!char.IsLowSurrogate(value[index]), "Invalid diagnostic Unicode.");
        }
    }

    internal static byte[] Encode(JsonElement value, int maximumBytes, int maximumDepth)
    {
        Validate(value, maximumDepth);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        })) value.WriteTo(writer);
        var bytes = output.ToArray();
        Require(bytes.Length is > 0 && bytes.Length <= maximumBytes, "Invalid diagnostic JSON size.");
        return bytes;
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new FormatException(message);
    }

    internal static void Fields(JsonElement value, params string[] names)
    {
        Require(value.ValueKind == JsonValueKind.Object, "Missing diagnostic object.");
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            Require(actual.Add(property.Name), "Duplicate diagnostic JSON field.");
        Require(actual.SetEquals(names), "Invalid diagnostic fields.");
    }

    internal static JsonElement Object(JsonElement value, string name)
    {
        Require(value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out _),
            "Missing diagnostic object.");
        var member = value.GetProperty(name);
        Require(member.ValueKind == JsonValueKind.Object, "Invalid diagnostic object.");
        return member;
    }

    internal static JsonElement Member(JsonElement value, string name)
    {
        Require(value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out _),
            "Missing diagnostic field.");
        return value.GetProperty(name);
    }

    internal static string Text(JsonElement value, string name, int maximum = 64)
    {
        var member = Member(value, name);
        Require(member.ValueKind == JsonValueKind.String, "Invalid diagnostic string.");
        var text = member.GetString()!;
        Require(text.Length is > 0 && text.Length <= maximum, "Invalid diagnostic string length.");
        return text;
    }

    internal static int Integer(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Number &&
            value.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0 && value.TryGetInt32(out _),
            "Diagnostic integer requires a signed-int32 JSON integer token.");
        return value.GetInt32();
    }

    internal static int Integer(JsonElement value, string name) => Integer(Member(value, name));

    internal static bool Boolean(JsonElement value, string name)
    {
        var member = Member(value, name);
        Require(member.ValueKind is JsonValueKind.True or JsonValueKind.False, "Invalid diagnostic Boolean.");
        return member.GetBoolean();
    }

    internal static long Decimal(JsonElement value, bool signed = false)
    {
        Require(value.ValueKind == JsonValueKind.String, "Diagnostic int64 requires a decimal string.");
        return Decimal(value.GetString()!, signed);
    }

    internal static long Decimal(string value, bool signed = false)
    {
        var start = signed && value.StartsWith('-') ? 1 : 0;
        Require(value.Length > start && value.Length - start <= 19 &&
            (value == "0" || value[start] is >= '1' and <= '9') &&
            value.AsSpan(start).IndexOfAnyExceptInRange('0', '9') < 0 &&
            long.TryParse(value, signed ? NumberStyles.AllowLeadingSign : NumberStyles.None,
                CultureInfo.InvariantCulture, out _), "Invalid diagnostic int64.");
        return long.Parse(value, signed ? NumberStyles.AllowLeadingSign : NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
