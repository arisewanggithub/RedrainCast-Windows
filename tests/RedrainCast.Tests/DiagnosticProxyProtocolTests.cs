using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

// Vectors from Android PR 37 DiagnosticProxyNegotiationTest.kt, head 02f001b85ced50f96ce6fade18a1ca600b8db10c.
public sealed class DiagnosticProxyProtocolTests
{
    private static JsonElement Element(JsonNode value) =>
        JsonSerializer.SerializeToElement(value, new JsonSerializerOptions());

    private static JsonObject Offered(params string[] flags) => JsonData.Object(("diagProxy",
        JsonData.Object(("version", 2), ("offer", JsonData.Object(("session", "77"), ("pairId", "pair"),
            ("armGeneration", "9223372036854775807"), ("receiverFlags", JsonData.Value(flags.Length == 0 ? ["session"] : flags)),
            ("durationMs", 250), ("samplePeriodMs", 100))))));

    private static JsonObject Request() => JsonData.Object(("diagProxy",
        JsonData.Object(("version", 2), ("pairId", "pair"), ("armGeneration", "9223372036854775807"))));

    private static JsonObject Accepted() => JsonData.Object(("diagProxy",
        JsonData.Object(("version", 2), ("pairId", "pair"), ("armGeneration", "9223372036854775807"),
            ("laneToken", new string('a', 64)), ("captureId", "capture"), ("clockId", "clock"))));

    private static JsonObject Lane() => JsonData.Object(("role", "diagnostic"), ("version", 2), ("pairId", "pair"),
        ("armGeneration", "9223372036854775807"), ("token", new string('a', 64)), ("remainingMs", 100));

    private static JsonObject Bootstrap() => JsonData.Object(("session", "77"), ("pairId", "pair"),
        ("captureId", "capture"), ("clockId", "clock"), ("complete", true), ("loss", false),
        ("stages", JsonData.Array(DiagnosticProxyProtocol.BootstrapStages.Select((stage, index) => (stage, index)),
            item => JsonData.Object(("stage", item.stage), ("monoNs", (item.index + 10).ToString())))));

    [Fact]
    public void AndroidOfferLeaseAndExactRequestIdentityRoundTrip()
    {
        var offer = DiagnosticProxyProtocol.ParseOffer(Element(Offered()), 1_000_000_000)!;
        Assert.Equal(1_250_000_000, offer.ExpiresNs);
        Assert.Equal(long.MaxValue, offer.ArmGeneration);
        Assert.Equal(77, offer.Session);
        DiagnosticProxyProtocol.ValidateRequest(Element(Request()), 77, offer);
        var request = Request();
        request["diagProxy"]!["armGeneration"] = "9";
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateRequest(Element(request), 77, offer));
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateRequest(Element(Request()), 78, offer));
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateRequest(Element(Request()), 77, null));
        DiagnosticProxyProtocol.ValidateRequest(Element(new JsonObject()), 77, null);
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ParseOffer(Element(Offered()), long.MaxValue - 1));
    }

    [Theory]
    [InlineData("session", "0")]
    [InlineData("session", 77)]
    [InlineData("armGeneration", "01")]
    [InlineData("armGeneration", "9223372036854775808")]
    [InlineData("pairId", "")]
    [InlineData("durationMs", 0)]
    [InlineData("durationMs", 180001)]
    [InlineData("durationMs", "250")]
    [InlineData("durationMs", true)]
    [InlineData("samplePeriodMs", 99)]
    [InlineData("samplePeriodMs", 5001)]
    [InlineData("extra", true)]
    public void MalformedOffersCannotCreateALease(string field, object value)
    {
        var hello = Offered();
        hello["diagProxy"]!["offer"]![field] = JsonSerializer.SerializeToNode(value);
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ParseOffer(Element(hello), 0));
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(180000, 5000)]
    public void RemainingOfferTimingBoundariesAreAccepted(int duration, int period)
    {
        var hello = Offered();
        hello["diagProxy"]!["offer"]!["durationMs"] = duration;
        hello["diagProxy"]!["offer"]!["samplePeriodMs"] = period;
        var offer = DiagnosticProxyProtocol.ParseOffer(Element(hello), 17)!;
        Assert.Equal(17 + duration * 1_000_000L, offer.ExpiresNs);
        Assert.Equal(period, offer.SamplePeriodMs);
    }

    [Theory]
    [InlineData("""{"diagProxy":{"version":1,"offer":{}}}""")]
    [InlineData("""{"diagProxy":{"version":3,"offer":{}}}""")]
    [InlineData("""{"diagProxy":{"version":0}}""")]
    [InlineData("""{"diagProxy":{"version":2.0}}""")]
    [InlineData("""{"diagProxy":{"version":2e0}}""")]
    [InlineData("""{"diagProxy":{"version":"2"}}""")]
    [InlineData("""{"diagProxy":{"version":2,"version":2}}""")]
    [InlineData("""{"diagProxy":{"version":2,"extra":true}}""")]
    [InlineData("""{"diagProxy":null}""")]
    public void InvalidOrUnsupportedArmedRevisionDoesNotFallBack(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ParseOffer(document.RootElement, 0));
    }

    [Fact]
    public void AbsentCapabilityIsNotNegotiationAndAdvertisementUsesActualRuntimeFlags()
    {
        Assert.Null(DiagnosticProxyProtocol.ParseOffer(Element(new JsonObject()), 0));
        Assert.Null(DiagnosticProxyProtocol.ParseOffer(Element(JsonData.Object(("diagProxy", DiagnosticProxyProtocol.Capability()))), 0));
        var receiver = Element(JsonData.Object(("diagProxy",
            DiagnosticProxyProtocol.ReceiverCapability(["session", "audio.timing"]))));
        Assert.True(DiagnosticProxyProtocol.SupportsReceiver(receiver, ["session", "audio.timing"]));
        Assert.False(DiagnosticProxyProtocol.SupportsReceiver(receiver, ["audio.timing.work"]));
        Assert.False(DiagnosticProxyProtocol.SupportsReceiver(Element(new JsonObject()), ["session"]));
        Assert.False(DiagnosticProxyProtocol.SupportsReceiver(Element(JsonData.Object(("diagProxy",
            JsonData.Object(("version", 1))))), ["session"]));
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ReceiverCapability(["session", "session"]));
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ReceiverCapability(["unknown"]));
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""["session","session"]""")]
    [InlineData("""["unknown"]""")]
    [InlineData("""["video.timing"]""")]
    [InlineData("""["audio.timing.work"]""")]
    [InlineData("""["audio.timing","audio.timing.detail"]""")]
    [InlineData("""["audio.timing","audio.timing.work","audio.timing.owner"]""")]
    [InlineData("""[1]""")]
    [InlineData("""null""")]
    public void SelectedFlagsRejectUnsupportedDuplicateOrMissingPrerequisites(string json)
    {
        var hello = Offered();
        hello["diagProxy"]!["offer"]!["receiverFlags"] = JsonNode.Parse(json);
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ParseOffer(Element(hello), 0));
    }

    [Fact]
    public void CurrentOwnerAndVideoTimingSelectionsAreExplicit()
    {
        string[] flags = ["audio.timing", "audio.timing.work", "audio.timing.detail", "audio.timing.owner",
            "video.progress", "video.timing"];
        var offer = DiagnosticProxyProtocol.ParseOffer(Element(Offered(flags)), 0)!;
        Assert.True(offer.Flags.SetEquals(flags));
        var receiver = Element(JsonData.Object(("diagProxy", DiagnosticProxyProtocol.ReceiverCapability(flags))));
        Assert.True(DiagnosticProxyProtocol.SupportsReceiver(receiver, flags));
    }

    [Fact]
    public void AcceptanceLaneAndReadyUseAllIdentitiesWithoutLoggingToken()
    {
        var offer = DiagnosticProxyProtocol.ParseOffer(Element(Offered()), 0)!;
        var accepted = DiagnosticProxyProtocol.ParseAcceptance(Element(Accepted()), offer);
        Assert.DoesNotContain(accepted.LaneToken, accepted.ToString());
        Assert.Equal(100, DiagnosticProxyProtocol.ValidateLaneHello(Element(Lane()), 77, offer, accepted.LaneToken));
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateLaneHello(Element(Lane()), 78, offer, accepted.LaneToken));
        var lane = Lane();
        lane["token"] = new string('b', 64);
        var error = Assert.Throws<FormatException>(() =>
            DiagnosticProxyProtocol.ValidateLaneHello(Element(lane), 77, offer, accepted.LaneToken));
        Assert.DoesNotContain(new string('b', 64), error.Message);
        var ready = JsonData.Object(("version", 2), ("state", "ready"), ("pairId", "pair"),
            ("armGeneration", "9223372036854775807"), ("captureId", "capture"), ("clockId", "clock"),
            ("bootstrap", Bootstrap()));
        Assert.Equal("clock", DiagnosticProxyProtocol.ValidateReady(Element(ready), offer, accepted).GetProperty("clockId").GetString());
        ready["captureId"] = "other";
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateReady(Element(ready), offer, accepted));
    }

    [Theory]
    [InlineData("version", 1)]
    [InlineData("pairId", "other")]
    [InlineData("armGeneration", "9")]
    [InlineData("laneToken", "not-a-token")]
    [InlineData("captureId", "")]
    [InlineData("clockId", "")]
    [InlineData("extra", true)]
    public void InvalidAcceptanceNeverAuthorizesALane(string field, object value)
    {
        var response = Accepted();
        response["diagProxy"]![field] = JsonSerializer.SerializeToNode(value);
        var offer = DiagnosticProxyProtocol.ParseOffer(Element(Offered()), 0)!;
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ParseAcceptance(Element(response), offer));
    }

    [Theory]
    [InlineData("remainingMs", 0)]
    [InlineData("remainingMs", 180001)]
    [InlineData("version", 1)]
    [InlineData("role", "media")]
    [InlineData("pairId", "other")]
    [InlineData("armGeneration", "9")]
    [InlineData("extra", true)]
    public void InvalidLaneHelloNeverAuthorizesALane(string field, object value)
    {
        var lane = Lane();
        lane[field] = JsonSerializer.SerializeToNode(value);
        var offer = DiagnosticProxyProtocol.ParseOffer(Element(Offered()), 0)!;
        Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateLaneHello(Element(lane), 77, offer, new string('a', 64)));
    }

    [Fact]
    public void BootstrapRequiresExactEightStagesOrderedClockAndCompleteCoverage()
    {
        DiagnosticProxyProtocol.ValidateBootstrap(Element(Bootstrap()), 77, "pair", "capture", "clock");
        var changes = new Action<JsonObject>[]
        {
            value => value["loss"] = true,
            value => value["complete"] = false,
            value => value["session"] = "78",
            value => value["clockId"] = "other",
            value => value["extra"] = true,
            value => value["stages"]![1]!["monoNs"] = "1",
            value => value["stages"]![7]!["stage"] = "capture_started",
            value => ((JsonArray)value["stages"]!).RemoveAt(7),
            value => value["stages"]![0]!["monoNs"] = 10,
            value => value["stages"]![0]!["extra"] = true
        };
        foreach (var change in changes)
        {
            var value = Bootstrap();
            change(value);
            Assert.Throws<FormatException>(() => DiagnosticProxyProtocol.ValidateBootstrap(Element(value), 77, "pair", "capture", "clock"));
        }
    }
}
