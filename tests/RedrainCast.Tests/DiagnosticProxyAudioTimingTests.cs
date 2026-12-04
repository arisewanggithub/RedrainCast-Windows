using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

public sealed class DiagnosticProxyAudioTimingTests
{
    private static JsonElement Element(JsonNode value) => JsonSerializer.SerializeToElement(value);
    private static HashSet<string> Flags(int revision) => new(new[]
    {
        "audio.timing", "audio.timing.work", "audio.timing.detail", "audio.timing.owner"
    }.Take(revision), StringComparer.Ordinal);

    private static JsonObject Source(int revision, int type, string a = "2", string b = "-1") =>
        JsonData.Object(("captureId", "capture"), ("seq", "9"), ("monoNs", "9223372036854775807"),
            ("role", "receiver"), ("session", "77"), ("kind", "AUDIO_TIMING"),
            ("data", JsonData.Object(("schema", $"audio_timing_v{revision}"), ("attempted", "1"),
                ("dropped", "0"), ("droppedBeforeSequence", "0"), ("batchDropped", "0"),
                ("events", new JsonArray(new JsonArray("1", "200", 1, "0", type, a, b))))));

    [Theory]
    [InlineData(1, 21, "1", "2")]
    [InlineData(2, 22, "2", "-1")]
    [InlineData(2, 23, "12", "100")]
    [InlineData(2, 24, "1", "0")]
    [InlineData(3, 22, "13", "100")]
    [InlineData(3, 24, "14", "100")]
    [InlineData(3, 29, "0", "100")]
    [InlineData(4, 30, "1", "2")]
    [InlineData(4, 31, "1", "2")]
    public void CurrentAndroidTimingSchemasRequireTheirExplicitSelections(int revision, int type, string a, string b)
    {
        var source = Element(Source(revision, type, a, b));
        DiagnosticProxyWire.ValidateSource(source, "receiver", 77, "capture", Flags(revision));
        if (revision > 1)
            Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(source, "receiver", 77, "capture", Flags(revision - 1)));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(source, "sender", 77, "capture", Flags(revision)));
    }

    [Theory]
    [InlineData(1, 22, "2", "100")]
    [InlineData(2, 25, "2", "100")]
    [InlineData(2, 22, "0", "100")]
    [InlineData(2, 22, "13", "100")]
    [InlineData(2, 22, "2", "-2")]
    [InlineData(3, 22, "15", "100")]
    [InlineData(4, 30, "0", "1")]
    [InlineData(4, 31, "1", "0")]
    [InlineData(4, 32, "1", "1")]
    [InlineData(1, 0, "1", "1")]
    public void InvalidEventAndWorkerOwnerBoundariesAreRejected(int revision, int type, string a, string b) =>
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(Source(revision, type, a, b)),
            "receiver", 77, "capture", Flags(revision)));

    [Fact]
    public void NumericFieldsEventSequenceCountAndLossCannotBeCoerced()
    {
        var changes = new Action<JsonObject>[]
        {
            value => value["data"]!["events"]![0]![0] = "0",
            value => value["data"]!["events"]![0]![0] = "2",
            value => value["data"]!["events"]![0]![1] = 200,
            value => value["data"]!["events"]![0]![2] = 0,
            value => value["data"]!["events"]![0]![4] = "22",
            value => value["data"]!["events"]![0]![5] = 2,
            value => value["data"]!["events"]![0]![6] = "-0",
            value => value["data"]!["dropped"] = "2",
            value => value["data"]!["batchDropped"] = "2",
            value => value["data"]!["extra"] = true,
            value => ((JsonArray)value["data"]!["events"]!).Clear(),
            value => ((JsonArray)value["data"]!["events"]!).Add(value["data"]!["events"]![0]!.DeepClone()),
            value => ((JsonArray)value["data"]!["events"]![0]!).Add("0")
        };
        foreach (var change in changes)
        {
            var source = Source(2, 22);
            change(source);
            Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(source), "receiver", 77, "capture", Flags(2)));
        }
    }

    [Fact]
    public void SelectedTerminalRequiresExactAudioLossAndProducerSummary()
    {
        var source = Source(1, 21);
        source["kind"] = "CAPTURE_ENDED";
        source["data"] = JsonData.Object(("audioTiming", JsonData.Object(("attempted", "2"), ("dropped", "1"),
            ("droppedBeforeSequence", "0"), ("batchDropped", "0"), ("producersAtClose", "0"), ("pendingProducers", "0"))));
        DiagnosticProxyWire.ValidateSource(Element(source), "receiver", 77, "capture", Flags(1));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(source), "receiver", 77, "capture", Flags(0)));
        source["data"]!["audioTiming"]!["dropped"] = "3";
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(source), "receiver", 77, "capture", Flags(1)));
        source["data"] = new JsonObject();
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(source), "receiver", 77, "capture", Flags(1)));
        DiagnosticProxyWire.ValidateSource(Element(source), "receiver", 77, "capture", Flags(0));
    }
}
