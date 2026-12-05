using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;
using RecordWire = RedrainCast.Protocol.LiveDiagnosticRecordWire;

namespace RedrainCast.Send.Tests;

public sealed class LiveDiagnosticBatchDecoderTests
{
    private static string Record(long sequence, string role = "receiver", string session = "93",
        string capture = "capture")
    {
        var result = JsonData.Object(("captureId", capture), ("seq", sequence.ToString()),
            ("monoNs", "-10"), ("kind", sequence % 2 == 0 ? "LIVE_SUMMARY" : "SESSION"),
            ("data", JsonData.Object(("sample", 1.5))), ("role", role), ("session", session),
            ("track", 1), ("generation", 1));
        return result.ToJsonString();
    }

    private static string[] Records() => Enumerable.Range(1, 8).Select(i => Record(i)).ToArray();
    private static byte[] Raw(IEnumerable<string> records) => Encoding.UTF8.GetBytes(string.Join("\n", records) + "\n");

    private static byte[] Compress(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(raw);
        return output.ToArray();
    }

    private static RecordWire.Batch Batch(byte[] raw, long first = 1, long last = 8, int count = 8) =>
        new(93, "capture", first, last, count, raw.Length, Compress(raw));

    private static IReadOnlyList<JsonElement> Decode(RecordWire.Batch batch, string role = "receiver") =>
        LiveDiagnosticBatchDecoder.DecodeOnDiagnosticWorker(batch, 93, "capture", role,
            RecordWire.ValidateCursor(0, null, 0));

    [Fact]
    public void MixedRecordsAcceptSequenceGapsSignedTimesAndFiniteNumbers()
    {
        var records = new[] { 1, 2, 4, 5, 6, 8, 10, 11 }.Select(i => Record(i));
        var batch = Batch(Raw(records), last: 11);
        var decoded = Decode(batch);
        Assert.Equal(8, decoded.Count);
        Assert.Equal("1", decoded[0].GetProperty("seq").GetString());
        Assert.Equal("11", decoded[^1].GetProperty("seq").GetString());
        Assert.Equal(-10, long.Parse(decoded[0].GetProperty("monoNs").GetString()!));
        Assert.Equal(1.5, decoded[0].GetProperty("data").GetProperty("sample").GetDouble());
    }

    [Fact]
    public void SenderRoleIsValidatedWithoutPairedFlags()
    {
        var batch = Batch(Raw(Enumerable.Range(1, 8).Select(i => Record(i, "sender"))));
        Assert.Equal(8, Decode(batch, "sender").Count);
        Assert.Throws<FormatException>(() => Decode(batch));
    }

    [Fact]
    public void TruncatedCorruptAndTrailingStreamsAreRejected()
    {
        var original = Batch(Raw(Records()));
        var compressed = original.CompressedData.ToArray();
        for (var missing = 1; missing <= 4; missing++)
            Assert.Throws<FormatException>(() => Decode(original with { CompressedData = compressed[..^missing] }));
        var damaged = compressed.ToArray();
        damaged[^1] ^= 1;
        Assert.Throws<FormatException>(() => Decode(original with { CompressedData = damaged }));
        var trailing = compressed.Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<FormatException>(() => Decode(original with { CompressedData = trailing }));
        var concatenated = compressed.Concat(compressed).ToArray();
        Assert.Throws<FormatException>(() => Decode(original with { CompressedData = concatenated }));
    }

    [Fact]
    public void ExpandedBytesCannotExceedDeclaredOrAbsoluteLimit()
    {
        var original = Batch(Raw(Records()));
        Assert.Throws<FormatException>(() => Decode(original with { RawBytes = original.RawBytes - 1 }));
        Assert.Throws<FormatException>(() => Decode(original with { RawBytes = original.RawBytes + 1 }));
        var bomb = Compress(new byte[RecordWire.MaximumBatchRawBytes + 1]);
        var oversized = new RecordWire.Batch(93, "capture", 1, 8, 8,
            RecordWire.MaximumBatchRawBytes, bomb);
        Assert.Throws<FormatException>(() => Decode(oversized));
        Assert.Throws<FormatException>(() => Decode(oversized with
        {
            CompressedData = new byte[RecordWire.MaximumBatchCompressedBytes + 1]
        }));
    }

    [Fact]
    public void EnvelopeCountSequenceAndNewlineAreEnforced()
    {
        var raw = Raw(Records());
        var original = Batch(raw);
        Assert.Throws<FormatException>(() => Decode(original with { Count = 9, LastSequence = 9 }));
        Assert.Throws<FormatException>(() => Decode(original with { LastSequence = 9 }));
        var unordered = Records();
        (unordered[3], unordered[4]) = (unordered[4], unordered[3]);
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(unordered))));
        Assert.Throws<FormatException>(() => Decode(Batch(raw[..^1])));
        var blank = Raw(Records()).Concat(new byte[] { (byte)'\n' }).ToArray();
        Assert.Throws<FormatException>(() => Decode(Batch(blank)));
    }

    [Theory]
    [InlineData("role", "sender")]
    [InlineData("session", "94")]
    [InlineData("captureId", "other")]
    [InlineData("seq", "0")]
    [InlineData("seq", "01")]
    public void WrongOrNoncanonicalIdentityIsRejected(string name, string value)
    {
        var records = Records();
        var record = JsonNode.Parse(records[3])!.AsObject();
        record[name] = value;
        records[3] = record.ToJsonString();
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(records))));
    }

    [Fact]
    public void StrictJsonRejectsDuplicatesNonfiniteNumbersAndInvalidUtf8()
    {
        var records = Records();
        records[3] = """{"captureId":"capture","seq":"4","seq":"4","role":"receiver","session":"93"}""";
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(records))));
        records[3] = """{"captureId":"capture","seq":"4","role":"receiver","session":"93","x":1e999}""";
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(records))));
        records[3] = """{"captureId":"capture","seq":"4","role":"receiver","session":"93","x":2147483648}""";
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(records))));
        var raw = Raw(Records());
        raw[5] = 0xff;
        Assert.Throws<FormatException>(() => Decode(Batch(raw)));
    }

    [Fact]
    public void ExcessiveRecordSizeAndDepthAreRejected()
    {
        var records = Records();
        var oversized = JsonNode.Parse(records[3])!.AsObject();
        oversized["padding"] = new string('x', RecordWire.MaximumRecordBytes);
        records[3] = oversized.ToJsonString();
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(records))));
        records = Records();
        var deep = JsonNode.Parse(records[3])!.AsObject();
        JsonNode node = JsonValue.Create(1)!;
        for (var i = 0; i < 12; i++) node = new JsonArray(node);
        deep["deep"] = node;
        records[3] = deep.ToJsonString();
        Assert.Throws<FormatException>(() => Decode(Batch(Raw(records))));
    }
}
