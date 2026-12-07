using System.Text;
using System.Text.Json;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

public sealed class SessionTelemetryV2WireTests
{
    // Same compact wire shape and numeric layouts as Android SessionTelemetryProtocol/collector.
    internal const string Empty = """
        {"state":"session-telemetry","message":"metadata","version":2,"seq":"1","atNs":"123","final":false,"current":[],"events":[],"firstPressure":null,"firstFailure":null,"dropped":"0","coalesced":"0","omitted":"0","unsent":"0"}
        """;
    internal static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    internal static TelemetryBatch Parse(string text, TelemetryEndpoint role = TelemetryEndpoint.Receiver) =>
        SessionTelemetryV2.Parse(Bytes(text), role, true);
    internal static JsonDocument Json(string text) => JsonDocument.Parse(text);

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192}}""", true)]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":2000,"maxBatchBytes":8192}}""", false)]
    [InlineData("""{"sessionTelemetry":{"version":3,"newField":{"mode":"batch"},"intervalMs":"different schema"}}""", false)]
    public void NegotiationMatchesAndroid(string text, bool expected)
    {
        using var document = Json(text);
        Assert.Equal(expected, SessionTelemetryV2.Negotiated(document.RootElement));
    }

    [Fact]
    public void NegotiationUsesWireDepthForUnknownFieldsAndTelemetryDepthForCapability()
    {
        var deepUnknown = "{\"unknownOption\":" + new string('[', 18) + "0" +
            new string(']', 18) + "}";
        using (var document = Json(deepUnknown))
            Assert.False(SessionTelemetryV2.Negotiated(document.RootElement));

        var deepCapability = "{\"sessionTelemetry\":{\"version\":3,\"unknown\":" +
            new string('[', 16) + "0" + new string(']', 16) + "}}";
        using var malformed = Json(deepCapability);
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Negotiated(malformed.RootElement));
    }

    [Theory]
    [InlineData("""{"sessionTelemetry":null}""")]
    [InlineData("""{"sessionTelemetry":{"version":2}}""")]
    [InlineData("""{"sessionTelemetry":{"version":"2","intervalMs":1000,"maxBatchBytes":8192}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2.0,"intervalMs":1000,"maxBatchBytes":8192}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2e0,"intervalMs":1000,"maxBatchBytes":8192}}""")]
    [InlineData("""{"sessionTelemetry":{"version":200e-2,"intervalMs":1000,"maxBatchBytes":8192}}""")]
    [InlineData("""{"sessionTelemetry":{"version":0}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2147483648}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192,"extra":true}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192,"version":2}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":0,"maxBatchBytes":8192}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":"8192"}}""")]
    [InlineData("""{"sessionTelemetry":{"version":3,"unknown":"\ud800"}}""")]
    [InlineData("""{"sessionTelemetry":{"version":3,"unknown":2147483648}}""")]
    [InlineData("""{"sessionTelemetry":{"version":3,"unknown":1e999}}""")]
    public void MalformedCapabilitiesFailClosed(string text)
    {
        using var document = Json(text);
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Negotiated(document.RootElement));
    }

    [Theory]
    [InlineData("\"version\":2", "\"version\":1")]
    [InlineData("\"version\":2", "\"version\":2,\"version\":2")]
    [InlineData("\"version\":2", "\"version\":2.0")]
    [InlineData("\"version\":2", "\"version\":2e0")]
    [InlineData("\"seq\":\"1\"", "\"seq\":1")]
    [InlineData("\"seq\":\"1\"", "\"seq\":\"0\"")]
    [InlineData("\"seq\":\"1\"", "\"seq\":\"01\"")]
    [InlineData("\"seq\":\"1\"", "\"seq\":\"+1\"")]
    [InlineData("\"atNs\":\"123\"", "\"atNs\":\"-1\"")]
    [InlineData("\"dropped\":\"0\"", "\"dropped\":\"-0\"")]
    [InlineData("\"unsent\":\"0\"", "\"unsent\":\"9223372036854775808\"")]
    [InlineData("\"final\":false", "\"final\":\"false\"")]
    [InlineData("\"events\":[]", "\"events\":null")]
    [InlineData("\"current\":[]", "\"current\":[null]")]
    [InlineData("\"firstPressure\":null", "\"firstPressure\":[2,2,2,1,\"1\",\"0\",[]]")]
    [InlineData("\"events\":[]", "\"events\":[[11,0,2,1,\"1\",\"0\",[\"1\",\"-1\",\"2\"]]]")]
    [InlineData("\"events\":[]", "\"events\":[[11,6,2,1,\"1\",\"3\",[]]]")]
    [InlineData("\"current\":[]", "\"current\":[[12,0,0,0,\"1\",\"0\",[]]]")]
    [InlineData("\"current\":[]", "\"current\":[[1,12,0,0e0,\"1\",\"0\",[]]]")]
    public void MalformedBatchesFailClosed(string original, string replacement) =>
        Assert.Throws<FormatException>(() => Parse(Empty.Replace(original, replacement)));

    [Fact]
    public void OriginalByteAndRowBoundsAreEnforced()
    {
        var atLimit = Empty + new string(' ', SessionTelemetryV2.MaximumBatchBytes - Bytes(Empty).Length);
        Parse(atLimit);
        Assert.Throws<FormatException>(() => Parse(atLimit + " "));
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Parse([0xc3, 0x28], TelemetryEndpoint.Receiver, true));
        var row = "[1,12,0,0,\"1\",\"0\",[]]";
        var paddedRow = row.Insert(1, new string(' ', 512 - row.Length));
        Parse(Empty.Replace("\"current\":[]", $"\"current\":[{paddedRow}]"));
        Assert.Throws<FormatException>(() => Parse(
            Empty.Replace("\"current\":[]", $"\"current\":[{paddedRow.Insert(1, " ")}]")));
        var sixtyFour = string.Join(",", Enumerable.Repeat(row, 64));
        Parse(Empty.Replace("\"events\":[]", $"\"events\":[{sixtyFour}]"));
        Assert.Throws<FormatException>(() => Parse(Empty.Replace("\"events\":[]", $"\"events\":[{sixtyFour},{row}]")));
        var nested = new string('[', 17) + "0" + new string(']', 17);
        Assert.Throws<FormatException>(() => Parse(Empty.Replace("\"current\":[]", $"\"current\":{nested}")));
    }

    [Fact]
    public void EscapedNamesAndOriginalEscapedRowBytesRemainStrict()
    {
        Assert.Throws<FormatException>(() => Parse(Empty.Replace("\"version\":2",
            "\"version\":2,\"\\u0076ersion\":2")));
        using var duplicate = Json("""{"sessionTelemetry":{"version":3,"unknown":{"x":1,"\u0078":2}}}""");
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Negotiated(duplicate.RootElement));
        var escapedDecimal = "\"" + string.Concat(Enumerable.Repeat("\\u0031", 19)) + "\"";
        var details = string.Join(",", Enumerable.Repeat(escapedDecimal, 4));
        Parse(Empty.Replace("\"current\":[]", $"\"current\":[[1,12,0,0,\"1\",\"0\",[{details}]]]"));
        details += "," + escapedDecimal;
        Assert.Throws<FormatException>(() => Parse(Empty.Replace("\"current\":[]",
            $"\"current\":[[1,12,0,0,\"1\",\"0\",[{details}]]]")));
    }

    [Fact]
    public void SerializationPreservesInt64AndAndroidAnchorAndCausalLayouts()
    {
        var batch = Parse(Empty) with
        {
            Final = true, Sequence = long.MaxValue, AtNs = long.MaxValue,
            Current = [new(6, 12, 2, 1, 123, long.MinValue, [long.MinValue, long.MaxValue])],
            Events = [new(11, 0, 2, 1, 100, 1, [42, -1, 1]),
                new(11, 8, 2, 1, 101, 3, [1, 255, 0, 1, 2])],
            FirstPressure = new(2, 8, 2, 1, 100, 8, Enumerable.Range(0, 9).Select(i => (long)i).ToArray()),
            FirstFailure = new(1, 5, 0, 0, 110, 8, [2]),
            Dropped = 3, Coalesced = 4, Omitted = 5, Unsent = 6
        };
        var encoded = SessionTelemetryV2.Serialize(batch, TelemetryEndpoint.Receiver, true);
        var decoded = SessionTelemetryV2.Parse(encoded, TelemetryEndpoint.Receiver, true);
        Assert.Equal(batch.Sequence, decoded.Sequence);
        Assert.True(decoded.Final);
        Assert.Equal(long.MinValue, decoded.Current.Single().Value);
        Assert.Equal(batch.Current.Single().Details, decoded.Current.Single().Details);
        Assert.Equal(batch.Events.Select(row => row.Value), decoded.Events.Select(row => row.Value));
        Assert.Equal(batch.FirstPressure.Details, decoded.FirstPressure!.Details);
        Assert.Equal(batch.FirstFailure.Value, decoded.FirstFailure!.Value);
        Assert.Equal((3L, 4L, 5L, 6L), (decoded.Dropped, decoded.Coalesced, decoded.Omitted, decoded.Unsent));
        Assert.Equal(encoded, SessionTelemetryV2.Serialize(decoded, TelemetryEndpoint.Receiver, true));
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Parse(encoded, TelemetryEndpoint.Sender, true));
    }

    [Fact]
    public void SerializationRejectsInvalidOrOversizedOutputAndUnnegotiatedInput()
    {
        var empty = Parse(Empty);
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Parse(Bytes(Empty), TelemetryEndpoint.Receiver, false));
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Serialize(empty, TelemetryEndpoint.Receiver, false));
        var row = new TelemetryRow(1, 12, 0, 0, 1, 0, Enumerable.Repeat(0L, 21).ToArray());
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Serialize(empty with { Events = [row] },
            TelemetryEndpoint.Receiver, true));
        row = row with { Generation = int.MaxValue, AtNs = long.MaxValue, Value = long.MinValue,
            Details = Enumerable.Repeat(long.MinValue, 20).ToArray() };
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Serialize(empty with { Events = [row] },
            TelemetryEndpoint.Receiver, true));
        row = row with { Details = Enumerable.Repeat(long.MaxValue, 10).ToArray() };
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Serialize(empty with
            { Events = Enumerable.Repeat(row, 64).ToArray() }, TelemetryEndpoint.Receiver, true));
        Assert.Throws<FormatException>(() => SessionTelemetryV2.Serialize(empty with
            { FirstPressure = new(2, 8, 2, 1, 1, 0, [0, 1, 2]) }, TelemetryEndpoint.Receiver, true));
    }
}
