using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RecordWire = RedrainCast.Protocol.LiveDiagnosticRecordWire;

namespace RedrainCast.Send.Core;

public enum LiveRecordStartCoverage { Prearmed, Late, Unavailable }
public enum LiveRecordFetchState { Pending, Response, Error }

/// <summary>
/// Sender-side state machine for the admitted cast-control rich-record STATUS bridge.
/// The host owns consent/session fencing, bounded asynchronous control writes, tail ownership,
/// and the receiver-owned 60-second lease. No capability negotiation or I/O is installed here.
/// </summary>
public sealed class SenderLiveDiagnosticBridge
{
    public const long RetryIntervalNs = 1_000_000_000;
    public const long ReceiverLeaseNs = 60_000_000_000;
    public const int MaximumStatusBytes = 8192;

    public sealed class OutboundRequest
    {
        private readonly byte[] payload;
        private readonly byte[] frame;
        private readonly object pendingIdentity;

        internal OutboundRequest(string requestId, object pendingIdentity, byte[] payload, byte[] frame)
        {
            RequestId = requestId;
            this.pendingIdentity = pendingIdentity;
            this.payload = payload.ToArray();
            this.frame = frame.ToArray();
        }

        public string RequestId { get; }
        public JsonObject Message => JsonNode.Parse(payload)!.AsObject();
        internal bool Matches(object identity, ReadOnlySpan<byte> expectedPayload, ReadOnlySpan<byte> expectedFrame) =>
            ReferenceEquals(pendingIdentity, identity) && payload.AsSpan().SequenceEqual(expectedPayload) &&
            frame.AsSpan().SequenceEqual(expectedFrame);
        internal ValueTask StartWrite(LiveTelemetryRegistry registry, SenderLiveDiagnosticBridge bridge,
            NetworkStream stream, CancellationToken token)
        {
            if (!registry.DiagnosticFenceHeld || !bridge.RequestFenceHeld)
                throw new InvalidOperationException("The diagnostic write fences must be held.");
            return stream.WriteAsync(frame.AsMemory(), token);
        }
    }
    public sealed record Response(string Status, string? ErrorCode, long? Session, string? CaptureId,
        string? ClockId, JsonElement? Watermarks, RecordWire.Chunk? Chunk, RecordWire.Batch? Batch, long? SelectionSkipped,
        LiveRecordStartCoverage StartCoverage);
    public sealed record FetchResult(LiveRecordFetchState State, OutboundRequest? Request,
        Response? Response, string? ErrorCode);

    private sealed class Pending(RecordWire.Cursor cursor, int? expectedTotal, string requestId, byte[] payload, byte[] frame)
    {
        public RecordWire.Cursor Cursor { get; } = cursor;
        public int? ExpectedTotal { get; } = expectedTotal;
        public string RequestId { get; } = requestId;
        public byte[] Payload { get; } = payload;
        public byte[] Frame { get; } = frame;
        public long? SentAt { get; set; }
        public bool AdmissionRejected { get; set; }
        public Response? Response { get; set; }
    }

    private readonly object gate = new();
    private bool RequestFenceHeld => Monitor.IsEntered(gate);
    private readonly long session;
    private readonly bool supported;
    private readonly LiveRecordStartCoverage coverage;
    private readonly Func<long> clock;
    private long lastNow;
    private long serial;
    private string? captureId;
    private string? clockId;
    private string? transportError;
    private Pending? pending;
    private bool closed;
    private bool stopTaken;

    public string Run { get; } = Guid.NewGuid().ToString("N");

    public SenderLiveDiagnosticBridge(long session, bool supported, LiveRecordStartCoverage coverage,
        Func<long> monotonicNanoseconds)
    {
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        if (!Enum.IsDefined(coverage)) throw new ArgumentOutOfRangeException(nameof(coverage));
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        this.session = session;
        this.supported = supported;
        this.coverage = coverage;
        clock = monotonicNanoseconds;
        lastNow = clock();
        if (lastNow < 0) throw new ArgumentOutOfRangeException(nameof(monotonicNanoseconds));
    }

    /// <summary>
    /// Returns at most one outbound message per second. The host must enqueue it on a bounded
    /// diagnostic writer, report failed admission, and recheck ownership at actual write time.
    /// A pending result is local only; it is not evidence that a source or lease exists.
    /// </summary>
    public FetchResult Fetch(RecordWire.Cursor cursor, int? expectedTotal = null)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        RecordWire.ValidateCursor(cursor.AfterSequence, cursor.Sequence, cursor.Offset);
        if (cursor.Offset != 0 && expectedTotal is null ||
            expectedTotal is < 1 or > RecordWire.MaximumRecordBytes ||
            expectedTotal is not null && (cursor.Sequence is null || cursor.Offset >= expectedTotal))
            throw new ArgumentException("Invalid expected record total.", nameof(expectedTotal));
        lock (gate)
        {
            if (closed) return Error("SESSION_ENDED");
            if (coverage == LiveRecordStartCoverage.Unavailable) return Error("PREARM_UNAVAILABLE");
            if (!supported) return Error("UNSUPPORTED");
            if (pending is null)
            {
                if (serial == long.MaxValue) return Error("STATE_UNAVAILABLE");
                var requestId = "q" + (++serial).ToString(CultureInfo.InvariantCulture);
                var message = JsonData.Object(("state", "live-diagnostic-request"),
                    ("message", "metadata"), ("run", Run), ("requestId", requestId),
                    ("after", Decimal(cursor.AfterSequence)),
                    ("sequence", cursor.Sequence is { } sequence ? Decimal(sequence) : null),
                    ("offset", cursor.Offset));
                var payload = JsonData.Bytes(message);
                pending = new(cursor, expectedTotal, requestId, payload,
                    Wire.PrepareDiagnosticStatusFrame(session, payload));
            }
            else if (pending.Cursor != cursor || pending.ExpectedTotal != expectedTotal) return Error("BUSY");

            if (pending.Response is { } response)
            {
                pending = null;
                return new(LiveRecordFetchState.Response, null, response, null);
            }
            if (transportError is not null) return Error(transportError);
            if (pending.AdmissionRejected)
            {
                pending = null;
                return Error("BUSY");
            }
            var now = Now();
            OutboundRequest? outbound = null;
            if (pending.SentAt is null || now - pending.SentAt.Value >= RetryIntervalNs)
            {
                pending.SentAt = now;
                outbound = new(pending.RequestId, pending, pending.Payload, pending.Frame);
            }
            return new(LiveRecordFetchState.Pending, outbound, null, null);
        }
    }

    /// <summary>Report bounded-writer admission failure before the request was enqueued.</summary>
    public void AdmissionRejected(string requestId)
    {
        lock (gate)
            if (!closed && pending is { } request && request.RequestId == requestId && request.Response is null)
                request.AdmissionRejected = true;
    }

    /// <summary>Check again at writer admission; the host must also fence its session and consent.</summary>
    public bool IsRequestCurrent(string requestId)
    {
        lock (gate)
            return !closed && transportError is null && pending is { } request &&
                request.RequestId == requestId && request.Response is null && !request.AdmissionRejected;
    }

    /// <summary>
    /// Checks the exact immutable request generation, not merely its printable identifier.
    /// This snapshot does not fence a later transport write.
    /// </summary>
    public bool IsRequestCurrent(OutboundRequest outbound)
    {
        ArgumentNullException.ThrowIfNull(outbound);
        lock (gate)
            return !closed && transportError is null && pending is { } request &&
                outbound.Matches(request, request.Payload, request.Frame) && request.RequestId == outbound.RequestId &&
                request.Response is null && !request.AdmissionRejected;
    }

    internal bool TryStartWriteUnderOwnerFence(LiveTelemetryRegistry registry, OutboundRequest outbound,
        NetworkStream stream, CancellationToken token, out ValueTask write)
    {
        if (!registry.DiagnosticFenceHeld)
            throw new InvalidOperationException("The diagnostic owner fence must be held.");
        lock (gate)
        {
            if (token.IsCancellationRequested || closed || transportError is not null ||
                pending is not { } request || !outbound.Matches(request, request.Payload, request.Frame) ||
                request.RequestId != outbound.RequestId || request.Response is not null || request.AdmissionRejected)
            {
                write = default;
                return false;
            }
            write = outbound.StartWrite(registry, this, stream, token);
            return true;
        }
    }

    /// <summary>Report a failed control transport; this never fabricates a receiver response.</summary>
    public void TransportFailed()
    {
        lock (gate) if (!closed) transportError = "TAIL_TRANSPORT_FAILED";
    }

    /// <summary>
    /// Accept only a correlated, bounded receiver STATUS. It validates batch envelopes without
    /// decompression; actual record expansion and identity checks belong on diagnostic workers.
    /// </summary>
    public bool Accept(ReadOnlySpan<byte> payload)
    {
        JsonElement frame;
        try { frame = LiveDiagnosticControlJson.Parse(payload, MaximumStatusBytes, WireDepth); }
        catch (FormatException) { return false; }
        lock (gate)
        {
            if (closed || pending is not { } request) return false;
            try
            {
                LiveDiagnosticValidation.Fields(frame, "state", "message", "run", "requestId", "result");
                if (LiveDiagnosticValidation.Text(frame, "state") != "session-live-diagnostic" ||
                    LiveDiagnosticValidation.Text(frame, "message") != "metadata" ||
                    LiveDiagnosticValidation.Text(frame, "run") != Run ||
                    LiveDiagnosticValidation.Text(frame, "requestId") != request.RequestId) return false;
                var response = ParseResponse(frame.GetProperty("result"), request);
                if (response.CaptureId is { } capture && response.ClockId is { } sourceClock)
                {
                    if (captureId is not null && captureId != capture || clockId is not null && clockId != sourceClock)
                        return false;
                    captureId = capture;
                    clockId = sourceClock;
                }
                request.Response = response;
                return true;
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException or
                KeyNotFoundException or ArgumentException or OverflowException)
            {
                return false;
            }
        }
    }

    /// <summary>Fence locally and return the one best-effort, run-scoped stop for the host writer.</summary>
    public JsonObject? Close()
    {
        lock (gate)
        {
            if (stopTaken) return null;
            stopTaken = true;
            closed = true;
            pending = null;
            return JsonData.Object(("state", "live-diagnostic-stop"), ("message", "metadata"), ("run", Run));
        }
    }

    private const int WireDepth = DiagnosticProxyWire.FetchDepth;

    private Response ParseResponse(JsonElement result, Pending request)
    {
        var status = LiveDiagnosticValidation.Text(result, "status");
        if (status == "error")
        {
            LiveDiagnosticValidation.Fields(result, "status", "code");
            var code = LiveDiagnosticValidation.Text(result, "code");
            Require(code.All(c => c is >= 'A' and <= 'Z' or '_'));
            return new(status, code, null, null, null, null, null, null, null, coverage);
        }
        Require(status is "available" or "pending" or "ended");
        var available = status == "available";
        var hasBatch = result.TryGetProperty("batch", out var batchValue);
        var hasChunk = result.TryGetProperty("chunk", out var chunkValue);
        var hasSkip = result.TryGetProperty("selectionSkipped", out var skipValue);
        var fields = new List<string> { "status", "session", "captureId", "clockId", "watermarks" };
        if (available)
        {
            Require(hasBatch != hasChunk);
            fields.Add(hasBatch ? "batch" : "chunk");
        }
        if (hasSkip) fields.Add("selectionSkipped");
        LiveDiagnosticValidation.Fields(result, [.. fields]);
        Require(Positive(result.GetProperty("session")) == session);
        var capture = Identifier(result, "captureId");
        var sourceClock = Identifier(result, "clockId");
        var watermarks = result.GetProperty("watermarks");
        ValidateLiveWatermarks(watermarks);
        RecordWire.Chunk? chunk = null;
        RecordWire.Batch? batch = null;
        long? skip = null;
        if (available)
        {
            long first;
            if (hasBatch)
            {
                batch = RecordWire.ParseBatchEnvelope(batchValue, session, capture, request.Cursor);
                first = batch.FirstSequence;
            }
            else
            {
                chunk = RecordWire.ParseChunk(chunkValue, session, capture, request.Cursor, request.ExpectedTotal);
                first = chunk.Sequence;
            }
            if (hasSkip) skip = RecordWire.ParseSelectionSkipped(skipValue, request.Cursor, first);
        }
        else Require(request.Cursor.Sequence is null && !hasSkip);
        return new(status, null, session, capture, sourceClock, watermarks.Clone(), chunk, batch, skip, coverage);
    }

    private static void ValidateLiveWatermarks(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 7 &&
            value[0].ValueKind == JsonValueKind.String && value[0].GetString() == "live1");
        var published = Count(value[1]);
        var oldest = Count(value[2]);
        var latest = Count(value[3]);
        Require(oldest.HasValue == latest.HasValue);
        if (oldest.HasValue)
        {
            Require(oldest == 0 && latest == 0 || oldest > 0 && latest >= oldest);
            Require(published is null || latest <= published);
        }
        if (published == 0) Require(oldest == 0 && latest == 0);
        var total = Count(value[4]);
        var admissions = value[5];
        var retentions = value[6];
        Require(admissions.ValueKind == JsonValueKind.Array && admissions.GetArrayLength() == 5 &&
            retentions.ValueKind == JsonValueKind.Array && retentions.GetArrayLength() == 3);
        long? sum = 0;
        foreach (var row in admissions.EnumerateArray())
        {
            Require(row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == 3);
            var count = Count(row[0]);
            var first = Timestamp(row[1]);
            var last = Timestamp(row[2]);
            ValidateRange(count, first, last);
            if (sum is not null && count is not null && count <= long.MaxValue - sum.Value) sum += count;
            else sum = null;
        }
        Require(total == sum);
        foreach (var row in retentions.EnumerateArray())
        {
            Require(row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == 4);
            var count = Count(row[0]);
            var first = NullablePositive(row[1]);
            var last = NullablePositive(row[2]);
            Require(row[3].ValueKind is JsonValueKind.True or JsonValueKind.False);
            ValidateRange(count, first, last);
            if (row[3].GetBoolean())
                Require(count is > 0 && first is not null && last is not null &&
                    last.Value - first.Value == count.Value - 1);
        }
    }

    private static void ValidateRange(long? count, long? first, long? last)
    {
        Require(first.HasValue == last.HasValue);
        if (count == 0) Require(first is null && last is null);
        if (first is not null && last is not null) Require(first <= last);
    }

    private static long? Count(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : DiagnosticProxyWire.ParseDecimal(value);
    private static long? Timestamp(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : DiagnosticProxyWire.ParseDecimal(value, signed: true);
    private static long? NullablePositive(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : Positive(value);
    private static long Positive(JsonElement value)
    {
        var number = DiagnosticProxyWire.ParseDecimal(value);
        Require(number > 0);
        return number;
    }
    private static string Identifier(JsonElement value, string name)
    {
        var text = LiveDiagnosticValidation.Text(value, name);
        Require(text.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'));
        return text;
    }
    private static void Require(bool condition)
    {
        if (!condition) throw new FormatException("Invalid live diagnostic STATUS.");
    }
    private static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static FetchResult Error(string code) => new(LiveRecordFetchState.Error, null, null, code);

    private long Now()
    {
        var now = clock();
        if (now < lastNow || now < 0)
        {
            closed = true;
            pending = null;
            throw new InvalidOperationException("Live diagnostic clock moved backwards.");
        }
        lastNow = now;
        return now;
    }
}
