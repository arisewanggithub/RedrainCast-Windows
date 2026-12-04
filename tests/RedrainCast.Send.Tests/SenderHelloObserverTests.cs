using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SenderHelloObserverTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulHelloWriteReportsActualAbsentOrTypedCapability(bool telemetryEnabled)
    {
        var observer = new DirectTelemetryObserver();
        var payload = await CaptureHello(telemetryEnabled, observer);
        Assert.True(observer.TryRead(out var observation));
        Assert.Equal(DirectTelemetryPhase.WriteCompleted, observation.Phase);
        Assert.Equal(DirectTelemetryStage.HelloOffer, observation.Stage);
        Assert.Equal(DirectTelemetryProvenance.LocalGeneratedValidated, observation.Provenance);
        Assert.Equal(TelemetryEndpoint.Sender, observation.LocalEndpoint);
        Assert.Equal(1, observation.ConnectionOrdinal);
        Assert.True(observation.LocalAtNs >= 0);
        var capability = observation.Capability!.Value;
        Assert.Null(capability.Selected);
        using var wire = System.Text.Json.JsonDocument.Parse(payload);
        Assert.Equal(telemetryEnabled, wire.RootElement.TryGetProperty("sessionTelemetry", out var actual));
        if (telemetryEnabled)
        {
            Assert.Equal(DirectTelemetryCapabilityOutcome.Supported, capability.Outcome);
            Assert.Equal(DirectTelemetryJsonKind.Object, capability.ContainerKind);
            Assert.Equal(DirectTelemetryFieldState.Value, capability.Version.State);
            Assert.Equal(DirectTelemetryJsonKind.Number, capability.Version.JsonKind);
            Assert.Equal(actual.GetProperty("version").GetInt32(), capability.Version.Value);
            Assert.Equal(actual.GetProperty("intervalMs").GetInt32(), capability.IntervalMs.Value);
            Assert.Equal(actual.GetProperty("maxBatchBytes").GetInt32(), capability.MaxBatchBytes.Value);
        }
        else
        {
            Assert.Equal(DirectTelemetryCapabilityOutcome.Absent, capability.Outcome);
            Assert.Equal(DirectTelemetryJsonKind.Missing, capability.ContainerKind);
            Assert.Equal(default, capability.Version);
            Assert.Equal(default, capability.IntervalMs);
            Assert.Equal(default, capability.MaxBatchBytes);
        }
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
        Assert.Equal(0, observer.InvalidObservationCount);
        observer.Retire();
        Assert.True(observer.RetiredAndDrained);
    }

    [Fact]
    public async Task EnabledObserverDoesNotChangeHelloBytes()
    {
        var disabled = await CaptureHello(false, null);
        var enabled = await CaptureHello(false, new DirectTelemetryObserver());
        Assert.Equal(disabled, enabled);
    }

    [Fact]
    public async Task CancelledSetupDoesNotInventSuccessfulHelloWrite()
    {
        var observer = new DirectTelemetryObserver();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await new SenderSession { ControlObserver = observer }.RunAsync(
            new(IPAddress.Loopback, 1, "fixture", false),
            new(EnableVideo: false, EnableAudio: true), null, _ => { }, stop.Token, new UnusedAudio());
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
    }

    [Fact]
    public async Task RecoveryRequestUsesSameObserverAndControlConnectionOrdinal()
    {
        var observer = new DirectTelemetryObserver();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var run = new SenderSession { ControlObserver = observer }.RunAsync(
            new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false),
            new(EnableVideo: false, EnableAudio: true), null, _ => { }, timeout.Token, new UnusedAudio());
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0,
            JsonData.Object(("role", "receiver"), ("name", "fixture"),
                ("versions", JsonData.Value(new[] { Wire.Version })),
                ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 1), ("videoClockVersion", 1),
                ("audioOnlyVersion", 1), ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue))),
            timeout.Token);
        var request = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
            JsonData.Object(("code", "UNSUPPORTED_CONFIG"), ("message", "Fixture rejection."))), timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.True(observer.TryRead(out var hello));
        Assert.True(observer.TryRead(out var ackRead));
        Assert.True(observer.TryRead(out var ackValidated));
        Assert.True(observer.TryRead(out var sentRequest));
        Assert.Equal(DirectTelemetryStage.HelloOffer, hello.Stage);
        Assert.Equal(DirectTelemetryStage.HelloAck, ackRead.Stage);
        Assert.Equal(DirectTelemetryPhase.ReadCompleted, ackRead.Phase);
        Assert.Equal(DirectTelemetryProvenance.UninspectedWire, ackRead.Provenance);
        Assert.Null(ackRead.Capability);
        Assert.Equal(DirectTelemetryStage.HelloAck, ackValidated.Stage);
        Assert.Equal(DirectTelemetryPhase.Validated, ackValidated.Phase);
        Assert.Equal(DirectTelemetryValidation.Valid, ackValidated.Validation);
        Assert.Equal(DirectTelemetryCapabilityOutcome.Absent, ackValidated.Capability!.Value.Outcome);
        Assert.Null(ackValidated.Capability.Value.Selected);
        Assert.Equal(hello.ConnectionOrdinal, ackRead.ConnectionOrdinal);
        Assert.Equal(hello.ConnectionOrdinal, ackValidated.ConnectionOrdinal);
        Assert.Equal(DirectTelemetryStage.SessionRequest, sentRequest.Stage);
        Assert.Equal(hello.ConnectionOrdinal, sentRequest.ConnectionOrdinal);
        Assert.Equal(1, sentRequest.ConnectionOrdinal);
        Assert.Equal(DirectTelemetryPhase.WriteCompleted, sentRequest.Phase);
        Assert.Equal(DirectTelemetryProvenance.LocalGeneratedValidated, sentRequest.Provenance);
        Assert.Equal(DirectTelemetryCapabilityOutcome.Absent, sentRequest.Capability!.Value.Outcome);
        Assert.Equal(false, sentRequest.Capability.Value.Selected);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
        observer.Retire();
        Assert.True(observer.RetiredAndDrained);
    }

    [Theory]
    [InlineData("""{"version":2,"intervalMs":1000,"maxBatchBytes":8192}""", true)]
    [InlineData("""{"version":3,"intervalMs":null,"maxBatchBytes":"unknown"}""", true)]
    [InlineData("null", false)]
    public async Task HelloAcknowledgementProjectsActualCapabilityOnlyAfterValidation(string capability, bool valid)
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-ack-observer-");
        try
        {
            await using var reports = new TelemetryReportWorker(new(directory.FullName));
            var observer = new DirectTelemetryObserver();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var run = new SenderSession(reports) { ControlObserver = observer }.RunAsync(
                new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false),
                new(EnableVideo: false, EnableAudio: true), null, _ => { }, timeout.Token, new UnusedAudio());
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = peer.GetStream();
            await Wire.ReadAsync(stream, timeout.Token);
            var reply = JsonData.Object(("role", "receiver"), ("name", "fixture"),
                ("versions", JsonData.Value(new[] { Wire.Version })),
                ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 1), ("videoClockVersion", 1),
                ("audioOnlyVersion", 1), ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
            reply["sessionTelemetry"] = JsonNode.Parse(capability);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, reply), timeout.Token);
            if (valid)
            {
                var request = await Wire.ReadAsync(stream, timeout.Token);
                await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
                    JsonData.Object(("code", "NOT_READY"), ("message", "fixture"))), timeout.Token);
            }
            await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            Assert.True(observer.TryRead(out _));
            Assert.True(observer.TryRead(out var read));
            Assert.Equal(DirectTelemetryStage.HelloAck, read.Stage);
            Assert.Equal(DirectTelemetryDirection.Inbound, read.Direction);
            Assert.Equal(DirectTelemetryPhase.ReadCompleted, read.Phase);
            Assert.Null(read.Capability);
            Assert.True(observer.TryRead(out var validated));
            Assert.Equal(DirectTelemetryPhase.Validated, validated.Phase);
            Assert.Equal(valid ? DirectTelemetryValidation.Valid : DirectTelemetryValidation.Invalid, validated.Validation);
            if (!valid)
            {
                Assert.Equal(DirectTelemetryIssue.OtherProtocolRejection, validated.Issue);
                Assert.Null(validated.Capability);
            }
            else
            {
                Assert.Equal(DirectTelemetryProvenance.ReceivedValidated, validated.Provenance);
                var actual = validated.Capability!.Value;
                Assert.Equal(DirectTelemetryJsonKind.Object, actual.ContainerKind);
                Assert.Null(actual.Selected);
                if (actual.Version.Value == 3)
                {
                    Assert.Equal(DirectTelemetryCapabilityOutcome.UnsupportedVersion, actual.Outcome);
                    Assert.Equal(DirectTelemetryFieldState.Null, actual.IntervalMs.State);
                    Assert.Equal(DirectTelemetryFieldState.Invalid, actual.MaxBatchBytes.State);
                    Assert.Equal(DirectTelemetryJsonKind.String, actual.MaxBatchBytes.JsonKind);
                }
                else Assert.Equal(DirectTelemetryCapabilityOutcome.Supported, actual.Outcome);
                Assert.True(observer.TryRead(out var request));
                Assert.Equal(DirectTelemetryStage.SessionRequest, request.Stage);
            }
            Assert.False(observer.TryRead(out _));
            Assert.Equal(0, observer.DroppedCount);
            observer.Retire();
            Assert.True(observer.RetiredAndDrained);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task MalformedIncomingHelloDoesNotInventReadCompletion()
    {
        var observer = new DirectTelemetryObserver();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var run = new SenderSession { ControlObserver = observer }.RunAsync(
            new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false),
            new(EnableVideo: false, EnableAudio: true), null, _ => { }, timeout.Token, new UnusedAudio());
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await Wire.ReadAsync(peer.GetStream(), timeout.Token);
        using var encoded = new MemoryStream();
        await Wire.WriteAsync(encoded, Message.Control(MessageType.Hello, 0, new JsonObject()), timeout.Token);
        var frame = encoded.ToArray();
        frame[^1] = (byte)'{';
        await peer.GetStream().WriteAsync(frame, timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.True(observer.TryRead(out var offer));
        Assert.Equal(DirectTelemetryStage.HelloOffer, offer.Stage);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(0, observer.DroppedCount);
    }

    private static async Task<byte[]> CaptureHello(bool telemetryEnabled, DirectTelemetryObserver? observer)
    {
        var directory = telemetryEnabled ? Directory.CreateTempSubdirectory("RedrainCast-hello-observer-") : null;
        TelemetryReportWorker? reports = null;
        try
        {
            if (directory is not null) reports = new(new(directory.FullName));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var run = new SenderSession(reports) { ControlObserver = observer }.RunAsync(
                new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false),
                new(EnableVideo: false, EnableAudio: true), null, _ => { }, timeout.Token, new UnusedAudio());
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var hello = await Wire.ReadAsync(peer.GetStream(), timeout.Token);
            Assert.Equal(MessageType.Hello, hello.Type);
            await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Reject, 0,
                JsonData.Object(("code", "NOT_READY"), ("message", "fixture"))), timeout.Token);
            await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            return hello.Payload;
        }
        finally
        {
            if (reports is not null) await reports.DisposeAsync();
            directory?.Delete(recursive: true);
        }
    }

    private sealed class UnusedAudio : IAudioSource
    {
        public JsonNode Configuration => throw new InvalidOperationException("Audio must not start before acceptance.");
        public void BeginTransmission() => throw new InvalidOperationException("Audio must not start before acceptance.");
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken token) =>
            throw new InvalidOperationException("Audio must not start before acceptance.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
