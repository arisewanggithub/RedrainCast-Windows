using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class LiveTelemetryTests
{
    [Fact]
    public async Task DiagnosticWriteStartsOnlyForAcceptedOwnedCurrentConnection()
    {
        var registry = new LiveTelemetryRegistry(() => 1);
        var token = registry.Enable(true);
        var owner = registry.TryAcquireDiagnosticOwner(token)!;
        var session = registry.Begin(93)!;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = client.GetStream();
            var fields = StrictJson.Parse(JsonData.Bytes(JsonData.Object(
                ("sessionTelemetry", SessionTelemetryV2.Capability()), ("liveDiagnostics", 1))));
            var hello = RecoverySender.VerifiedLiveDiagnosticsHello.Verify(fields, fields, 93, stream,
                LiveRecordStartCoverage.Late, () => 1, client)!;
            Assert.Null(RecoverySender.VerifiedLiveDiagnosticsHello.Verify(fields, fields, 93, stream,
                LiveRecordStartCoverage.Late, () => 1, peer));
            var bridge = hello.Bridge;
            var proof = RecoverySender.AcceptedLiveDiagnostics.Verify(hello, fields, true, true, 93,
                stream, client.Client, bridge)!;
            Assert.NotNull(proof);
            Assert.Null(RecoverySender.AcceptedLiveDiagnostics.Verify(hello, fields, true, true, 93,
                stream, peer.Client, bridge));
            Assert.Null(registry.TryAttachDiagnostic(owner, session, peer.GetStream(), client.Client, bridge, proof));
            var binding = registry.TryAttachDiagnostic(owner, session, stream, client.Client, bridge, proof)!;
            Assert.NotNull(binding);
            var request = bridge.Fetch(new LiveDiagnosticRecordWire.Cursor(0, null, 0)).Request!;
            Assert.Throws<InvalidOperationException>(() => { _ = request.StartWrite(registry, bridge, stream, timeout.Token); });
            Assert.True(registry.TryStartDiagnosticWrite(binding, request, timeout.Token, out var write));
            await write;
            var packet = await Wire.ReadAsync(peer.GetStream(), timeout.Token);
            Assert.Equal(MessageType.Status, packet.Type);
            Assert.Equal(93, packet.Session);
            Assert.Equal(request.RequestId, packet.Json().GetProperty("requestId").GetString());

            registry.RetireDiagnostics(session);
            Assert.False(registry.TryStartDiagnosticWrite(binding, request, timeout.Token, out _));
            Assert.True(session.Current);
            Assert.False(bridge.IsRequestCurrent(request));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void InternalPrearmBindsRealSessionAndOwnerRevocationDiscardsItsSource()
    {
        long now = 100;
        var registry = new LiveTelemetryRegistry(() => now);
        var token = registry.Enable(true);
        var owner = registry.TryAcquireDiagnosticOwner(token)!;
        Assert.NotNull(owner);
        Assert.Null(registry.TryAcquireDiagnosticOwner(token));
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Armed, registry.ArmNextDiagnosticSession(owner, 1));
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Busy, registry.ArmNextDiagnosticSession(owner, 1));

        var session = registry.Begin(93)!;
        var source = Assert.IsType<SenderLiveRecordSource>(session.DiagnosticSource);
        Assert.Empty(source.CopySnapshot().Records);
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Busy, registry.ArmNextDiagnosticSession(owner, 1));
        session.ObserveDiagnosticSessionStarted();
        var started = Assert.Single(source.CopySnapshot().Records);
        Assert.Equal("started", JsonNode.Parse(started)!["data"]!["stage"]!.GetValue<string>());
        registry.ReleaseDiagnosticOwner(owner);
        Assert.True(session.Current);
        Assert.True(source.CopySnapshot().AdmissionClosed);
        Assert.False(source.CopySnapshot().TerminalRecorded);
        Assert.False(source.TryObserveSessionOutcome(SenderLiveRecordSource.Outcome.Ended));
        Assert.Equal(LiveTelemetryRegistry.ArmResult.PermissionRequired, registry.ArmNextDiagnosticSession(owner, 1));
        registry.Revoke(token);
    }

    [Fact]
    public void InternalPrearmExpiresWithoutChangingOrdinaryTelemetrySessions()
    {
        long now = 0;
        var registry = new LiveTelemetryRegistry(() => now);
        var legacy = registry.Enable(false);
        Assert.Null(registry.TryAcquireDiagnosticOwner(legacy));
        registry.Revoke(legacy);
        var token = registry.Enable(true);
        var owner = registry.TryAcquireDiagnosticOwner(token)!;
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.ArmNextDiagnosticSession(owner, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.ArmNextDiagnosticSession(owner, 600_001));
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Armed, registry.ArmNextDiagnosticSession(owner, 1));
        now = 1_000_000;
        var session = registry.Begin(93)!;
        Assert.Null(session.DiagnosticSource);
        Assert.True(session.Current);
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Current, registry.ArmNextDiagnosticSession(owner, 1));
        registry.Retire(session);
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Armed, registry.ArmNextDiagnosticSession(owner, 1));
        registry.Revoke(token);
        Assert.Equal(LiveTelemetryRegistry.ArmResult.PermissionRequired, registry.ArmNextDiagnosticSession(owner, 1));
    }

    [Fact]
    public void ReplacingPrearmedSessionReleasesOwnerArm()
    {
        var registry = new LiveTelemetryRegistry(() => 1);
        var token = registry.Enable(true);
        var owner = registry.TryAcquireDiagnosticOwner(token)!;
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Armed, registry.ArmNextDiagnosticSession(owner, 1));
        var first = registry.Begin(93)!;
        var source = Assert.IsType<SenderLiveRecordSource>(first.DiagnosticSource);
        var replacement = registry.Begin(94)!;
        Assert.True(source.CopySnapshot().AdmissionClosed);
        Assert.False(first.Current);
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Current, registry.ArmNextDiagnosticSession(owner, 1));
        registry.Retire(replacement);
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Armed, registry.ArmNextDiagnosticSession(owner, 1));
        registry.Revoke(token);
    }

    [Fact]
    public void DiagnosticStopRetiresOnlyItsOwnSourceWithoutInventingTail()
    {
        var registry = new LiveTelemetryRegistry(() => 1);
        var token = registry.Enable(true);
        var owner = registry.TryAcquireDiagnosticOwner(token)!;
        Assert.Equal(LiveTelemetryRegistry.ArmResult.Armed, registry.ArmNextDiagnosticSession(owner, 10));
        var old = registry.Begin(93)!;
        old.ObserveDiagnosticSessionStarted();
        var source = Assert.IsType<SenderLiveRecordSource>(old.DiagnosticSource);
        registry.RetireDiagnostics(old);
        Assert.True(old.Current);
        Assert.True(old.DiagnosticsRetired);
        Assert.True(source.CopySnapshot().AdmissionClosed);
        Assert.False(source.CopySnapshot().TerminalRecorded);
        Assert.False(source.TryObserveSessionOutcome(SenderLiveRecordSource.Outcome.Ended));
        var replacement = registry.Begin(94)!;
        registry.RetireDiagnostics(old);
        Assert.False(replacement.DiagnosticsRetired);
        Assert.True(replacement.Current);
        registry.Revoke(token);
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, false)]
    public async Task DiagnosticConsentSnapshotRequiresCurrentExplicitDisclosure(
        bool telemetryAllowed, int revision, bool expected)
    {
        var registry = new LiveTelemetryRegistry();
        var settings = new CaptureSettings(AllowRemoteLiveTelemetry: telemetryAllowed,
            RemoteLiveDisclosureRevision: revision);
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true,
            diagnosticConsentSettings: settings);
        var session = registry.Begin(42)!;
        Assert.Equal(expected, session.DiagnosticRecordsConsentCurrent);
        Assert.Throws<InvalidOperationException>(() => LiveTelemetryListener.StartLoopback(
            new LiveTelemetryRegistry(), false, diagnosticConsentSettings: settings));
    }

    [Fact]
    public async Task DiagnosticConsentIsBoundToListenerAndSessionEpochsWithoutAdvertisingRecords()
    {
        var registry = new LiveTelemetryRegistry();
        var legacy = new CaptureSettings(AllowRemoteLiveTelemetry: true);
        var accepted = legacy.WithRemoteLiveConsent(true, true);
        await using var oldEndpoint = LiveTelemetryListener.StartLoopback(registry, true,
            diagnosticConsentSettings: legacy);
        var old = registry.Begin(42)!;
        Assert.False(old.DiagnosticRecordsConsentCurrent);

        oldEndpoint.Stop();
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true,
            diagnosticConsentSettings: accepted);
        var current = registry.Begin(42)!;
        Assert.False(old.Current);
        Assert.True(current.DiagnosticRecordsConsentCurrent);
        oldEndpoint.Stop();
        registry.Retire(old);
        Assert.True(current.DiagnosticRecordsConsentCurrent);

        var control = new LiveTelemetryControl(registry, "clock", () => 1);
        JsonNode Call(string id, string op) => JsonNode.Parse(control.Handle(
            Encoding.UTF8.GetBytes(JsonData.Object(("v", 2), ("id", id), ("op", op),
                ("args", new JsonObject())).ToJsonString())))!;
        Assert.Null(Call("h", "HELLO")["result"]!["liveRecordProxy"]);
        Assert.Equal("UNKNOWN_OPERATION", Call("a", "LIVE_ARM")["error"]!["code"]!.GetValue<string>());
        Assert.Equal("UNKNOWN_OPERATION", Call("f", "LIVE_RECORD_FETCH")["error"]!["code"]!.GetValue<string>());

        var replacement = registry.Begin(42)!;
        Assert.False(current.DiagnosticRecordsConsentCurrent);
        Assert.True(replacement.DiagnosticRecordsConsentCurrent);
        endpoint.Stop();
        Assert.False(replacement.DiagnosticRecordsConsentCurrent);
        await using var nextEndpoint = LiveTelemetryListener.StartLoopback(registry, true,
            diagnosticConsentSettings: legacy);
        var next = registry.Begin(42)!;
        Assert.False(next.DiagnosticRecordsConsentCurrent);
        registry.Retire(replacement);
        Assert.True(next.Current);
    }

    [Fact]
    public async Task LoopbackWireUsesActualTelemetryAndFencesRetiredSession()
    {
        var registry = new LiveTelemetryRegistry();
        Assert.Throws<InvalidOperationException>(() => LiveTelemetryListener.StartLoopback(registry, false));
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true);
        var session = registry.Begin(42)!;
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(), live: session);
        telemetry.EnableReceiverTelemetry();
        var batch = SessionTelemetryV2.Serialize(new(3, 10, false, [], [], null, null, 0, 0, 0, 0),
            TelemetryEndpoint.Receiver, true);
        Assert.True(telemetry.AcceptReceiver(new(MessageType.Status, 42, 0, 0, -1, 0, batch)));
        await telemetry.FinishAsync(true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        using var stream = socket.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        async Task<JsonNode> Request(string id, string op, JsonObject? args = null)
        {
            var value = JsonData.Object(("v", 2), ("id", id), ("op", op), ("args", args ?? new JsonObject()));
            await stream.WriteAsync(Encoding.UTF8.GetBytes(value.ToJsonString() + "\n"), timeout.Token);
            return JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!;
        }

        var hello = (await Request("h", "HELLO"))["result"]!;
        Assert.Equal("loopback", hello["access"]!.GetValue<string>());
        Assert.Equal(1, hello["liveTelemetry"]!.GetValue<int>());
        Assert.Null(hello["pairedNextCast"]);
        Assert.Null(hello["liveRecordProxy"]);
        var inspection = (await Request("i", "LIVE_INSPECT"))["result"]!;
        Assert.Equal("42", inspection["session"]!.GetValue<string>());
        Assert.Equal("available", inspection["receiver"]!.GetValue<string>());
        Assert.False(inspection["coverage"]!["liveSummaryV1"]!.GetValue<bool>());
        var args = JsonData.Object(("session", "42"), ("role", "receiver"), ("afterSeq", "1"));
        var page = (await Request("f", "LIVE_FETCH", args))["result"]!;
        Assert.Equal("available", page["status"]!.GetValue<string>());
        Assert.Equal("3", page["batch"]!["seq"]!.GetValue<string>());
        Assert.Equal("1", page["sequenceGap"]!.GetValue<string>());
        Assert.Equal("0", page["stagingDropped"]!.GetValue<string>());
        var sender = (await Request("s", "LIVE_FETCH",
            JsonData.Object(("session", "42"), ("role", "sender"), ("afterSeq", "0"))))["result"]!;
        Assert.Equal("available", sender["status"]!.GetValue<string>());
        Assert.Null(sender["sequenceGap"]);
        registry.Retire(session);
        var ended = await Request("e", "LIVE_FETCH", args);
        Assert.Equal("SESSION_ENDED", ended["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReplacementAndRevocationFenceOldOwnerAndCloseClient()
    {
        var registry = new LiveTelemetryRegistry();
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true);
        var old = registry.Begin(1)!;
        var replacement = registry.Begin(2)!;
        registry.Retire(old);
        Assert.False(old.Current);
        Assert.True(replacement.Current);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"v\":2,\"id\":\"h\",\"op\":\"HELLO\",\"args\":{}}\n"), timeout.Token);
        Assert.NotNull(await new LiveDiagnosticLineReader(stream).ReadAsync(timeout.Token));
        Assert.True(endpoint.IsRunning);
        endpoint.Stop();
        Assert.False(endpoint.IsRunning);
        await endpoint.Completion.WaitAsync(timeout.Token);
        Assert.Null(registry.Current);
        Assert.Null(registry.Begin(3));
        var read = -1;
        var error = await Record.ExceptionAsync(async () => read = await stream.ReadAsync(new byte[1], timeout.Token));
        Assert.True(error is IOException or SocketException || error is null && read == 0);
    }

    [Theory]
    [InlineData("retire", false)]
    [InlineData("replace", true)]
    [InlineData("revoke", true)]
    public async Task InvalidationBetweenFinalCheckAndWriteNeverSendsLiveResponse(string action, bool fetch)
    {
        var registry = new LiveTelemetryRegistry();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        var events = new ConcurrentQueue<LiveTelemetryListenerEvent>();
        await using var endpoint = LiveTelemetryListener.StartLoopbackForTest(registry, events.Enqueue, () =>
        {
            if (Interlocked.Increment(ref arrivals) != (fetch ? 2 : 1)) return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        });
        var session = registry.Begin(42)!;
        session.PublishSender(1, 1, SessionTelemetryV2.Serialize(
            new(1, 1, false, [], [], null, null, 0, 0, 0, 0), TelemetryEndpoint.Sender, true));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        using var stream = socket.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        async Task Send(string id, string op, JsonObject? args = null) =>
            await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonData.Object(("v", 2), ("id", id),
                ("op", op), ("args", args ?? new JsonObject())).ToJsonString() + "\n"), timeout.Token);
        await Send("h", "HELLO");
        Assert.NotNull(await reader.ReadAsync(timeout.Token));
        await Send("i", "LIVE_INSPECT");
        if (fetch)
        {
            Assert.NotNull(await reader.ReadAsync(timeout.Token));
            await Send("f", "LIVE_FETCH", JsonData.Object(("session", "42"), ("role", "sender"), ("afterSeq", "0")));
        }
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            if (action == "retire") registry.Retire(session);
            else if (action == "replace") _ = registry.Begin(43);
            else endpoint.Stop();
        }
        finally { release.TrySetResult(); }
        byte[]? received = null;
        var error = await Record.ExceptionAsync(async () => received = await reader.ReadAsync(timeout.Token));
        Assert.True(error is IOException or SocketException || error is null && received is null);
        Assert.Empty(events);
    }

    [Fact]
    public async Task MalformedInputReportsOnlySanitizedEventAndEofIsNormal()
    {
        var registry = new LiveTelemetryRegistry();
        var reported = new TaskCompletionSource<LiveTelemetryListenerEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<LiveTelemetryListenerEvent>();
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true, value =>
        {
            events.Enqueue(value);
            reported.TrySetResult(value);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
            await socket.GetStream().WriteAsync("{\"private-window-title\"\n"u8.ToArray(), timeout.Token);
            Assert.Equal(LiveTelemetryListenerEvent.MalformedFrame, await reported.Task.WaitAsync(timeout.Token));
        }
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
            var stream = socket.GetStream();
            socket.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
        }
        endpoint.Stop();
        await endpoint.Completion.WaitAsync(timeout.Token);
        Assert.Equal(new[] { LiveTelemetryListenerEvent.MalformedFrame }, events.ToArray());
    }

    [Theory]
    [InlineData(true, LiveTelemetryListenerEvent.PeerIoFailure)]
    [InlineData(false, LiveTelemetryListenerEvent.ControlFailure)]
    public async Task ListenerReportsSanitizedFailures(bool io, LiveTelemetryListenerEvent expected)
    {
        var registry = new LiveTelemetryRegistry();
        var reported = new TaskCompletionSource<LiveTelemetryListenerEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var endpoint = LiveTelemetryListener.StartLoopbackForTest(registry,
            value => reported.TrySetResult(value),
            () => Task.FromException(io ? new IOException("private peer text") : new InvalidOperationException("private peer text")));
        _ = registry.Begin(42);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        using var stream = socket.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        await stream.WriteAsync("{\"v\":2,\"id\":\"h\",\"op\":\"HELLO\",\"args\":{}}\n"u8.ToArray(), timeout.Token);
        Assert.NotNull(await reader.ReadAsync(timeout.Token));
        await stream.WriteAsync("{\"v\":2,\"id\":\"i\",\"op\":\"LIVE_INSPECT\",\"args\":{}}\n"u8.ToArray(), timeout.Token);
        Assert.Equal(expected, await reported.Task.WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task ControlRejectsMalformedCursorAndDoesNotAdvertiseUnsupportedOperations()
    {
        var registry = new LiveTelemetryRegistry();
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true);
        var session = registry.Begin(7)!;
        var control = new LiveTelemetryControl(registry, "clock", () => 1);
        JsonNode Call(string id, string op, JsonObject args) => JsonNode.Parse(control.Handle(
            Encoding.UTF8.GetBytes(JsonData.Object(("v", 2), ("id", id), ("op", op), ("args", args)).ToJsonString())))!;
        Call("h", "HELLO", new());
        Call("i", "LIVE_INSPECT", new());
        var bad = Call("b", "LIVE_FETCH", JsonData.Object(("session", "7"), ("role", "sender"), ("afterSeq", "01")));
        Assert.Equal("INVALID_ARGUMENT", bad["error"]!["code"]!.GetValue<string>());
        var absent = Call("a", "LIVE_FETCH", JsonData.Object(("session", "7"), ("role", "receiver"), ("afterSeq", "0")));
        Assert.Equal("unsupported", absent["result"]!["status"]!.GetValue<string>());
        var start = Call("x", "START", new());
        Assert.Null(start["op"]);
        Assert.Equal("UNKNOWN_OPERATION", start["error"]!["code"]!.GetValue<string>());
        registry.Retire(session);
    }

    [Fact]
    public async Task ListenerRejectsUnconsentedAndUnverifiedNetworkBindings()
    {
        var registry = new LiveTelemetryRegistry();
        Assert.Throws<InvalidOperationException>(() => LiveTelemetryListener.Start(registry, IPAddress.Any, false));
        Assert.Throws<ArgumentException>(() => LiveTelemetryListener.Start(registry, IPAddress.Any, true));
        Assert.Throws<ArgumentException>(() => LiveTelemetryListener.Start(registry, IPAddress.Loopback, true));
        Assert.Throws<ArgumentException>(() => LiveTelemetryListener.Start(registry, IPAddress.Parse("8.8.8.8"), true));
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true);
        Assert.Throws<InvalidOperationException>(() => LiveTelemetryListener.StartLoopback(registry, true));
    }

    [Fact]
    public async Task SnapshotDefensivelyCopiesAndOldSessionCannotReplaceNewOwner()
    {
        var registry = new LiveTelemetryRegistry();
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true);
        var old = registry.Begin(10)!;
        var data = new byte[] { 1, 2 };
        old.PublishSender(1, 10, data);
        data[0] = 9;
        Assert.Equal(1, old.Latest(false, 0)!.CopyPayload()[0]);
        var copy = old.Latest(false, 0)!.CopyPayload();
        copy[0] = 8;
        Assert.Equal(1, old.Latest(false, 0)!.CopyPayload()[0]);
        var current = registry.Begin(11)!;
        old.PublishSender(2, 20, data);
        registry.Retire(old);
        Assert.Null(old.Latest(false, 0));
        Assert.Same(current, registry.Current);
    }

    [Fact]
    public async Task SenderOwnsSessionOnlyUntilItsActualControlAttemptRetires()
    {
        var registry = new LiveTelemetryRegistry();
        await using var endpoint = LiveTelemetryListener.StartLoopback(registry, true);
        using var remote = new TcpListener(IPAddress.Loopback, 0);
        remote.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var directory = Path.Combine(AppContext.BaseDirectory, "live-telemetry-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var reports = new TelemetryReportWorker(new(directory));
            var cast = new SenderSession(reports, liveTelemetry: registry).RunAsync(
                new(IPAddress.Loopback, ((IPEndPoint)remote.LocalEndpoint).Port, "test", false),
                new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
                null, _ => { }, timeout.Token, new EmptyAudio());
            using var peer = await remote.AcceptTcpClientAsync(timeout.Token);
            var hello = await Wire.ReadAsync(peer.GetStream(), timeout.Token);
            Assert.Equal(MessageType.Hello, hello.Type);
            Assert.NotNull(registry.Current);
            await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Reject, 0,
                new { code = "BUSY", message = "Fixture busy" }), timeout.Token);
            await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(timeout.Token));
            Assert.Null(registry.Current);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class EmptyAudio : IAudioSource
    {
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
