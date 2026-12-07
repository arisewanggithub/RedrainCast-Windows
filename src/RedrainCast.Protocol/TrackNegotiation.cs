using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedrainCast.Protocol;

public static class TrackNegotiation
{
    public const int Version = 1;

    public static bool Capability(JsonElement hello, string name, bool offered = true, bool acknowledgement = false)
    {
        var members = hello.EnumerateObject().Where(member => member.Name == name).ToArray();
        if (members.Length == 0) return false;
        if (members.Length != 1 || members[0].Value.ValueKind != JsonValueKind.Number ||
            !members[0].Value.TryGetInt32(out var version) || version <= 0)
            throw new FormatException($"{name} requires an exact positive signed-int32 integer.");
        if (acknowledgement && (!offered || version != Version))
            throw new FormatException($"Unrequested or incompatible {name} acknowledgement.");
        return version == Version;
    }

    public static bool VideoClock(JsonElement request, bool video, bool audio, bool negotiated)
    {
        var members = request.EnumerateObject().Where(member => member.Name == "videoClock").ToArray();
        if (!video || !audio)
        {
            if (members.Length != 0) throw new FormatException("Single-track sessions must omit videoClock.");
            return false;
        }
        if (!negotiated || members.Length != 1)
            throw new FormatException("Dual-track sessions require negotiated independent videoClock v1. Update the peer.");
        var value = members[0].Value;
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 2 ||
            !value.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != Version ||
            !value.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() != "independent")
            throw new FormatException("videoClock requires version 1 and mode independent.");
        return true;
    }

    public static JsonObject IndependentVideoClock => JsonData.Object(("version", Version), ("mode", "independent"));

    public static void RequireTracks(JsonElement accept, bool video, bool audio)
    {
        uint[] expected = video ? audio ? [1u, 2u] : [1u] : audio ? [2u] : [];
        if (expected.Length == 0 || !accept.TryGetProperty("tracks", out var tracks) ||
            tracks.ValueKind != JsonValueKind.Array || tracks.GetArrayLength() != expected.Length ||
            tracks.EnumerateArray().Select((item, index) => item.ValueKind == JsonValueKind.Number &&
                item.TryGetInt32(out var value) && value == expected[index]).Any(matches => !matches))
            throw new FormatException("SESSION_ACCEPT must contain exactly the requested enabled tracks in order.");
    }
}
