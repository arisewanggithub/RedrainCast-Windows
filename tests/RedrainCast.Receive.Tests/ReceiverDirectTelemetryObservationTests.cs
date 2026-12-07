using System.Globalization;
using System.Net;
using System.Net.Sockets;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverDirectTelemetryObservationTests
{
    private static System.Text.Json.Nodes.JsonObject Hello()
    {
        var hello = JsonData.Object(("role", "sender"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Direct observer test"), ("streamRecovery", true),
            ("streamRecoveryVersion", StreamRecovery.Version), ("audioRecoveryCommitRevision", 2),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        hello["sessionTelemetry"] = SessionTelemetryV2.Capability();
        return hello;
    }

    private static async Task<Packet> ExchangeHello(TcpClient client, ReceiverServer server,
        System.Text.Json.Nodes.JsonObject hello, CancellationToken token)
    {
        await client.ConnectAsync(IPAddress.Loopback, server.Port, token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0, hello), token);
        return await Wire.ReadAsync(client.GetStream(), token);
    }

    private static List<DirectTelemetryObservation> Drain(DirectTelemetryObserver observer)
    {
        var result = new List<DirectTelemetryObservation>();
        while (observer.TryRead(out var value)) result.Add(value);
        Assert.Equal(0, observer.DroppedCount);
        Assert.Equal(0, observer.InvalidObservationCount);
        Assert.False(observer.CountSaturated);
        return result;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DirectHandshakeDistinguishesReadValidationAdmissionAndSuccessfulWrites(bool enabled, bool offered)
    {
        var observer = new DirectTelemetryObserver();
        await using var server = new ReceiverServer("Direct test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback, enableSessionTelemetry: enabled, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hello = Hello();
        if (!offered) hello.Remove("sessionTelemetry");
        var ack = await ExchangeHello(client, server, hello, deadline.Token);
        Assert.Equal(PacketType.Hello, ack.Type);
        Assert.Equal(enabled && offered, SessionTelemetryV2.Negotiated(ack.Object()));
        await Wire.WriteAsync(client.GetStream(),
            Packet.Control(PacketType.SessionRequest, 7, RequestTests.Settings(false)), deadline.Token);
        Assert.Equal(PacketType.SessionAccept,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Stop, 7, new { reason = "test" }),
            deadline.Token);
        Assert.Equal(PacketType.SessionEnd,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        client.Dispose();
        await server.DisposeAsync();
        await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);

        var events = Drain(observer);
        Assert.Equal(new[]
        {
            (DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.ReadCompleted),
            (DirectTelemetryStage.HelloOffer, DirectTelemetryPhase.Validated),
            (DirectTelemetryStage.HelloAck, DirectTelemetryPhase.WriteCompleted),
            (DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.ReadCompleted),
            (DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Validated),
            (DirectTelemetryStage.SessionRequest, DirectTelemetryPhase.Consumed),
            (DirectTelemetryStage.SessionAccept, DirectTelemetryPhase.WriteCompleted)
        }, events.Select(value => (value.Stage, value.Phase)).ToArray());
        Assert.Single(events.Select(value => value.ConnectionOrdinal).Distinct());
        Assert.All(events, value =>
        {
            Assert.Equal(TelemetryEndpoint.Receiver, value.LocalEndpoint);
            Assert.True(value.ConnectionOrdinal > 0);
            Assert.True(value.LocalAtNs >= 0);
        });
        Assert.All(events.Where(value => value.Phase == DirectTelemetryPhase.ReadCompleted), value =>
        {
            Assert.Null(value.Capability);
            Assert.Equal(DirectTelemetryValidation.Uninspected, value.Validation);
            Assert.Equal(DirectTelemetryProvenance.UninspectedWire, value.Provenance);
        });
        Assert.Equal(offered ? DirectTelemetryCapabilityOutcome.Supported : DirectTelemetryCapabilityOutcome.Absent,
            events[1].Capability!.Value.Outcome);
        Assert.Equal(enabled && offered ? DirectTelemetryCapabilityOutcome.Supported : DirectTelemetryCapabilityOutcome.Absent,
            events[2].Capability!.Value.Outcome);
        Assert.Null(events[1].Capability!.Value.Selected);
        Assert.False(events[5].Capability!.Value.Selected);
        Assert.Equal(DirectTelemetryCapabilityOutcome.Absent, events[6].Capability!.Value.Outcome);
        Assert.False(observer.RetiredAndDrained);
        Assert.False(server.HandshakeObservationFailed);
    }

    [Fact]
    public async Task UnsupportedVersionLeavesUnvalidatedFieldsUnobserved()
    {
        var observer = new DirectTelemetryObserver();
        await using var server = new ReceiverServer("Direct test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hello = Hello();
        hello["sessionTelemetry"] = JsonData.Object(("version", 3), ("intervalMs", "not inspected"),
            ("maxBatchBytes", null));
        Assert.Equal(PacketType.Hello, (await ExchangeHello(client, server, hello, deadline.Token)).Type);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Stop, 0, new { reason = "test" }),
            deadline.Token);
        Assert.Equal(PacketType.SessionEnd,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        client.Dispose();
        await server.DisposeAsync();
        await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);
        var capability = Assert.Single(Drain(observer), value =>
            value.Stage == DirectTelemetryStage.HelloOffer && value.Phase == DirectTelemetryPhase.Validated).Capability!.Value;
        Assert.Equal(DirectTelemetryCapabilityOutcome.UnsupportedVersion, capability.Outcome);
        Assert.Equal(3, capability.Version.Value);
        Assert.Equal(default(DirectTelemetryField<int>), capability.IntervalMs);
        Assert.Equal(default(DirectTelemetryField<int>), capability.MaxBatchBytes);
    }

    [Fact]
    public async Task InvalidCapabilityEmitsIssueOnlyAndActualSetupReject()
    {
        var observer = new DirectTelemetryObserver();
        await using var server = new ReceiverServer("Direct test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hello = Hello();
        hello["sessionTelemetry"] = null;
        Assert.Equal(PacketType.Reject, (await ExchangeHello(client, server, hello, deadline.Token)).Type);
        client.Dispose();
        await server.DisposeAsync();
        await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);
        var events = Drain(observer);
        var invalid = Assert.Single(events, value => value.Validation == DirectTelemetryValidation.Invalid);
        Assert.Null(invalid.Capability);
        Assert.NotEqual(DirectTelemetryIssue.None, invalid.Issue);
        Assert.DoesNotContain(events, value => value.Stage == DirectTelemetryStage.HelloAck);
        Assert.Contains(events, value => value.Stage == DirectTelemetryStage.Terminal &&
            value.ControlType == DirectTelemetryControlType.Reject && value.Phase == DirectTelemetryPhase.WriteCompleted);
    }

    [Fact]
    public async Task FactoryRejectionIsNotSessionAdmissionOrAcceptWrite()
    {
        var observer = new DirectTelemetryObserver();
        await using var server = new ReceiverServer("Direct test", new Factory(reject: true), _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal(PacketType.Hello, (await ExchangeHello(client, server, Hello(), deadline.Token)).Type);
        await Wire.WriteAsync(client.GetStream(),
            Packet.Control(PacketType.SessionRequest, 7, RequestTests.Settings(false)), deadline.Token);
        Assert.Equal(PacketType.Reject,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        client.Dispose();
        await server.DisposeAsync();
        await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);
        var events = Drain(observer);
        Assert.Contains(events, value => value.Stage == DirectTelemetryStage.SessionRequest &&
            value.Phase == DirectTelemetryPhase.Validated);
        Assert.DoesNotContain(events, value => value.Phase == DirectTelemetryPhase.Consumed ||
            value.Stage == DirectTelemetryStage.SessionAccept);
        Assert.Contains(events, value => value.ControlType == DirectTelemetryControlType.Reject);
    }

    [Fact]
    public async Task HandshakeFenceRequiresSealedListenerAndOutstandingProducerCompletion()
    {
        var observer = new DirectTelemetryObserver();
        var factory = new Factory(hold: true);
        await using var server = new ReceiverServer("Direct test", factory, _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(PacketType.Hello, (await ExchangeHello(client, server, Hello(), deadline.Token)).Type);
            await Wire.WriteAsync(client.GetStream(),
                Packet.Control(PacketType.SessionRequest, 7, RequestTests.Settings(false)), deadline.Token);
            await factory.Opened.Task.WaitAsync(deadline.Token);
            Assert.False(server.HandshakeObservationCompletion.IsCompleted);
            Assert.False(server.ControlWriteObservationCompletion.IsCompleted);
            var shutdown = server.DisposeAsync().AsTask();
            Assert.False(server.HandshakeObservationCompletion.IsCompleted);
            Assert.False(server.ControlWriteObservationCompletion.IsCompleted);
            factory.Release.TrySetResult();
            client.Dispose();
            await shutdown.WaitAsync(deadline.Token);
            await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);
            await server.ControlWriteObservationCompletion.WaitAsync(deadline.Token);
            Drain(observer);
        }
        finally { factory.Release.TrySetResult(); }
    }

    [Fact]
    public async Task MediaHelloCannotBecomeControlHandshakeEvidence()
    {
        var observer = new DirectTelemetryObserver();
        await using var server = new ReceiverServer("Direct test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 7,
            new { role = "media", channel = "video", token = "unknown", incarnation = 1 }), deadline.Token);
        Assert.Equal(PacketType.Reject,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        client.Dispose();
        await server.DisposeAsync();
        await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);
        Assert.Empty(Drain(observer));
    }

    [Fact]
    public void ProjectionExceptionIsCountedAndLatchedWithoutValidEvidence()
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var result = projection.Project<int>(() => throw new InvalidOperationException("Test projection failure."));
        Assert.Null(result);
        Assert.True(projection.Failed);
        Assert.Equal(1, observer.InvalidObservationCount);
        Assert.Equal(1, observer.DroppedCount);
        Assert.False(observer.TryRead(out _));

        projection.Record(() => throw new InvalidOperationException("Test event failure."));
        Assert.True(projection.Failed);
        Assert.Equal(2, observer.InvalidObservationCount);
        Assert.Equal(2, observer.DroppedCount);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(1, projection.Project(() => 1));
        Assert.True(projection.Failed);
    }

    [Fact]
    public async Task RetiredObserverCannotBreakCastingAndLatchesIncompleteEvidence()
    {
        var observer = new DirectTelemetryObserver();
        observer.Retire();
        await using var server = new ReceiverServer("Direct test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal(PacketType.Hello, (await ExchangeHello(client, server, Hello(), deadline.Token)).Type);
        await Wire.WriteAsync(client.GetStream(),
            Packet.Control(PacketType.SessionRequest, 7, RequestTests.Settings(false)), deadline.Token);
        Assert.Equal(PacketType.SessionAccept,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Stop, 7, new { reason = "test" }),
            deadline.Token);
        Assert.Equal(PacketType.SessionEnd,
            (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        client.Dispose();
        await server.DisposeAsync();
        await server.HandshakeObservationCompletion.WaitAsync(deadline.Token);
        Assert.True(server.HandshakeObservationFailed);
        Assert.True(observer.DroppedCount > 0);
        Assert.Equal(observer.DroppedCount, observer.RejectedAfterRetireCount);
        Assert.False(observer.TryRead(out _));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static byte[] TelemetryPayload(bool final = false) => SessionTelemetryV2.Serialize(
        new(7, 100, final, [], [], null, null, 2, 3, 4, 5), TelemetryEndpoint.Receiver, true);

    private static Packet StatusPacket(byte[] payload) => new(PacketType.Status, 7, 0, 0, -1, 0, payload);

    private static Packet TerminalPacket(PacketType type, TelemetryTerminal reference)
    {
        var body = JsonData.Object(("reason", "test"),
            ("finalSeq", reference.FinalSequence?.ToString(CultureInfo.InvariantCulture)),
            ("cleanupSucceeded", reference.CleanupSucceeded));
        if (type == PacketType.Error) body["fatal"] = true;
        return Packet.Control(type, 7, body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatusIsObservedOnlyAfterActualWriteWithExactNumericSnapshot(bool final)
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        var pending = Signal();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writing = projection.WriteTelemetryAsync(StatusPacket(TelemetryPayload(final)),
            () => pending.Task, operations, 1);
        var joined = operations.SealAndJoinAsync();
        Assert.False(joined.IsCompleted);
        Assert.False(observer.TryRead(out _));
        pending.TrySetResult();
        await writing.WaitAsync(deadline.Token);
        await joined.WaitAsync(deadline.Token);
        var item = Assert.Single(Drain(observer));
        Assert.Equal(DirectTelemetryStage.Status, item.Stage);
        Assert.Equal(DirectTelemetryControlType.Status, item.ControlType);
        Assert.Equal(DirectTelemetryPhase.WriteCompleted, item.Phase);
        Assert.Equal(DirectTelemetryProvenance.LocalGeneratedValidated, item.Provenance);
        Assert.Equal(new DirectTelemetryStatusSnapshot(2, 7, 100, final, 2, 3, 4, 5, 0, 0, false, false),
            item.Status);
        Assert.Null(item.Capability);
        Assert.Null(item.Terminal);
        Assert.False(projection.Failed);
        Assert.False(operations.Failed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TerminalProjectionPreservesAbsentNullAndValueWithoutLosingCleanupFalse(int sequenceForm)
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        var body = JsonData.Object(("reason", "test"), ("cleanupSucceeded", false));
        if (sequenceForm == 1)
        {
            body["finalSeq"] = null;
            body["finalSkipReason"] = "UNAVAILABLE";
        }
        if (sequenceForm == 2) body["finalSeq"] = "7";
        await projection.WriteTelemetryAsync(Packet.Control(PacketType.SessionEnd, 7, body),
            () => Task.CompletedTask, operations, 1);
        await operations.SealAndJoinAsync();
        var item = Assert.Single(Drain(observer));
        var terminal = item.Terminal!.Value;
        DirectTelemetryField<long> expectedSequence = sequenceForm switch
        {
            0 => new(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null),
            1 => new(DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null),
            _ => new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, 7)
        };
        Assert.Equal(expectedSequence, terminal.FinalSequence);
        Assert.Equal(new DirectTelemetryField<bool>(DirectTelemetryFieldState.Value,
            DirectTelemetryJsonKind.Boolean, false), terminal.CleanupSucceeded);
        DirectTelemetryField<TelemetryFinalSkipReason> expectedSkip = sequenceForm == 1
            ? new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, TelemetryFinalSkipReason.Unavailable)
            : new(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null);
        Assert.Equal(expectedSkip, terminal.FinalSkipReason);
        Assert.Equal(DirectTelemetryControlType.SessionEnd, item.ControlType);
        Assert.Null(item.Status);
        Assert.False(projection.Failed);
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("conflict")]
    [InlineData("cleanup")]
    [InlineData("reject")]
    [InlineData("nonfatal")]
    public async Task InvalidTerminalProjectionCountsFailureButStillPerformsOriginalWrite(string invalid)
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        var body = JsonData.Object(("finalSeq", "7"), ("cleanupSucceeded", true), ("fatal", true));
        if (invalid == "sequence") body["finalSeq"] = 7;
        if (invalid == "conflict") body["finalSkipReason"] = "UNAVAILABLE";
        if (invalid == "cleanup") body["cleanupSucceeded"] = null;
        if (invalid == "nonfatal") body["fatal"] = false;
        var packet = Packet.Control(invalid == "reject" ? PacketType.Reject : PacketType.Error, 7, body);
        var writes = 0;
        await projection.WriteTelemetryAsync(packet, () =>
        {
            writes++;
            return Task.CompletedTask;
        }, operations, 1);
        await operations.SealAndJoinAsync();
        Assert.Equal(1, writes);
        Assert.True(projection.Failed);
        Assert.False(operations.Failed);
        Assert.Equal(1, observer.InvalidObservationCount);
        Assert.Equal(1, observer.DroppedCount);
        Assert.False(observer.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeriodicWrapperCancellationCannotJoinOutstandingActualWrite(bool lateFailure)
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        var entered = Signal();
        var pending = Signal();
        Task? actual = null;
        using var lifetime = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var writer = new ReceiverTelemetryWriter((payload, _) =>
            actual = projection.WriteTelemetryAsync(StatusPacket(payload), () =>
            {
                entered.TrySetResult();
                return pending.Task;
            }, operations, 1), _ => operations.Fail(), () => { }, () => { }, lifetime.Token);
        try
        {
            Assert.True(writer.Offer(TelemetryPayload()));
            await entered.Task.WaitAsync(deadline.Token);
            lifetime.Cancel();
            await writer.Quiesce().WaitAsync(deadline.Token);
            var joined = operations.SealAfterAsync(writer.Quiesce());
            Assert.False(joined.IsCompleted);
            Assert.False(observer.TryRead(out _));
            Assert.True(operations.Failed);
            Assert.Equal(0, observer.InvalidObservationCount);
            if (lateFailure) pending.TrySetException(new IOException("Test late write failure."));
            else pending.TrySetResult();
            var actualWrite = Assert.IsAssignableFrom<Task>(actual);
            if (lateFailure) await Assert.ThrowsAsync<IOException>(() => actualWrite);
            else await actualWrite.WaitAsync(deadline.Token);
            await joined.WaitAsync(deadline.Token);
            Assert.Equal(lateFailure ? 0 : 1, Drain(observer).Count);
            Assert.True(operations.Failed);
        }
        finally
        {
            pending.TrySetResult();
            lifetime.Cancel();
            await writer.Quiesce().WaitAsync(deadline.Token);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TransactionCancellationCannotJoinLateFinalOrTerminalWrite(bool terminalHeld, bool lateFailure)
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var failures = new ReceiverDirectTelemetryOperations();
        var operations = new ReceiverDirectTelemetryOperations(failures.Fail);
        var roots = new ReceiverDirectTelemetryOperations(failures.Fail);
        var entered = Signal();
        var pending = Signal();
        Task? held = null;
        var terminalInvoked = false;
        using var teardown = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task Write(Packet packet, bool hold)
        {
            var task = projection.WriteTelemetryAsync(packet, () =>
            {
                if (!hold) return Task.CompletedTask;
                entered.TrySetResult();
                return pending.Task;
            }, operations, 1);
            if (hold) held = task;
            return task;
        }
        using var writer = new ReceiverTelemetryWriter((payload, _) => Write(StatusPacket(payload), !terminalHeld),
            _ => operations.Fail(), () => { }, () => { }, CancellationToken.None);
        try
        {
            var transaction = roots.Track(() => writer.WriteTerminalAsync(
                new(TelemetryPayload(final: true), 7, true, null), (reference, _) =>
                {
                    terminalInvoked = true;
                    return Write(TerminalPacket(PacketType.SessionEnd, reference), terminalHeld);
                }, teardown.Token));
            await entered.Task.WaitAsync(deadline.Token);
            teardown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction);
            var joined = operations.SealAfterAsync(roots.SealAndJoinAsync(), writer.Quiesce());
            Assert.False(joined.IsCompleted);
            Assert.True(failures.Failed);
            Assert.Equal(terminalHeld, terminalInvoked);
            if (lateFailure) pending.TrySetException(new IOException("Test late actual write failure."));
            else pending.TrySetResult();
            var actualWrite = Assert.IsAssignableFrom<Task>(held);
            if (lateFailure) await Assert.ThrowsAsync<IOException>(() => actualWrite);
            else await actualWrite.WaitAsync(deadline.Token);
            await joined.WaitAsync(deadline.Token);
            var items = Drain(observer);
            Assert.Equal((terminalHeld ? 1 : 0) + (lateFailure ? 0 : 1), items.Count);
            if (!terminalHeld) Assert.DoesNotContain(items, item => item.Terminal is not null);
            Assert.True(failures.Failed);
        }
        finally { pending.TrySetResult(); }
    }

    [Fact]
    public async Task SealingWaitsForScheduledRootBeforeItRegistersActualWrite()
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        var roots = new ReceiverDirectTelemetryOperations();
        var enter = Signal();
        var writing = Signal();
        var pending = Signal();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var root = roots.Track(async () =>
        {
            await enter.Task;
            await projection.WriteTelemetryAsync(StatusPacket(TelemetryPayload()), () =>
            {
                writing.TrySetResult();
                return pending.Task;
            }, operations, 1);
        });
        var joined = operations.SealAfterAsync(roots.SealAndJoinAsync());
        try
        {
            Assert.False(joined.IsCompleted);
            enter.TrySetResult();
            await writing.Task.WaitAsync(deadline.Token);
            Assert.False(joined.IsCompleted);
            pending.TrySetResult();
            await root.WaitAsync(deadline.Token);
            await joined.WaitAsync(deadline.Token);
            Assert.Single(Drain(observer));
            Assert.False(operations.Failed);
        }
        finally
        {
            enter.TrySetResult();
            pending.TrySetResult();
        }
    }

    [Fact]
    public async Task AbandonedPeriodicWorkerCannotRegisterAnObservationAfterSealing()
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        Func<Task>? scheduled = null;
        using var writer = new ReceiverTelemetryWriter((payload, _) =>
            projection.WriteTelemetryAsync(StatusPacket(payload), () => Task.CompletedTask, operations, 1),
            _ => operations.Fail(), () => { }, () => { }, CancellationToken.None,
            schedule: action => scheduled = action);
        Assert.True(writer.Offer(TelemetryPayload()));
        var abandoned = Assert.IsType<Func<Task>>(scheduled);
        await writer.WaitAsync(CancellationToken.None);
        try
        {
            await operations.SealAfterAsync(writer.Quiesce());
            await abandoned();
            Assert.Empty(Drain(observer));
            Assert.False(operations.Failed);
        }
        finally { writer.Release(); }
    }

    [Fact]
    public async Task JoinIncludesObserverCallbackWorkAfterUnderlyingWriteHasSettled()
    {
        var operations = new ReceiverDirectTelemetryOperations();
        var actual = Signal();
        var callbackEntered = Signal();
        var callbackFinished = Signal();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var observing = operations.Track(async () =>
        {
            await actual.Task;
            callbackEntered.TrySetResult();
            await callbackFinished.Task;
        });
        var joined = operations.SealAndJoinAsync();
        try
        {
            actual.TrySetResult();
            await callbackEntered.Task.WaitAsync(deadline.Token);
            Assert.False(joined.IsCompleted);
            callbackFinished.TrySetResult();
            await observing.WaitAsync(deadline.Token);
            await joined.WaitAsync(deadline.Token);
        }
        finally
        {
            actual.TrySetResult();
            callbackFinished.TrySetResult();
        }
    }

    [Fact]
    public async Task CompletedFailedRootRemainsLatchedWhileAnotherConnectionIsStillOutstanding()
    {
        var server = new ReceiverDirectTelemetryOperations();
        var firstRoots = new ReceiverDirectTelemetryOperations(server.Fail);
        var firstWrites = new ReceiverDirectTelemetryOperations(server.Fail);
        var secondWrites = new ReceiverDirectTelemetryOperations(server.Fail);
        var first = server.Track(() => firstWrites.Completion);
        var second = server.Track(() => secondWrites.Completion);
        await Assert.ThrowsAsync<IOException>(() => firstRoots.Track(() =>
            Task.FromException(new IOException("Test retired root failure."))));
        await firstWrites.SealAfterAsync(firstRoots.SealAndJoinAsync());
        await first;
        var joined = server.SealAndJoinAsync();
        Assert.False(joined.IsCompleted);
        Assert.True(server.Failed);
        await secondWrites.SealAndJoinAsync();
        await second;
        await joined;
        Assert.True(server.Failed);
    }

    [Fact]
    public async Task PostSealObservationAdmissionFailsClosedWithoutPreventingOriginalWrite()
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        await operations.SealAndJoinAsync();
        var writes = 0;
        await projection.WriteTelemetryAsync(StatusPacket(TelemetryPayload()), () =>
        {
            writes++;
            return Task.CompletedTask;
        }, operations, 1);
        Assert.Equal(1, writes);
        Assert.True(operations.Failed);
        Assert.False(observer.TryRead(out _));
    }

    [Fact]
    public async Task RetiredSinkDoesNotChangeTelemetryWriteButInvalidatesEvidence()
    {
        var observer = new DirectTelemetryObserver();
        var projection = new ReceiverDirectTelemetryProjection(observer);
        var operations = new ReceiverDirectTelemetryOperations();
        observer.Retire();
        var writes = 0;
        await projection.WriteTelemetryAsync(StatusPacket(TelemetryPayload()), () =>
        {
            writes++;
            return Task.CompletedTask;
        }, operations, 1);
        await operations.SealAndJoinAsync();
        Assert.Equal(1, writes);
        Assert.True(projection.Failed);
        Assert.Equal(1, observer.DroppedCount);
        Assert.Equal(1, observer.RejectedAfterRetireCount);
        Assert.Equal(0, observer.InvalidObservationCount);
    }

    [Theory]
    [InlineData("peer-stop", true)]
    [InlineData("local-stop", true)]
    [InlineData("crossed-stop", true)]
    [InlineData("fatal", true)]
    [InlineData("peer-stop", false)]
    public async Task ReceiverObservesActualFinalAndTerminalWritesIncludingStopEndReference(string scenario, bool observed)
    {
        var observer = observed ? new DirectTelemetryObserver() : null;
        await using var server = new ReceiverServer("Direct telemetry test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback, directTelemetryObserver: observer);
        server.Start(false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal(PacketType.Hello, (await ExchangeHello(client, server, Hello(), deadline.Token)).Type);
        var stream = client.GetStream();
        var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
        request["sessionTelemetry"] = SessionTelemetryV2.Capability();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 7, request),
            deadline.Token);
        var acceptance = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.SessionAccept, acceptance.Type);
        Assert.True(SessionTelemetryV2.Negotiated(acceptance.Object()));
        var mediaToken = JsonObject.Text(acceptance.Object(), "mediaToken", 64);
        async Task<TcpClient> Attach(string channel)
        {
            var media = new TcpClient();
            await media.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
            await Wire.WriteAsync(media.GetStream(), Packet.Control(PacketType.Hello, 7,
                new { role = "media", channel, token = mediaToken, incarnation = 1 }), deadline.Token);
            Assert.Equal(PacketType.Hello,
                (await Wire.ReadAsync(media.GetStream(), deadline.Token)).Type);
            return media;
        }
        using var video = await Attach("video");
        Task? disconnect = null;
        if (scenario == "peer-stop")
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 7, new { reason = "test" }),
                deadline.Token);
        else if (scenario == "fatal")
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Error, 7,
                new { code = "CAPTURE_FAILED", message = "test", fatal = true }), deadline.Token);
        else disconnect = server.DisconnectAsync("test");
        TelemetryBatch? final = null;
        Packet terminal;
        while (true)
        {
            var packet = await Wire.ReadAsync(stream, deadline.Token);
            if (packet.Type == PacketType.Ping)
            {
                await Wire.WriteAsync(stream, Packet.Control(PacketType.Pong, 7,
                    new { nonce = JsonObject.Number(packet.Object(), "nonce") }), deadline.Token);
                continue;
            }
            if (packet.Type != PacketType.Status) { terminal = packet; break; }
            var batch = SessionTelemetryV2.Parse(packet.Payload, TelemetryEndpoint.Receiver, true);
            if (batch.Final) final = batch;
        }
        Assert.NotNull(final);
        Assert.Equal(scenario switch
        {
            "peer-stop" => PacketType.SessionEnd,
            "fatal" => PacketType.Error,
            _ => PacketType.Stop
        }, terminal.Type);
        Assert.Equal(final.Sequence, TelemetryTerminal.Parse(terminal.Object(), true).FinalSequence);
        if (disconnect is not null)
        {
            await Wire.WriteAsync(stream, Packet.Control(scenario == "crossed-stop" ? PacketType.Stop : PacketType.SessionEnd,
                7, new { reason = "test" }), deadline.Token);
            if (scenario == "crossed-stop")
                Assert.Equal(PacketType.SessionEnd,
                    (await Wire.ReadAsync(stream, deadline.Token)).Type);
            await disconnect.WaitAsync(deadline.Token);
        }
        client.Dispose();
        await server.DisposeAsync();
        await server.ControlWriteObservationCompletion.WaitAsync(deadline.Token);
        Assert.False(server.ControlWriteObservationFailed);
        Assert.False(server.HandshakeObservationFailed);
        if (observer is null) return;
        observer.Retire();
        var items = Drain(observer);
        Assert.True(observer.RetiredAndDrained);
        var finalItem = Assert.Single(items, item => item.Status is { Final: true });
        Assert.Equal(final.Sequence, finalItem.Status!.Value.Sequence);
        var terminals = items.Where(item => item.Terminal is not null).ToArray();
        Assert.Equal(scenario == "crossed-stop" ? 2 : 1, terminals.Length);
        Assert.All(terminals, item =>
        {
            var snapshot = item.Terminal!.Value;
            Assert.Equal(finalItem.ConnectionOrdinal, item.ConnectionOrdinal);
            Assert.Equal(DirectTelemetryPhase.WriteCompleted, item.Phase);
            Assert.Equal(DirectTelemetryProvenance.LocalGeneratedValidated, item.Provenance);
            Assert.Equal(final.Sequence, snapshot.FinalSequence.Value);
            Assert.True(snapshot.CleanupSucceeded.Value);
        });
        Assert.Equal(terminal.Type switch
        {
            PacketType.Stop => DirectTelemetryControlType.Stop,
            PacketType.Error => DirectTelemetryControlType.Error,
            _ => DirectTelemetryControlType.SessionEnd
        }, terminals[0].ControlType);
        if (scenario == "crossed-stop")
        {
            Assert.Equal(DirectTelemetryControlType.SessionEnd, terminals[1].ControlType);
            Assert.Equal(terminals[0].Terminal, terminals[1].Terminal);
        }
    }

    private sealed class Factory(bool reject = false, bool hold = false) : IPlaybackFactory
    {
        public string Description => "Direct observation tests";
        public bool SupportsStreamRecovery => true;
        public ReceiverOptionCapabilities ReceiverOptions => ReceiverOptionCapabilities.Implemented;
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken)
        {
            Opened.TrySetResult();
            if (hold) await Release.Task.WaitAsync(cancellationToken);
            if (reject) throw new ProtocolException("Test factory rejection.", "UNSUPPORTED_CONFIG");
            return new Playback();
        }
    }

    private sealed class Playback : IStreamRecoveryPlayback
    {
        public long? DecodedRecoveryKeyPtsUs => null;
        public long? FirstRecoverySourceAudioPtsUs => null;
        public long? PresentedRecoveryKeyPtsUs => null;
        public long? PresentedRecoverySourceAudioPtsUs => null;
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public void SetAudioRecoveryCutoff(long cutoffPtsUs) { }
        public void SetRecoveryKey(long keyPtsUs) { }
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet media, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
