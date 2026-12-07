using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using Xunit;
using Wire = RedrainCast.Protocol.LiveDiagnosticRecordWire;

namespace RedrainCast.Tests;

public sealed class LiveDiagnosticRecordWireTests
{
    private static JsonElement E(JsonNode value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement E(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonObject Chunk(long seq = 11, int offset = 0, int total = 3000) =>
        JsonData.Object(("session", "93"), ("captureId", "capture"), ("seq", seq.ToString()),
            ("offset", offset), ("total", total),
            ("data", Convert.ToBase64String(new byte[Math.Min(Wire.MaximumChunkBytes, total - offset)])));

    private static JsonObject Batch() => JsonData.Object(("session", "93"), ("captureId", "capture"),
        ("firstSeq", "11"), ("lastSeq", "21"), ("count", 8), ("rawBytes", 100),
        ("data", Convert.ToBase64String(new byte[] { 1, 2, 3 })));

    [Fact]
    public void ChunkContinuationPinsSequenceOffsetAndTotal()
    {
        var firstCursor = Wire.ValidateCursor(10, null, 0);
        var first = Wire.ParseChunk(E(Chunk()), 93, "capture", firstCursor);
        Assert.False(first.Complete);
        Assert.Equal(2048, first.Data.Length);
        var next = Wire.ContinueChunk(firstCursor, first);
        Assert.Equal(11, next.Sequence);
        Assert.Equal(2048, next.Offset);
        var last = Wire.ParseChunk(E(Chunk(offset: 2048)), 93, "capture", next, first.Total);
        Assert.True(last.Complete);
        Assert.Equal(952, last.Data.Length);
        Assert.Throws<FormatException>(() => Wire.ContinueChunk(next, last));
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(Chunk(offset: 2048)), 93, "capture", next));
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(Chunk(offset: 2048, total: 2999)),
            93, "capture", next, first.Total));
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(Chunk(seq: 12, offset: 2048)),
            93, "capture", next, first.Total));
    }

    [Theory]
    [InlineData(-1L, null, 0)]
    [InlineData(0L, null, 1)]
    [InlineData(10L, 10L, 0)]
    [InlineData(10L, 11L, -1)]
    [InlineData(10L, 11L, 12000)]
    public void InvalidRequestCursorsAreRejected(long after, long? sequence, int offset) =>
        Assert.Throws<FormatException>(() => Wire.ValidateCursor(after, sequence, offset));

    [Fact]
    public void SequenceCanBeSpecifiedAtZeroOffsetAndMaximumCursorIsBounded()
    {
        Assert.Equal(11, Wire.ValidateCursor(10, 11, 0).Sequence);
        Assert.Equal(11999, Wire.ValidateCursor(10, 11, 11999).Offset);
        var frame = Chunk(offset: 11999, total: 12000);
        var chunk = Wire.ParseChunk(E(frame), 93, "capture", Wire.ValidateCursor(10, 11, 11999), 12000);
        Assert.Single(chunk.Data.ToArray());
        Assert.True(chunk.Complete);
    }

    [Theory]
    [InlineData("data", "AB==")]
    [InlineData("data", "AA")]
    [InlineData("data", " AA==")]
    [InlineData("session", "093")]
    [InlineData("seq", "10")]
    [InlineData("captureId", "other")]
    public void ChunkRejectsNoncanonicalDataAndWrongIdentity(string field, string replacement)
    {
        var frame = Chunk(total: 1);
        frame[field] = replacement;
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(frame), 93, "capture", Wire.ValidateCursor(10, null, 0)));
    }

    [Fact]
    public void ChunkRejectsWrongLengthOversizeAndAdditionalOrDuplicateFields()
    {
        var cursor = Wire.ValidateCursor(0, null, 0);
        var frame = Chunk(total: 1);
        frame["data"] = Convert.ToBase64String(new byte[2]);
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(frame), 93, "capture", cursor));
        frame["data"] = Convert.ToBase64String(new byte[2049]);
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(frame), 93, "capture", cursor));
        frame = Chunk(total: 1);
        frame["extra"] = true;
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(frame), 93, "capture", cursor));
        var duplicate = E("""{"session":"93","captureId":"capture","seq":"11","offset":0,"total":1,"data":"AA==","seq":"11"}""");
        Assert.Throws<FormatException>(() => Wire.ParseChunk(duplicate, 93, "capture", cursor));
        Assert.Throws<FormatException>(() => Wire.ParseChunk(E(Chunk(total: 1)), 93, "bad.capture", cursor));
    }

    [Fact]
    public void BatchEnvelopeAllowsGapsAndDoesNotInflateCompressedBytes()
    {
        var batch = Wire.ParseBatchEnvelope(E(Batch()), 93, "capture", Wire.ValidateCursor(10, null, 0));
        Assert.Equal(11, batch.FirstSequence);
        Assert.Equal(21, batch.LastSequence);
        Assert.Equal(8, batch.Count);
        Assert.Equal(100, batch.RawBytes);
        Assert.Equal(new byte[] { 1, 2, 3 }, batch.CompressedData.ToArray());
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(Batch()), 93, "capture",
            Wire.ValidateCursor(10, 11, 0)));
    }

    [Fact]
    public void BatchAcceptsMaximumEnvelopeBoundsWithoutDecompression()
    {
        var value = Batch();
        value["lastSeq"] = "138";
        value["count"] = 128;
        value["rawBytes"] = 65536;
        value["data"] = Convert.ToBase64String(new byte[4096]);
        var batch = Wire.ParseBatchEnvelope(E(value), 93, "capture", Wire.ValidateCursor(10, null, 0));
        Assert.Equal(128, batch.Count);
        Assert.Equal(65536, batch.RawBytes);
        Assert.Equal(4096, batch.CompressedData.Length);
    }

    [Theory]
    [InlineData("count", 7)]
    [InlineData("count", 129)]
    [InlineData("rawBytes", 0)]
    [InlineData("rawBytes", 65537)]
    public void BatchRejectsOutOfRangeEnvelopeNumbers(string field, int replacement)
    {
        var batch = Batch();
        batch[field] = replacement;
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(batch), 93, "capture",
            Wire.ValidateCursor(0, null, 0)));
    }

    [Fact]
    public void BatchRejectsBadOrderingExtraFieldsAndNoncanonicalOrOversizedData()
    {
        var cursor = Wire.ValidateCursor(10, null, 0);
        var batch = Batch();
        batch["lastSeq"] = "17";
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(batch), 93, "capture", cursor));
        batch = Batch();
        batch["firstSeq"] = "10";
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(batch), 93, "capture", cursor));
        batch = Batch();
        batch["data"] = "AB==";
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(batch), 93, "capture", cursor));
        batch["data"] = Convert.ToBase64String(new byte[4097]);
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(batch), 93, "capture", cursor));
        batch = Batch();
        batch["extra"] = 1;
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(E(batch), 93, "capture", cursor));
        var fractional = E("""{"session":"93","captureId":"capture","firstSeq":"11","lastSeq":"21","count":8.0,"rawBytes":100,"data":""}""");
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(fractional, 93, "capture", cursor));
        var duplicate = E("""{"session":"93","captureId":"capture","firstSeq":"11","lastSeq":"21","count":8,"count":8,"rawBytes":100,"data":""}""");
        Assert.Throws<FormatException>(() => Wire.ParseBatchEnvelope(duplicate, 93, "capture", cursor));
    }

    [Fact]
    public void SelectionSkippedIsPositiveBoundaryOnlyAndNotASequenceGap()
    {
        var cursor = Wire.ValidateCursor(10, null, 0);
        Assert.Equal(4, Wire.ParseSelectionSkipped(E("\"4\""), cursor, 15));
        Assert.Throws<FormatException>(() => Wire.ParseSelectionSkipped(E("\"5\""), cursor, 15));
        Assert.Throws<FormatException>(() => Wire.ParseSelectionSkipped(E("\"0\""), cursor, 15));
        Assert.Throws<FormatException>(() => Wire.ParseSelectionSkipped(E("\"1\""),
            Wire.ValidateCursor(10, 15, 0), 15));
    }
}
