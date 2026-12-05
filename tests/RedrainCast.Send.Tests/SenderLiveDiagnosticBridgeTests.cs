using System.Text;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;
using RecordWire = RedrainCast.Protocol.LiveDiagnosticRecordWire;

namespace RedrainCast.Send.Tests;

public sealed class SenderLiveDiagnosticBridgeTests
{
    private static RecordWire.Cursor Cursor(long after = 0, long? sequence = null, int offset = 0) =>
        RecordWire.ValidateCursor(after, sequence, offset);

    private static JsonArray Watermarks()
    {
        var admissions = new JsonArray();
        for (var i = 0; i < 5; i++) admissions.Add(new JsonArray("0", null, null));
        var retentions = new JsonArray();
        for (var i = 0; i < 3; i++) retentions.Add(new JsonArray("0", null, null, false));
        return new JsonArray("live1", "0", "0", "0", "0", admissions, retentions);
    }

    private static JsonObject Result(string status = "pending") =>
        JsonData.Object(("status", status), ("session", "93"), ("captureId", "capture"),
            ("clockId", "clock"), ("watermarks", Watermarks()));

    private static JsonObject Frame(SenderLiveDiagnosticBridge bridge, string requestId, JsonObject result) =>
        JsonData.Object(("state", "session-live-diagnostic"), ("message", "metadata"),
            ("run", bridge.Run), ("requestId", requestId), ("result", result));

    private static JsonObject Chunk(int offset = 0, int total = 3000, string sequence = "11") =>
        JsonData.Object(("session", "93"), ("captureId", "capture"), ("seq", sequence),
            ("offset", offset), ("total", total),
            ("data", Convert.ToBase64String(new byte[Math.Min(RecordWire.MaximumChunkBytes, total - offset)])));

    private static JsonObject Batch() =>
        JsonData.Object(("session", "93"), ("captureId", "capture"), ("firstSeq", "11"),
            ("lastSeq", "21"), ("count", 8), ("rawBytes", 100), ("data", "AQID"));

    private static SenderLiveDiagnosticBridge Bridge(Func<long> clock, bool supported = true,
        LiveRecordStartCoverage coverage = LiveRecordStartCoverage.Late) => new(93, supported, coverage, clock);

    [Fact]
    public void OnePendingRequestRetriesAtOneSecondWithStableCorrelation()
    {
        long now = 0;
        var bridge = Bridge(() => now);
        var cursor = Cursor(10);
        var initial = bridge.Fetch(cursor);
        Assert.Equal(LiveRecordFetchState.Pending, initial.State);
        Assert.Equal("q1", initial.Request!.RequestId);
        Assert.Equal(bridge.Run, initial.Request.Message["run"]!.GetValue<string>());
        Assert.Equal("10", initial.Request.Message["after"]!.GetValue<string>());
        Assert.Null(initial.Request.Message["sequence"]);
        Assert.Equal(0, initial.Request.Message["offset"]!.GetValue<int>());
        Assert.True(bridge.IsRequestCurrent("q1"));
        Assert.Equal("BUSY", bridge.Fetch(Cursor(11)).ErrorCode);
        now = 999_999_999;
        Assert.Null(bridge.Fetch(cursor).Request);
        now = 1_000_000_000;
        var retry = bridge.Fetch(cursor);
        Assert.Equal("q1", retry.Request!.RequestId);
        Assert.True(JsonNode.DeepEquals(initial.Request.Message, retry.Request.Message));
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, "q1", Result()))));
        Assert.False(bridge.IsRequestCurrent("q1"));
        var response = bridge.Fetch(cursor);
        Assert.Equal(LiveRecordFetchState.Response, response.State);
        Assert.Equal("pending", response.Response!.Status);
        Assert.Equal(LiveRecordStartCoverage.Late, response.Response.StartCoverage);
        Assert.Equal("q2", bridge.Fetch(cursor).Request!.RequestId);
    }

    [Fact]
    public void RequestIdentityIsBoundToImmutableFullCursorAndPendingGeneration()
    {
        long now = 0;
        var bridge = Bridge(() => now);
        var cursor = Cursor(10, 11, 2048);
        var request = bridge.Fetch(cursor, 3000).Request!;
        var mutableCopy = request.Message;
        mutableCopy["after"] = "0";
        mutableCopy["sequence"] = "99";
        mutableCopy["offset"] = 0;
        Assert.Equal("10", request.Message["after"]!.GetValue<string>());
        Assert.Equal("11", request.Message["sequence"]!.GetValue<string>());
        Assert.Equal(2048, request.Message["offset"]!.GetValue<int>());
        Assert.True(bridge.IsRequestCurrent(request));
        Assert.Equal("BUSY", bridge.Fetch(cursor, 2999).ErrorCode);

        var other = Bridge(() => 0).Fetch(cursor, 3000).Request!;
        Assert.Equal(request.RequestId, other.RequestId);
        Assert.False(bridge.IsRequestCurrent(other));
        now = SenderLiveDiagnosticBridge.RetryIntervalNs;
        var retry = bridge.Fetch(cursor, 3000).Request!;
        Assert.True(bridge.IsRequestCurrent(retry));
        Assert.True(JsonNode.DeepEquals(request.Message, retry.Message));

        var error = JsonData.Object(("status", "error"), ("code", "RECORD_LOST"));
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.RequestId, error))));
        Assert.False(bridge.IsRequestCurrent(request));
        _ = bridge.Fetch(cursor, 3000);
        _ = bridge.Fetch(cursor, 3000);
        Assert.False(bridge.IsRequestCurrent(retry));
    }

    [Fact]
    public void CorrelationRejectsMalformedStaleAndUnboundFrames()
    {
        var bridge = Bridge(() => 0);
        var request = bridge.Fetch(Cursor()).Request!;
        var wrongRun = Frame(bridge, request.RequestId, Result());
        wrongRun["run"] = new string('0', 32);
        Assert.False(bridge.Accept(JsonData.Bytes(wrongRun)));
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, "q2", Result()))));
        var extra = Frame(bridge, request.RequestId, Result());
        extra["extra"] = true;
        Assert.False(bridge.Accept(JsonData.Bytes(extra)));
        var duplicate = Encoding.UTF8.GetBytes(
            $$$"""{"state":"session-live-diagnostic","message":"metadata","run":"{{{bridge.Run}}}","requestId":"q1","requestId":"q1","result":{"status":"error","code":"BUSY"}}""");
        Assert.False(bridge.Accept(duplicate));
        Assert.False(bridge.Accept(new byte[SenderLiveDiagnosticBridge.MaximumStatusBytes + 1]));
        Assert.Null(bridge.Fetch(Cursor()).Request);
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.RequestId, Result()))));
        Assert.Equal("pending", bridge.Fetch(Cursor()).Response!.Status);
    }

    [Fact]
    public void ActualErrorPendingAndEndedShapesRemainDistinct()
    {
        var bridge = Bridge(() => 0, coverage: LiveRecordStartCoverage.Prearmed);
        var pending = bridge.Fetch(Cursor());
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, pending.Request!.RequestId, Result("pending")))));
        Assert.Equal("pending", bridge.Fetch(Cursor()).Response!.Status);
        var next = bridge.Fetch(Cursor());
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request!.RequestId, Result("ended")))));
        var ended = bridge.Fetch(Cursor()).Response!;
        Assert.Equal("ended", ended.Status);
        Assert.Equal(LiveRecordStartCoverage.Prearmed, ended.StartCoverage);
        Assert.Null(ended.Chunk);
        var errorRequest = bridge.Fetch(Cursor());
        var error = JsonData.Object(("status", "error"), ("code", "RECORD_LOST"));
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, errorRequest.Request!.RequestId, error))));
        var rejected = bridge.Fetch(Cursor()).Response!;
        Assert.Equal("error", rejected.Status);
        Assert.Equal("RECORD_LOST", rejected.ErrorCode);
        Assert.Null(rejected.Watermarks);
    }

    [Fact]
    public void CaptureAndClockArePinnedEvenAcrossPendingResponses()
    {
        var bridge = Bridge(() => 0);
        var first = bridge.Fetch(Cursor());
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, first.Request!.RequestId, Result()))));
        _ = bridge.Fetch(Cursor());
        var next = bridge.Fetch(Cursor());
        var wrongCapture = Result();
        wrongCapture["captureId"] = "other";
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request!.RequestId, wrongCapture))));
        var wrongClock = Result();
        wrongClock["clockId"] = "other";
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request.RequestId, wrongClock))));
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request.RequestId, Result("ended")))));
    }

    [Fact]
    public void AvailableChunkAndContinuationUseExactCursorAndKnownTotal()
    {
        var bridge = Bridge(() => 0);
        var cursor = Cursor(10);
        var first = bridge.Fetch(cursor);
        var result = Result("available");
        result["chunk"] = Chunk();
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, first.Request!.RequestId, result))));
        var chunk = bridge.Fetch(cursor).Response!.Chunk!;
        var continuation = RecordWire.ContinueChunk(cursor, chunk);
        var next = bridge.Fetch(continuation, chunk.Total);
        var wrong = Result("available");
        wrong["chunk"] = Chunk(offset: 2048, total: 2999);
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request!.RequestId, wrong))));
        var valid = Result("available");
        valid["chunk"] = Chunk(offset: 2048);
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request.RequestId, valid))));
        Assert.True(bridge.Fetch(continuation, chunk.Total).Response!.Chunk!.Complete);
    }

    [Fact]
    public void ContinuationRequiresAnEstablishedPriorTotal()
    {
        var bridge = Bridge(() => 0);
        var cursor = Cursor(10, 11, 2048);
        Assert.Throws<ArgumentException>(() => bridge.Fetch(cursor));
        Assert.Equal(LiveRecordFetchState.Pending, bridge.Fetch(cursor, 3000).State);
    }

    [Fact]
    public void AvailableBatchIsValidatedWithoutInflationAndSkipIsExplicit()
    {
        var bridge = Bridge(() => 0);
        var cursor = Cursor(5);
        var request = bridge.Fetch(cursor);
        var result = Result("available");
        result["batch"] = Batch();
        result["selectionSkipped"] = "4";
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request!.RequestId, result))));
        var response = bridge.Fetch(cursor).Response!;
        Assert.Equal(4, response.SelectionSkipped);
        Assert.Equal(new byte[] { 1, 2, 3 }, response.Batch!.CompressedData.ToArray());
        Assert.Null(response.Chunk);
    }

    [Fact]
    public void InvalidPayloadsDoNotCommitOrChangeThePendingRequest()
    {
        var bridge = Bridge(() => 0);
        var request = bridge.Fetch(Cursor(10));
        var invalid = Result("available");
        invalid["chunk"] = Chunk();
        invalid["batch"] = Batch();
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request!.RequestId, invalid))));
        invalid = Result("available");
        invalid["batch"] = Batch();
        invalid["selectionSkipped"] = "1";
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, invalid))));
        invalid = Result("pending");
        invalid["selectionSkipped"] = "1";
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, invalid))));
        invalid = JsonData.Object(("status", "error"), ("code", "bad-code"));
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, invalid))));
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, Result()))));
    }

    [Fact]
    public void LiveWatermarksPreserveUnknownsAndRejectPairedOrInconsistentShapes()
    {
        var bridge = Bridge(() => 0);
        var request = bridge.Fetch(Cursor());
        var invalid = Result();
        invalid["watermarks"]![0] = "compact1";
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request!.RequestId, invalid))));
        invalid = Result();
        invalid["watermarks"]![4] = "1";
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, invalid))));
        invalid = Result();
        invalid["watermarks"]![6]![0]![3] = true;
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, invalid))));
        var unknown = Result();
        var watermarks = unknown["watermarks"]!.AsArray();
        watermarks[1] = null;
        watermarks[2] = null;
        watermarks[3] = null;
        watermarks[4] = null;
        watermarks[5]![0]![0] = null;
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, unknown))));
        var accepted = bridge.Fetch(Cursor()).Response!;
        Assert.Equal("live1", accepted.Watermarks!.Value[0].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, accepted.Watermarks.Value[4].ValueKind);
    }

    [Fact]
    public void LiveWatermarksAcceptSignedTimestampsAndOverflowAsUnknownTotal()
    {
        var bridge = Bridge(() => 0);
        var request = bridge.Fetch(Cursor());
        var result = Result();
        var watermarks = result["watermarks"]!.AsArray();
        watermarks[4] = null;
        watermarks[5]![0]![0] = long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        watermarks[5]![0]![1] = "-8";
        watermarks[5]![0]![2] = "-1";
        watermarks[5]![1]![0] = "1";
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request!.RequestId, result))));
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            bridge.Fetch(Cursor()).Response!.Watermarks!.Value[4].ValueKind);
    }

    [Fact]
    public void LocalFencingAdmissionFailureAndTransportFailureStayExplicit()
    {
        var bridge = Bridge(() => 0);
        var request = bridge.Fetch(Cursor()).Request!;
        bridge.AdmissionRejected("stale");
        Assert.Equal(LiveRecordFetchState.Pending, bridge.Fetch(Cursor()).State);
        bridge.AdmissionRejected(request.RequestId);
        Assert.False(bridge.IsRequestCurrent(request.RequestId));
        Assert.Equal("BUSY", bridge.Fetch(Cursor()).ErrorCode);
        var next = bridge.Fetch(Cursor());
        bridge.TransportFailed();
        Assert.Equal("TAIL_TRANSPORT_FAILED", bridge.Fetch(Cursor()).ErrorCode);
        var stop = bridge.Close()!;
        Assert.Equal("live-diagnostic-stop", stop["state"]!.GetValue<string>());
        Assert.Equal(bridge.Run, stop["run"]!.GetValue<string>());
        Assert.Null(bridge.Close());
        Assert.False(bridge.IsRequestCurrent(next.Request!.RequestId));
        Assert.False(bridge.Accept(JsonData.Bytes(Frame(bridge, next.Request!.RequestId, Result()))));
        Assert.Equal("SESSION_ENDED", bridge.Fetch(Cursor()).ErrorCode);
    }

    [Fact]
    public void UnsupportedUnavailableAndReceiverOwnedLeaseNeverInventAvailability()
    {
        Assert.Equal("UNSUPPORTED", Bridge(() => 0, supported: false).Fetch(Cursor()).ErrorCode);
        Assert.Equal("PREARM_UNAVAILABLE",
            Bridge(() => 0, coverage: LiveRecordStartCoverage.Unavailable).Fetch(Cursor()).ErrorCode);
        long now = 0;
        var bridge = Bridge(() => now);
        var request = bridge.Fetch(Cursor());
        now = SenderLiveDiagnosticBridge.ReceiverLeaseNs + 1;
        var retry = bridge.Fetch(Cursor());
        Assert.Equal(LiveRecordFetchState.Pending, retry.State);
        Assert.Equal(request.Request!.RequestId, retry.Request!.RequestId);
        var error = JsonData.Object(("status", "error"), ("code", "SESSION_ENDED"));
        Assert.True(bridge.Accept(JsonData.Bytes(Frame(bridge, request.Request.RequestId, error))));
        Assert.Equal("SESSION_ENDED", bridge.Fetch(Cursor()).Response!.ErrorCode);
    }

    [Fact]
    public void BackwardsClockFencesTheBridgeButStillAllowsBestEffortStop()
    {
        long now = 10;
        var bridge = Bridge(() => now);
        var request = bridge.Fetch(Cursor());
        now = 9;
        Assert.Throws<InvalidOperationException>(() => bridge.Fetch(Cursor()));
        Assert.False(bridge.IsRequestCurrent(request.Request!.RequestId));
        Assert.Equal("SESSION_ENDED", bridge.Fetch(Cursor()).ErrorCode);
        Assert.NotNull(bridge.Close());
        Assert.Null(bridge.Close());
    }
}
