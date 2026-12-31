using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedrainCast.Protocol;

public static class VideoClockProtocol
{
    public const int EstimatedVersion = 2;
    public const string EstimatedProfile = "android-projection-estimated-pcm";
    public const int WindowsEstimatedVersion = 1;
    public const string WindowsEstimatedProfile = "windows-wgc-process-loopback-estimated-pcm-v1";
    public const string WindowsAv1Sdr = "videoClock.windows.av1.sdr.v1";
    public const string WindowsHevcHdr10 = "videoClock.windows.hevc.hdr10.v1";
    public static OptionalFeatureCapabilities WindowsCombinations { get; } = new(WindowsAv1Sdr, WindowsHevcHdr10);

    public static string? WindowsCombination(string codec, HdrVideoFormat color) => (codec, color.Hdr10) switch
    {
        ("h264" or "h265", false) => null,
        ("av1", false) => WindowsAv1Sdr,
        ("h265", true) => WindowsHevcHdr10,
        _ => throw new FormatException("Unsupported selected Windows codec/color combination.")
    };

    public static void RequireWindowsCombination(string codec, HdrVideoFormat color,
        OptionalFeatureCapabilities offered, OptionalFeatureCapabilities accepted)
    {
        if (WindowsCombination(codec, color) is { } required &&
            (!offered.Supports(required) || !accepted.Supports(required)))
            throw new FormatException($"Selected Windows timing requires exact {required} agreement. No codec/color fallback is permitted.");
    }

    public static bool EstimatedCapability(JsonElement hello, bool offered = true, bool acknowledgement = false) =>
        Capability(hello, "estimatedAudioLedPresentationVersion", EstimatedVersion, offered, acknowledgement);

    public static bool WindowsEstimatedCapability(JsonElement hello, bool offered = true, bool acknowledgement = false) =>
        Capability(hello, "windowsEstimatedAudioLedPresentationVersion", WindowsEstimatedVersion, offered, acknowledgement);

    public static void RequireWindowsAcknowledgement(JsonElement hello, bool offered)
    {
        var supported = WindowsEstimatedCapability(hello, offered, acknowledgement: true);
        if (!offered) return;
        StreamRecovery.RequireAudioCommitRevision(hello);
        if (!StreamRecovery.Negotiated(hello, acknowledgement: true))
            throw new FormatException("Selected Windows timing requires base streamRecovery v2.");
        if (!TrackNegotiation.Capability(hello, "videoClockVersion", acknowledgement: true))
            throw new FormatException("Selected Windows timing requires base videoClock v1.");
        if (!supported)
            throw new FormatException("Receiver does not support the selected Windows audio-led timing profile. No fallback is permitted.");
    }

    private static bool Capability(JsonElement hello, string field, int supported, bool offered, bool acknowledgement)
    {
        var members = hello.EnumerateObject()
            .Where(member => member.NameEquals(field)).ToArray();
        if (members.Length == 0) return false;
        if (members.Length != 1 || members[0].Value.ValueKind != JsonValueKind.Number ||
            !members[0].Value.TryGetInt32(out var version) || version <= 0 ||
            members[0].Value.GetRawText().Any(character => character is < '0' or > '9'))
            throw new FormatException($"{field} requires an exact positive signed-int32 integer.");
        if (acknowledgement && (!offered || version != supported))
            throw new FormatException("Unrequested or incompatible estimated audio-led acknowledgement.");
        return version == supported;
    }

    public static JsonObject EstimatedSelection => JsonData.Object(
        ("version", TrackNegotiation.Version), ("mode", "audio-led"), ("sourceTiming", EstimatedProfile));
    public static JsonObject WindowsEstimatedSelection => JsonData.Object(
        ("version", TrackNegotiation.Version), ("mode", "audio-led"), ("sourceTiming", WindowsEstimatedProfile));

    public static bool IsWindowsSelection(JsonElement request) =>
        request.TryGetProperty("videoClock", out var clock) && clock.ValueKind == JsonValueKind.Object &&
        clock.TryGetProperty("sourceTiming", out var timing) && timing.ValueKind == JsonValueKind.String &&
        timing.GetString() == WindowsEstimatedProfile;

    public static bool Selection(JsonElement request, bool video, bool audio, bool negotiated,
        bool estimatedNegotiated, string codec, string source, bool windowsEstimatedNegotiated = false)
    {
        if (!request.TryGetProperty("videoClock", out var value) ||
            value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String ||
            mode.GetString() != "audio-led")
        {
            _ = TrackNegotiation.VideoClock(request, video, audio, negotiated);
            return false;
        }
        var windows = IsWindowsSelection(request);
        if (!video || !audio || !negotiated || !(windows ? windowsEstimatedNegotiated : estimatedNegotiated) ||
            request.EnumerateObject().Count(member => member.NameEquals("videoClock")) != 1 ||
            value.EnumerateObject().Count() != 3 ||
            value.EnumerateObject().Select(member => member.Name).Distinct(StringComparer.Ordinal).Count() != 3 ||
            !value.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != TrackNegotiation.Version || version.GetRawText() != "1" ||
            !value.TryGetProperty("sourceTiming", out var timing) || timing.ValueKind != JsonValueKind.String ||
            timing.GetString() != (windows ? WindowsEstimatedProfile : EstimatedProfile) ||
            codec is not ("raw" or "opus" or "aac") ||
            (windows ? source != "output" : source is not ("playback" or "output")))
            throw new FormatException("Unsupported audio-led presentation profile.");
        return true;
    }
}
