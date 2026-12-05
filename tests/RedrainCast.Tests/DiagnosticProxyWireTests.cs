using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

// Inline vectors correspond to Android PR 37 DiagnosticProxyWireTest.kt at the pinned contract head.
public sealed class DiagnosticProxyWireTests
{
    private static JsonElement Element(JsonNode value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement Element(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }
    private static IReadOnlySet<string> Flags(params string[] values) => new HashSet<string>(values, StringComparer.Ordinal);
    private static JsonObject Record() => JsonData.Object(("captureId", "capture"), ("seq", "9"),
        ("monoNs", "9223372036854775807"), ("kind", "CAPTURE_STARTED"), ("data", new JsonObject()));
    private static JsonObject Frame() => JsonData.Object(("v", 2), ("type", "END"), ("pairId", "pair"),
        ("session", "77"), ("armGeneration", "9"), ("captureId", "capture"));

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void CanonicalUnsignedDecimalPreservesInt64(string value, long expected) =>
        Assert.Equal(expected, DiagnosticProxyWire.ParseDecimal(value));

    [Theory]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("-1", -1L)]
    [InlineData("0", 0L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void SignedMetricDecimalPreservesInt64(string value, long expected) =>
        Assert.Equal(expected, DiagnosticProxyWire.ParseDecimal(value, signed: true));

    [Theory]
    [InlineData("")]
    [InlineData("01")]
    [InlineData("-0")]
    [InlineData("-01")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1.0")]
    [InlineData("1e0")]
    [InlineData("9223372036854775808")]
    [InlineData("-9223372036854775809")]
    [InlineData("\u0661")]
    public void MalformedDecimalIsRejectedWithoutEchoingInput(string value)
    {
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ParseDecimal(value));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ParseDecimal(value, signed: true));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.0")]
    [InlineData("true")]
    [InlineData("null")]
    public void NumericAndCoercedInt64ValuesAreRejected(string json) =>
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ParseDecimal(Element(json)));

    [Fact]
    public async Task AndroidLaneVectorUsesFourByteBigEndianLengthAndReportsWireBytes()
    {
        var value = Element("""{"v":2,"type":"RECORD","record":{"captureId":"capture","seq":"9","monoNs":"9223372036854775807","kind":"CAPTURE_STARTED","data":{}}}""");
        using var output = new MemoryStream();
        await DiagnosticProxyWire.WriteAsync(output, value);
        var bytes = output.ToArray();
        var expectedPayload = Encoding.UTF8.GetBytes(value.GetRawText());
        Assert.Equal((uint)expectedPayload.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes));
        Assert.Equal(expectedPayload, bytes[4..]);
        using var fragmented = new FragmentedStream(bytes, 1);
        var received = (await DiagnosticProxyWire.ReadAsync(fragmented))!;
        Assert.Equal(bytes.Length, received.Bytes);
        Assert.Equal(DiagnosticProxyWire.EncodeFrame(value), DiagnosticProxyWire.EncodeFrame(received.Value));
        Assert.Null(await DiagnosticProxyWire.ReadAsync(fragmented));
        Assert.DoesNotContain("CAPTURE_STARTED", received.ToString());
    }

    [Theory]
    [InlineData("RECORD")]
    [InlineData("LOSS")]
    [InlineData("CLOCK_REQUEST")]
    [InlineData("CLOCK_RESPONSE")]
    [InlineData("END")]
    [InlineData("ENDED")]
    [InlineData("AUDIO_PRESSURE")]
    public async Task CurrentLaneTypesRemainDistinctAndCoalescedFramesArePreserved(string type)
    {
        var frame = Frame();
        frame["type"] = type;
        using var stream = new MemoryStream();
        await DiagnosticProxyWire.WriteAsync(stream, Element(frame));
        await DiagnosticProxyWire.WriteAsync(stream, Element(Frame()));
        stream.Position = 0;
        Assert.Equal(type, (await DiagnosticProxyWire.ReadAsync(stream))!.Value.GetProperty("type").GetString());
        Assert.Equal("END", (await DiagnosticProxyWire.ReadAsync(stream))!.Value.GetProperty("type").GetString());
        Assert.Null(await DiagnosticProxyWire.ReadAsync(stream));
    }

    [Theory]
    [InlineData("00000000")]
    [InlineData("00004001")]
    [InlineData("ffffffff")]
    public async Task InvalidLengthIsRejectedBeforePayloadRead(string hex)
    {
        using var stream = new FragmentedStream(Convert.FromHexString(hex), 1);
        await Assert.ThrowsAsync<FormatException>(async () => await DiagnosticProxyWire.ReadAsync(stream));
    }

    [Theory]
    [InlineData("00")]
    [InlineData("000000")]
    [InlineData("000000027b")]
    public async Task PartialHeadersAndPayloadsAreNotOrderlyEof(string hex)
    {
        using var stream = new MemoryStream(Convert.FromHexString(hex));
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await DiagnosticProxyWire.ReadAsync(stream));
    }

    [Theory]
    [InlineData("""{"v":1,"type":"END"}""")]
    [InlineData("""{"v":2.0,"type":"END"}""")]
    [InlineData("""{"v":2e0,"type":"END"}""")]
    [InlineData("""{"v":"2","type":"END"}""")]
    [InlineData("""{"v":true,"type":"END"}""")]
    [InlineData("""{"v":2,"type":"UNKNOWN"}""")]
    [InlineData("""{"v":2,"v":2,"type":"END"}""")]
    [InlineData("""{"v":2,"type":"END","data":{"x":1,"x":2}}""")]
    [InlineData("""{"v":2,"type":"END","x":2147483648}""")]
    [InlineData("""{"v":2,"type":"END","x":1e999}""")]
    [InlineData("""{"v":2,"type":"END","x":"\uD800"}""")]
    [InlineData("""[]""")]
    [InlineData("""{}{}""")]
    public async Task InvalidJsonFailsClosedOnReadAndCannotBeWritten(string json)
    {
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ParseFrame(Encoding.UTF8.GetBytes(json)));
        if (json == "{}{}") return;
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<FormatException>(async () => await DiagnosticProxyWire.WriteAsync(output, Element(json)));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void MalformedUtf8AndFrameByteBoundaryAreStrict()
    {
        var invalid = Encoding.UTF8.GetBytes("""{"v":2,"type":"END","x":""").Concat(new byte[] { 0xff }).Concat("\"}"u8.ToArray()).ToArray();
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ParseFrame(invalid));
        var frame = Frame();
        frame["padding"] = "";
        var overhead = DiagnosticProxyWire.EncodeFrame(Element(frame)).Length;
        frame["padding"] = new string('x', DiagnosticProxyWire.MaximumFrameBytes - overhead);
        Assert.Equal(DiagnosticProxyWire.MaximumFrameBytes, DiagnosticProxyWire.EncodeFrame(Element(frame)).Length);
        frame["padding"] = new string('x', DiagnosticProxyWire.MaximumFrameBytes - overhead + 1);
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.EncodeFrame(Element(frame)));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ParseFrame(new byte[DiagnosticProxyWire.MaximumFrameBytes + 1]));
    }

    [Fact]
    public async Task CancelledReadAndWritePropagateWithoutProducingAFrame()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var stream = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await DiagnosticProxyWire.ReadAsync(stream, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await DiagnosticProxyWire.WriteAsync(stream, Element(Frame()), cancelled.Token));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public void UnboundSourceStaysUnboundAndBoundSourceRequiresExactIdentity()
    {
        var record = Record();
        var before = record.ToJsonString();
        Assert.Null(DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags()));
        Assert.Equal(before, record.ToJsonString());
        record["role"] = "receiver";
        record["session"] = "77";
        record["kind"] = "SESSION_BOUND";
        Assert.Equal(77, DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags()));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", null, "capture", Flags()));
    }

    [Theory]
    [InlineData("role", "receiver")]
    [InlineData("session", "77")]
    [InlineData("kind", "SESSION_BOUND")]
    [InlineData("kind", "AUDIO_TIMING")]
    [InlineData("captureId", "other")]
    [InlineData("seq", "0")]
    [InlineData("monoNs", 1)]
    [InlineData("track", 1)]
    [InlineData("generation", 1)]
    [InlineData("extra", true)]
    public void MalformedSourceCannotBeReboundOrAccepted(string field, object value)
    {
        var record = Record();
        record[field] = JsonSerializer.SerializeToNode(value);
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags()));
    }

    [Fact]
    public void SourceAndLaneDepthLimitsMatchAndroidValueDepth()
    {
        static JsonObject Nested(int depth)
        {
            var value = JsonData.Object(("x", 1));
            for (var index = 0; index < depth; index++) value = JsonData.Object(("x", value));
            return value;
        }
        var record = Record();
        record["data"] = Nested(5);
        DiagnosticProxyWire.ValidateSource(Element(record), "sender", null, "capture", Flags());
        _ = DiagnosticProxyWire.EncodeFrame(Element(JsonData.Object(("v", 2), ("type", "RECORD"), ("record", record))));
        record["data"] = Nested(6);
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "sender", null, "capture", Flags()));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.EncodeFrame(Element(JsonData.Object(("v", 2), ("type", "RECORD"), ("record", record)))));
    }

    [Fact]
    public void NormalAndSelectedVideoTimingUtf8BudgetsAreDifferent()
    {
        var record = Record();
        record["data"]!["padding"] = "";
        var overhead = Encoding.UTF8.GetByteCount(record.ToJsonString());
        record["data"]!["padding"] = new string('x', DiagnosticProxyWire.MaximumSourceBytes - overhead);
        DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags());
        record["data"]!["padding"] = record["data"]!["padding"]!.GetValue<string>() + "x";
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags()));
        record["kind"] = "VIDEO_PROGRESS";
        record["data"] = JsonData.Object(("metrics", JsonData.Object(("schema", "video_frame_timing"))), ("padding", ""));
        overhead = Encoding.UTF8.GetByteCount(record.ToJsonString());
        record["data"]!["padding"] = new string('x', DiagnosticProxyWire.MaximumVideoTimingBytes - overhead);
        DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags("video.progress", "video.timing"));
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags("video.progress")));
        record["data"]!["padding"] = record["data"]!["padding"]!.GetValue<string>() + "x";
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags("video.progress", "video.timing")));
    }

    [Fact]
    public void SourceBudgetCountsUtf8BytesRatherThanCharactersOrEscapedJson()
    {
        var record = Record();
        record["data"]!["padding"] = "";
        var available = DiagnosticProxyWire.MaximumSourceBytes - Encoding.UTF8.GetByteCount(record.ToJsonString());
        var padding = new string('\u4e2d', available / 3) + new string('x', available % 3);
        record["data"]!["padding"] = padding;
        var source = DiagnosticProxyWire.ParseSource(Encoding.UTF8.GetBytes(
            record.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            })));
        DiagnosticProxyWire.ValidateSource(source, "receiver", 77, "capture", Flags());
        record["data"]!["padding"] = padding + "x";
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags()));
    }

    [Fact]
    public void LaneAndOperationIdentitiesRemainExactDecimalStrings()
    {
        var binding = new DiagnosticProxyWire.Binding("pair", 77, 9, "capture");
        DiagnosticProxyWire.ValidateIdentity(Element(Frame()), binding);
        foreach (var (field, value) in new[] { ("pairId", "other"), ("session", "78"), ("armGeneration", "10"), ("captureId", "other") })
        {
            var frame = Frame();
            frame[field] = value;
            Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateIdentity(Element(frame), binding));
        }
        var record = Record();
        record["data"] = JsonData.Object(("operationId", "9223372036854775807"),
            ("inFlight", new JsonArray(JsonData.Object(("operationId", "7")))),
            ("metrics", JsonData.Object(("slowExampleOperationId", "8"))));
        DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags());
        record["data"]!["operationId"] = 7;
        Assert.Throws<FormatException>(() => DiagnosticProxyWire.ValidateSource(Element(record), "receiver", 77, "capture", Flags()));
    }

    private sealed class FragmentedStream(byte[] bytes, int fragment) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, fragment)], cancellationToken);
    }
}
