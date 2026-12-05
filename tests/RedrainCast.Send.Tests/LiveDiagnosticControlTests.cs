using System.Text;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class LiveDiagnosticControlTests
{
    private sealed class Fixture : IDisposable
    {
        public long Now;
        public LiveDiagnosticCollector Collector { get; }
        public LiveDiagnosticControl Control { get; }
        public Fixture(bool consent = true)
        {
            Collector = new(["session"], () => Now);
            if (consent) Collector.EnableLocalConsent();
            Control = new(Collector, () => Now);
        }

        public JsonObject Send(string id, string op, JsonObject? args = null) =>
            JsonNode.Parse(Control.Handle(JsonData.Bytes(Request(id, op, args))))!.AsObject();

        public void Dispose() => Control.Dispose();
    }

    private static JsonObject Request(string id, string op, JsonObject? args = null) =>
        JsonData.Object(("v", 2), ("id", id), ("op", op), ("args", args ?? new JsonObject()));

    private static JsonObject StartArgs() => JsonData.Object(("target", JsonData.Object(("nextSession", true))),
        ("senderFlags", JsonData.Value(new[] { "session" })), ("receiverFlags", JsonData.Value(new[] { "session" })),
        ("durationMs", 1000), ("samplePeriodMs", 100));

    private static string Error(JsonObject response) => response["error"]!["code"]!.GetValue<string>();

    private static LiveDiagnosticCollector.AuthorizedResponse Authorized(LiveDiagnosticControl control,
        string id, string op, JsonObject? args = null) =>
        control.HandleAuthorized(JsonData.Bytes(Request(id, op, args)));

    [Fact]
    public void ReenabledConsentCannotReviveOldConnectionOrAuthorizeItsSideEffects()
    {
        using var f = new Fixture();
        var permission = f.Collector.CaptureConnectionPermit();
        var hello = Authorized(f.Control, "hello", "HELLO");
        f.Collector.RevokeLocalConsent();
        f.Collector.EnableLocalConsent();
        Assert.False(f.Collector.TryStartWrite(hello.Permit, null!, hello.Payload, default, out _));
        Assert.Throws<LiveDiagnosticCollector.AuthorizationException>(() =>
            Authorized(f.Control, "stale-start", "START", StartArgs()));
        using var pending = new LiveDiagnosticControl(f.Collector, () => f.Now, permission);
        Assert.Throws<LiveDiagnosticCollector.AuthorizationException>(() => Authorized(pending, "stale-hello", "HELLO"));
        using var replacement = new LiveDiagnosticControl(f.Collector, () => f.Now);
        var next = Authorized(replacement, "hello", "HELLO");
        Assert.True(JsonNode.Parse(next.Payload)!["ok"]!.GetValue<bool>());
        Assert.Null(f.Collector.Status(replacement.CurrentOwner!)["pair"]);
    }

    [Fact]
    public void OwnerReplacementRejectsOldResponsesAndRequestsWithoutRevokingReplacement()
    {
        using var f = new Fixture();
        var response = Authorized(f.Control, "hello", "HELLO");
        var oldOwner = f.Control.CurrentOwner!;
        f.Collector.DisconnectCollector(oldOwner);
        using var next = new LiveDiagnosticControl(f.Collector, () => f.Now);
        Authorized(next, "hello", "HELLO");
        Assert.False(f.Collector.TryStartWrite(response.Permit, null!, response.Payload, default, out _));
        Assert.Throws<LiveDiagnosticCollector.AuthorizationException>(() =>
            Authorized(f.Control, "start", "START", StartArgs()));
        Assert.True(f.Collector.LocalConsentEnabled);
        Assert.Null(f.Collector.Status(next.CurrentOwner!)["pair"]);
    }

    [Fact]
    public void ClearAcknowledgmentUsesPostClearIncarnationAndRearmRejectsOlderResponses()
    {
        using var f = new Fixture();
        Authorized(f.Control, "hello", "HELLO");
        var started = Authorized(f.Control, "start", "START", StartArgs());
        var pair = JsonNode.Parse(started.Payload)!["result"]!["pairId"]!.GetValue<string>();
        var ended = Authorized(f.Control, "end", "END", JsonData.Object(("pairId", pair)));
        var cleared = Authorized(f.Control, "clear", "CLEAR", JsonData.Object(("pairId", pair)));
        Assert.True(JsonNode.Parse(cleared.Payload)!["result"]!["cleared"]!.GetValue<bool>());
        Assert.False(f.Collector.TryStartWrite(started.Permit, null!, started.Payload, default, out _));
        Assert.False(f.Collector.TryStartWrite(ended.Permit, null!, ended.Payload, default, out _));
        // A current permit reaches stream validation; an obsolete one is refused before touching the stream.
        Assert.Throws<ArgumentNullException>(() =>
            f.Collector.TryStartWrite(cleared.Permit, null!, cleared.Payload, default, out _));
        Authorized(f.Control, "rearm", "START", StartArgs());
        Assert.False(f.Collector.TryStartWrite(cleared.Permit, null!, cleared.Payload, default, out _));
    }

    [Fact]
    public void ClaimBindingRejectsResponseFromPriorUnclaimedSnapshot()
    {
        using var f = new Fixture();
        Authorized(f.Control, "hello", "HELLO");
        var started = Authorized(f.Control, "start", "START", StartArgs());
        Assert.NotNull(f.Collector.ClaimNextCast(77));
        Assert.False(f.Collector.TryStartWrite(started.Permit, null!, started.Payload, default, out _));
        var status = Authorized(f.Control, "status", "STATUS");
        Assert.Throws<ArgumentNullException>(() =>
            f.Collector.TryStartWrite(status.Permit, null!, status.Payload, default, out _));
    }

    [Fact]
    public void PreHelloErrorPermitExpiresWithItsOriginalConsentEpoch()
    {
        using var f = new Fixture();
        var response = Authorized(f.Control, "invalid", "HELLO", JsonData.Object(("extra", true)));
        Assert.Equal("INVALID_ARGUMENT", Error(JsonNode.Parse(response.Payload)!.AsObject()));
        f.Collector.RevokeLocalConsent();
        f.Collector.EnableLocalConsent();
        Assert.False(f.Collector.TryStartWrite(response.Permit, null!, response.Payload, default, out _));
        Assert.True(f.Collector.LocalConsentEnabled);
    }

    [Fact]
    public void RevocationBetweenParsingAndTransactionCannotAcquireOwner()
    {
        var collector = new LiveDiagnosticCollector(["session"], () => 0);
        collector.EnableLocalConsent();
        Action? beforeTransaction = null;
        using var control = new LiveDiagnosticControl(collector, () => { beforeTransaction?.Invoke(); return 0; });
        beforeTransaction = () =>
        {
            beforeTransaction = null;
            collector.RevokeLocalConsent();
            collector.EnableLocalConsent();
        };
        Assert.Throws<LiveDiagnosticCollector.AuthorizationException>(() => Authorized(control, "hello", "HELLO"));
        var owner = collector.AcquireCollector();
        Assert.Null(collector.Status(owner)["pair"]);
        collector.DisconnectCollector(owner);
    }

    [Fact]
    public void HelloCannotEnableConsentOrClaimFullRuntimeSupport()
    {
        using var disabled = new Fixture(consent: false);
        Assert.Equal("CONSENT_REQUIRED", Error(disabled.Send("hello", "HELLO")));
        Assert.True(disabled.Control.Closing);
        Assert.False(disabled.Collector.LocalConsentEnabled);
        using var enabled = new Fixture();
        var hello = enabled.Send("hello", "HELLO");
        Assert.True(hello["ok"]!.GetValue<bool>());
        Assert.Equal("loopback", hello["result"]!["access"]!.GetValue<string>());
        Assert.False(hello["result"]!["runtimeComplete"]!.GetValue<bool>());
        Assert.DoesNotContain("video.timing", hello["result"]!["receiverFlags"]!.AsArray().Select(value => value!.GetValue<string>()));
        Assert.Null(enabled.Collector.ClaimNextCast(77));
    }

    [Fact]
    public void HelloMustPrecedeCommandsAndOwnsOneCollectorSlot()
    {
        using var f = new Fixture();
        Assert.Equal("HELLO_REQUIRED", Error(f.Send("start", "START", StartArgs())));
        Assert.True(f.Control.Closing);
        using var first = new Fixture();
        first.Send("hello", "HELLO");
        using var other = new LiveDiagnosticControl(first.Collector, () => first.Now);
        var response = JsonNode.Parse(other.Handle(JsonData.Bytes(Request("hello", "HELLO"))))!.AsObject();
        Assert.Equal("BUSY", Error(response));
        Assert.True(other.Closing);
    }

    [Theory]
    [InlineData("""{"v":2,"id":"x","op":"HELLO","args":{},"id":"y"}""")]
    [InlineData("""{"v":2.0,"id":"x","op":"HELLO","args":{}}""")]
    [InlineData("""{"v":2e0,"id":"x","op":"HELLO","args":{}}""")]
    [InlineData("""{"v":2147483648,"id":"x","op":"HELLO","args":{}}""")]
    [InlineData("""{"v":2,"id":"x","op":"HELLO","args":{"x":"\ud800"}}""")]
    [InlineData("""[]""")]
    public void BadFramingClosesWithoutReflectingPeerInput(string input)
    {
        using var f = new Fixture();
        Assert.Throws<FormatException>(() => f.Control.Handle(Encoding.UTF8.GetBytes(input)));
        Assert.True(f.Control.Closing);
    }

    [Fact]
    public void MalformedUtf8AndExcessDepthAreRejected()
    {
        using var f = new Fixture();
        Assert.Throws<FormatException>(() => f.Control.Handle([0xff]));
        using var nested = new Fixture();
        var value = """{"v":2,"id":"x","op":"HELLO","args":{"a":[[[[[[[[0]]]]]]]]}}""";
        Assert.Throws<FormatException>(() => nested.Control.Handle(Encoding.UTF8.GetBytes(value)));
    }

    [Fact]
    public void UnknownOperationsAndInvalidIdentifiersHaveSanitizedNullEchoes()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        var unknown = f.Send("unknown", "peer-secret");
        Assert.Equal("UNKNOWN_OPERATION", Error(unknown));
        Assert.Null(unknown["op"]);
        Assert.DoesNotContain("peer-secret", unknown.ToJsonString());
        var invalid = f.Send("invalid\nidentifier", "PING");
        Assert.Equal("INVALID_ARGUMENT", Error(invalid));
        Assert.Null(invalid["id"]);
    }

    [Fact]
    public void InvalidStartDoesNotPartiallyArmAndUnsupportedFlagsAreExplicit()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        var args = StartArgs();
        args["durationMs"] = "1000";
        Assert.Equal("INVALID_ARGUMENT", Error(f.Send("bad-duration", "START", args)));
        Assert.Null(f.Collector.ClaimNextCast(77));
        args = StartArgs();
        args["receiverFlags"] = JsonData.Value(new[] { "video.progress", "video.timing" });
        Assert.Equal("UNSUPPORTED_FLAG", Error(f.Send("unsupported", "START", args)));
        Assert.Null(f.Collector.ClaimNextCast(77));
        args = StartArgs();
        args["target"]!["nextSession"] = false;
        Assert.Equal("INVALID_ARGUMENT", Error(f.Send("existing", "START", args)));
        Assert.Null(f.Collector.ClaimNextCast(77));
    }

    [Fact]
    public void StartAndFetchCarryStableAndroidPairContextWithoutClaimingReceiverEvidence()
    {
        using var f = new Fixture();
        f.Now = 123;
        var hello = f.Send("hello", "HELLO");
        var started = f.Send("start", "START", StartArgs())["result"]!;
        Assert.Equal("armed", started["state"]!.GetValue<string>());
        Assert.Equal("123", started["startedNs"]!.GetValue<string>());
        Assert.Equal("1000000123", started["expiresNs"]!.GetValue<string>());
        Assert.Equal(hello["result"]!["clockId"]!.GetValue<string>(), started["senderClockId"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(started["senderCaptureId"]!.GetValue<string>()));
        Assert.Equal("active", started["senderRole"]!["state"]!.GetValue<string>());
        Assert.Equal("unavailable", started["receiverRole"]!["state"]!.GetValue<string>());
        Assert.Null(started["receiverCaptureId"]);

        var claim = f.Collector.ClaimNextCast(77)!;
        var args = JsonData.Object(("pairId", claim.PairId), ("afterSenderSeq", "0"), ("afterReceiverSeq", "0"), ("limit", 1));
        var page = f.Send("fetch", "FETCH", args)["result"]!;
        Assert.Equal("binding", page["state"]!.GetValue<string>());
        Assert.Equal("77", page["session"]!.GetValue<string>());
        Assert.Equal(started["armGeneration"]!.GetValue<string>(), page["armGeneration"]!.GetValue<string>());
        Assert.Equal(started["senderCaptureId"]!.GetValue<string>(), page["senderCaptureId"]!.GetValue<string>());
        Assert.Equal(started["senderClockId"]!.GetValue<string>(), page["senderClockId"]!.GetValue<string>());
        Assert.Equal("unavailable", page["receiverRole"]!["state"]!.GetValue<string>());
        Assert.Null(page["receiver"]);
        Assert.Equal("compact1", page["sender"]!["lossWatermarks"]![0]!.GetValue<string>());
        Assert.Null(page["sender"]!["droppedBeforeRetention"]);
        var ended = f.Send("end", "END", JsonData.Object(("pairId", claim.PairId)))["result"]!;
        Assert.Equal("requested", ended["endReason"]!.GetValue<string>());
        Assert.Null(ended["receiverRole"]!["outcome"]);
    }

    [Fact]
    public void DuplicateIdsConsumeRequestBudgetWithoutRepeatingEffects()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        var started = f.Send("start", "START", StartArgs());
        Assert.True(started["ok"]!.GetValue<bool>());
        for (var index = 0; index < 18; index++) Assert.Equal("DUPLICATE_ID", Error(f.Send("start", "START", StartArgs())));
        Assert.Equal("RATE_LIMITED", Error(f.Send("twenty-one", "PING")));
        var claim = f.Collector.ClaimNextCast(77)!;
        Assert.Equal(started["result"]!["pairId"]!.GetValue<string>(), claim.PairId);
        Assert.Null(f.Collector.ClaimNextCast(78));
    }

    [Fact]
    public void SenderClockWorksAndUnimplementedReceiverClockAndConnectionsDoNotFakeSuccess()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        f.Now = 10;
        var clock = f.Send("clock", "CLOCK", JsonData.Object(("role", "sender"), ("clientSendNs", "9223372036854775807")));
        Assert.True(clock["ok"]!.GetValue<bool>());
        Assert.Equal("10", clock["result"]!["receiveNs"]!.GetValue<string>());
        Assert.Equal("10", clock["result"]!["sendNs"]!.GetValue<string>());
        Assert.Equal("CLOCK_UNAVAILABLE", Error(f.Send("receiver", "CLOCK",
            JsonData.Object(("role", "receiver"), ("pairId", "pair"), ("clientSendNs", "0")))));
        Assert.Equal("UNSUPPORTED_OPERATION", Error(f.Send("connections", "CONNECTIONS")));
        Assert.Equal("INVALID_ARGUMENT", Error(f.Send("bad-clock", "CLOCK",
            JsonData.Object(("role", "sender"), ("clientSendNs", "01")))));
    }

    [Fact]
    public void FetchDrainsStagingAndPreservesIndependentCursorsAndUnknownReceiver()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        var started = f.Send("start", "START", StartArgs());
        var claim = f.Collector.ClaimNextCast(77)!;
        var source = JsonData.Object(("captureId", claim.SenderCaptureId), ("seq", "1"), ("monoNs", "1"),
            ("role", "sender"), ("session", "77"), ("kind", "SESSION"), ("data", new JsonObject()));
        Assert.True(f.Collector.SubmitSender(claim, System.Text.Json.JsonSerializer.SerializeToElement(source)));
        var args = JsonData.Object(("pairId", claim.PairId), ("afterSenderSeq", "0"), ("afterReceiverSeq", "9"), ("limit", 1));
        var page = f.Send("fetch", "FETCH", args)["result"]!;
        Assert.Single(page["records"]!.AsArray());
        Assert.Equal("1", page["sender"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.Null(page["receiver"]);
        Assert.Equal("compact1", page["sender"]!["lossWatermarks"]![0]!.GetValue<string>());
        Assert.Null(page["sender"]!["droppedBeforeRetention"]);
        f.Send("end", "END", JsonData.Object(("pairId", claim.PairId)));
        Assert.True(claim.Lifetime.IsCancellationRequested);
        Assert.Equal("frozen", f.Send("status", "STATUS")["result"]!["state"]!.GetValue<string>());
        Assert.True(f.Send("clear", "CLEAR", JsonData.Object(("pairId", claim.PairId)))["ok"]!.GetValue<bool>());
        Assert.Null(f.Send("empty", "STATUS")["result"]!["pair"]);
        Assert.NotNull(started["result"]);
    }

    [Fact]
    public void EveryResponseIncludingErrorsAndNewlineConsumesDeliveryBudget()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        f.Send("start", "START", StartArgs());
        var claim = f.Collector.ClaimNextCast(77)!;
        for (var sequence = 1; sequence <= 32; sequence++)
        {
            var source = JsonData.Object(("captureId", claim.SenderCaptureId), ("seq", sequence.ToString()),
                ("monoNs", "1"), ("kind", "SESSION"), ("data", new JsonObject()));
            Assert.True(f.Collector.SubmitSender(claim, System.Text.Json.JsonSerializer.SerializeToElement(source)));
        }
        var args = JsonData.Object(("pairId", claim.PairId), ("afterSenderSeq", "0"), ("afterReceiverSeq", "0"), ("limit", 32));
        for (var index = 0; index < 7; index++) Assert.True(f.Send($"fetch-{index}", "FETCH", args)["ok"]!.GetValue<bool>());
        Assert.Equal("RATE_LIMITED", Error(f.Send("source-slot-reserve", "FETCH", args)));
        // 2 startup responses + 7*32 source records + one error = 227 delivery slots.
        for (var index = 0; index < 29; index++)
        {
            var response = f.Control.Handle(JsonData.Bytes(Request($"ping-{index}", "PING")));
            Assert.Equal((byte)'\n', response[^1]);
            Assert.True(response.Length <= 16_384);
        }
        Assert.Throws<IOException>(() => f.Send("delivery-exhausted", "PING"));
        Assert.True(f.Control.Closing);
    }

    [Fact]
    public void ByteReserveRejectsEndBeforeItCanFreezeTheCast()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        f.Send("start", "START", StartArgs());
        var claim = f.Collector.ClaimNextCast(77)!;
        for (var sequence = 1; sequence <= 32; sequence++)
        {
            var source = JsonData.Object(("captureId", claim.SenderCaptureId), ("seq", sequence.ToString()),
                ("monoNs", "1"), ("kind", "SESSION"), ("data", JsonData.Object(("sample", new string('x', 1200)))));
            Assert.True(f.Collector.SubmitSender(claim, System.Text.Json.JsonSerializer.SerializeToElement(source)));
        }
        var args = JsonData.Object(("pairId", claim.PairId), ("afterSenderSeq", "0"), ("afterReceiverSeq", "0"), ("limit", 32));
        var failed = false;
        var bytes = 0;
        for (var index = 0; index < 12; index++)
        {
            var line = f.Control.Handle(JsonData.Bytes(Request($"fetch-{index}", "FETCH", args)));
            bytes += line.Length;
            var response = JsonNode.Parse(line)!;
            if (!response["ok"]!.GetValue<bool>())
            {
                Assert.Equal("RATE_LIMITED", response["error"]!["code"]!.GetValue<string>());
                failed = true;
                break;
            }
        }
        Assert.True(failed);
        Assert.True(bytes <= 128 * 1024);
        Assert.Equal("RATE_LIMITED", Error(f.Send("end", "END", JsonData.Object(("pairId", claim.PairId)))));
        Assert.False(claim.Lifetime.IsCancellationRequested);
        f.Now = 1_000_000_000;
        Assert.True(f.Send("new-window", "FETCH", args)["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void IdStorageIsBoundedAndRetainsDuplicateRejectionAcrossDeliveryWindows()
    {
        using var f = new Fixture();
        f.Send("hello", "HELLO");
        for (var index = 1; index < 4096; index++)
        {
            f.Now += 1_000_000_000;
            Assert.True(f.Send($"id-{index}", "PING")["ok"]!.GetValue<bool>());
        }
        f.Now += 1_000_000_000;
        Assert.Equal("DUPLICATE_ID", Error(f.Send("id-1", "PING")));
        Assert.Equal("RATE_LIMITED", Error(f.Send("overflow", "PING")));
        Assert.True(f.Control.Closing);
    }
}
