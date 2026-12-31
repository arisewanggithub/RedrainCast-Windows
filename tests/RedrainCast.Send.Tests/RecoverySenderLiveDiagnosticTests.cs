using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;
using RecordWire = RedrainCast.Protocol.LiveDiagnosticRecordWire;

namespace RedrainCast.Send.Tests;

public sealed class RecoverySenderLiveDiagnosticTests
{
    private static readonly RecordWire.Cursor Cursor = RecordWire.ValidateCursor(0, null, 0);

    [Fact]
    public async Task RemoteStopRetiresDiagnosticOwnershipBeforeMediaCancellation()
    {
        using var fixture = new Fixture();
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SetRetireDiagnostics(() => observed.TrySetResult(fixture.Media.IsCancellationRequested));
        var reader = fixture.ReadControls();
        await fixture.Send(MessageType.Stop, JsonData.Object(("reason", "receiver stop")));
        await reader.WaitAsync(fixture.Limit.Token);
        Assert.False(await observed.Task.WaitAsync(fixture.Limit.Token));
        Assert.True(fixture.Media.IsCancellationRequested);
    }

    [Fact]
    public void VerifiedHelloSelectsOnlyLiveDiagnosticsAndAcceptsMissingEcho()
    {
        using var fixture = new Fixture();
        using var other = new Fixture();
        var hello = fixture.Verify(Hello(), Hello())!;
        var bridge = hello.Bridge;
        var request = JsonData.Object(("sessionTelemetry", SessionTelemetryV2.Capability()));

        RecoverySender.SelectLiveDiagnostics(request, hello, bridge, true, 93, fixture.ControlStream);
        Assert.Equal(1, request["liveDiagnostics"]!.GetValue<int>());
        Assert.False(request.ContainsKey("liveDiagnosticTail"));
        Assert.True(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(Hello()), hello, telemetryAccepted: true));
        Assert.Throws<ProtocolException>(() =>
            RecoverySender.SelectLiveDiagnostics(new JsonObject(), hello, null, true, 93, fixture.ControlStream));
        Assert.Throws<ProtocolException>(() =>
            RecoverySender.SelectLiveDiagnostics(new JsonObject(), hello,
                new SenderLiveDiagnosticBridge(93, true, LiveRecordStartCoverage.Late, () => 0),
                true, 93, fixture.ControlStream));
        Assert.Throws<ProtocolException>(() =>
            RecoverySender.SelectLiveDiagnostics(new JsonObject(), hello, bridge, false, 93, fixture.ControlStream));
        Assert.Throws<ProtocolException>(() =>
            RecoverySender.SelectLiveDiagnostics(new JsonObject(), hello, bridge, true, 94, fixture.ControlStream));
        Assert.Throws<ProtocolException>(() =>
            RecoverySender.SelectLiveDiagnostics(new JsonObject(), hello, bridge, true, 93, other.ControlStream));
        Assert.False(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(TelemetryOnly()), hello, telemetryAccepted: true));
        Assert.False(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(new JsonObject()), hello, telemetryAccepted: false));
        Assert.False(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(Hello()), hello, telemetryAccepted: false));
    }

    [Fact]
    public void DefaultOffIgnoresUnsolicitedSelectionAndNeverSelectsTail()
    {
        using var fixture = new Fixture();
        var request = new JsonObject();
        RecoverySender.SelectLiveDiagnostics(request, null, null, false, 93, fixture.ControlStream);
        Assert.Empty(request);
        Assert.False(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(new JsonObject()), null, false));
        Assert.False(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(Hello()), null, true));

        var offered = Hello();
        offered["liveDiagnosticTail"] = 1;
        var echoed = Hello();
        echoed["liveDiagnosticTail"] = 1;
        var hello = fixture.Verify(offered, echoed)!;
        var acceptance = Hello();
        acceptance["liveDiagnosticTail"] = 1;
        Assert.True(RecoverySender.ValidateLiveDiagnosticsAcceptance(Json(acceptance), hello, true));
    }

    [Theory]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192}}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192},"liveDiagnostics":2}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192},"liveDiagnostics":"1"}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192},"liveDiagnostics":true}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192},"liveDiagnostics":null}""")]
    [InlineData("""{"liveDiagnostics":1}""")]
    [InlineData("""{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192},"liveDiagnosticTail":1}""")]
    public void UnrecognizedOrIncompleteHelloCannotProduceVerifiedHandoff(string invalid)
    {
        using var fixture = new Fixture();
        Assert.Null(
            RecoverySender.VerifiedLiveDiagnosticsHello.Verify(Json(Hello()),
                StrictJson.Parse(Encoding.UTF8.GetBytes(invalid)), 93, fixture.ControlStream,
                LiveRecordStartCoverage.Late, () => 0));
    }

    [Theory]
    [InlineData("""{"liveDiagnostics":1.0}""")]
    [InlineData("""{"liveDiagnosticTail":1.0}""")]
    public void FloatingPointOptionalFlagsAreRejectedByWholeFrameJsonValidation(string frame)
    {
        Assert.Throws<ProtocolException>(() => StrictJson.Parse(Encoding.UTF8.GetBytes(frame)));
    }

    [Fact]
    public void UnsolicitedRichOrTailCannotProduceUnsolicitedSelection()
    {
        using var fixture = new Fixture();
        Assert.Null(fixture.Verify(TelemetryOnly(), Hello()));
        var echoed = Hello();
        echoed["liveDiagnosticTail"] = 1;
        var hello = fixture.Verify(Hello(), echoed);
        Assert.NotNull(hello);
        var request = new JsonObject();
        RecoverySender.SelectLiveDiagnostics(request, hello, hello.Bridge, true, 93, fixture.ControlStream);
        Assert.Equal(1, request["liveDiagnostics"]!.GetValue<int>());
        Assert.False(request.ContainsKey("liveDiagnosticTail"));
    }

    [Fact]
    public void MalformedHelloTelemetryStillFails()
    {
        using var fixture = new Fixture();
        var echoed = Hello();
        echoed["sessionTelemetry"] = null;
        Assert.Throws<ProtocolException>(() => fixture.Verify(Hello(), echoed));
    }

    [Fact]
    public void UnsolicitedHelloTelemetryStillFails()
    {
        using var fixture = new Fixture();
        var offered = new JsonObject { ["liveDiagnostics"] = 1 };
        Assert.Throws<ProtocolException>(() => fixture.Verify(offered, Hello()));
    }

    [Theory]
    [InlineData(true, true, """{"liveDiagnostics":1}""", true)]
    [InlineData(true, true, "{}", false)]
    [InlineData(true, false, "{}", false)]
    [InlineData(true, false, """{"liveDiagnostics":1}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":null}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":true}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":"1"}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":0}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":-1}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":2}""", false)]
    [InlineData(true, true, """{"liveDiagnosticTail":1}""", false)]
    [InlineData(true, true, """{"liveDiagnostics":1,"liveDiagnosticTail":1}""", true)]
    [InlineData(true, true, """{"liveDiagnostics":1,"liveDiagnosticTail":2}""", true)]
    [InlineData(true, true, """{"liveDiagnostics":1,"liveDiagnosticTail":"1"}""", true)]
    [InlineData(true, true, """{"liveDiagnostics":1,"liveDiagnosticTail":null}""", true)]
    [InlineData(false, true, """{"liveDiagnostics":1}""", false)]
    [InlineData(false, true, """{"liveDiagnosticTail":1}""", false)]
    public async Task OptionalRichAcceptanceDoesNotBlockCasting(bool selected, bool telemetryEcho,
        string optionalFields, bool richAccepted)
    {
        using var fixture = new Fixture();
        var hello = selected ? fixture.Verify(Hello(), Hello()) : null;
        var bridge = hello?.Bridge ?? new SenderLiveDiagnosticBridge(93, true, LiveRecordStartCoverage.Late, () => 0);
        var settings = new CaptureSettings();
        var telemetry = new SenderLocalTelemetry(new ReceiverTelemetryIntake(93, false), settings);
        telemetry.SelectReceiverTelemetry();
        var options = new ReceiverOptions(false, 2000, null);
        var observer = new DirectTelemetryObserver();
        var run = RecoverySender.RunWithLiveDiagnosticBridgeAsync(fixture.Endpoint, settings, null, null,
            _ => { }, 93, fixture.ControlStream, fixture.Limit.Token, bridge, options, telemetry,
            liveDiagnosticsHello: hello, directObserver: observer, directConnectionOrdinal: 7);
        try
        {
            var request = await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            Assert.Equal(selected, request.Json().TryGetProperty("liveDiagnostics", out _));
            Assert.True(SessionTelemetryV2.Negotiated(request.Json()));
            Assert.False(request.Json().TryGetProperty("liveDiagnosticTail", out _));
            var pending = bridge.Fetch(Cursor).Request!;
            var acceptance = JsonNode.Parse(optionalFields)!.AsObject();
            acceptance["tracks"] = JsonData.Value(new[] { 1 });
            acceptance["mediaToken"] = new string('A', 64);
            acceptance["receiverOptions"] = ReceiverOptionProtocol.WireValue(options);
            if (telemetryEcho) acceptance["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await fixture.Send(MessageType.SessionAccept, acceptance);
            await fixture.Send(MessageType.Status, Frame(bridge, pending.RequestId));
            await fixture.Send(MessageType.Ping, JsonData.Object(("nonce", 42)));
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token)).Type);
            Assert.Equal(telemetryEcho, telemetry.ReceiverNegotiated);
            if (!richAccepted) Assert.Equal(LiveRecordFetchState.Pending, bridge.Fetch(Cursor).State);
            await fixture.Send(MessageType.Stop, JsonData.Object(("reason", "receiver stop")));
            Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token)).Type);
            await run.WaitAsync(fixture.Limit.Token);
            Assert.True(observer.TryRead(out var written));
            Assert.Equal(DirectTelemetryStage.SessionRequest, written.Stage);
            Assert.True(observer.TryRead(out var read));
            Assert.Equal(DirectTelemetryStage.SessionAccept, read.Stage);
            Assert.Equal(DirectTelemetryPhase.ReadCompleted, read.Phase);
            Assert.Equal(DirectTelemetryProvenance.UninspectedWire, read.Provenance);
            Assert.Null(read.Capability);
            Assert.True(observer.TryRead(out var validated));
            Assert.Equal(DirectTelemetryStage.SessionAccept, validated.Stage);
            Assert.Equal(DirectTelemetryDirection.Inbound, validated.Direction);
            Assert.Equal(DirectTelemetryPhase.Validated, validated.Phase);
            Assert.Equal(DirectTelemetryProvenance.ReceivedValidated, validated.Provenance);
            Assert.Equal(DirectTelemetryValidation.Valid, validated.Validation);
            Assert.Equal(telemetryEcho ? DirectTelemetryCapabilityOutcome.Supported :
                DirectTelemetryCapabilityOutcome.Absent, validated.Capability!.Value.Outcome);
            Assert.Equal(telemetryEcho, validated.Capability.Value.Selected);
            Assert.Equal(7, read.ConnectionOrdinal);
            Assert.Equal(7, validated.ConnectionOrdinal);
            Assert.False(observer.TryRead(out _));
            Assert.Equal(0, observer.DroppedCount);
            observer.Retire();
            Assert.True(observer.RetiredAndDrained);
        }
        finally
        {
            fixture.Limit.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
            await telemetry.FinishAsync(null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidOrUnsolicitedTelemetryAcceptanceStillFails(bool malformed)
    {
        using var fixture = new Fixture();
        var settings = new CaptureSettings();
        var telemetry = new SenderLocalTelemetry(new ReceiverTelemetryIntake(93, false), settings);
        if (malformed) telemetry.SelectReceiverTelemetry();
        var options = new ReceiverOptions(false, 2000, null);
        var observer = new DirectTelemetryObserver();
        var run = RecoverySender.RunWithLiveDiagnosticBridgeAsync(fixture.Endpoint, settings, null, null,
            _ => { }, 93, fixture.ControlStream, fixture.Limit.Token, null, options, telemetry,
            directObserver: observer, directConnectionOrdinal: 7);
        try
        {
            var request = await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
            Assert.Equal(malformed, request.Json().TryGetProperty("sessionTelemetry", out _));
            var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1 })),
                ("mediaToken", new string('A', 64)),
                ("receiverOptions", ReceiverOptionProtocol.WireValue(options)),
                ("liveDiagnostics", 1));
            acceptance["sessionTelemetry"] = malformed ? null : SessionTelemetryV2.Capability();
            await fixture.Send(MessageType.SessionAccept, acceptance);
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(fixture.Limit.Token));
            Assert.IsType<ProtocolException>(error.InnerException);
            Assert.False(telemetry.ReceiverNegotiated);
            Assert.True(observer.TryRead(out _));
            Assert.True(observer.TryRead(out var read));
            Assert.Equal(DirectTelemetryPhase.ReadCompleted, read.Phase);
            Assert.True(observer.TryRead(out var rejected));
            Assert.Equal(DirectTelemetryStage.SessionAccept, rejected.Stage);
            Assert.Equal(DirectTelemetryValidation.Invalid, rejected.Validation);
            Assert.Equal(DirectTelemetryIssue.OtherProtocolRejection, rejected.Issue);
            Assert.Null(rejected.Capability);
            Assert.False(observer.TryRead(out _));
            Assert.Equal(0, observer.DroppedCount);
        }
        finally
        {
            fixture.Limit.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
            await telemetry.FinishAsync(null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestWriteObservationUsesActualBytesAndReportsAbsentOrSelectedCapability(bool telemetrySelected)
    {
        using var fixture = new Fixture();
        var settings = new CaptureSettings();
        var options = new ReceiverOptions(false, 2000, null);
        var observer = new DirectTelemetryObserver();
        SenderLocalTelemetry? telemetry = null;
        if (telemetrySelected)
        {
            telemetry = new SenderLocalTelemetry(new ReceiverTelemetryIntake(93, false), settings);
            telemetry.SelectReceiverTelemetry();
        }
        var run = RecoverySender.RunWithLiveDiagnosticBridgeAsync(fixture.Endpoint, settings, null, null,
            _ => { }, 93, fixture.ControlStream, fixture.Limit.Token, null, options, telemetry,
            directObserver: observer, directConnectionOrdinal: 7);
        try
        {
            var request = await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            var expected = settings.Request("", options, null);
            if (telemetrySelected) expected["sessionTelemetry"] = SessionTelemetryV2.Capability();
            Assert.Equal(JsonData.Bytes(expected), request.Payload);
            await fixture.Send(MessageType.Reject, JsonData.Object(("code", "NOT_READY"), ("message", "fixture")));
            await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(fixture.Limit.Token));

            Assert.True(observer.TryRead(out var observation));
            Assert.Equal(7, observation.ConnectionOrdinal);
            Assert.Equal(DirectTelemetryStage.SessionRequest, observation.Stage);
            Assert.Equal(DirectTelemetryDirection.Outbound, observation.Direction);
            Assert.Equal(DirectTelemetryPhase.WriteCompleted, observation.Phase);
            Assert.Equal(DirectTelemetryProvenance.LocalGeneratedValidated, observation.Provenance);
            Assert.Equal(DirectTelemetryControlType.SessionRequest, observation.ControlType);
            var capability = observation.Capability!.Value;
            Assert.Equal(telemetrySelected ? DirectTelemetryCapabilityOutcome.Supported :
                DirectTelemetryCapabilityOutcome.Absent, capability.Outcome);
            Assert.Equal(telemetrySelected, capability.Selected);
            if (telemetrySelected)
            {
                Assert.Equal(2, capability.Version.Value);
                Assert.Equal(1000, capability.IntervalMs.Value);
                Assert.Equal(8192, capability.MaxBatchBytes.Value);
            }
            else Assert.Equal(DirectTelemetryJsonKind.Missing, capability.ContainerKind);
            Assert.False(observer.TryRead(out _));
            Assert.Equal(0, observer.DroppedCount);
        }
        finally
        {
            fixture.Limit.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
            if (telemetry is not null) await telemetry.FinishAsync(null);
        }
    }

    [Fact]
    public async Task FailedRequestWriteDoesNotProduceCompletedWriteObservation()
    {
        using var fixture = new Fixture();
        using var control = fixture.FailingControlStream();
        var observer = new DirectTelemetryObserver();
        var run = RecoverySender.RunWithLiveDiagnosticBridgeAsync(fixture.Endpoint, new(), null, null,
            _ => { }, 93, control, fixture.Limit.Token, null,
            directObserver: observer, directConnectionOrdinal: 1);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(fixture.Limit.Token));
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
    }

    [Fact]
    public void DirectProjectionPreservesUnsupportedValuesAndCountsUnprojectablePayload()
    {
        var observer = new DirectTelemetryObserver();
        var payload = JsonData.Object(("sessionTelemetry",
            JsonData.Object(("version", 3), ("intervalMs", 2000), ("maxBatchBytes", 4096))));
        var packet = Message.Control(MessageType.Hello, 0, payload);
        var original = packet.Payload.ToArray();
        RecoverySender.ObserveDirectWrite(observer, 1, DirectTelemetryStage.HelloOffer, packet);
        Assert.Equal(original, packet.Payload);
        Assert.True(observer.TryRead(out var written));
        Assert.Equal(DirectTelemetryCapabilityOutcome.UnsupportedVersion, written.Capability!.Value.Outcome);
        Assert.Equal(3, written.Capability.Value.Version.Value);
        Assert.Equal(2000, written.Capability.Value.IntervalMs.Value);
        Assert.Equal(4096, written.Capability.Value.MaxBatchBytes.Value);
        Assert.Null(written.Capability.Value.Selected);

        var bad = packet with { Payload = Encoding.UTF8.GetBytes("{") };
        RecoverySender.ObserveDirectWrite(observer, 1, DirectTelemetryStage.HelloOffer, bad);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(1, observer.InvalidObservationCount);
        Assert.Equal(1, observer.DroppedCount);
    }

    [Theory]
    [InlineData("""{"version":3}""", DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing)]
    [InlineData("""{"version":3,"intervalMs":null,"maxBatchBytes":"unknown"}""",
        DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.String)]
    [InlineData("""{"version":3,"intervalMs":2000,"maxBatchBytes":4096}""",
        DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Number)]
    public async Task UnsupportedAcceptancePreservesEndpointSpecificFields(string capability,
        DirectTelemetryFieldState intervalState, DirectTelemetryJsonKind bytesKind)
    {
        using var fixture = new Fixture();
        var observer = new DirectTelemetryObserver();
        var options = new ReceiverOptions(false, 2000, null);
        var run = RecoverySender.RunWithLiveDiagnosticBridgeAsync(fixture.Endpoint, new(), null, null,
            _ => { }, 93, fixture.ControlStream, fixture.Limit.Token, null, options,
            directObserver: observer, directConnectionOrdinal: 7);
        await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
        var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1 })),
            ("mediaToken", new string('A', 64)), ("receiverOptions", ReceiverOptionProtocol.WireValue(options)));
        acceptance["sessionTelemetry"] = JsonNode.Parse(capability);
        await fixture.Send(MessageType.SessionAccept, acceptance);
        await fixture.Send(MessageType.Stop, JsonData.Object(("reason", "receiver stop")));
        Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token)).Type);
        await run.WaitAsync(fixture.Limit.Token);
        Assert.True(observer.TryRead(out _));
        Assert.True(observer.TryRead(out _));
        Assert.True(observer.TryRead(out var validated));
        Assert.Equal(DirectTelemetryValidation.Valid, validated.Validation);
        var actual = validated.Capability!.Value;
        Assert.Equal(DirectTelemetryCapabilityOutcome.UnsupportedVersion, actual.Outcome);
        Assert.Equal(3, actual.Version.Value);
        Assert.Equal(intervalState, actual.IntervalMs.State);
        Assert.Equal(bytesKind, actual.MaxBatchBytes.JsonKind);
        if (intervalState == DirectTelemetryFieldState.Value)
        {
            Assert.Equal(2000, actual.IntervalMs.Value);
            Assert.Equal(4096, actual.MaxBatchBytes.Value);
        }
        Assert.Null(actual.Selected);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidAcceptanceTokenOrJsonCannotInventValidatedSuccess(bool malformedJson)
    {
        using var fixture = new Fixture();
        var observer = new DirectTelemetryObserver();
        var options = new ReceiverOptions(false, 2000, null);
        var run = RecoverySender.RunWithLiveDiagnosticBridgeAsync(fixture.Endpoint, new(), null, null,
            _ => { }, 93, fixture.ControlStream, fixture.Limit.Token, null, options,
            directObserver: observer, directConnectionOrdinal: 7);
        await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
        var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1 })),
            ("mediaToken", "invalid"), ("receiverOptions", ReceiverOptionProtocol.WireValue(options)));
        using var encoded = new MemoryStream();
        await Wire.WriteAsync(encoded, Message.Control(MessageType.SessionAccept, 93, acceptance), fixture.Limit.Token);
        var frame = encoded.ToArray();
        if (malformedJson) frame[^1] = (byte)'{';
        await fixture.PeerStream.WriteAsync(frame, fixture.Limit.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(fixture.Limit.Token));
        Assert.True(observer.TryRead(out _));
        if (!malformedJson)
        {
            Assert.True(observer.TryRead(out var read));
            Assert.Equal(DirectTelemetryPhase.ReadCompleted, read.Phase);
            Assert.True(observer.TryRead(out var rejected));
            Assert.Equal(DirectTelemetryPhase.Validated, rejected.Phase);
            Assert.Equal(DirectTelemetryValidation.Invalid, rejected.Validation);
            Assert.Null(rejected.Capability);
        }
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
    }

    [Fact]
    public void InboundProjectionLossAndRetirementRemainExplicit()
    {
        var observer = new DirectTelemetryObserver();
        var packet = Message.Control(MessageType.SessionAccept, 93, JsonData.Object(("sessionTelemetry",
            JsonData.Object(("version", 3), ("intervalMs", 0)))));
        RecoverySender.ObserveDirectValidation(observer, 7, DirectTelemetryStage.SessionAccept, packet, valid: true);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(1, observer.InvalidObservationCount);
        Assert.Equal(1, observer.DroppedCount);
        observer.Retire();
        RecoverySender.ObserveDirectRead(observer, 7, DirectTelemetryStage.SessionAccept);
        Assert.Equal(2, observer.DroppedCount);
        Assert.Equal(1, observer.RejectedAfterRetireCount);
    }

    [Theory]
    [InlineData(false, MessageType.Stop)]
    [InlineData(true, MessageType.Stop)]
    [InlineData(true, MessageType.SessionEnd)]
    public async Task CorrelatedStatusIsDeliveredBeforeOrAfterMediaCancellation(bool cancelMedia, MessageType terminal)
    {
        using var fixture = new Fixture();
        var bridge = fixture.Bridge();
        var request = bridge.Fetch(Cursor).Request!;
        if (cancelMedia) fixture.Media.Cancel();
        var reader = fixture.ReadControls();

        await fixture.Send(MessageType.Status, Frame(bridge, "stale"));
        await fixture.Send(MessageType.Status, Frame(bridge, request.RequestId));
        await fixture.Send(terminal, JsonData.Object(("reason", "finished")));
        await reader.WaitAsync(fixture.Limit.Token);
        await fixture.Worker.WaitAsync(fixture.Limit.Token);

        var result = bridge.Fetch(Cursor);
        Assert.Equal(LiveRecordFetchState.Response, result.State);
        Assert.Equal("BUSY", result.Response!.ErrorCode);
        Assert.True(fixture.Media.IsCancellationRequested);
        Assert.Equal(terminal == MessageType.Stop, fixture.Field<bool>("remoteStop"));
    }

    [Fact]
    public async Task ReaderProcessesPingAndStopWhileBridgeIsBusy()
    {
        using var fixture = new Fixture();
        var bridge = fixture.Bridge();
        var request = bridge.Fetch(Cursor).Request!;
        var bridgeGate = typeof(SenderLiveDiagnosticBridge).GetField("gate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bridge)!;
        using var release = new ManualResetEventSlim();
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (bridgeGate)
            {
                acquired.TrySetResult();
                release.Wait(fixture.Limit.Token);
            }
        });
        try
        {
            await acquired.Task.WaitAsync(fixture.Limit.Token);
            var reader = fixture.ReadControls();
            await fixture.Send(MessageType.Status, Frame(bridge, request.RequestId));
            for (var i = 0; i < 20; i++)
                await fixture.Send(MessageType.Status, Frame(bridge, "stale"));
            await fixture.Send(MessageType.Ping, JsonData.Object(("nonce", 42)));
            await fixture.Send(MessageType.Stop, JsonData.Object(("reason", "receiver stop")));

            var pong = await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
            Assert.Equal(MessageType.Pong, pong.Type);
            await reader.WaitAsync(fixture.Limit.Token);
            Assert.True(fixture.Media.IsCancellationRequested);
        }
        finally
        {
            release.Set();
            await holder.WaitAsync(fixture.Limit.Token);
        }
        await fixture.Worker.WaitAsync(fixture.Limit.Token);
        Assert.Equal(LiveRecordFetchState.Response, bridge.Fetch(Cursor).State);
    }

    [Fact]
    public async Task WrongControlSessionStillFailsWithoutDispatch()
    {
        using var fixture = new Fixture();
        var bridge = fixture.Bridge();
        var request = bridge.Fetch(Cursor).Request!;
        var reader = fixture.ReadControls();
        await fixture.Send(MessageType.Status, Frame(bridge, request.RequestId), session: 94);

        await Assert.ThrowsAsync<ProtocolException>(() => reader.WaitAsync(fixture.Limit.Token));
        await fixture.Worker.WaitAsync(fixture.Limit.Token);
        Assert.Equal(LiveRecordFetchState.Pending, bridge.Fetch(Cursor).State);
        Assert.False(fixture.Media.IsCancellationRequested);
    }

    [Fact]
    public async Task UninjectedBridgeLeavesOrdinaryStatusAndStopHandlingUnchanged()
    {
        using var fixture = new Fixture();
        var reader = fixture.ReadControls();
        await fixture.Send(MessageType.Status, JsonData.Object(("state", "unrelated"), ("message", "ok")));
        await fixture.Send(MessageType.Status, JsonData.Object(("state", "session-live-diagnostic"),
            ("message", "metadata")));
        await fixture.Send(MessageType.Stop, JsonData.Object(("reason", "receiver stop")));
        await reader.WaitAsync(fixture.Limit.Token);
        Assert.Null(fixture.Field<Task?>("liveDiagnosticWorker"));
        Assert.True(fixture.Media.IsCancellationRequested);
        Assert.True(fixture.Field<bool>("remoteStop"));
    }

    [Fact]
    public async Task InjectedBridgeIsInactiveWithoutAcceptance()
    {
        using var fixture = new Fixture();
        var bridge = fixture.Bridge(negotiated: false);
        var request = bridge.Fetch(Cursor).Request!;
        var reader = fixture.ReadControls();
        await fixture.Send(MessageType.Status, Frame(bridge, request.RequestId));
        await fixture.Send(MessageType.Stop, JsonData.Object(("reason", "receiver stop")));
        await reader.WaitAsync(fixture.Limit.Token);
        Assert.Null(fixture.Field<Task?>("liveDiagnosticWorker"));
        Assert.Equal(LiveRecordFetchState.Pending, bridge.Fetch(Cursor).State);
    }

    private static JsonObject TelemetryOnly() => JsonData.Object(("sessionTelemetry", SessionTelemetryV2.Capability()));
    private static JsonObject Hello()
    {
        var hello = TelemetryOnly();
        hello["liveDiagnostics"] = 1;
        return hello;
    }
    private static System.Text.Json.JsonElement Json(JsonObject value) => StrictJson.Parse(JsonData.Bytes(value));

    private static JsonObject Frame(SenderLiveDiagnosticBridge bridge, string requestId) =>
        JsonData.Object(("state", "session-live-diagnostic"), ("message", "metadata"),
            ("run", bridge.Run), ("requestId", requestId),
            ("result", JsonData.Object(("status", "error"), ("code", "BUSY"))));

    private sealed class Fixture : IDisposable
    {
        private readonly Type type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly TcpClient client = new();
        private readonly TcpClient peer;
        private readonly object sender;
        public readonly CancellationTokenSource Limit = new(TimeSpan.FromSeconds(5));

        public Fixture()
        {
            listener.Start();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            peer = listener.AcceptTcpClient();
            sender = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
                [new CaptureSettings(), null, null, (Action<string>)(_ => { }), 93L, client.GetStream(), null, null]);
        }

        public NetworkStream PeerStream => peer.GetStream();
        public NetworkStream ControlStream => client.GetStream();
        public ReceiverEndpoint Endpoint =>
            new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false);
        public NetworkStream FailingControlStream() => new FailedWriteStream(client.Client);
        public CancellationTokenSource Media => Field<CancellationTokenSource>("media");
        public Task Worker => Field<Task>("liveDiagnosticWorker");
        public T Field<T>(string name) =>
            (T)type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        private void Set(string name, object value) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sender, value);
        public void SetRetireDiagnostics(Action callback) => Set("retireDiagnostics", callback);
        public SenderLiveDiagnosticBridge Bridge(bool negotiated = true)
        {
            var bridge = new SenderLiveDiagnosticBridge(93, true, LiveRecordStartCoverage.Prearmed, () => 0);
            Set("liveDiagnosticBridge", bridge);
            Set("liveDiagnosticsNegotiated", negotiated);
            return bridge;
        }
        public RecoverySender.VerifiedLiveDiagnosticsHello? Verify(JsonObject offered, JsonObject echoed) =>
            RecoverySender.VerifiedLiveDiagnosticsHello.Verify(Json(offered), Json(echoed), 93, ControlStream,
                LiveRecordStartCoverage.Late, () => 0);
        public Task ReadControls() =>
            (Task)type.GetMethod("ReadControlsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null)!;
        public Task Send(MessageType type, JsonObject payload, long session = 93) =>
            Wire.WriteAsync(PeerStream, Message.Control(type, session, payload), Limit.Token).AsTask();

        public void Dispose()
        {
            peer.Dispose();
            client.Dispose();
            listener.Stop();
            Limit.Dispose();
            Field<CancellationTokenSource>("media").Dispose();
            Field<CancellationTokenSource>("transport").Dispose();
            Field<CancellationTokenSource>("laneWrites").Dispose();
            Field<SemaphoreSlim>("videoWake").Dispose();
            Field<SemaphoreSlim>("audioWake").Dispose();
            Field<SemaphoreSlim>("controlGate").Dispose();
        }
    }

    private sealed class FailedWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Task.FromException(new IOException("fixture write failure")));
    }
}
