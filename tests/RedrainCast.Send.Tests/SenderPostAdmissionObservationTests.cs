using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SenderPostAdmissionObservationTests
{
    [Theory]
    [InlineData("{}", DirectTelemetryFieldState.Absent, null)]
    [InlineData("""{"finalSeq":null,"cleanupSucceeded":false}""", DirectTelemetryFieldState.Null, false)]
    [InlineData("""{"finalSeq":"1","cleanupSucceeded":true}""", DirectTelemetryFieldState.Value, true)]
    [InlineData("""{"finalSkipReason":"WRITE_SKIPPED"}""", DirectTelemetryFieldState.Absent, null)]
    public async Task RealRecoveryReaderReportsAdmittedFinalAndExactTerminalPresence(
        string fields, DirectTelemetryFieldState sequenceState, bool? cleanup)
    {
        using var fixture = new Fixture();
        await using var telemetry = new TelemetryLifetime();
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        var run = fixture.Run(telemetry.Value, observer, observation);
        await fixture.Accept(telemetry: true);
        await fixture.Send(Status(1, final: true));
        var terminal = JsonNode.Parse(fields)!.AsObject();
        terminal["reason"] = "fixture";
        await fixture.Send(Message.Control(MessageType.Stop, 93, terminal));
        Assert.Equal(MessageType.SessionEnd, (await fixture.Read()).Type);
        await run.WaitAsync(fixture.Limit.Token);

        var admitted = Drain(observer).Where(item => item.Phase == DirectTelemetryPhase.Consumed).ToArray();
        Assert.Equal(2, admitted.Length);
        var status = admitted[0];
        Assert.Equal(DirectTelemetryStage.Status, status.Stage);
        Assert.Equal(DirectTelemetryDirection.Inbound, status.Direction);
        Assert.Equal(DirectTelemetryProvenance.ReceivedValidated, status.Provenance);
        Assert.Equal(7, status.ConnectionOrdinal);
        Assert.Equal(status.ConnectionOrdinal, observation.ConnectionOrdinal);
        Assert.Equal(1, status.Status!.Value.Sequence);
        Assert.True(status.Status.Value.Final);
        var end = admitted[1];
        Assert.Equal(DirectTelemetryControlType.Stop, end.ControlType);
        Assert.Equal(sequenceState, end.Terminal!.Value.FinalSequence.State);
        Assert.Equal(cleanup, end.Terminal.Value.CleanupSucceeded.Value);
        Assert.Equal(cleanup.HasValue ? DirectTelemetryFieldState.Value : DirectTelemetryFieldState.Absent,
            end.Terminal.Value.CleanupSucceeded.State);
        if (sequenceState == DirectTelemetryFieldState.Value)
            Assert.Equal(1L, end.Terminal.Value.FinalSequence.Value);
        if (fields.Contains("WRITE_SKIPPED", StringComparison.Ordinal))
            Assert.Equal(TelemetryFinalSkipReason.WriteSkipped, end.Terminal.Value.FinalSkipReason.Value);
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.ProducerCompleted);
        Assert.False(observation.Failed);
        Assert.Equal(0, observer.DroppedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealRecoveryReaderDoesNotObserveFilteredOrRejectedControls(bool negotiated)
    {
        using var fixture = new Fixture();
        await using var telemetry = new TelemetryLifetime();
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        var run = fixture.Run(telemetry.Value, observer, observation);
        await fixture.Accept(negotiated);
        await fixture.Send(Message.Control(MessageType.Status, 93,
            JsonData.Object(("state", "session-live-diagnostic"), ("message", "metadata"))));
        await fixture.Send(Message.Control(MessageType.Error, 93,
            JsonData.Object(("code", "INTERNAL"), ("message", "fixture"), ("fatal", false))));
        await fixture.Send(Status(1));
        if (negotiated)
        {
            await fixture.Send(Status(1));
            Assert.Equal(MessageType.Error, (await fixture.Read()).Type);
        }
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(fixture.Limit.Token));
        var admitted = Drain(observer).Where(item => item.Phase == DirectTelemetryPhase.Consumed).ToArray();
        if (negotiated)
            Assert.Equal(1L, Assert.Single(admitted).Status!.Value.Sequence);
        else
            Assert.Empty(admitted);
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.Failed);
        Assert.False(observation.ProducerCompleted);
    }

    [Fact]
    public async Task FatalTerminalIsObservedBeforeReaderThrows()
    {
        using var fixture = new Fixture();
        await using var telemetry = new TelemetryLifetime();
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        var run = fixture.Run(telemetry.Value, observer, observation);
        await fixture.Accept(telemetry: true);
        await fixture.Send(Message.Control(MessageType.Error, 93,
            JsonData.Object(("code", "INTERNAL"), ("message", "fixture"), ("fatal", true),
                ("finalSeq", (JsonNode?)null), ("cleanupSucceeded", false))));
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(fixture.Limit.Token));
        var admitted = Assert.Single(Drain(observer), item => item.Phase == DirectTelemetryPhase.Consumed);
        Assert.Equal(DirectTelemetryControlType.Error, admitted.ControlType);
        Assert.Equal(DirectTelemetryFieldState.Null, admitted.Terminal!.Value.FinalSequence.State);
        Assert.Equal(false, admitted.Terminal.Value.CleanupSucceeded.Value);
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.Failed);
    }

    [Fact]
    public async Task UnnegotiatedTerminalIsFilteredWithoutAnAdmissionObservation()
    {
        using var fixture = new Fixture();
        await using var telemetry = new TelemetryLifetime();
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        var run = fixture.Run(telemetry.Value, observer, observation);
        await fixture.Accept(telemetry: false);
        await fixture.Send(Message.Control(MessageType.Stop, 93,
            JsonData.Object(("reason", "fixture"), ("cleanupSucceeded", false))));
        Assert.Equal(MessageType.SessionEnd, (await fixture.Read()).Type);
        await run.WaitAsync(fixture.Limit.Token);
        Assert.DoesNotContain(Drain(observer), item => item.Phase == DirectTelemetryPhase.Consumed);
        Assert.True(observation.ProducerCompleted);
    }

    [Fact]
    public async Task FinalStatusAndSessionEndRemainObservableAfterLocalStop()
    {
        using var fixture = new Fixture();
        await using var telemetry = new TelemetryLifetime();
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        using var stop = new CancellationTokenSource();
        var run = fixture.Run(telemetry.Value, observer, observation, stop.Token);
        await fixture.Accept(telemetry: true);
        await fixture.Send(Message.Control(MessageType.Ping, 93, JsonData.Object(("nonce", 1))));
        Assert.Equal(MessageType.Pong, (await fixture.Read()).Type);
        stop.Cancel();
        Assert.Equal(MessageType.Stop, (await fixture.Read()).Type);
        await fixture.Send(Status(1, final: true));
        await fixture.Send(Message.Control(MessageType.SessionEnd, 93,
            JsonData.Object(("reason", "fixture"), ("finalSeq", (JsonNode?)null), ("cleanupSucceeded", false))));
        await run.WaitAsync(fixture.Limit.Token);
        var admitted = Drain(observer).Where(item => item.Phase == DirectTelemetryPhase.Consumed).ToArray();
        Assert.Equal(2, admitted.Length);
        Assert.True(admitted[0].Status!.Value.Final);
        Assert.Equal(DirectTelemetryControlType.SessionEnd, admitted[1].ControlType);
        var terminal = admitted[1].Terminal!.Value;
        Assert.Equal(DirectTelemetryFieldState.Null, terminal.FinalSequence.State);
        Assert.Equal(false, terminal.CleanupSucceeded.Value);
        Assert.True(observation.ProducerCompleted);
    }

    [Fact]
    public async Task ExceptionalTeardownStillJoinsActualReaderProducer()
    {
        using var fixture = new Fixture();
        await using var telemetry = new TelemetryLifetime();
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        using var stop = new CancellationTokenSource();
        var run = fixture.Run(telemetry.Value, observer, observation, stop.Token,
            state => { if (state == "Stopping") throw new InvalidOperationException("fixture teardown"); });
        await fixture.Accept(telemetry: true);
        await fixture.Send(Message.Control(MessageType.Ping, 93, JsonData.Object(("nonce", 1))));
        Assert.Equal(MessageType.Pong, (await fixture.Read()).Type);
        stop.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(fixture.Limit.Token));
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.ReaderSettlement.IsCompleted);
        Assert.True(observation.Failed);
        Assert.False(observation.ProducerCompleted);
        Assert.DoesNotContain(Drain(observer), item => item.Phase == DirectTelemetryPhase.Consumed);
        var before = observer.DroppedCount;
        observation.ObserveAccepted(Status(1), 7);
        Assert.Equal(before + 1, observer.DroppedCount);
        Assert.True(observation.Failed);
        Assert.False(observation.ProducerCompleted);
    }

    [Fact]
    public async Task UnjoinedProducerTimesOutAndLateContinuationCannotPublishSuccess()
    {
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = observation.RunReaderAsync(async () =>
        {
            await release.Task;
            observation.ObserveAccepted(Status(1), 7);
        }, 7);
        try
        {
            await observation.SealAfterReaderAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(observation.ReaderCompleted);
            Assert.False(observation.ReaderSettlement.IsCompleted);
            Assert.True(observation.Failed);
            Assert.False(observation.ProducerCompleted);
        }
        finally { release.TrySetResult(); await reader; }
        await observation.ReaderSettlement;
        Assert.True(observation.ReaderCompleted);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(1, observer.DroppedCount);
        Assert.Equal(1, observer.InvalidObservationCount);
        Assert.False(observation.ProducerCompleted);
    }

    [Fact]
    public async Task CancellationPreservesActualReaderOutcomeAndLatchesIncomplete()
    {
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = observation.RunReaderAsync(() => pending.Task.WaitAsync(cancellation.Token), 7);
        Assert.Same(reader, observation.ReaderSettlement);
        Assert.False(observation.ReaderCompleted);
        Assert.False(observation.ProducerCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader);
        await observation.SealAfterReaderAsync();
        Assert.True(observation.ReaderSettlement.IsCanceled);
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.Failed);
        Assert.False(observation.ProducerCompleted);
        Assert.False(observer.TryRead(out _));
    }

    [Fact]
    public async Task WrongConnectionAttemptCannotBeClearedByLaterSuccessfulObservation()
    {
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        await observation.RunReaderAsync(() =>
        {
            observation.ObserveAccepted(Status(1), 8);
            observation.ObserveAccepted(Status(2), 7);
            return Task.CompletedTask;
        }, 7);
        await observation.SealAfterReaderAsync();
        Assert.Equal(2L, Assert.Single(Drain(observer)).Status!.Value.Sequence);
        Assert.Equal(1, observer.InvalidObservationCount);
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.Failed);
        Assert.False(observation.ProducerCompleted);
    }

    [Fact]
    public async Task BoundedSinkLossMakesTheExplicitProducerFenceIncomplete()
    {
        var observer = new DirectTelemetryObserver();
        var observation = new SenderPostAdmissionObservation(observer);
        await observation.RunReaderAsync(() =>
        {
            for (var sequence = 1; sequence <= DirectTelemetryObserver.Capacity + 1; sequence++)
                observation.ObserveAccepted(Status(sequence), 7);
            return Task.CompletedTask;
        }, 7);
        await observation.SealAfterReaderAsync();
        Assert.True(observation.ReaderCompleted);
        Assert.True(observation.Failed);
        Assert.False(observation.ProducerCompleted);
        Assert.Equal(1, observer.DroppedCount);
        Assert.Equal(DirectTelemetryObserver.Capacity, Drain(observer).Count);
    }

    [Fact]
    public async Task PublicSenderHandoffSharesExplicitRuntimeFence()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-admission-");
        try
        {
            await using var reports = new TelemetryReportWorker(new(directory.FullName));
            var observer = new DirectTelemetryObserver();
            var sender = new SenderSession(reports)
            {
                ControlObserver = observer,
                IntakeObservation = new SenderPostAdmissionObservation(observer)
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var run = sender.RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false),
                new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
                null, _ => { }, timeout.Token, new WaitingAudio());
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = peer.GetStream();
            await Wire.ReadAsync(stream, timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0,
                JsonData.Object(("role", "receiver"), ("name", "fixture"),
                    ("versions", JsonData.Value(new[] { Wire.Version })),
                    ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
                    ("audioOnlyVersion", 1), ("sessionTelemetry", SessionTelemetryV2.Capability()),
                    ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue))), timeout.Token);
            var request = await Wire.ReadAsync(stream, timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
                JsonData.Object(("tracks", JsonData.Value(new[] { 2 })), ("mediaToken", new string('A', 64)),
                    ("sessionTelemetry", SessionTelemetryV2.Capability()),
                    ("receiverOptions", JsonNode.Parse(request.Json().GetProperty("receiverOptions").GetRawText())))),
                timeout.Token);
            await Wire.WriteAsync(stream, Status(1, final: true) with { Session = request.Session }, timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session,
                JsonData.Object(("reason", "fixture"), ("finalSeq", "1"), ("cleanupSucceeded", false))), timeout.Token);
            Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            await run.WaitAsync(timeout.Token);
            Assert.True(sender.IntakeObservation!.ReaderCompleted);
            Assert.True(sender.IntakeObservation.ReaderSettlement.IsCompletedSuccessfully);
            Assert.True(sender.IntakeObservation.ProducerCompleted);
            Assert.Equal(2, Drain(observer).Count(item => item.Phase == DirectTelemetryPhase.Consumed));
            Assert.Equal(0, observer.DroppedCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Message Status(long sequence, bool final = false) => new(MessageType.Status, 93, 0, 0, -1, 0,
        SessionTelemetryV2.Serialize(new(sequence, sequence, final, [], [], null, null, 0, 0, 0, 0),
            TelemetryEndpoint.Receiver, true));

    private static List<DirectTelemetryObservation> Drain(DirectTelemetryObserver observer)
    {
        var result = new List<DirectTelemetryObservation>();
        while (observer.TryRead(out var item)) result.Add(item);
        return result;
    }

    private sealed class TelemetryLifetime : IAsyncDisposable
    {
        public SenderLocalTelemetry Value { get; } = new(new ReceiverTelemetryIntake(93, false), new());
        public TelemetryLifetime() => Value.SelectReceiverTelemetry();
        public ValueTask DisposeAsync() => new(Value.FinishAsync(null));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly TcpClient client = new();
        private readonly TcpClient peer;
        internal readonly CancellationTokenSource Limit = new(TimeSpan.FromSeconds(8));
        internal Fixture()
        {
            listener.Start();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            peer = listener.AcceptTcpClient();
        }
        internal Task Run(SenderLocalTelemetry telemetry, DirectTelemetryObserver observer,
            SenderPostAdmissionObservation observation, CancellationToken stop = default, Action<string>? state = null) =>
            RecoverySender.RunWithIntakeObservationAsync(
                new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false),
                new(), null, null, state ?? (_ => { }), 93, client.GetStream(), stop, null,
                new ReceiverOptions(false, 2000, null), telemetry,
                directObserver: observer, directConnectionOrdinal: 7, intakeObservation: observation);
        internal async Task Accept(bool telemetry)
        {
            var request = await Read();
            var fields = JsonData.Object(("tracks", JsonData.Value(new[] { 1 })),
                ("mediaToken", new string('A', 64)),
                ("receiverOptions", JsonNode.Parse(request.Json().GetProperty("receiverOptions").GetRawText())));
            if (telemetry) fields["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Send(Message.Control(MessageType.SessionAccept, 93, fields));
        }
        internal Task Send(Message packet) => Wire.WriteAsync(peer.GetStream(), packet, Limit.Token).AsTask();
        internal ValueTask<Message> Read() => Wire.ReadAsync(peer.GetStream(), Limit.Token);
        public void Dispose()
        {
            peer.Dispose(); client.Dispose(); listener.Stop(); Limit.Dispose();
        }
    }

    private sealed class WaitingAudio : IAudioSource
    {
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            yield break;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
