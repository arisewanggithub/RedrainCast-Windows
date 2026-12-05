using System.Text;
using System.Text.Json;
using ICSharpCode.SharpZipLib;
using ICSharpCode.SharpZipLib.Zip.Compression;
using RedrainCast.Protocol;
using RecordWire = RedrainCast.Protocol.LiveDiagnosticRecordWire;

namespace RedrainCast.Send.Core;

/// <summary>
/// Bounded worker-only expansion of the rich-record batch representation. The caller must
/// schedule this on a bounded diagnostic worker, never the cast-control reader.
/// </summary>
public static class LiveDiagnosticBatchDecoder
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static IReadOnlyList<JsonElement> DecodeOnDiagnosticWorker(RecordWire.Batch batch,
        long session, string captureId, string role, RecordWire.Cursor cursor)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(cursor);
        if (role is not ("sender" or "receiver")) throw new FormatException("Invalid diagnostic source role.");
        if (batch.CompressedData.Length > RecordWire.MaximumBatchCompressedBytes)
            throw new FormatException("Diagnostic compressed batch exceeds its bound.");
        var compressed = batch.CompressedData.ToArray();
        var envelope = JsonData.Object(("session", LiveDiagnosticBuffer.Decimal(batch.Session)),
            ("captureId", batch.CaptureId), ("firstSeq", LiveDiagnosticBuffer.Decimal(batch.FirstSequence)),
            ("lastSeq", LiveDiagnosticBuffer.Decimal(batch.LastSequence)), ("count", batch.Count),
            ("rawBytes", batch.RawBytes), ("data", Convert.ToBase64String(compressed)));
        using var document = JsonDocument.Parse(JsonData.Bytes(envelope));
        var validated = RecordWire.ParseBatchEnvelope(document.RootElement, session, captureId, cursor);
        var raw = Inflate(compressed, validated.RawBytes);
        if (raw[^1] != (byte)'\n') throw new FormatException("Diagnostic batch must end with a newline.");

        var records = new List<JsonElement>(validated.Count);
        var start = 0;
        long previous = 0;
        for (var index = 0; index < raw.Length; index++)
        {
            if (raw[index] != (byte)'\n') continue;
            var length = index - start;
            if (length is < 1 or > RecordWire.MaximumRecordBytes || records.Count >= validated.Count)
                throw new FormatException("Invalid diagnostic batch record count or size.");
            var record = ParseRecord(raw.AsSpan(start, length));
            var sequence = ValidateIdentity(record, session, captureId, role);
            if (sequence <= previous || records.Count == 0 && sequence != validated.FirstSequence)
                throw new FormatException("Invalid diagnostic record order.");
            previous = sequence;
            records.Add(record);
            start = index + 1;
        }
        if (start != raw.Length || records.Count != validated.Count || previous != validated.LastSequence)
            throw new FormatException("Diagnostic batch does not match its envelope.");
        return records.AsReadOnly();
    }

    private static byte[] Inflate(byte[] compressed, int expectedSize)
    {
        var inflater = new Inflater();
        var output = new byte[expectedSize + 1];
        var count = 0;
        try
        {
            inflater.SetInput(compressed);
            while (!inflater.IsFinished)
            {
                if (count == output.Length) throw new FormatException("Diagnostic batch expands beyond its bound.");
                var written = inflater.Inflate(output, count, output.Length - count);
                count += written;
                if (written == 0 && !inflater.IsFinished)
                    throw new FormatException("Incomplete or dictionary-dependent diagnostic batch.");
            }
        }
        catch (Exception error) when (error is SharpZipBaseException or ArgumentException)
        {
            throw new FormatException("Invalid compressed diagnostic batch.", error);
        }
        if (inflater.RemainingInput != 0 || count != expectedSize)
            throw new FormatException("Diagnostic compressed batch has trailing bytes or an invalid size.");
        return output[..count];
    }

    private static JsonElement ParseRecord(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(Utf8.GetString(bytes),
                new JsonDocumentOptions { MaxDepth = DiagnosticProxyWire.FetchDepth + 1 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("Diagnostic record must be an object.");
            ValidateJson(document.RootElement, 0);
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new FormatException("Invalid diagnostic record JSON.", error);
        }
    }

    private static void ValidateJson(JsonElement value, int depth)
    {
        if (depth > DiagnosticProxyWire.FetchDepth) throw new FormatException("Diagnostic record is too deep.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new FormatException("Duplicate diagnostic record field.");
                    ValidateUnicode(property.Name);
                    ValidateJson(property.Value, depth + 1);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) ValidateJson(item, depth + 1);
                break;
            case JsonValueKind.String:
                ValidateUnicode(value.GetString()!);
                break;
            case JsonValueKind.Number:
                var raw = value.GetRawText();
                if (raw.IndexOfAny(['.', 'e', 'E']) >= 0
                    ? !value.TryGetDouble(out var number) || !double.IsFinite(number)
                    : !value.TryGetInt32(out _))
                    throw new FormatException("Invalid diagnostic JSON number.");
                break;
            case JsonValueKind.Undefined:
                throw new FormatException("Invalid diagnostic JSON value.");
        }
    }

    private static void ValidateUnicode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                    throw new FormatException("Invalid diagnostic Unicode.");
            }
            else if (char.IsLowSurrogate(value[index])) throw new FormatException("Invalid diagnostic Unicode.");
        }
    }

    private static long ValidateIdentity(JsonElement record, long session, string captureId, string role)
    {
        if (!record.TryGetProperty("session", out var sessionValue) ||
            !record.TryGetProperty("captureId", out var captureValue) || captureValue.ValueKind != JsonValueKind.String ||
            !record.TryGetProperty("role", out var roleValue) || roleValue.ValueKind != JsonValueKind.String ||
            !record.TryGetProperty("seq", out var sequenceValue) ||
            DiagnosticProxyWire.ParseDecimal(sessionValue) != session || captureValue.GetString() != captureId ||
            roleValue.GetString() != role)
            throw new FormatException("Diagnostic record identity mismatch.");
        var sequence = DiagnosticProxyWire.ParseDecimal(sequenceValue);
        if (sequence <= 0) throw new FormatException("Invalid diagnostic record sequence.");
        return sequence;
    }
}
