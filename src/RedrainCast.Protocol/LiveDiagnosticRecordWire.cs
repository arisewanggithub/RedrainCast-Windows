using System.Text.Json;
using static RedrainCast.Protocol.ProtocolJson;

namespace RedrainCast.Protocol;

/// <summary>
/// Bounded record payloads for the STATUS live-diagnostics bridge. This does not validate
/// the surrounding STATUS, live1 watermarks, source records, or negotiate a capability.
/// Batch parsing validates only the envelope and never inflates its compressed data.
/// </summary>
public static class LiveDiagnosticRecordWire
{
    public const int MaximumChunkBytes = 2048;
    public const int MaximumRecordBytes = 12_000;
    public const int MinimumBatchRecords = 8;
    public const int MaximumBatchRecords = 128;
    public const int MaximumBatchRawBytes = 65_536;
    public const int MaximumBatchCompressedBytes = 4096;

    public sealed record Cursor(long AfterSequence, long? Sequence, int Offset);
    public sealed record Chunk(long Session, string CaptureId, long Sequence, int Offset, int Total,
        ReadOnlyMemory<byte> Data)
    {
        public int NextOffset => Offset + Data.Length;
        public bool Complete => NextOffset == Total;
    }

    /// <summary>The data is still compressed and must be decoded on a bounded diagnostic worker.</summary>
    public sealed record Batch(long Session, string CaptureId, long FirstSequence, long LastSequence,
        int Count, int RawBytes, ReadOnlyMemory<byte> CompressedData);

    /// <summary>Validate the request cursor; sequence may be supplied with offset zero.</summary>
    public static Cursor ValidateCursor(long afterSequence, long? sequence, int offset)
    {
        Require(afterSequence >= 0 && (sequence is null || sequence > afterSequence) &&
            offset is >= 0 and < MaximumRecordBytes && (sequence is not null || offset == 0),
            "Invalid live diagnostic record cursor.");
        return new(afterSequence, sequence, offset);
    }

    /// <summary>
    /// Validate a chunk against its request and bound identity. For a nonzero continuation
    /// offset, expectedTotal must be the total established by the first chunk.
    /// </summary>
    public static Chunk ParseChunk(JsonElement value, long session, string captureId, Cursor cursor,
        int? expectedTotal = null)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        ValidateBinding(session, captureId);
        ValidateCursor(cursor.AfterSequence, cursor.Sequence, cursor.Offset);
        Require(expectedTotal is null || cursor.Sequence is not null, "Unexpected live diagnostic record total.");
        Require(cursor.Offset == 0 || expectedTotal is not null, "Missing continuation record total.");
        Validate(value, DiagnosticProxyWire.FetchDepth);
        Fields(value, "session", "captureId", "seq", "offset", "total", "data");
        Require(Positive(Member(value, "session")) == session && Text(value, "captureId") == captureId,
            "Live diagnostic record identity mismatch.");
        var sequence = Positive(Member(value, "seq"));
        var offset = Integer(value, "offset");
        var total = Integer(value, "total");
        Require(total is >= 1 and <= MaximumRecordBytes && offset >= 0 && offset < total &&
            offset == cursor.Offset && sequence > cursor.AfterSequence &&
            (cursor.Sequence is null || sequence == cursor.Sequence) &&
            (expectedTotal is null || total == expectedTotal), "Invalid live diagnostic chunk cursor.");
        var data = DecodeBase64(Member(value, "data"), MaximumChunkBytes);
        Require(data.Length == Math.Min(MaximumChunkBytes, total - offset), "Invalid live diagnostic chunk length.");
        return new(session, captureId, sequence, offset, total, data);
    }

    /// <summary>Build the exact next request from a validated incomplete chunk.</summary>
    public static Cursor ContinueChunk(Cursor cursor, Chunk chunk)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(chunk);
        ValidateCursor(cursor.AfterSequence, cursor.Sequence, cursor.Offset);
        Require(chunk.Sequence > cursor.AfterSequence && chunk.Offset == cursor.Offset &&
            (cursor.Sequence is null || chunk.Sequence == cursor.Sequence) &&
            chunk.Total is >= 1 and <= MaximumRecordBytes && chunk.Offset >= 0 &&
            chunk.Offset < chunk.Total && chunk.Data.Length == Math.Min(MaximumChunkBytes, chunk.Total - chunk.Offset) &&
            !chunk.Complete, "Invalid live diagnostic continuation.");
        return ValidateCursor(cursor.AfterSequence, chunk.Sequence, chunk.NextOffset);
    }

    /// <summary>
    /// Validate the batch envelope and compressed byte bound only. A successful result does not
    /// establish that the compressed stream or its records are valid.
    /// </summary>
    public static Batch ParseBatchEnvelope(JsonElement value, long session, string captureId, Cursor cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        ValidateBinding(session, captureId);
        ValidateCursor(cursor.AfterSequence, cursor.Sequence, cursor.Offset);
        Require(cursor.Sequence is null && cursor.Offset == 0, "Batch requires a record boundary.");
        Validate(value, DiagnosticProxyWire.FetchDepth);
        Fields(value, "session", "captureId", "firstSeq", "lastSeq", "count", "rawBytes", "data");
        Require(Positive(Member(value, "session")) == session && Text(value, "captureId") == captureId,
            "Live diagnostic batch identity mismatch.");
        var first = Positive(Member(value, "firstSeq"));
        var last = Positive(Member(value, "lastSeq"));
        var count = Integer(value, "count");
        var rawBytes = Integer(value, "rawBytes");
        Require(count is >= MinimumBatchRecords and <= MaximumBatchRecords &&
            rawBytes is >= 1 and <= MaximumBatchRawBytes && first > cursor.AfterSequence &&
            last >= first && last - first >= count - 1L, "Invalid live diagnostic batch bounds.");
        var compressed = DecodeBase64(Member(value, "data"), MaximumBatchCompressedBytes);
        return new(session, captureId, first, last, count, rawBytes, compressed);
    }

    /// <summary>Validate deliberate selection skips independently from source loss and sequence gaps.</summary>
    public static long ParseSelectionSkipped(JsonElement value, Cursor cursor, long firstSequence)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        ValidateCursor(cursor.AfterSequence, cursor.Sequence, cursor.Offset);
        var skipped = Positive(value);
        Require(cursor.Sequence is null && cursor.Offset == 0 && firstSequence > cursor.AfterSequence &&
            skipped <= firstSequence - cursor.AfterSequence - 1, "Invalid live diagnostic selection skip.");
        return skipped;
    }

    private static void ValidateBinding(long session, string captureId)
    {
        Require(session > 0 && captureId is { Length: > 0 and <= 64 } &&
            captureId.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'),
            "Invalid live diagnostic record binding.");
    }

    private static long Positive(JsonElement value)
    {
        var number = Decimal(value);
        Require(number > 0, "Expected positive live diagnostic decimal.");
        return number;
    }

    private static byte[] DecodeBase64(JsonElement value, int maximumBytes)
    {
        Require(value.ValueKind == JsonValueKind.String, "Invalid live diagnostic data.");
        var encoded = value.GetString()!;
        Require(encoded.Length <= ((maximumBytes + 2) / 3) * 4, "Live diagnostic data exceeds its bound.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new FormatException("Invalid live diagnostic base64."); }
        Require(bytes.Length <= maximumBytes && Convert.ToBase64String(bytes) == encoded,
            "Noncanonical or oversized live diagnostic base64.");
        return bytes;
    }
}
