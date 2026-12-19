using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedrainCast.Protocol;

public sealed record ReceiverOptions(bool PlaybackStats = false, int? VideoQueueLimitMs = null, int? AudioQueueLimitMs = null)
{
    public static ReceiverOptions None { get; } = new();
}

public sealed record ReceiverOptionCapabilities(bool PlaybackStats = false, bool VideoQueueLimitMs = false, bool AudioQueueLimitMs = false)
{
    public static ReceiverOptionCapabilities None { get; } = new();
    public static ReceiverOptionCapabilities Implemented { get; } = new(true, true, true);
    public bool Any => PlaybackStats || VideoQueueLimitMs || AudioQueueLimitMs;
    public ReceiverOptionCapabilities Intersect(ReceiverOptionCapabilities other) => new(PlaybackStats && other.PlaybackStats,
        VideoQueueLimitMs && other.VideoQueueLimitMs, AudioQueueLimitMs && other.AudioQueueLimitMs);
    public ReceiverOptions Select(bool playbackStats) => new(PlaybackStats && playbackStats);
    public ReceiverOptions Select(bool playbackStats, bool video, bool audio, int videoLimit, int audioLimit)
    {
        if (video && !VideoQueueLimitMs || audio && !AudioQueueLimitMs)
            throw new FormatException("Enabled tracks require receiver queue-limit support. Update the receiver.");
        ValidateLimit(videoLimit); ValidateLimit(audioLimit);
        return new(PlaybackStats && playbackStats, video ? videoLimit : null, audio ? audioLimit : null);
    }
    private static void ValidateLimit(int limit)
    {
        if (!ReceiverOptionProtocol.IsQueueLimit(limit)) throw new FormatException("Queue limits must be 250, 500, 750, 1000 or 2000 ms.");
    }
    public JsonObject WireValue => JsonData.Object(("version", ReceiverOptionProtocol.Version),
        ("supported", JsonData.Value(new[] { PlaybackStats ? "playbackStats" : null,
            VideoQueueLimitMs ? "videoQueueLimitMs" : null, AudioQueueLimitMs ? "audioQueueLimitMs" : null }
            .OfType<string>().ToArray())));
}

public static class ReceiverOptionProtocol
{
    public const int Version = 1;
    public const int MaximumBytes = 2048;
    public static bool IsQueueLimit(int value) => value is 250 or 500 or 750 or 1000 or 2000;
    private static void Envelope(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > MaximumBytes)
            throw new FormatException("receiverOptions requires an object of at most 2048 UTF-8 bytes.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in value.EnumerateObject())
            if (names.Count >= 16 || member.Name.Length is < 1 or > 64 || member.Name.Any(char.IsControl) || !names.Add(member.Name))
                throw new FormatException("receiverOptions has too many, oversized or duplicate members.");
    }

    private static int Revision(JsonElement value)
    {
        if (!value.TryGetProperty("version", out var revision) || revision.ValueKind != JsonValueKind.Number ||
            !revision.TryGetInt32(out var number) || number <= 0)
            throw new FormatException("receiverOptions.version requires a positive signed-int32 integer.");
        return number;
    }

    private static bool Member(JsonElement root, out JsonElement value)
    {
        value = default;
        var count = 0;
        foreach (var member in root.EnumerateObject())
            if (member.NameEquals("receiverOptions")) { value = member.Value; count++; }
        if (count > 1) throw new FormatException("Duplicate receiverOptions.");
        if (count == 0) return false;
        Envelope(value);
        return true;
    }

    public static ReceiverOptionCapabilities Capabilities(JsonElement hello)
    {
        if (!Member(hello, out var value)) return ReceiverOptionCapabilities.None;
        var version = Revision(value);
        if (!value.TryGetProperty("supported", out var supported) || supported.ValueKind != JsonValueKind.Array ||
            supported.GetArrayLength() > 16)
            throw new FormatException("receiverOptions.supported requires at most 16 names.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in supported.EnumerateArray())
        {
            if (name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: >= 1 and <= 64 } text ||
                text.Any(char.IsControl) || !names.Add(text))
                throw new FormatException("Invalid or duplicate receiver option name.");
        }
        return new(version == Version && names.Contains("playbackStats"),
            version == Version && names.Contains("videoQueueLimitMs"), version == Version && names.Contains("audioQueueLimitMs"));
    }

    public static ReceiverOptions Parse(JsonElement request, ReceiverOptionCapabilities negotiated)
    {
        if (!Member(request, out var value)) return ReceiverOptions.None;
        var version = Revision(value);
        var enabled = false;
        if (value.TryGetProperty("playbackStats", out var stats))
        {
            if (stats.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException("receiverOptions.playbackStats requires Boolean.");
            enabled = stats.GetBoolean();
        }
        int? Limit(string name, bool supported)
        {
            if (!value.TryGetProperty(name, out var limit)) return null;
            if (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var milliseconds) || !IsQueueLimit(milliseconds))
                throw new FormatException($"receiverOptions.{name} requires an exact integer 250, 500, 750, 1000 or 2000.");
            if (version != Version || !supported) throw new FormatException($"receiverOptions.{name} was not negotiated.");
            return milliseconds;
        }
        return new(version == Version && negotiated.PlaybackStats && enabled,
            Limit("videoQueueLimitMs", negotiated.VideoQueueLimitMs), Limit("audioQueueLimitMs", negotiated.AudioQueueLimitMs));
    }

    public static void RequireTracks(ReceiverOptions options, bool video, bool audio)
    {
        if (video != options.VideoQueueLimitMs.HasValue || audio != options.AudioQueueLimitMs.HasValue)
            throw new FormatException("Queue-limit selections are required for enabled tracks and forbidden for disabled tracks. Update the peer.");
    }

    public static void RequireAcknowledgement(JsonElement accept, ReceiverOptions selected)
    {
        if (!Member(accept, out var value) || Revision(value) != Version)
            throw new FormatException("SESSION_ACCEPT must echo receiverOptions revision 1.");
        var echoed = Parse(accept, ReceiverOptionCapabilities.Implemented);
        if (echoed != selected) throw new FormatException("SESSION_ACCEPT must echo the exact selected receiverOptions.");
    }

    public static JsonObject WireValue(ReceiverOptions options)
    {
        var value = JsonData.Object(("version", Version));
        if (options.PlaybackStats) value["playbackStats"] = true;
        if (options.VideoQueueLimitMs is { } video)
        {
            if (!IsQueueLimit(video)) throw new FormatException("Invalid video queue limit.");
            value["videoQueueLimitMs"] = video;
        }
        if (options.AudioQueueLimitMs is { } audio)
        {
            if (!IsQueueLimit(audio)) throw new FormatException("Invalid audio queue limit.");
            value["audioQueueLimitMs"] = audio;
        }
        return value;
    }
}
