using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Collections.Concurrent;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverControlRetirementTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class Factory : IPlaybackFactory
    {
        public string Description => "Active control retirement";
        public bool SupportsStreamRecovery => true;
        public bool SupportsIndependentVideoClock => true;
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token) =>
            ValueTask.FromResult<IPlayback>(new Playback());
    }

    private sealed class Playback : IStreamRecoveryPlayback
    {
        public long? DecodedRecoveryKeyPtsUs => null;
        public long? FirstRecoverySourceAudioPtsUs => null;
        public void SetAudioRecoveryCutoff(long pts) { }
        public void SetRecoveryKey(long pts) { }
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet media, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ObservedContext(Action afterTurn) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) =>
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try { callback(state); }
                finally
                {
                    SetSynchronizationContext(previous);
                    afterTurn();
                }
            });
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<Action> turns = new();
        private bool resumed;
        public TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (turns)
            {
                if (!resumed)
                {
                    turns.Enqueue(() => callback(state));
                    Posted.TrySetResult();
                    return;
                }
            }
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }
        public void Resume()
        {
            lock (turns)
            {
                resumed = true;
                while (turns.TryDequeue(out var turn))
                    ThreadPool.QueueUserWorkItem(_ => turn());
            }
        }
    }

    [Fact]
    public async Task FailedUnaffiliatedRejectDoesNotPublishCleanupFailure()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Failed reject", new Factory(), notices.Enqueue,
            bindAddress: IPAddress.Loopback, port: 0, directTelemetryObserver: new DirectTelemetryObserver());
        server.Start(false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var transport = await listener.AcceptTcpClientAsync(deadline.Token);
        var type = typeof(ReceiverServer).GetNestedType("Connection", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, server, transport)!;
        using var output = new PausedStream(transport.Client) { Failure = new IOException("peer closed") };
        type.GetField("stream", Private)!.SetValue(connection, output);
        var producers = (ReceiverDirectTelemetryOperations)typeof(ReceiverServer)
            .GetField("controlWriteObservationProducers", Private)!.GetValue(server)!;
        _ = producers.Track(() => (Task)type.GetProperty("ControlWriteObservationCompletion")!.GetValue(connection)!);
        var run = (Task)typeof(ReceiverServer).GetMethod("RunConnectionAsync", Private)!.Invoke(server, [connection])!;
        await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.Ping, 0, new { nonce = 1 }), deadline.Token);
        await output.Entered.Task.WaitAsync(deadline.Token);
        output.Release.TrySetResult();
        await run.WaitAsync(deadline.Token);

        Assert.Contains(notices, notice => notice.State == "Control reply failed" && notice.Detail == "Reject: IOException");
        Assert.DoesNotContain(notices, notice => notice.State == "Cleanup failed");
        var state = notices.Aggregate(new ReceiverUiState { AddressesKnown = true, Addresses = ["127.0.0.1"] },
            (current, notice) => current.Apply(notice));
        Assert.Equal(ReceiverUiPhase.Ready, state.Phase);
        Assert.Null(state.ProblemCode);
        await server.DisposeAsync();
        await server.ControlWriteObservationCompletion.WaitAsync(deadline.Token);
        Assert.True(server.ControlWriteObservationFailed);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task ActiveControlLoopDistinguishesRetiredPongFromStartedWriteFailure(
        bool telemetry, bool failStartedWrite, bool observe)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var notices = new ConcurrentQueue<ReceiverNotice>();
        var observer = observe ? new DirectTelemetryObserver() : null;
        await using var server = new ReceiverServer("Active control retirement", new Factory(), notices.Enqueue,
            enableSessionTelemetry: telemetry, directTelemetryObserver: observer);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var transport = await listener.AcceptTcpClientAsync(deadline.Token);
        var type = typeof(ReceiverServer).GetNestedType("Connection", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, server, transport)!;
        if (typeof(ReceiverServer).GetField("controlWriteObservationProducers", Private)!.GetValue(server)
            is ReceiverDirectTelemetryOperations producers)
            _ = producers.Track(() => (Task)type.GetProperty("ControlWriteObservationCompletion")!.GetValue(connection)!);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        var context = new ObservedContext(() =>
        {
            lock (transport)
            {
                var pendingRead = type.GetField("pendingControlRead", Private)!.GetValue(connection);
                if (pendingRead is not null)
                {
                    reading.TrySetResult();
                    if (queued.Task.IsCompleted) resumed.TrySetResult();
                }
                else if (armed && ((HashSet<Task>)type.GetField("pendingWrites", Private)!.GetValue(connection)!).Count > 0)
                    queued.TrySetResult();
            }
        });
        var previous = SynchronizationContext.Current;
        Task run;
        SynchronizationContext.SetSynchronizationContext(context);
        try { run = (Task)typeof(ReceiverServer).GetMethod("RunConnectionAsync", Private)!.Invoke(server, [connection])!; }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        type.GetProperty("Completion")!.SetValue(connection, run);
        var controlWriter = (ReceiverTelemetryWriter)type.GetField("telemetryWriter", Private)!.GetValue(connection)!;
        using var failingStream = new PausedStream(transport.Client) { Failure = new IOException("real write failure") };
        var held = false;
        try
        {
            var hello = JsonData.Object(("role", "sender"), ("name", "active-stop"), ("versions", JsonData.Value(new[] { 4 })),
                ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
                ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
            if (telemetry) hello["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.Hello, 0, hello), deadline.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(peer.GetStream(), deadline.Token)).Type);
            var request = JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
            if (telemetry) request["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.SessionRequest, 9, request), deadline.Token);
            Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(peer.GetStream(), deadline.Token)).Type);
            await reading.Task.WaitAsync(deadline.Token);
            if (failStartedWrite) type.GetField("stream", Private)!.SetValue(connection, failingStream);
            else
            {
                await controlWriter.WaitLegacyAsync(deadline.Token);
                held = true;
            }
            lock (transport) armed = true;
            await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.Ping, 9, new { nonce = 123 }), deadline.Token);
            await (failStartedWrite ? failingStream.Entered.Task : queued.Task).WaitAsync(deadline.Token);

            var stop = (Task)type.GetMethod("StopAsync")!.Invoke(connection, ["local stop"])!;
            if (failStartedWrite)
            {
                failingStream.Release.TrySetResult();
                await Task.WhenAll(stop, run).WaitAsync(deadline.Token);
                Assert.Equal(1, (int)type.GetField("failing", Private)!.GetValue(connection)!);
                Assert.True((bool)type.GetField("brokenWriter", Private)!.GetValue(connection)!);
                Assert.Contains(notices, notice =>
                    notice.State is "PROTOCOL" or "Failure during stop" && notice.Detail.Contains("real write failure", StringComparison.Ordinal));
                return;
            }
            controlWriter.Release(); held = false;
            Assert.Same(resumed.Task, await Task.WhenAny(resumed.Task, run).WaitAsync(deadline.Token));
            Packet terminal;
            do { terminal = await Wire.ReadAsync(peer.GetStream(), deadline.Token); }
            while (terminal.Type == PacketType.Status);
            Assert.Equal(PacketType.Stop, terminal.Type);
            Assert.False(run.IsCompleted);
            Assert.Equal(0, (int)type.GetField("failing", Private)!.GetValue(connection)!);
            await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.SessionEnd, 9, new { reason = "peer acknowledged" }), deadline.Token);
            await Task.WhenAll(stop, run).WaitAsync(deadline.Token);
            Assert.DoesNotContain(notices, notice => notice.State is "TIMEOUT" or "Failure during stop");
        }
        finally
        {
            if (held) controlWriter.Release();
            failingStream.Release.TrySetResult();
            type.GetMethod("Abort")!.Invoke(connection, null);
            await run.WaitAsync(deadline.Token);
            if (observe)
            {
                await server.DisposeAsync();
                await server.ControlWriteObservationCompletion.WaitAsync(deadline.Token);
                Assert.Equal(failStartedWrite, server.ControlWriteObservationFailed);
            }
        }
    }

    private sealed class PausedStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? Failure { get; init; }
        private int writes;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
                if (Failure is { } failure) throw failure;
            }
            await base.WriteAsync(buffer, token);
        }
    }

    [Theory]
    [InlineData(false, "epoch-linked")]
    [InlineData(true, "epoch-linked")]
    [InlineData(false, "epoch-fence")]
    [InlineData(true, "epoch-fence")]
    [InlineData(false, "external")]
    [InlineData(true, "external")]
    [InlineData(false, "external-retired")]
    [InlineData(true, "external-retired")]
    [InlineData(false, "queued-timeout")]
    [InlineData(true, "queued-timeout")]
    [InlineData(false, "started-epoch")]
    [InlineData(true, "started-epoch")]
    [InlineData(false, "started-failure")]
    [InlineData(true, "started-failure")]
    [InlineData(false, "started-timeout")]
    [InlineData(true, "started-timeout")]
    public async Task ReadyObservationDistinguishesEpochRetirementFromWriteFailure(bool telemetry, string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var observer = new DirectTelemetryObserver();
        await using var server = new ReceiverServer("READY retirement", new Factory(), _ => { },
            directTelemetryObserver: observer);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var transport = await listener.AcceptTcpClientAsync(deadline.Token);
        var type = typeof(ReceiverServer).GetNestedType("Connection", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, server, transport)!;
        type.GetField("telemetryNegotiated", Private)!.SetValue(connection, telemetry);
        var producers = (ReceiverDirectTelemetryOperations)typeof(ReceiverServer)
            .GetField("controlWriteObservationProducers", Private)!.GetValue(server)!;
        _ = producers.Track(() => (Task)type.GetProperty("ControlWriteObservationCompletion")!.GetValue(connection)!);
        var roots = (ReceiverDirectTelemetryOperations)type.GetField("directWriteRoots", Private)!.GetValue(connection)!;
        var controlWriter = (ReceiverTelemetryWriter)type.GetField("telemetryWriter", Private)!.GetValue(connection)!;
        using var queue = new ReceiveQueue();
        await using var recovery = new RecoveryPlayback(new Factory(),
            new("h264", "raw", 60, "auto", HasVideo: false), new Playback(), queue, 1,
            (_, _) => Task.CompletedTask, _ => { }, default);
        recovery.BeginSetup();
        Assert.True(recovery.BeginLane(2, 1));
        var configuration = QueueAndTrackTests.Configuration(2);
        Assert.True(recovery.Admit(configuration, 1));
        await recovery.ConfigureAsync(configuration, deadline.Token);
        recovery.MarkReady(configuration);
        var ready = recovery.CreateReady(configuration);
        Assert.True(recovery.IsCurrentConfiguration(ready));
        using var external = new CancellationTokenSource();
        using var stream = new PausedStream(transport.Client)
        {
            Failure = scenario switch
            {
                "started-failure" => new IOException("actual READY write failure"),
                "started-timeout" => new OperationCanceledException("actual started write timeout"),
                _ => null
            }
        };
        type.GetField("stream", Private)!.SetValue(connection, stream);
        var started = scenario.StartsWith("started-", StringComparison.Ordinal);
        var failure = scenario is "external" or "external-retired" or "started-failure" or "started-timeout";
        var context = new QueuedContext();
        var held = false;
        Task? sending = null;
        try
        {
            if (!started)
            {
                await controlWriter.WaitLegacyAsync(deadline.Token);
                held = true;
            }
            var previous = SynchronizationContext.Current;
            if (scenario is "external-retired" or "epoch-fence")
                SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                sending = (Task)type.GetMethod("SendAsync", Private)!
                    .Invoke(connection, [ready, external.Token, recovery])!;
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            if (started) await stream.Entered.Task.WaitAsync(deadline.Token);
            else Assert.False(sending.IsCompleted);
            var joined = roots.SealAndJoinAsync();
            Assert.False(joined.IsCompleted);

            if (scenario == "epoch-fence")
            {
                controlWriter.Release(); held = false;
                await context.Posted.Task.WaitAsync(deadline.Token);
            }
            if (scenario == "external") external.Cancel();
            else if (scenario != "queued-timeout")
            {
                Assert.True(recovery.RetireLane(2, 1));
                await recovery.TrackRetirementCompletion(2).WaitAsync(deadline.Token);
                Assert.False(recovery.IsCurrentConfiguration(ready));
            }
            if (scenario is "external-retired" or "epoch-fence")
            {
                if (scenario == "external-retired") external.Cancel();
                context.Resume();
            }
            if (scenario is "epoch-linked" or "external" or "queued-timeout")
            {
                // Cancellation must settle the queued root without acquiring the writer.
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(deadline.Token));
                Assert.False(stream.Entered.Task.IsCompleted);
            }
            if (held) { controlWriter.Release(); held = false; }
            stream.Release.TrySetResult();
            var error = await Record.ExceptionAsync(() => sending.WaitAsync(deadline.Token));
            if (scenario == "started-epoch")
            {
                Assert.Null(error);
                Assert.Equal(PacketType.StreamReady, (await Wire.ReadAsync(peer.GetStream(), deadline.Token)).Type);
            }
            else if (scenario == "started-timeout")
                Assert.Equal("TIMEOUT", Assert.IsType<ProtocolException>(error).Code);
            else if (scenario == "started-failure")
                Assert.IsType<IOException>(error);
            else
                Assert.IsAssignableFrom<OperationCanceledException>(error);
            await joined.WaitAsync(deadline.Token);
            Assert.Equal(started && failure, (bool)type.GetField("brokenWriter", Private)!.GetValue(connection)!);
            Assert.Equal(failure, server.ControlWriteObservationFailed);
        }
        finally
        {
            if (held) controlWriter.Release();
            stream.Release.TrySetResult();
            context.Resume();
            if (sending is not null)
                try { await sending.WaitAsync(deadline.Token); } catch { }
            type.GetMethod("Abort")!.Invoke(connection, null);
            type.GetMethod("Dispose")!.Invoke(connection, null);
            await ((Task)type.GetField("resourceDisposal", Private)!.GetValue(connection)!).WaitAsync(deadline.Token);
            await server.DisposeAsync();
            await server.ControlWriteObservationCompletion.WaitAsync(deadline.Token);
        }
        Assert.Equal(failure, server.ControlWriteObservationFailed);
    }

    [Theory]
    [InlineData("independent", false, false, "deadline")]
    [InlineData("independent", false, true, "deadline")]
    [InlineData("independent", true, false, "deadline")]
    [InlineData("independent", true, true, "deadline")]
    [InlineData("android-v2", false, false, "deadline")]
    [InlineData("android-v2", false, true, "deadline")]
    [InlineData("android-v2", true, false, "deadline")]
    [InlineData("android-v2", true, true, "deadline")]
    [InlineData("windows-v1", false, false, "deadline")]
    [InlineData("windows-v1", false, true, "deadline")]
    [InlineData("windows-v1", true, false, "deadline")]
    [InlineData("windows-v1", true, true, "deadline")]
    [InlineData("windows-v1", false, false, "stale")]
    [InlineData("windows-v1", false, true, "stale")]
    [InlineData("windows-v1", false, false, "external")]
    [InlineData("windows-v1", false, true, "session")]
    [InlineData("windows-v1", true, true, "started-failure")]
    [InlineData("windows-v1", true, true, "started-timeout")]
    public async Task QueuedVideoReadyCancellationClassifiesOnlyCurrentPreStartLocalExpiry(
        string profile, bool established, bool telemetry, string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new ReceiverServer("Queued READY", new Factory(), _ => { });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var transport = await listener.AcceptTcpClientAsync(deadline.Token);
        var type = typeof(ReceiverServer).GetNestedType("Connection", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, server, transport)!;
        type.GetField("telemetryNegotiated", Private)!.SetValue(connection, telemetry);
        var controlWriter = (ReceiverTelemetryWriter)type.GetField("telemetryWriter", Private)!.GetValue(connection)!;
        using var queue = new ReceiveQueue();
        long time = 0;
        await using var recovery = new RecoveryPlayback(new Factory(),
            new("h264", "raw", 60, "auto", EstimatedAudioLed: profile != "independent",
                WindowsEstimatedAudioLed: profile == "windows-v1"), new Playback(), queue, 1,
            (_, _) => Task.CompletedTask, _ => { }, default, () => Interlocked.Read(ref time),
            validateVideo: (_, _, _, _, _) => { });
        recovery.BeginSetup();
        Assert.True(recovery.BeginLane(1, 1));
        var configuration = QueueAndTrackTests.Configuration(1);
        Assert.True(recovery.Admit(configuration, 1));
        await recovery.ConfigureAsync(configuration, deadline.Token);
        Assert.True(recovery.TryMarkReady(configuration));
        var ready = recovery.CreateReady(configuration);
        if (established)
        {
            var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", Private)!.GetValue(recovery)!;
            var track = tracks.GetValue(0)!;
            lock (track.GetType().GetField("Gate")!.GetValue(track)!)
            {
                track.GetType().GetField("Established")!.SetValue(track, true);
                ((RecoveryDeadline)track.GetType().GetField("Deadline")!.GetValue(track)!).Begin(0);
            }
        }
        using var localCancellation = new CancellationTokenSource();
        var started = scenario.StartsWith("started-", StringComparison.Ordinal);
        using var stream = new PausedStream(transport.Client)
        {
            Failure = scenario switch
            {
                "started-failure" => new IOException("Actual started READY failure"),
                "started-timeout" => new OperationCanceledException("Actual started READY timeout"),
                _ => null
            }
        };
        type.GetField("stream", Private)!.SetValue(connection, stream);
        var context = new QueuedContext();
        var held = false;
        Task? sending = null;
        Packet? replacement = null;
        try
        {
            if (!started)
            {
                await controlWriter.WaitLegacyAsync(deadline.Token);
                held = true;
            }
            var previous = SynchronizationContext.Current;
            if (scenario == "stale") SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                sending = (Task)type.GetMethod("SendAsync", Private)!
                    .Invoke(connection, [ready, localCancellation.Token, recovery])!;
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            if (started) await stream.Entered.Task.WaitAsync(deadline.Token);
            else Assert.False(sending.IsCompleted);
            if (scenario == "stale")
            {
                Interlocked.Exchange(ref time, 5_000);
                Assert.True(recovery.BeginLane(1, 2));
                localCancellation.Cancel();
                await context.Posted.Task.WaitAsync(deadline.Token);
                var body = JsonSerializer.SerializeToNode(configuration.Object())!.AsObject();
                body["incarnation"] = 2;
                replacement = configuration with { Payload = JsonData.Bytes(body) };
                Assert.True(recovery.Admit(replacement, 2));
                await recovery.ConfigureAsync(replacement, deadline.Token);
                Assert.True(recovery.TryMarkReady(replacement));
            }
            if (scenario != "external") Interlocked.Exchange(ref time, 10_000);
            if (scenario == "session")
                ((CancellationTokenSource)type.GetField("cancellation", Private)!.GetValue(connection)!).Cancel();
            localCancellation.Cancel();
            context.Resume();
            if (started) stream.Release.TrySetResult();
            var error = await Record.ExceptionAsync(() => sending.WaitAsync(deadline.Token));
            if (scenario == "deadline" && established)
                Assert.True(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(Assert.IsType<ProtocolException>(error)));
            else if (scenario == "deadline")
            {
                Assert.IsType<ReceiverServer.ControlWriteRetiredException>(error);
                Assert.False(recovery.IsCurrentConfiguration(configuration));
                await recovery.TrackRetirementCompletion(1).WaitAsync(deadline.Token);
                Assert.True(recovery.BeginLane(1, 2));
            }
            else if (scenario == "started-timeout")
                Assert.Equal("TIMEOUT", Assert.IsType<ProtocolException>(error).Code);
            else if (scenario == "started-failure") Assert.IsType<IOException>(error);
            else
            {
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                Assert.IsNotType<ReceiverServer.ControlWriteRetiredException>(error);
                Assert.True(recovery.IsCurrentConfiguration(replacement ?? configuration));
                Assert.Equal(0, recovery.RetiredLaneIncarnation(1));
            }
            Assert.Equal(started, (bool)type.GetField("brokenWriter", Private)!.GetValue(connection)!);
            Assert.Equal(started, stream.Entered.Task.IsCompleted);
        }
        finally
        {
            if (held) controlWriter.Release();
            stream.Release.TrySetResult();
            context.Resume();
            if (sending is not null)
                try { await sending.WaitAsync(deadline.Token); } catch { }
            type.GetMethod("Abort")!.Invoke(connection, null);
            type.GetMethod("Dispose")!.Invoke(connection, null);
            await ((Task)type.GetField("resourceDisposal", Private)!.GetValue(connection)!).WaitAsync(deadline.Token);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task StopRetiresWatchdogPingAndReadyWithoutDependingOnPlaybackCancellation(
        bool telemetry, bool ready, bool failStartedWrite)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Producer retirement", new Factory(), notices.Enqueue);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var transport = await listener.AcceptTcpClientAsync(deadline.Token);
        var type = typeof(ReceiverServer).GetNestedType("Connection", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, server, transport)!;
        type.GetField("telemetryNegotiated", Private)!.SetValue(connection, telemetry);
        type.GetField("accepted", Private)!.SetValue(connection, true);
        type.GetField("session", Private)!.SetValue(connection, 1L);
        // Model the scheduling gap before native retirement gets to cancel playback.
        type.GetField("nativeRetirement", Private)!.SetValue(connection, Task.CompletedTask);
        var playbackCancellation = (CancellationTokenSource)type.GetField("playbackCancellation", Private)!.GetValue(connection)!;
        var controlWriter = (ReceiverTelemetryWriter)type.GetField("telemetryWriter", Private)!.GetValue(connection)!;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new ObservedContext(() =>
        {
            lock (transport)
                if (((HashSet<Task>)type.GetField("pendingWrites", Private)!.GetValue(connection)!).Count > 0)
                    queued.TrySetResult();
        });
        using var stream = new PausedStream(transport.Client) { Failure = new IOException("real producer write failure") };
        var held = false;
        Task? producer = null;
        try
        {
            if (failStartedWrite) type.GetField("stream", Private)!.SetValue(connection, stream);
            else
            {
                await controlWriter.WaitLegacyAsync(deadline.Token);
                held = true;
            }
            if (ready)
                ((ReceiveQueue)type.GetField("queue", Private)!.GetValue(connection)!).Add(QueueAndTrackTests.Configuration());
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                producer = ready
                    ? (Task)type.GetMethod("PumpAsync", Private)!.Invoke(connection,
                        [new Playback(), new TrackState(new("h264", null, 60, "auto")), 1u])!
                    : (Task)type.GetMethod("WatchdogAsync", Private)!.Invoke(connection, [new Playback()])!;
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            if (ready && !failStartedWrite) queued.TrySetResult();
            await (failStartedWrite ? stream.Entered.Task : queued.Task).WaitAsync(deadline.Token);
            var stop = (Task)type.GetMethod("StopAsync")!.Invoke(connection, ["producer stop"])!;
            if (telemetry) Assert.False(playbackCancellation.IsCancellationRequested);
            if (held) { controlWriter.Release(); held = false; }
            stream.Release.TrySetResult();
            await producer.WaitAsync(deadline.Token);
            if (!failStartedWrite)
            {
                Packet terminal;
                do { terminal = await Wire.ReadAsync(peer.GetStream(), deadline.Token); }
                while (terminal.Type == PacketType.Status);
                Assert.Equal(PacketType.Stop, terminal.Type);
            }
            ((TaskCompletionSource)type.GetField("ended", Private)!.GetValue(connection)!).TrySetResult();
            await stop.WaitAsync(deadline.Token);
            Assert.Equal(failStartedWrite ? 1 : 0, (int)type.GetField("failing", Private)!.GetValue(connection)!);
            if (failStartedWrite)
                Assert.Contains(notices, notice => notice.Detail.Contains("real producer write failure", StringComparison.Ordinal));
            else
                Assert.DoesNotContain(notices, notice => notice.State is "TIMEOUT" or "Failure during stop" or "DECODER_FAILED");
        }
        finally
        {
            if (held) controlWriter.Release();
            stream.Release.TrySetResult();
            type.GetMethod("Abort")!.Invoke(connection, null);
            if (producer is not null) await producer.WaitAsync(deadline.Token);
            type.GetMethod("Dispose")!.Invoke(connection, null);
            await ((Task)type.GetField("resourceDisposal", Private)!.GetValue(connection)!).WaitAsync(deadline.Token);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TerminalRetiresQueuedAndNewOrdinaryWritesWithoutBreakingWriter(bool telemetry, bool fatal)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Control retirement", new UnavailablePlaybackFactory(), _ => { });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var transport = await listener.AcceptTcpClientAsync(deadline.Token);
        var type = typeof(ReceiverServer).GetNestedType("Connection", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(type, server, transport)!;
        type.GetField("telemetryNegotiated", Private)!.SetValue(connection, telemetry);
        using var stream = new PausedStream(transport.Client);
        type.GetField("stream", Private)!.SetValue(connection, stream);
        Task Send(Packet packet) => (Task)type.GetMethod("SendAsync", Private)!
            .Invoke(connection, [packet, CancellationToken.None, null])!;
        try
        {
            var started = Send(Packet.Control(PacketType.Pong, 0, new { nonce = 1 }));
            await stream.Entered.Task.WaitAsync(deadline.Token);
            var ordinary = Packet.Control(PacketType.Pong, 0, new { nonce = 123 });
            var queued = Send(ordinary);
            Assert.False(queued.IsCompleted);
            var terminal = fatal
                ? (Task)type.GetMethod("FailAsync", Private)!.Invoke(connection, [new IOException("operational failure"), null])!
                : (Task)type.GetMethod("StopAsync")!.Invoke(connection, ["local stop"])!;
            var late = Send(ordinary);
            stream.Release.TrySetResult();
            await started.WaitAsync(deadline.Token);
            var queuedError = await Record.ExceptionAsync(() => queued.WaitAsync(deadline.Token));
            var lateError = await Record.ExceptionAsync(() => late.WaitAsync(deadline.Token));
            await terminal.WaitAsync(deadline.Token);
            // STOP before admission has no session to notify; exercise its terminal write explicitly.
            if (!fatal) await Send(Packet.Control(PacketType.Stop, 0, new { reason = "local stop" }));
            var completed = await Wire.ReadAsync(peer.GetStream(), deadline.Token);
            Assert.Equal(PacketType.Pong, completed.Type);
            Assert.Equal(1, JsonObject.Number(completed.Object(), "nonce"));
            var packet = await Wire.ReadAsync(peer.GetStream(), deadline.Token);
            Assert.IsAssignableFrom<OperationCanceledException>(queuedError);
            Assert.IsAssignableFrom<OperationCanceledException>(lateError);
            Assert.Equal(fatal ? PacketType.Reject : PacketType.Stop, packet.Type);
            Assert.False((bool)type.GetField("brokenWriter", Private)!.GetValue(connection)!);
        }
        finally
        {
            stream.Release.TrySetResult();
            type.GetMethod("Abort")!.Invoke(connection, null);
            type.GetMethod("Dispose")!.Invoke(connection, null);
            await ((Task)type.GetField("resourceDisposal", Private)!.GetValue(connection)!).WaitAsync(deadline.Token);
        }
    }
}
