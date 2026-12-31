using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public sealed class VideoSyncNegotiationException(string detail, Exception? inner = null)
    : IOException($"UNSUPPORTED_CONFIG: {detail}", inner)
{
    public static bool Contains(Exception error) =>
        error is VideoSyncNegotiationException ||
        error is AggregateException aggregate && aggregate.InnerExceptions.Any(Contains) ||
        error.InnerException is { } inner && Contains(inner);

    public static void RequireAcknowledgement(JsonElement hello, bool selected)
    {
        ValidateKnownShape(hello, selected);
        try { VideoClockProtocol.RequireWindowsAcknowledgement(hello, selected); }
        catch (FormatException error)
        {
            if (selected)
                throw new VideoSyncNegotiationException(error.Message, error);
            throw new ProtocolException(error.Message, "UNSUPPORTED_CONFIG");
        }
    }

    public static void RequireCombination(JsonElement hello, string codec, HdrVideoFormat color,
        OptionalFeatureCapabilities offered)
    {
        ValidateKnownShape(hello, selected: true);
        var accepted = OptionalFeatureProtocol.Capabilities(hello);
        try { VideoClockProtocol.RequireWindowsCombination(codec, color, offered, accepted); }
        catch (FormatException error) { throw new VideoSyncNegotiationException(error.Message, error); }
    }

    private static void ValidateKnownShape(JsonElement hello, bool selected)
    {
        if (!WellFormedCapabilities(hello) ||
            hello.TryGetProperty("uncappedFps", out var uncapped) &&
                uncapped.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProtocolException("Malformed receiver capability acknowledgement.");
        try
        {
            _ = TrackNegotiation.Capability(hello, "audioOnlyVersion", offered: !selected, acknowledgement: selected);
            _ = SessionTelemetryV2.Negotiated(hello);
            _ = ReceiverOptionProtocol.Capabilities(hello);
            _ = OptionalFeatureProtocol.Capabilities(hello);
            _ = HdrVideoProtocol.Capabilities(hello);
        }
        catch (FormatException error) { throw new ProtocolException(error.Message); }
    }

    private static bool WellFormedCapabilities(JsonElement hello)
    {
        string[] revisions = ["audioRecoveryCommitRevision", "streamRecoveryVersion", "videoClockVersion",
            "windowsEstimatedAudioLedPresentationVersion"];
        foreach (var name in revisions.Append("streamRecovery"))
        {
            var members = hello.EnumerateObject().Where(member => member.NameEquals(name)).ToArray();
            if (members.Length == 0) continue;
            if (members.Length != 1) return false;
            var value = members[0].Value;
            if (name == "streamRecovery")
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            }
            else if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version) ||
                version <= 0 || value.GetRawText().Any(character => character is < '0' or > '9')) return false;
        }
        return true;
    }
}
