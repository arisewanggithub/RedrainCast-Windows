using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RedrainCast.Protocol.ProtocolJson;

namespace RedrainCast.Protocol;

/// <summary>
/// Provisional Android PR 37 contract, head 02f001b85ced50f96ce6fade18a1ca600b8db10c:
/// protocol/REMOTE_DIAGNOSTICS.md and DiagnosticProxyNegotiation.kt. No session or consent policy.
/// </summary>
public static class DiagnosticProxyProtocol
{
    public const int Version = 2;
    public const int MaximumBootstrapBytes = 4096;
    public const int MaximumDurationMs = 180_000;
    public static IReadOnlyList<string> BootstrapStages { get; } = Array.AsReadOnly(new[]
    {
        "socket_accepted", "hello_received", "hello_validated", "hello_reply_queued",
        "request_received", "owner_admitted", "capture_started", "lane_admitted"
    });
    public static IReadOnlySet<string> ReceiverFlags { get; } = new[]
    {
        "session", "recovery", "audio.transport", "audio.queue", "audio.output", "video.progress",
        "video.timing", "transport.health", "tail.details", "audio.timing", "audio.timing.work",
        "audio.timing.detail", "audio.timing.owner"
    }.ToFrozenSet(StringComparer.Ordinal);

    public sealed record Offer(long Session, string PairId, long ArmGeneration, IReadOnlySet<string> Flags,
        long ExpiresNs, int SamplePeriodMs);

    public sealed class Acceptance(string laneToken, string captureId, string clockId)
    {
        public string LaneToken { get; } = laneToken;
        public string CaptureId { get; } = captureId;
        public string ClockId { get; } = clockId;
    }

    public static JsonObject Capability() => JsonData.Object(("version", Version));

    // Callers supply actual runtime support; protocol support is not instrumentation availability.
    public static JsonObject ReceiverCapability(IEnumerable<string> supported)
    {
        var flags = supported.ToArray();
        Require(flags.Length is >= 1 and <= 64 && flags.Distinct(StringComparer.Ordinal).Count() == flags.Length &&
            flags.All(ReceiverFlags.Contains), "Invalid advertised receiver flags.");
        return JsonData.Object(("version", Version), ("receiverFlags", JsonData.Value(flags.Order(StringComparer.Ordinal))));
    }

    public static bool SupportsReceiver(JsonElement hello, IEnumerable<string> requested)
    {
        Validate(hello, DiagnosticProxyWire.LaneDepth);
        if (!hello.TryGetProperty("diagProxy", out _)) return false;
        var proxy = Object(hello, "diagProxy");
        var version = Integer(proxy, "version");
        Require(version > 0, "Invalid diagnostic proxy version.");
        if (version != Version) return false;
        Fields(proxy, "version", "receiverFlags");
        var advertised = Member(proxy, "receiverFlags");
        Require(advertised.ValueKind == JsonValueKind.Array && advertised.GetArrayLength() is >= 1 and <= 64,
            "Invalid advertised receiver flag count.");
        var flags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in advertised.EnumerateArray())
        {
            Require(item.ValueKind == JsonValueKind.String, "Invalid advertised receiver flag.");
            var flag = item.GetString()!;
            Require(flag.Length is > 0 and <= 64 && flags.Add(flag), "Invalid advertised receiver flag.");
        }
        return requested.All(flags.Contains);
    }

    public static Offer? ParseOffer(JsonElement hello, long receivedNs)
    {
        Validate(hello, DiagnosticProxyWire.LaneDepth);
        if (!hello.TryGetProperty("diagProxy", out _)) return null;
        var proxy = Object(hello, "diagProxy");
        var version = Integer(proxy, "version");
        Require(version > 0, "Invalid diagnostic proxy version.");
        if (version != Version)
        {
            Require(!proxy.TryGetProperty("offer", out _), "Unsupported armed diagnostic proxy revision.");
            return null;
        }
        if (!proxy.TryGetProperty("offer", out _))
        {
            Fields(proxy, "version");
            return null;
        }
        Fields(proxy, "version", "offer");
        var value = Object(proxy, "offer");
        Fields(value, "session", "pairId", "armGeneration", "receiverFlags", "durationMs", "samplePeriodMs");
        var session = Decimal(Member(value, "session"));
        var generation = Decimal(Member(value, "armGeneration"));
        Require(session > 0 && generation > 0, "Invalid diagnostic proxy identity.");
        var duration = Integer(value, "durationMs");
        var period = Integer(value, "samplePeriodMs");
        Require(duration is >= 1 and <= MaximumDurationMs && period is >= 100 and <= 5000,
            "Invalid diagnostic proxy timing.");
        long expiry;
        try { expiry = checked(receivedNs + duration * 1_000_000L); }
        catch (OverflowException) { throw new FormatException("Invalid diagnostic proxy deadline."); }
        return new(session, Text(value, "pairId"), generation,
            ParseFlags(Member(value, "receiverFlags")), expiry, period);
    }

    public static IReadOnlySet<string> ParseFlags(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is >= 1 and <= 16,
            "Invalid selected receiver flag count.");
        var flags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            Require(item.ValueKind == JsonValueKind.String, "Invalid selected receiver flag.");
            var flag = item.GetString()!;
            Require(ReceiverFlags.Contains(flag) && flags.Add(flag), "Unsupported or duplicate receiver flag.");
        }
        ValidateSelection(flags);
        return flags.ToFrozenSet(StringComparer.Ordinal);
    }

    internal static void ValidateSelection(IReadOnlySet<string> flags)
    {
        Require(flags.All(ReceiverFlags.Contains), "Unsupported receiver flag.");
        foreach (var (selected, required) in new[]
        {
            ("video.timing", "video.progress"), ("audio.timing.work", "audio.timing"),
            ("audio.timing.detail", "audio.timing.work"), ("audio.timing.owner", "audio.timing.detail")
        }) Require(!flags.Contains(selected) || flags.Contains(required), "Missing diagnostic flag prerequisite.");
    }

    public static void ValidateRequest(JsonElement request, long session, Offer? offer)
    {
        Validate(request, DiagnosticProxyWire.LaneDepth);
        if (offer is null)
        {
            Require(!request.TryGetProperty("diagProxy", out _), "Unsolicited diagnostic proxy request.");
            return;
        }
        var proxy = Object(request, "diagProxy");
        Fields(proxy, "version", "pairId", "armGeneration");
        Require(Integer(proxy, "version") == Version && session == offer.Session &&
            Text(proxy, "pairId") == offer.PairId && Decimal(Member(proxy, "armGeneration")) == offer.ArmGeneration,
            "Diagnostic proxy request identity mismatch.");
    }

    public static Acceptance ParseAcceptance(JsonElement response, Offer offer)
    {
        Validate(response, DiagnosticProxyWire.LaneDepth);
        var proxy = Object(response, "diagProxy");
        Fields(proxy, "version", "pairId", "armGeneration", "laneToken", "captureId", "clockId");
        Require(Integer(proxy, "version") == Version && Text(proxy, "pairId") == offer.PairId &&
            Decimal(Member(proxy, "armGeneration")) == offer.ArmGeneration, "Invalid diagnostic proxy acceptance.");
        var token = Text(proxy, "laneToken");
        ValidateToken(token);
        return new(token, Text(proxy, "captureId"), Text(proxy, "clockId"));
    }

    private static void ValidateToken(string token) =>
        Require(token.Length == 64 && token.All(char.IsAsciiHexDigit), "Invalid diagnostic lane token.");

    public static int ValidateLaneHello(JsonElement hello, long session, Offer offer, string token)
    {
        Validate(hello, DiagnosticProxyWire.LaneDepth);
        Fields(hello, "role", "version", "pairId", "armGeneration", "token", "remainingMs");
        Require(Text(hello, "role", 16) == "diagnostic" && Integer(hello, "version") == Version &&
            session == offer.Session && Text(hello, "pairId") == offer.PairId &&
            Decimal(Member(hello, "armGeneration")) == offer.ArmGeneration, "Invalid diagnostic lane owner.");
        var supplied = Text(hello, "token");
        ValidateToken(supplied);
        ValidateToken(token);
        Require(CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), Encoding.ASCII.GetBytes(token)),
            "Invalid diagnostic lane token.");
        var remaining = Integer(hello, "remainingMs");
        Require(remaining is >= 1 and <= MaximumDurationMs, "Invalid diagnostic lane lease.");
        return remaining;
    }

    public static JsonElement ValidateReady(JsonElement ready, Offer offer, Acceptance accepted)
    {
        Validate(ready, DiagnosticProxyWire.LaneDepth);
        Fields(ready, "version", "state", "pairId", "armGeneration", "captureId", "clockId", "bootstrap");
        Require(Integer(ready, "version") == Version && Text(ready, "state", 16) == "ready" &&
            Text(ready, "pairId") == offer.PairId && Decimal(Member(ready, "armGeneration")) == offer.ArmGeneration &&
            Text(ready, "captureId") == accepted.CaptureId && Text(ready, "clockId") == accepted.ClockId,
            "Invalid diagnostic READY identity.");
        var bootstrap = Object(ready, "bootstrap");
        ValidateBootstrap(bootstrap, offer.Session, offer.PairId, accepted.CaptureId, accepted.ClockId);
        return bootstrap.Clone();
    }

    public static void ValidateBootstrap(JsonElement bootstrap, long session, string pairId, string captureId, string clockId)
    {
        _ = Encode(bootstrap, MaximumBootstrapBytes, DiagnosticProxyWire.LaneDepth);
        Fields(bootstrap, "session", "pairId", "captureId", "clockId", "complete", "loss", "stages");
        Require(Decimal(Member(bootstrap, "session")) == session && Text(bootstrap, "pairId") == pairId &&
            Text(bootstrap, "captureId") == captureId && Text(bootstrap, "clockId") == clockId &&
            Boolean(bootstrap, "complete") && !Boolean(bootstrap, "loss"), "Invalid diagnostic bootstrap identity or coverage.");
        var stages = Member(bootstrap, "stages");
        Require(stages.ValueKind == JsonValueKind.Array && stages.GetArrayLength() == BootstrapStages.Count,
            "Invalid diagnostic bootstrap stage count.");
        long previous = -1;
        for (var index = 0; index < BootstrapStages.Count; index++)
        {
            var stage = stages[index];
            Fields(stage, "stage", "monoNs");
            var at = Decimal(Member(stage, "monoNs"));
            Require(Text(stage, "stage") == BootstrapStages[index] && at >= previous,
                "Invalid diagnostic bootstrap stage order.");
            previous = at;
        }
    }
}
