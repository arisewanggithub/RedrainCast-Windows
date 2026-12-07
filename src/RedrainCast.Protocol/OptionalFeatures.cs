using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedrainCast.Protocol;

public sealed class OptionalFeatureCapabilities
{
    public static OptionalFeatureCapabilities None { get; } = new();
    private readonly HashSet<string> supported;
    public IReadOnlyList<string> Names { get; }
    public bool Any => supported.Count != 0;

    public OptionalFeatureCapabilities(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        supported = new(StringComparer.Ordinal);
        foreach (var name in names)
            if (!OptionalFeatureProtocol.ValidName(name) || !supported.Add(name) || supported.Count > 16)
                throw new ArgumentException("Invalid, duplicate or excessive optional feature names.", nameof(names));
        Names = Array.AsReadOnly(supported.Order(StringComparer.Ordinal).ToArray());
    }

    public bool Supports(string name) => supported.Contains(name);
    public OptionalFeatureCapabilities Intersect(OptionalFeatureCapabilities other) =>
        new(Names.Where(other.Supports).ToArray());
    public JsonObject WireValue
    {
        get
        {
            var value = JsonData.Object(("version", OptionalFeatureProtocol.Version),
                ("supported", JsonData.Value(Names)));
            if (JsonData.Bytes(value).Length > OptionalFeatureProtocol.MaximumBytes)
                throw new InvalidOperationException("Optional feature capability envelope exceeds 2048 UTF-8 bytes.");
            return value;
        }
    }
}

public static class DiagnosticFeatureIds
{
    public const string ReceiveDrop = "diagnostic.video.receiveDrop.v1";
    public const string QueueDrop = "diagnostic.video.queueDrop.v1";
    public const string DecodeDrop = "diagnostic.video.decodeDrop.v1";
    public static OptionalFeatureCapabilities VideoDropPoints { get; } = new(ReceiveDrop, QueueDrop, DecodeDrop);
}

public static class OptionalFeatureProtocol
{
    public const int Version = 1;
    public const int MaximumBytes = 2048;
    internal static bool ValidName(string? name) => name is { Length: >= 1 and <= 64 } && !name.Any(char.IsControl);

    public static OptionalFeatureCapabilities Capabilities(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Optional feature capabilities require an object.");
        var envelopes = root.EnumerateObject().Where(member => member.NameEquals("optionalFeatures")).ToArray();
        if (envelopes.Length == 0) return OptionalFeatureCapabilities.None;
        if (envelopes.Length != 1) throw new FormatException("Duplicate optionalFeatures.");
        var value = envelopes[0].Value;
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes)
            throw new FormatException("optionalFeatures requires an object of at most 2048 UTF-8 bytes.");
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in value.EnumerateObject())
            if (members.Count >= 16 || !ValidName(member.Name) || !members.Add(member.Name))
                throw new FormatException("Invalid or duplicate optionalFeatures member.");
        if (!value.TryGetProperty("version", out var revision) || revision.ValueKind != JsonValueKind.Number ||
            !revision.TryGetInt32(out var version) || version <= 0 ||
            revision.GetRawText().Any(character => character is < '0' or > '9'))
            throw new FormatException("optionalFeatures.version requires an exact positive signed-int32 integer.");
        if (!value.TryGetProperty("supported", out var supported) || supported.ValueKind != JsonValueKind.Array ||
            supported.GetArrayLength() > 16)
            throw new FormatException("optionalFeatures.supported requires at most 16 names.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in supported.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !ValidName(item.GetString()) || !names.Add(item.GetString()!))
                throw new FormatException("Invalid or duplicate optional feature name.");
        return version == Version ? new(names.ToArray()) : OptionalFeatureCapabilities.None;
    }

    public static OptionalFeatureCapabilities SessionCapabilities(JsonElement acceptance,
        OptionalFeatureCapabilities negotiated) => Capabilities(acceptance).Intersect(negotiated);
}
