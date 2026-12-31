using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Media;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ListenerTests
{
    [Fact]
    public async Task PreferredPortIsUsedWhenAvailable()
    {
        using var reservation = new TcpListener(IPAddress.IPv6Any, 0);
        reservation.ExclusiveAddressUse = true;
        reservation.Server.DualMode = true;
        reservation.Start();
        var preferredPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer(Wire.Version, "Preferred port",
            new UnavailablePlaybackFactory(), notices.Enqueue, preferDefaultPort: true, preferredPort: preferredPort);

        server.Start(false);

        Assert.Equal(preferredPort, server.Port);
        Assert.DoesNotContain($"Preferred TCP port {preferredPort} unavailable", Assert.Single(notices).Detail);
        using var peer = await ConnectAsync(server);
        using var ipv6 = await ConnectAsync(server, IPAddress.IPv6Loopback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OccupiedPreferredPortFallsBackAndAdvertisesActualPort(bool ipv6)
    {
        using var blocker = new TcpListener(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        if (ipv6) blocker.Server.DualMode = false;
        blocker.ExclusiveAddressUse = true;
        blocker.Start();
        var preferredPort = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer(Wire.Version, "Fallback port", new UnavailablePlaybackFactory(),
            notices.Enqueue, preferDefaultPort: true, preferredPort: preferredPort);

        server.Start(false);

        Assert.InRange(server.Port, 1, 65535);
        Assert.NotEqual(preferredPort, server.Port);
        Assert.Contains($"Preferred TCP port {preferredPort} unavailable", Assert.Single(notices).Detail);
        Assert.Contains("IPv4+IPv6 dual-stack", Assert.Single(notices).Detail);
        using var advertisement = JsonDocument.Parse(server.Advertisement);
        Assert.Equal(server.Port, advertisement.RootElement.GetProperty("port").GetInt32());
        using var peer = await ConnectAsync(server);
        using var ipv6Peer = await ConnectAsync(server, IPAddress.IPv6Loopback);
    }

    [Fact]
    public async Task ExplicitOccupiedPortDoesNotFallBack()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Explicit port", new UnavailablePlaybackFactory(), notices.Enqueue,
            port, IPAddress.Loopback, preferDefaultPort: true);

        Assert.Throws<SocketException>(() => server.Start(false));
        Assert.Throws<InvalidOperationException>(() => server.Port);
        Assert.Empty(notices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DualStackListenerRunsControlAndBothMediaLanes(bool ipv6)
    {
        var factory = new TestFactory { SupportsRecovery = true };
        var video = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnPresent = (packet, _) =>
        {
            (packet.Track == 1 ? video : audio).TrySetResult();
            return ValueTask.CompletedTask;
        };
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Dual-stack session", factory, notices.Enqueue);
        server.Start(false);
        Assert.Contains("[::]:", Assert.Single(notices).Detail);
        Assert.Contains("IPv4+IPv6 dual-stack", Assert.Single(notices).Detail);
        using var peer = await ConnectAsync(server, ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);
        await HelloAsync(peer, recovery: true, telemetry: true);
        await RequestAsync(peer, audio: true, telemetry: true);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        foreach (var track in new[] { 1u, 2u })
        {
            await SendAsync(peer, RecoveryConfiguration(track));
            Assert.Equal(PacketType.StreamReady, (await ReadTerminalAsync(peer, telemetry: true)).Type);
        }
        await SendAsync(peer, RecoveryVideo(0));
        await SendAsync(peer, QueueAndTrackTests.Media(0, track: 2));
        await Task.WhenAll(video.Task, audio.Task).WaitAsync(TimeSpan.FromSeconds(5));
        await SendAsync(peer, Packet.Control(PacketType.Ping, 1, new { nonce = 42 }));
        Assert.Equal(PacketType.Pong, (await ReadTerminalAsync(peer, telemetry: true)).Type);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "dual-stack test" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer, telemetry: true)).Type);
        await server.DisposeAsync();
        using var rebound = new TcpListener(IPAddress.IPv6Any, server.Port);
        rebound.Server.DualMode = true;
        rebound.Start();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public async Task ExplicitBindDoesNotEnableTheOtherAddressFamily(string bindAddress)
    {
        var address = IPAddress.Parse(bindAddress);
        var ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        await using var server = new ReceiverServer("Explicit family", new UnavailablePlaybackFactory(), _ => { },
            bindAddress: address);
        server.Start(false);
        using var opposite = new TcpClient(ipv6 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<SocketException>(async () =>
            await opposite.ConnectAsync(ipv6 ? IPAddress.Loopback : IPAddress.IPv6Loopback, server.Port, timeout.Token));
    }

    [Fact]
    public async Task DualStackListenerPreservesIpv4LiveSummaryTuples()
    {
        var live = new TestLiveSummaryListener();
        await using var server = new ReceiverServer("Mapped IPv4", new TestFactory { SupportsRecovery = true },
            _ => { }, liveSummaryListener: live);
        server.Start(false);
        live.Port = server.Port == 65535 ? 65534 : server.Port + 1;
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer, recovery: true);
        Assert.Equal(IPAddress.Loopback, live.LocalAddress);
        Assert.Equal(LiveSummaryProbeAdmission.HelloCompleted, server.RegisterLiveSummaryProbe(
            (IPEndPoint)peer.Client.LocalEndPoint!, (IPEndPoint)peer.Client.RemoteEndPoint!,
            "0123456789abcdef0123456789abcdef"));
    }

    private sealed class TestLiveSummaryListener : ILiveSummaryReceiverListener
    {
        public int Port { get; set; }
        public IPAddress? LocalAddress { get; private set; }
        public void TryWithReadyBinding(IPAddress localAddress, Action<LiveSummaryReceiverBinding> admission)
        {
            LocalAddress = localAddress;
            admission(new(Port, 1, 1, 1));
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    public async Task StartupReportsActualBindWithoutPromisingCandidateReachability(string bindAddress)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Bind test", new UnavailablePlaybackFactory(), notices.Enqueue,
            bindAddress: IPAddress.Parse(bindAddress));

        server.Start(false);

        var notice = Assert.Single(notices);
        Assert.Equal("Listening", notice.State);
        Assert.Contains($"TCP listener bound to {new IPEndPoint(IPAddress.Parse(bindAddress), server.Port)}.", notice.Detail);
        Assert.Contains("local candidates, not guaranteed reachable", notice.Detail);
        Assert.Null(notice.ListeningEndpoints);
        using var peer = new TcpClient(IPAddress.Parse(bindAddress).AddressFamily);
        var target = bindAddress == "0.0.0.0" ? IPAddress.Loopback : IPAddress.Parse(bindAddress);
        await peer.ConnectAsync(target, server.Port);
    }

    [Fact]
    public async Task ConnectionLimitNotificationDoesNotOwnMediaAdmissionGate()
    {
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        object? admissionGate = null;
        await using var server = new ReceiverServer("Limit test", new UnavailablePlaybackFactory(), notice =>
        {
            if (notice.State == "Connection limit")
                observed.TrySetResult(Monitor.IsEntered(admissionGate!));
        }, 0, IPAddress.Loopback);
        admissionGate = typeof(ReceiverServer).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(server)!;
        server.Start(false);
        var clients = new List<TcpClient>();
        try
        {
            for (var index = 0; index < 33; index++) clients.Add(await ConnectAsync(server));
            Assert.False(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreHelloEofLeavesReceiverReadyAndRejectsOnlyTruncatedFrames(bool truncated)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("EOF test", new TestFactory(), notices.Enqueue,
            0, IPAddress.Loopback);
        server.Start(false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var probe = await ConnectAsync(server))
        {
            var input = probe.GetStream();
            if (truncated) await input.WriteAsync(new byte[] { 0x53 }, deadline.Token);
            probe.Client.Shutdown(SocketShutdown.Send);
            if (truncated)
            {
                var rejection = await Wire.ReadAsync(input, deadline.Token);
                Assert.Equal(PacketType.Reject, rejection.Type);
                Assert.Equal("PROTOCOL", JsonObject.Text(rejection.Object(), "code"));
                Assert.Contains(notices, notice => notice.State == "Connection rejected");
            }
            else
            {
                Assert.Equal(0, await input.ReadAsync(new byte[1], deadline.Token));
                Assert.Contains(notices, notice => notice.State == "Control closed" &&
                    notice.Detail.Contains("before sending HELLO", StringComparison.Ordinal));
            }
        }

        var state = notices.Aggregate(new ReceiverUiState { AddressesKnown = true, Addresses = ["127.0.0.1"] },
            (current, notice) => current.Apply(notice));
        Assert.Equal(ReceiverUiPhase.Ready, state.Phase);
        Assert.Null(state.ProblemCode);
        using var sender = await ConnectAsync(server);
        await HelloAsync(sender);
        await RequestAsync(sender);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(sender)).Type);
        await SendAsync(sender, Packet.Control(PacketType.Stop, 1, new { reason = "done" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(sender)).Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlEofAfterSessionAcceptanceDoesNotPoisonRetirement(bool observe)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        var leaseReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leasesDisposed = 0;
        var observer = observe ? new DirectTelemetryObserver() : null;
        await using var server = new ReceiverServer("EOF test", new TestFactory(), notices.Enqueue,
            0, IPAddress.Loopback, () => new TestLease(() =>
            {
                Interlocked.Increment(ref leasesDisposed);
                leaseReleased.TrySetResult();
            }), directTelemetryObserver: observer);
        server.Start(false);
        var peer = await ConnectAsync(server);
        try
        {
            await HelloAsync(peer, telemetry: true);
            await RequestAsync(peer, telemetry: true);
            Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
            peer.Dispose();

            var retirement = await Task.WhenAny(leaseReleased.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(ReferenceEquals(leaseReleased.Task, retirement),
                string.Join(Environment.NewLine, notices.Select(notice => $"{notice.State}: {notice.Detail}")));

            Assert.Equal(1, Volatile.Read(ref leasesDisposed));
            Assert.False(server.IsBusy);
            Assert.Contains(notices, notice => notice.State == "Listening" &&
                notice.Detail == "Cast resources released; ready for a new sender.");
            Assert.Contains(notices, notice => notice.State == "Control closed");
            Assert.DoesNotContain(notices, notice => notice.State is "Cleanup failed" or "Cleanup pending");
            if (observe)
            {
                await server.DisposeAsync();
                await server.ControlWriteObservationCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(server.ControlWriteObservationFailed);
            }
        }
        finally { peer.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptInMediaReadersKeepBothSocketsOnTheirOwnLaneThroughStop(bool affine)
    {
        var factory = new TestFactory { SupportsRecovery = true };
        factory.Playback.AffineMediaReaders = affine;
        var readers = new ConcurrentDictionary<uint, int>();
        var retired = new ConcurrentDictionary<uint, int>();
        factory.Playback.OnEnterReader = track =>
        {
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            Assert.True(readers.TryAdd(track, Environment.CurrentManagedThreadId));
            return new ReaderLease(() =>
            {
                Assert.Equal(readers[track], Environment.CurrentManagedThreadId);
                retired.AddOrUpdate(track, 1, (_, count) => count + 1);
            });
        };
        factory.Playback.OnReceived = packet =>
        {
            if (affine)
            {
                Assert.False(Thread.CurrentThread.IsThreadPoolThread);
                Assert.Equal(readers[packet.Track], Environment.CurrentManagedThreadId);
            }
        };
        factory.Playback.OnPresent = async (_, _) => await Task.Yield();
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer, recovery: true);
        await RequestAsync(peer, audio: true);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        foreach (var track in new uint[] { 1, 2 })
        {
            await SendAsync(peer, RecoveryConfiguration(track));
            Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
        }
        await SendAsync(peer, RecoveryVideo(100));
        await SendAsync(peer, QueueAndTrackTests.Media(100, track: 2));
        await factory.Playback.TwoPresented.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "affine test" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        await factory.Playback.DisposalObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(affine ? 2 : 0, readers.Count);
        if (affine)
        {
            Assert.NotEqual(readers[1], readers[2]);
            Assert.Equal(1, retired[1]);
            Assert.Equal(1, retired[2]);
        }
    }

    private sealed class ReaderLease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task VideoOnlyProductionReadersAttachOnlyEnabledVideo(int audioPacket)
    {
        if (!OperatingSystem.IsWindows()) return;
        var factory = new TestFactory();
        var messages = new ConcurrentQueue<string>();
        var readers = new ConcurrentDictionary<uint, int>();
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.AffineMediaReaders = true;
        factory.Playback.OnEnterReader = track =>
        {
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            Assert.True(readers.TryAdd(track, Environment.CurrentManagedThreadId));
            return MediaLaneScheduling.EnterReader(track, true, false,
                () => throw new InvalidOperationException("Disabled audio must not register."), messages.Enqueue);
        };
        factory.Playback.OnReceived = packet =>
        {
            Assert.Equal(readers[packet.Track], Environment.CurrentManagedThreadId);
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
        };
        factory.Playback.OnPresent = (_, _) =>
        {
            presented.TrySetResult();
            return ValueTask.CompletedTask;
        };
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await SendAsync(peer, Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Native video-only test",
            streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 2,
            receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue
        }));
        Assert.Equal(PacketType.Hello, (await ReadAsync(peer)).Type);
        var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!;
        request["receiverOptions"] = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 250));
        await SendAsync(peer, Packet.Control(PacketType.SessionRequest, 1, request));
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        Assert.Single(readers);
        Assert.Contains(messages, message => message.Contains("lane=video_read stage=mmcss_registered"));
        Assert.DoesNotContain(messages, message => message.Contains("lane=audio_read"));
        await SendAsync(peer, RecoveryConfiguration(1));
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
        await SendAsync(peer, RecoveryVideo(100));
        await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (audioPacket == 0)
        {
            await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "video-only readers" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        }
        else
        {
            using var disabled = new TcpClient();
            await disabled.ConnectAsync(IPAddress.Loopback, server.Port);
            await Wire.WriteAsync(disabled.GetStream(), Packet.Control(PacketType.Hello, 1,
                new { role = "media", channel = "audio", token = peer.MediaToken, incarnation = 1 }));
            Assert.Equal(PacketType.Reject, (await Wire.ReadAsync(disabled.GetStream())).Type);
            Assert.DoesNotContain(2u, factory.Playback.Configured);
            await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "video-only readers" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        }
        await factory.Playback.DisposalObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await server.DisposeAsync();
        Assert.Contains(messages, message => message.Contains("lane=video_read stage=mmcss_reverted"));
    }

    [Fact]
    public async Task IdleDiagnosticsDoNotInventAnActiveSession()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        Assert.Equal("session=none", server.Diagnostics);
    }

    private static ReceiverServer Server(IPlaybackFactory? factory = null) =>
        new("Test receiver", factory ?? new TestFactory(), _ => { }, 0, IPAddress.Loopback);

    [Fact]
    public async Task SocketReceiveObservationPrecedesQueueTakeWhileDecodeIsBlocked()
    {
        var firstDequeued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new TestFactory();
        factory.Playback.OnReceived = packet =>
        {
            if (packet.PtsUs == 200) secondReceived.TrySetResult();
        };
        factory.Playback.OnPresent = async (packet, token) =>
        {
            if (packet.PtsUs == 100)
            {
                firstDequeued.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        await SendAsync(peer, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
        await SendAsync(peer, QueueAndTrackTests.Media(100));
        await firstDequeued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SendAsync(peer, QueueAndTrackTests.Media(200));
        await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 100, 200 }, factory.Playback.Received);
        Assert.Equal(new long[] { 100 }, factory.Playback.Dequeued);
        release.TrySetResult();
        await factory.Playback.TwoPresented.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 100, 200 }, factory.Playback.Dequeued);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "done" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
    }

    [Fact]
    public async Task QueuedMediaDoesNotBlockThreeTcpStop()
    {
        var presenting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new TestFactory();
        factory.Playback.OnPresent = async (_, token) =>
        {
            presenting.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await using var server = new ReceiverServer("Synthetic test", factory,
            _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        await SendAsync(peer, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
        await SendAsync(peer, QueueAndTrackTests.Media(100));
        await presenting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SendAsync(peer, QueueAndTrackTests.Media(200));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (server.Statistics!.Video.Packets < 2) await Task.Delay(5, timeout.Token);
        Assert.Empty(factory.Playback.Presented);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "test complete" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        while (server.IsBusy) await Task.Delay(5, timeout.Token);
    }

    private sealed class TestClient(AddressFamily family = AddressFamily.InterNetwork) : TcpClient(family)
    {
        public TcpClient Video { get; } = new(family) { NoDelay = true };
        public TcpClient Audio { get; } = new(family) { NoDelay = true };
        public string MediaToken { get; set; } = "";
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Video.Dispose(); Audio.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private static async Task<TestClient> ConnectAsync(ReceiverServer server, IPAddress? address = null)
    {
        address ??= IPAddress.Loopback;
        var client = new TestClient(address.AddressFamily) { NoDelay = true };
        await client.ConnectAsync(address, server.Port);
        return client;
    }

    private static async Task<Packet> ReadAsync(TcpClient client)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var packet = await Wire.ReadAsync(client.GetStream(), cancellation.Token);
        if (packet.Type == PacketType.SessionAccept && client is TestClient peer)
        {
            var endpoint = (IPEndPoint)client.Client.RemoteEndPoint!;
            var token = JsonObject.Text(packet.Object(), "mediaToken", 64);
            peer.MediaToken = token;
            foreach (var (socket, channel) in new[] { (peer.Video, "video"), (peer.Audio, "audio") })
            {
                var track = channel == "video" ? 1 : 2;
                if (!packet.Object().GetProperty("tracks").EnumerateArray().Any(item => item.GetInt32() == track))
                    continue;
                await socket.ConnectAsync(endpoint.Address, endpoint.Port, cancellation.Token);
                await Wire.WriteAsync(socket.GetStream(), Packet.Control(PacketType.Hello, packet.Session,
                    new { role = "media", channel, token, incarnation = 1 }), cancellation.Token);
                Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(socket.GetStream(), cancellation.Token)).Type);
            }
        }
        return packet;
    }

    private static Task SendAsync(TcpClient client, Packet packet)
    {
        if (packet.Type == PacketType.StreamConfig && packet.Track == 1 &&
            packet.Object().TryGetProperty("csd", out var csd) && csd.ValueKind == JsonValueKind.Array &&
            csd.GetArrayLength() == 1 && csd[0].ValueKind == JsonValueKind.String && csd[0].GetString() == "AAAAAQ==")
            packet = RecoveryConfiguration(1, packet.Generation) with { Session = packet.Session };
        if (packet.Type == PacketType.VideoFrame && packet.Payload.All(value => value == 0))
            packet = packet with { Payload = RecoveryVideo(packet.PtsUs).Payload, Flags = packet.Flags | 1 };
        return Wire.WriteAsync(client is TestClient peer && packet.Type is
            (PacketType.StreamConfig or PacketType.VideoFrame or PacketType.AudioPacket)
                ? (packet.Track == 1 ? peer.Video : peer.Audio).GetStream() : client.GetStream(), packet).AsTask();
    }

    private static async Task HelloAsync(TcpClient client, bool recovery = false, bool telemetry = false)
    {
        var hello = JsonData.Object(("role", "sender"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Test sender"), ("sessionCode", "ignored"),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        hello["streamRecovery"] = true;
        hello["streamRecoveryVersion"] = StreamRecovery.Version;
        hello["audioRecoveryCommitRevision"] = 2;
        hello["videoClockVersion"] = 1;
        if (telemetry) hello["sessionTelemetry"] = SessionTelemetryV2.Capability();
        await SendAsync(client, Packet.Control(PacketType.Hello, 0, hello));
        Assert.Equal(PacketType.Hello, (await ReadAsync(client)).Type);
    }

    private static async Task<Packet> ReadTerminalAsync(TcpClient client, bool telemetry = false)
    {
        Packet packet;
        do
        {
            packet = await ReadAsync(client);
            if (packet.Type == PacketType.Status)
            {
                var state = JsonObject.Text(packet.Object(), "state");
                if (telemetry && state == "session-telemetry")
                    _ = SessionTelemetryV2.Parse(packet.Payload, TelemetryEndpoint.Receiver, true);
                else Assert.Contains(state, new[] { StreamRecovery.Key, StreamRecovery.Complete, StreamRecovery.Request });
            }
        }
        while (packet.Type == PacketType.Status);
        return packet;
    }

    private static Packet RecoveryConfiguration(uint track, uint generation = 1)
    {
        if (track == 2)
        {
            var packet = QueueAndTrackTests.Configuration(track, generation);
            if (generation == 1) return packet;
            var json = System.Text.Json.Nodes.JsonNode.Parse(packet.Payload)!.AsObject();
            json["recoveryPtsUs"] = "0";
            return packet with { Payload = JsonSerializer.SerializeToUtf8Bytes(json) };
        }
        using var fixture = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
        var video = fixture.RootElement.GetProperty("generations")[0];
        return Packet.Control(PacketType.StreamConfig, 1, new
        {
            incarnation = 1, codec = "h264", width = video.GetProperty("width").GetInt32(), height = video.GetProperty("height").GetInt32(),
            csd = new[] { video.GetProperty("frames")[0].GetProperty("configuration").GetString() }
        }) with { Track = 1, Generation = generation };
    }

    private static Packet RecoveryVideo(long pts)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
        var data = fixture.RootElement.GetProperty("generations")[0].GetProperty("frames")[0].GetProperty("data").GetString()!;
        return new(PacketType.VideoFrame, 1, 1, 1, pts, 1, Convert.FromBase64String(data));
    }

    private static async Task RequestAsync(TcpClient client, long session = 1, bool audio = false, bool telemetry = false)
    {
        object settings = RequestTests.Settings(audio);
        if (telemetry)
        {
            var telemetrySettings = System.Text.Json.JsonSerializer.SerializeToNode(settings)!.AsObject();
            telemetrySettings["sessionTelemetry"] = SessionTelemetryV2.Capability();
            settings = telemetrySettings;
        }
        await SendAsync(client, Packet.Control(PacketType.SessionRequest, session, settings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(240)]
    public async Task HighFpsAdmissionStopAndReconnectKeepTheExactRequest(int fps)
    {
        var factory = new TestFactory { FreshAfterFirstOpen = true };
        await using var server = Server(factory);
        server.Start(false);
        for (var session = 1; session <= 2; session++)
        {
            using var peer = await ConnectAsync(server);
            await HelloAsync(peer);
            var settings = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!;
            settings["video"]!["maxFps"] = fps;
            await SendAsync(peer, Packet.Control(PacketType.SessionRequest, session, settings));
            Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
            Assert.Equal(fps, factory.Requests.Last().VideoProcessingFramesPerSecond);
            await SendAsync(peer, Packet.Control(PacketType.Stop, session, new { reason = "high FPS test" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (server.IsBusy) await Task.Delay(10, timeout.Token);
            Assert.False(server.IsBusy);
        }
        Assert.Equal(2, factory.Opens);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncappedSupportIsAdvertisedEvenWithoutAnOffer(bool? offer)
    {
        await using var server = Server();
        server.Start(false);
        using var peer = await ConnectAsync(server);
        var hello = new Dictionary<string, object>
        {
            ["role"] = "sender", ["versions"] = new[] { 4 }, ["name"] = "Android uncapped test",
            ["streamRecovery"] = true, ["streamRecoveryVersion"] = StreamRecovery.Version,
            ["audioRecoveryCommitRevision"] = 2, ["videoClockVersion"] = 1
        };
        if (offer is { } value) hello["uncappedFps"] = value;
        await SendAsync(peer, Packet.Control(PacketType.Hello, 0, hello));
        var response = await ReadAsync(peer);
        Assert.Equal(PacketType.Hello, response.Type);
        Assert.True(JsonObject.Boolean(response.Object(), "uncappedFps"));
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("true,\"uncappedFps\":false")]
    public async Task MalformedUncappedOfferIsRejectedBeforeOpeningPlayback(string value)
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        var payload = System.Text.Encoding.UTF8.GetBytes(
            "{\"role\":\"sender\",\"versions\":[4],\"name\":\"Malformed\",\"streamRecovery\":true," +
            "\"streamRecoveryVersion\":2,\"audioRecoveryCommitRevision\":2,\"videoClockVersion\":1,\"uncappedFps\":" + value + "}");
        // Write raw bytes so malformed JSON reaches the receiver rather than the writer's validator.
        var valid = Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Malformed", streamRecovery = true,
            streamRecoveryVersion = 2, audioRecoveryCommitRevision = 2, videoClockVersion = 1
        });
        using var bytes = new MemoryStream();
        await Wire.WriteAsync(bytes, valid);
        var header = bytes.ToArray()[..Wire.HeaderSize];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)payload.Length);
        await peer.GetStream().WriteAsync(header);
        await peer.GetStream().WriteAsync(payload);
        var response = await ReadAsync(peer);
        Assert.Equal(PacketType.Reject, response.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(response.Object(), "code"));
        Assert.Equal(0, factory.Opens);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task RotationRequiresBothPeerOfferAndPlaybackSupport(bool? offer, bool supported, bool expected)
    {
        var factory = new TestFactory { SupportsVideoRotation = supported };
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        var hello = new Dictionary<string, object>
        {
            ["role"] = "sender", ["versions"] = new[] { 4 }, ["name"] = "Android rotation test",
            ["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue,
            ["streamRecovery"] = true, ["streamRecoveryVersion"] = StreamRecovery.Version, ["audioRecoveryCommitRevision"] = 2
        };
        if (offer is { } offered) hello["videoRotation"] = offered;
        await SendAsync(client, Packet.Control(PacketType.Hello, 0, hello));
        var response = (await ReadAsync(client)).Object();
        Assert.Equal(expected, response.TryGetProperty("videoRotation", out var value) && value.GetBoolean());
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Media(100) with { Flags = 3 });
        if (expected)
        {
            await SendAsync(client, QueueAndTrackTests.Media(100) with { Flags = 6 });
            await factory.Playback.TwoPresented.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { 90, 270 }, factory.Playback.Rotations.ToArray());
            Assert.Equal(new[] { 100L, 100L }, factory.Playback.Presented.ToArray());
            await SendAsync(client, Packet.Control(PacketType.Stop, 1, new { reason = "test" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(client)).Type);
        }
        else
        {
            Assert.Equal(PacketType.Error, (await ReadAsync(client)).Type);
            Assert.Empty(factory.Playback.Presented);
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData(1)]
    public async Task MalformedRotationCapabilityIsRejected(object capability)
    {
        await using var server = Server(new TestFactory { SupportsVideoRotation = true });
        server.Start(false);
        using var client = await ConnectAsync(server);
        await SendAsync(client, Packet.Control(PacketType.Hello, 0,
            new
            {
                role = "sender", versions = new[] { 4 }, name = "Test", videoRotation = capability,
                streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version,
                audioRecoveryCommitRevision = 2, videoClockVersion = 1
            }));
        Assert.Equal(PacketType.Reject, (await ReadAsync(client)).Type);
    }

    [Fact]
    public async Task FoundationRejectsBeforeCaptureWithoutPretendReadiness()
    {
        await using var server = Server(new UnavailablePlaybackFactory());
        server.Start(false);
        using var client = await ConnectAsync(server);
        await SendAsync(client, Packet.Control(PacketType.Hello, 0,
            new { role = "sender", versions = new[] { 4 }, name = "Test",
                streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 2 }));
        var rejected = await ReadAsync(client);
        Assert.Equal(PacketType.Reject, rejected.Type);
        Assert.Equal(0, rejected.Session);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(rejected.Object(), "code"));
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task TransportOverrideRejectsBeforeOpeningPlayback()
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await SendAsync(client, Packet.Control(PacketType.SessionRequest, 1, RequestTests.Settings(false, "raw", new
        {
            kind = "external", url = "udp://127.0.0.1:1234"
        })));
        var rejected = await ReadAsync(client);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(rejected.Object(), "code"));
        Assert.Equal(0, factory.Opens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnsupportedAudioCodecIsRejectedBeforeOpeningPlayback(bool audioEnabled)
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await SendAsync(client, Packet.Control(PacketType.SessionRequest, 1, RequestTests.Settings(audioEnabled, "unknown")));
        var rejected = await ReadAsync(client);
        Assert.Equal(PacketType.Reject, rejected.Type);
        Assert.Equal(1, rejected.Session);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(rejected.Object(), "code"));
        Assert.Equal("Unsupported audio codec.", JsonObject.Text(rejected.Object(), "message"));
        Assert.Equal(0, factory.Opens);
    }

    [Fact]
    public async Task BusyDoesNotEvictAndStopAcknowledgesMatchingSession()
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var first = await ConnectAsync(server);
        await HelloAsync(first);
        await RequestAsync(first);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(first)).Type);
        Assert.True(server.IsBusy);
        using var other = await ConnectAsync(server);
        await SendAsync(other, Packet.Control(PacketType.Hello, 0,
            new { role = "sender", versions = new[] { 4 }, name = "Other sender",
                streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 2 }));
        Assert.Equal("BUSY", JsonObject.Text((await ReadAsync(other)).Object(), "code"));
        await SendAsync(first, Packet.Control(PacketType.Stop, 1, new { reason = "user" }));
        var ended = await ReadAsync(first);
        Assert.Equal(PacketType.SessionEnd, ended.Type);
        Assert.Equal(1, ended.Session);
        Assert.True(factory.Playback.Disposed);
    }

    [Fact]
    public async Task ConcurrentHelloDoesNotAllowTwoActiveSessions()
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var first = await ConnectAsync(server);
        using var second = await ConnectAsync(server);
        await HelloAsync(first);
        await HelloAsync(second);
        await RequestAsync(first);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(first)).Type);
        await RequestAsync(second, 2);
        var rejected = await ReadAsync(second);
        Assert.Equal(2, rejected.Session);
        Assert.Equal("BUSY", JsonObject.Text(rejected.Object(), "code"));
        Assert.Equal(1, factory.Opens);
        await SendAsync(first, Packet.Control(PacketType.Stop, 1, new { reason = "test" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(first)).Type);
    }

    [Fact]
    public async Task ReadyFollowsActualConfigurationAndMediaRemainsOrdered()
    {
        var factory = new TestFactory { SupportsRecovery = true };
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client, recovery: true);
        await RequestAsync(client, audio: true);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, RecoveryConfiguration(1));
        var ready = await ReadAsync(client);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Contains(1u, factory.Playback.Configured);
        await SendAsync(client, QueueAndTrackTests.Configuration(2));
        Assert.Equal(2u, (await ReadAsync(client)).Track);
        await SendAsync(client, RecoveryVideo(100));
        await SendAsync(client, RecoveryVideo(200));
        await factory.Playback.TwoPresented.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { 100L, 200L }, factory.Playback.Presented.ToArray());
        await SendAsync(client, Packet.Control(PacketType.Stop, 1, new { reason = "done" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(client)).Type);
    }

    [Fact]
    public async Task PingsEchoSignedNonceAndReceiverStopIsAcknowledged()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, Packet.Control(PacketType.Ping, 1, new { nonce = int.MinValue }));
        var pong = await ReadAsync(client);
        Assert.Equal(PacketType.Pong, pong.Type);
        Assert.Equal(int.MinValue, JsonObject.Number(pong.Object(), "nonce"));
        var disconnect = server.DisconnectAsync();
        Assert.Equal(PacketType.Stop, (await ReadAsync(client)).Type);
        await SendAsync(client, Packet.Control(PacketType.SessionEnd, 1, new { reason = "user" }));
        await disconnect.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task MediaBeforeConfigurationFailsExplicitly()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Media(0));
        var error = await ReadAsync(client);
        Assert.Equal(PacketType.Error, error.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(error.Object(), "code"));
    }

    [Fact]
    public async Task ShutdownCancelsTrickledSetupAndReleasesPort()
    {
        var server = Server();
        server.Start(false);
        var port = server.Port;
        using var client = await ConnectAsync(server);
        await client.GetStream().WriteAsync("SC"u8.ToArray());
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        using var replacement = new TcpListener(IPAddress.Loopback, port);
        replacement.Start();
    }

    [Fact]
    public async Task SetupSupportsPingAndStopBeforeRequest()
    {
        await using var server = Server();
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await SendAsync(client, Packet.Control(PacketType.Ping, 0, new { nonce = -7 }));
        var pong = await ReadAsync(client);
        Assert.Equal(PacketType.Pong, pong.Type);
        Assert.Equal(-7, JsonObject.Number(pong.Object(), "nonce"));
        await SendAsync(client, Packet.Control(PacketType.Stop, 0, new { reason = "cancel setup" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(client)).Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BufferedStopAfterAcceptanceRetiresTracksWithoutFatalPlaybackError(bool audio)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var factory = new TestFactory { SupportsRecovery = audio };
            await using var server = Server(factory);
            server.Start(false);
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            await HelloAsync(client, recovery: audio);
            using var packets = new MemoryStream();
            await Wire.WriteAsync(packets, Packet.Control(PacketType.SessionRequest, 1, RequestTests.Settings(audio)),
                timeout.Token);
            await Wire.WriteAsync(packets, Packet.Control(PacketType.Stop, 1, new { reason = "cancel before tracks start" }),
                timeout.Token);
            await client.GetStream().WriteAsync(packets.ToArray(), timeout.Token);
            Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(client.GetStream(), timeout.Token)).Type);
            var ended = await Wire.ReadAsync(client.GetStream(), timeout.Token);
            Assert.Equal(PacketType.SessionEnd, ended.Type);
            Assert.Equal("cancel before tracks start", JsonObject.Text(ended.Object(), "reason", 1024));
            Assert.True(factory.Playback.Disposed);
            Assert.Equal(1, factory.Playback.DisposeCalls);
            Assert.Empty(factory.Playback.Configured);
            Assert.Empty(factory.Playback.Presented);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], timeout.Token));
        }
    }

    [Fact]
    public async Task UnacknowledgedReceiverStopClosesWithinRecoveryBudget()
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        var elapsed = Stopwatch.StartNew();
        var disconnect = server.DisconnectAsync();
        Assert.Equal(PacketType.Stop, (await ReadAsync(client)).Type);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(StreamRecovery.StopAcknowledgementTimeoutSeconds + 3));
        Assert.InRange(elapsed.Elapsed.TotalSeconds, StreamRecovery.StopAcknowledgementTimeoutSeconds - 1,
            StreamRecovery.StopAcknowledgementTimeoutSeconds + 2);
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task TrickledSetupDoesNotExtendOverallTenSecondDeadline()
    {
        await using var server = Server();
        server.Start(false);
        using var client = await ConnectAsync(server);
        var elapsed = Stopwatch.StartNew();
        await client.GetStream().WriteAsync("S"u8.ToArray());
        await Task.Delay(TimeSpan.FromSeconds(7));
        await client.GetStream().WriteAsync("C"u8.ToArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var rejected = await Wire.ReadAsync(client.GetStream(), timeout.Token);
        Assert.Equal("TIMEOUT", JsonObject.Text(rejected.Object(), "code"));
        Assert.InRange(elapsed.Elapsed.TotalSeconds, 9.0, 13.0);
    }

    [Fact]
    public async Task UnsolicitedSessionEndIsAProtocolError()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, Packet.Control(PacketType.SessionEnd, 1, new { reason = "not a STOP acknowledgement" }));
        Assert.Equal("PROTOCOL", JsonObject.Text((await ReadAsync(client)).Object(), "code"));
    }

    [Fact]
    public async Task SimultaneousShutdownCallersAwaitTheSameCleanup()
    {
        var server = Server();
        server.Start(false);
        using var client = await ConnectAsync(server);
        await client.GetStream().WriteAsync("SC"u8.ToArray());
        await Task.WhenAll(server.DisposeAsync().AsTask(), server.DisposeAsync().AsTask())
            .WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AbortDoesNotHoldTheClientLockWhileWaitingForTheServerGate()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
        var connection = Field(server, "active");
        var clientLock = Field(connection, "client");
        var serverGate = Field(server, "gate");
        var abort = connection.GetType().GetMethod("Abort")!.CreateDelegate<Action>(connection);
        using var entered = new ManualResetEventSlim();
        Exception? abortFailure = null;
        var thread = new Thread(() =>
        {
            entered.Set();
            try { abort(); }
            catch (Exception error) { abortFailure = error; }
        }) { IsBackground = true };
        var clientLockAvailable = false;
        try
        {
            lock (serverGate)
            {
                thread.Start();
                Assert.True(entered.Wait(TimeSpan.FromSeconds(2)), "Abort thread did not start.");
                Assert.True(SpinWait.SpinUntil(() => (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(2)), "Abort did not reach the held server gate.");
                clientLockAvailable = Monitor.TryEnter(clientLock, TimeSpan.FromMilliseconds(200));
                if (clientLockAvailable) Monitor.Exit(clientLock);
            }
        }
        finally
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(2)), "Abort did not retire after releasing the server gate.");
        }
        Assert.Null(abortFailure);
        Assert.True(clientLockAvailable, "Abort held the client lock while waiting for the server gate, reversing shutdown's lock order.");
    }

    [Fact]
    public async Task ReadyTracksAndLivePongsDoNotMasqueradeAsRenderedVideo()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        var elapsed = Stopwatch.StartNew();
        await SendAsync(client, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(13));
        var closed = client.Video.GetStream().ReadAsync(new byte[1], deadline.Token).AsTask();
        Task<Packet>? reading = null;
        while (!closed.IsCompleted)
        {
            reading ??= Wire.ReadAsync(client.GetStream(), deadline.Token).AsTask();
            if (await Task.WhenAny(reading, closed) == closed) break;
            var packet = await reading;
            reading = null;
            if (packet.Type == PacketType.Ping)
            {
                await SendAsync(client, Packet.Control(PacketType.Pong, 1, new { nonce = JsonObject.Number(packet.Object(), "nonce") }));
                continue;
            }
            Assert.Equal(PacketType.Status, packet.Type);
        }
        Assert.Equal(0, await closed);
        Assert.InRange(elapsed.Elapsed.TotalSeconds, 9.0, 12.0);
        Assert.True(server.IsBusy);
        deadline.Cancel();
        if (reading is not null)
        {
            try { await reading; }
            catch (Exception error) when (error is OperationCanceledException or IOException) { }
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task UnusableMediaDeadlineRetiresOnlyAffectedTrack(uint track)
    {
        var factory = new TestFactory();
        var siblingPresented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnPresent = (packet, _) =>
        {
            if (packet.Track != track) siblingPresented.TrySetResult();
            return ValueTask.CompletedTask;
        };
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client, recovery: true);
        await RequestAsync(client, audio: true);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, RecoveryConfiguration(1));
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        await SendAsync(client, RecoveryConfiguration(2));
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        await SendAsync(client, track == 1 ? QueueAndTrackTests.Media(0, track: 2) : RecoveryVideo(0));
        await siblingPresented.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var closed = (track == 1 ? client.Video : client.Audio).GetStream()
            .ReadAsync(new byte[1], deadline.Token).AsTask();
        Task<Packet>? reading = null;
        while (!closed.IsCompleted)
        {
            reading ??= Wire.ReadAsync(client.GetStream(), deadline.Token).AsTask();
            if (await Task.WhenAny(reading, closed) == closed) break;
            var incoming = await reading;
            reading = null;
            if (incoming.Type == PacketType.Ping)
                await SendAsync(client, Packet.Control(PacketType.Pong, 1,
                    new { nonce = JsonObject.Number(incoming.Object(), "nonce") }));
            else Assert.Equal(PacketType.Status, incoming.Type);
        }
        Assert.Equal(0, await closed);
        await SendAsync(client, Packet.Control(PacketType.Ping, 1, new { nonce = 12345 }));
        while (true)
        {
            var packet = reading is null
                ? await Wire.ReadAsync(client.GetStream(), deadline.Token) : await reading;
            reading = null;
            if (packet.Type == PacketType.Ping)
            {
                await SendAsync(client, Packet.Control(PacketType.Pong, 1, new { nonce = JsonObject.Number(packet.Object(), "nonce") }));
                continue;
            }
            if (packet.Type == PacketType.Status) continue;
            Assert.Equal(PacketType.Pong, packet.Type);
            Assert.Equal(12345, JsonObject.Number(packet.Object(), "nonce"));
            break;
        }
        Assert.True(server.IsBusy);
        Assert.False(factory.Playback.Disposed);
        await SendAsync(client, Packet.Control(PacketType.Stop, 1, new { reason = "deadline test" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(client)).Type);
    }

    [Fact]
    public async Task TcpPresentationHistorySurvivesSubsequentReconfiguration()
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Media(0));
        await SendAsync(client, QueueAndTrackTests.Media(33_333));
        await factory.Playback.TwoPresented.Task.WaitAsync(TimeSpan.FromSeconds(2));
        factory.Playback.SuppressCurrentPresentation = true;
        Assert.False(factory.Playback.HasPresentedVideo);
        Assert.True(factory.Playback.HasEverPresentedVideo);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var replacement = new TcpClient();
        await replacement.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        await Wire.WriteAsync(replacement.GetStream(), Packet.Control(PacketType.Hello, 1,
            new { role = "media", channel = "video", token = client.MediaToken, incarnation = 2 }), deadline.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(replacement.GetStream(), deadline.Token)).Type);
        var config = RecoveryConfiguration(1, 2);
        var body = System.Text.Json.Nodes.JsonNode.Parse(config.Payload)!.AsObject();
        body["incarnation"] = 2;
        await Wire.WriteAsync(replacement.GetStream(), config with { Payload = JsonData.Bytes(body) }, deadline.Token);
        Packet ready;
        do { ready = await Wire.ReadAsync(client.GetStream(), deadline.Token); }
        while (ready.Type == PacketType.Status);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(2, JsonObject.Number(ready.Object(), "incarnation"));
        Assert.True(factory.Playback.HasEverPresentedVideo);
        Assert.True(server.IsBusy);
        await SendAsync(client, Packet.Control(PacketType.Stop, 1, new { reason = "post-start-reconfiguration" }));
        while (true)
        {
            var packet = await ReadAsync(client);
            if (packet.Type == PacketType.StreamReady) continue;
            Assert.Equal(PacketType.SessionEnd, packet.Type);
            break;
        }
        Assert.True(factory.Playback.Disposed);
    }

    [Fact]
    public async Task PlaybackHealthFailureRetiresLaneWithoutNewMedia()
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        factory.Playback.HealthFailure = new IOException("GPU resize failed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await client.Video.GetStream().ReadAsync(new byte[1], timeout.Token));
        await SendAsync(client, Packet.Control(PacketType.Ping, 1, new { nonce = 42 }));
        Assert.Equal(PacketType.Pong, (await ReadAsync(client)).Type);
        Assert.True(server.IsBusy);
    }

    [Fact]
    public async Task SenderFatalErrorIncludesReceiverWorkerAndQueueEvidence()
    {
        var factory = new TestFactory();
        var presenting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnPresent = async (_, token) =>
        {
            presenting.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        await using var server = new ReceiverServer("Test", factory, notice =>
        {
            if (notice.State == "Sender error") failure.TrySetResult(notice.Detail);
        }, 0, IPAddress.Loopback);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(client)).Type);
        await SendAsync(client, QueueAndTrackTests.Media(0));
        await presenting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await Task.Delay(450);
            await SendAsync(client, Packet.Control(PacketType.Error, 1,
                new { code = "CONGESTION", message = "Synthetic sender admission timeout", fatal = true }));
            var detail = await failure.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("Synthetic sender admission timeout", detail);
            Assert.Contains("Video=VideoFrame generation=1", detail);
            Assert.Contains("videoInFlight=VideoFrame", detail);
            Assert.Contains("socketAvailableBytes=", detail);
            Assert.Contains("receive handlingMaxMs=", detail);
            Assert.Contains("transportStalls=[atMs=", detail);
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains("kernelBytesIn=", detail);
                Assert.Contains("receiveWindow=", detail);
            }
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaEofDrainsCurrentSessionFatalOrNormalStopBeforeClosingControl(bool fatal)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        var factory = new TestFactory();
        await using var server = new ReceiverServer("Test", factory, notices.Enqueue, 0, IPAddress.Loopback);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        peer.Video.Client.Shutdown(SocketShutdown.Send);
        var watch = Stopwatch.StartNew();
        await Task.Delay(350);
        await SendAsync(peer, Packet.Control(fatal ? PacketType.Error : PacketType.Stop, 1,
            fatal ? (object)new { code = "CAPTURE_FAILED", message = "Exact sender terminal message", fatal = true }
                : new { reason = "normal sender stop" }));
        if (!fatal) Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], timeout.Token));
        while (server.IsBusy) await Task.Delay(10, timeout.Token);
        Assert.True(factory.Playback.Disposed);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.DoesNotContain(notices, notice => notice.State == "PROTOCOL");
        if (fatal)
            Assert.Contains(notices, notice => notice.State == "Sender error" &&
                notice.Detail.Contains("CAPTURE_FAILED: Exact sender terminal message"));
    }

    [Fact]
    public async Task NativePlaybackFailureRetiresOnlyItsMediaLane()
    {
        var factory = new TestFactory();
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnPresent = (_, _) => throw new IOException("Synthetic decoder failure");
        factory.Playback.OnDispose = async () =>
        {
            disposing.TrySetResult();
            await release.Task;
        };
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer, audio: true);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        await SendAsync(peer, QueueAndTrackTests.Configuration());
        Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
        await SendAsync(peer, QueueAndTrackTests.Media(0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            Assert.Equal(0, await peer.Video.GetStream().ReadAsync(new byte[1], timeout.Token));
            Assert.False(disposing.Task.IsCompleted);
            await SendAsync(peer, Packet.Control(PacketType.Ping, 1, new { nonce = 42 }));
            Assert.Equal(PacketType.Pong, (await ReadAsync(peer)).Type);
            await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "test" }));
            await disposing.Task.WaitAsync(timeout.Token);
            release.TrySetResult();
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledPlaybackRetirementHasOneBoundedBudgetAndClosesAllSockets(bool remoteStop)
    {
        var factory = new TestFactory();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnDispose = async () => await release.Task;
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        var watch = Stopwatch.StartNew();
        await SendAsync(peer, Packet.Control(remoteStop ? PacketType.Stop : PacketType.Error, 1,
            remoteStop ? (object)new { reason = "normal stop" }
                : new { code = "CAPTURE_FAILED", message = "Synthetic sender failure", fatal = true }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            if (remoteStop)
            {
                var error = await ReadAsync(peer);
                Assert.Equal(PacketType.Error, error.Type);
                Assert.Equal("TIMEOUT", JsonObject.Text(error.Object(), "code"));
            }
            Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], timeout.Token));
            Assert.Equal(0, await peer.Video.GetStream().ReadAsync(new byte[1], timeout.Token));
            Assert.InRange(watch.Elapsed.TotalSeconds, 1.8, 3.2);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task TruncatedMediaHeaderRetiresOnlyItsLane()
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        var video = peer.Video.GetStream();
        await video.WriteAsync(new byte[] { 0x53 });
        peer.Video.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await video.ReadAsync(new byte[1]));
        await SendAsync(peer, Packet.Control(PacketType.Ping, 1, new { nonce = 1 }));
        Assert.Equal(PacketType.Pong, (await ReadAsync(peer)).Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutRetirementOwnsResourcesUntilTheLastCallbackFinishes(bool blockDisposal)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leasesDisposed = 0;
        var factory = new TestFactory { FreshAfterFirstOpen = true };
        Action probe = () => { };
        if (blockDisposal) factory.Playback.OnDispose = BlockAsync;
        else factory.Playback.OnPresent = (_, _) => BlockAsync();
        await using var server = new ReceiverServer("Test", factory, notice =>
        {
            notices.Enqueue(notice);
            if (notice.State == "Cleanup pending") pending.TrySetResult();
        }, 0, IPAddress.Loopback, () => new TestLease(() => Interlocked.Increment(ref leasesDisposed)));
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        var connection = Field(server, "active");
        var writer = (SemaphoreSlim)Field(connection, "writer");
        var transport = (CancellationTokenSource)Field(connection, "cancellation");
        var playbackCancellation = (CancellationTokenSource)Field(connection, "playbackCancellation");
        var signals = (SemaphoreSlim[])Field(Field(connection, "queue"), "signals");
        probe = () =>
        {
            _ = writer.AvailableWaitHandle;
            _ = transport.Token;
            _ = playbackCancellation.Token;
            foreach (var signal in signals) _ = signal.AvailableWaitHandle;
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        if (!blockDisposal)
        {
            await SendAsync(peer, QueueAndTrackTests.Configuration());
            Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
            await SendAsync(peer, QueueAndTrackTests.Media(0));
            await blocked.Task.WaitAsync(timeout.Token);
        }
        var watch = Stopwatch.StartNew();
        await SendAsync(peer, Packet.Control(PacketType.Error, 1,
            new { code = "CAPTURE_FAILED", message = "Synthetic sender terminal failure", fatal = true }));
        try
        {
            await blocked.Task.WaitAsync(timeout.Token);
            Assert.Equal(0, await peer.Video.GetStream().ReadAsync(new byte[1], timeout.Token));
            Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], timeout.Token));
            await pending.Task.WaitAsync(timeout.Token);
            Assert.InRange(watch.Elapsed.TotalSeconds, 1.8, 3.5);
            probe();
            Assert.Equal(0, Volatile.Read(ref leasesDisposed));
            Assert.Equal(blockDisposal ? 1 : 0, factory.Playback.DisposeCalls);
            Assert.True(server.IsBusy);
            var disposingResources = (Task)Field(connection, "resourceDisposal");
            Assert.False(disposingResources.IsCompleted);
            release.TrySetResult();
            await callbackFinished.Task.WaitAsync(timeout.Token);
            await disposingResources.WaitAsync(timeout.Token);
            Assert.Equal(1, factory.Playback.DisposeCalls);
            Assert.Equal(1, Volatile.Read(ref leasesDisposed));
            Assert.Throws<ObjectDisposedException>(() => _ = writer.AvailableWaitHandle);
            Assert.Throws<ObjectDisposedException>(() => _ = transport.Token);
            Assert.Throws<ObjectDisposedException>(() => _ = playbackCancellation.Token);
            foreach (var signal in signals)
                Assert.Throws<ObjectDisposedException>(() => _ = signal.AvailableWaitHandle);
            Assert.False(server.IsBusy);
            Assert.Contains(notices, notice => notice.State == "Cleanup failed" &&
                notice.Detail.Contains("origin=connection-retirement"));
            Assert.Contains(notices, notice => notice.State == "Cleanup complete");
            Assert.DoesNotContain(notices, notice => notice.Detail.Contains("ObjectDisposedException"));

            using var next = await ConnectAsync(server);
            await HelloAsync(next);
            await RequestAsync(next, session: 2);
            Assert.Equal(PacketType.SessionAccept, (await ReadAsync(next)).Type);
            await SendAsync(next, Packet.Control(PacketType.Stop, 2, new { reason = "next session" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(next)).Type);
            Assert.Equal(1, factory.Playback.DisposeCalls);
        }
        finally { release.TrySetResult(); }

        async ValueTask BlockAsync()
        {
            blocked.TrySetResult();
            await release.Task;
            try { probe(); callbackFinished.TrySetResult(); }
            catch (Exception error) { callbackFinished.TrySetException(error); throw; }
        }

        static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    }

    private sealed class TestLease(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    [Fact]
    public void DiscoveryMatchesPairedContractWithoutHostOrCodes()
    {
        var identity = Guid.NewGuid().ToString("N");
        var json = JsonObject.Parse(Discovery.Advertisement("Test", 27184, true, identity,
            addresses: [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("fd00::1")]));
        Assert.Equal("screencopy", JsonObject.Text(json, "protocol"));
        Assert.Equal(4, JsonObject.Number(json, "version"));
        Assert.Equal("busy", JsonObject.Text(json, "state"));
        Assert.True(json.TryGetProperty("addresses", out var addresses));
        Assert.Equal(JsonValueKind.Array, addresses.ValueKind);
        Assert.Equal(identity, JsonObject.Text(json, "instanceId"));
        Assert.Equal(7, json.EnumerateObject().Count());
    }

    [Fact]
    public async Task RepeatedConnectionsAndListenerRestartsReleaseOwnership()
    {
        for (var index = 0; index < 10; index++)
        {
            await using var server = Server();
            server.Start(false);
            using var client = await ConnectAsync(server);
            await HelloAsync(client);
            await RequestAsync(client);
            Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
            await SendAsync(client, Packet.Control(PacketType.Stop, 1, new { reason = "test" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(client)).Type);
        }
    }

    private sealed class TestFactory : IPlaybackFactory
    {
        public bool FreshAfterFirstOpen { get; init; }
        public bool SupportsVideoRotation { get; init; }
        public bool SupportsRecovery { get; init; }
        public bool SupportsStreamRecovery => true;
        public bool SupportsIndependentVideoClock => true;
        public ReceiverOptionCapabilities ReceiverOptions => ReceiverOptionCapabilities.Implemented;
        public string Description => "TEST ONLY - no real rendering.";
        public TestPlayback Playback { get; } = new();
        public int Opens { get; private set; }
        public ConcurrentQueue<CastRequest> Requests { get; } = new();
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            Opens++;
            return ValueTask.FromResult<IPlayback>(FreshAfterFirstOpen && Opens > 1 ? new TestPlayback() : Playback);
        }
    }

    [Fact]
    public async Task RemoteStopSuppressesHealthChecksWhilePlaybackRetires()
    {
        var factory = new TestFactory();
        var retiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnDispose = () =>
        {
            factory.Playback.HealthFailure = new ProtocolException("Retired output must not be health-checked.", "AUDIO_FAILED");
            retiring.TrySetResult();
            return new ValueTask(release.Task);
        };
        await using var server = Server(factory);
        server.Start(false);
        using var client = await ConnectAsync(server);
        await HelloAsync(client);
        await RequestAsync(client);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(client)).Type);
        await SendAsync(client, Packet.Control(PacketType.Stop, 1, new { reason = "user" }));
        await retiring.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try { await Task.Delay(250); }
        finally { release.TrySetResult(); }
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(client)).Type);
    }

    [Theory]
    [InlineData("video")]
    [InlineData("audio")]
    public async Task ClosingEitherMediaChannelLeavesSessionAndSiblingAlive(string channel)
    {
        var factory = new TestFactory();
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer, recovery: true);
        await RequestAsync(peer, audio: true);
        Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
        (channel == "video" ? peer.Video : peer.Audio).Dispose();
        await SendAsync(peer, Packet.Control(PacketType.Ping, 1, new { nonce = 1 }));
        Assert.Equal(PacketType.Pong, (await ReadAsync(peer)).Type);
        Assert.False(factory.Playback.Disposed);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "test" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("session")]
    [InlineData("duplicate")]
    public async Task InvalidOrDuplicateMediaAttachmentDoesNotEvictTheActiveCast(string fault)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Test receiver", new TestFactory(), notices.Enqueue,
            0, IPAddress.Loopback);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        var accepted = await ReadAsync(peer);
        using var rogue = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await rogue.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        await Wire.WriteAsync(rogue.GetStream(), Packet.Control(PacketType.Hello, fault == "session" ? 2 : 1,
            new { role = "media", channel = "video", token = fault == "token" ? new string('0', 64) :
                JsonObject.Text(accepted.Object(), "mediaToken", 64), incarnation = 1 }), timeout.Token);
        Assert.Equal(PacketType.Reject, (await Wire.ReadAsync(rogue.GetStream(), timeout.Token)).Type);
        Assert.True(server.IsBusy);
        Assert.Contains(notices, notice => notice.State == "Media connection rejected");
        Assert.Null(notices.Aggregate(new ReceiverUiState(), (state, notice) => state.Apply(notice)).ProblemCode);
        await SendAsync(peer, Packet.Control(PacketType.Ping, 1, new { nonce = 42 }));
        Assert.Equal(PacketType.Pong, (await ReadAsync(peer)).Type);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "done" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
    }

    [Theory]
    [InlineData("video")]
    [InlineData("audio")]
    public async Task LateMediaAttachmentAfterStopDoesNotReplaceReadyWithPlaybackFailure(string channel)
    {
        var notices = new ConcurrentQueue<ReceiverNotice>();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReceiverServer("Test receiver", new TestFactory(), notice =>
        {
            notices.Enqueue(notice);
            if (notice.State == "Listening" && notice.Detail.StartsWith("Cast resources released", StringComparison.Ordinal))
                released.TrySetResult();
        }, 0, IPAddress.Loopback);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        var accepted = await ReadAsync(peer);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "user" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var late = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await late.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        await Wire.WriteAsync(late.GetStream(), Packet.Control(PacketType.Hello, 1,
            new { role = "media", channel, token = JsonObject.Text(accepted.Object(), "mediaToken", 64),
                incarnation = 2 }), timeout.Token);
        var rejection = await Wire.ReadAsync(late.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(rejection.Object(), "code"));
        Assert.Contains(notices, notice => notice.State == "Media connection rejected" &&
            notice.Detail.Contains("Unknown or retired media session.", StringComparison.Ordinal));
        var state = notices.Aggregate(new ReceiverUiState { AddressesKnown = true, Addresses = ["127.0.0.1"] },
            (current, notice) => current.Apply(notice));
        Assert.Equal(ReceiverUiPhase.Ready, state.Phase);
        Assert.Null(state.ProblemCode);
        Assert.False(server.IsBusy);
    }

    [Theory]
    [InlineData("matching", "SESSION_ENDED")]
    [InlineData("token", "PROTOCOL")]
    [InlineData("session", "PROTOCOL")]
    public async Task EndingSessionRejectionRequiresTheMatchingSessionAndToken(string attachment, string expectedCode)
    {
        await using var server = Server(new TestFactory());
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer);
        await RequestAsync(peer);
        var accepted = await ReadAsync(peer);
        var disconnect = server.DisconnectAsync();
        Assert.Equal(PacketType.Stop, (await ReadAsync(peer)).Type);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var media = new TcpClient();
            await media.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            var requestedSession = attachment == "session" ? 2 : 1;
            await Wire.WriteAsync(media.GetStream(), Packet.Control(PacketType.Hello, requestedSession,
                new { role = "media", channel = "video", token = attachment == "token" ? new string('0', 64) :
                    JsonObject.Text(accepted.Object(), "mediaToken", 64), incarnation = 1 }), timeout.Token);
            var reply = await Wire.ReadAsync(media.GetStream(), timeout.Token);
            Assert.Equal(PacketType.Reject, reply.Type);
            Assert.Equal(requestedSession, reply.Session);
            Assert.Equal(expectedCode, JsonObject.Text(reply.Object(), "code"));
        }
        finally
        {
            await SendAsync(peer, Packet.Control(PacketType.SessionEnd, 1, new { reason = "receiver stopped" }));
            await disconnect.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MediaOnTheWrongConnectionFailsExplicitly(bool control)
    {
        await using var server = Server(new TestFactory { SupportsRecovery = true });
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer, recovery: true);
        await RequestAsync(peer, audio: true);
        _ = await ReadAsync(peer);
        await Wire.WriteAsync(control ? peer.GetStream() : peer.Audio.GetStream(), QueueAndTrackTests.Configuration());
        var error = await ReadAsync(peer);
        Assert.Equal(PacketType.Error, error.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(error.Object(), "code"));
    }

    [Fact]
    public async Task PartialVideoPacketDoesNotBlockAudioOrControl()
    {
        var factory = new TestFactory { SupportsRecovery = true };
        var audioPresented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnPresent = (packet, _) =>
        {
            if (packet.Track == 2) audioPresented.TrySetResult();
            return ValueTask.CompletedTask;
        };
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        await HelloAsync(peer, recovery: true);
        await RequestAsync(peer, audio: true);
        _ = await ReadAsync(peer);
        foreach (var track in new[] { 1u, 2u })
        {
            await SendAsync(peer, RecoveryConfiguration(track));
            Assert.Equal(PacketType.StreamReady, (await ReadAsync(peer)).Type);
        }
        using var serialized = new MemoryStream();
        await Wire.WriteAsync(serialized, RecoveryVideo(0));
        await peer.Video.GetStream().WriteAsync(serialized.ToArray().AsMemory(0, Wire.HeaderSize));
        var watch = Stopwatch.StartNew();
        await SendAsync(peer, QueueAndTrackTests.Media(0, track: 2));
        await audioPresented.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await SendAsync(peer, Packet.Control(PacketType.Ping, 1, new { nonce = 42 }));
        Assert.Equal(PacketType.Pong, (await ReadTerminalAsync(peer)).Type);
        await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "done" }));
        Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(1u, 2u)]
    [InlineData(2u, 1u)]
    public async Task InitialTrackPresentsWhileOtherConfigurationIsBlocked(uint readyTrack, uint blockedTrack)
    {
        var factory = new TestFactory { SupportsRecovery = true };
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Playback.OnConfigure = async (packet, token) =>
        {
            if (packet.Track != blockedTrack) return;
            blocked.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        factory.Playback.OnPresent = (packet, _) =>
        {
            if (packet.Track == readyTrack) presented.TrySetResult();
            return ValueTask.CompletedTask;
        };
        await using var server = Server(factory);
        server.Start(false);
        using var peer = await ConnectAsync(server);
        try
        {
            await HelloAsync(peer, recovery: true);
            await RequestAsync(peer, audio: true);
            Assert.Equal(PacketType.SessionAccept, (await ReadAsync(peer)).Type);
            await SendAsync(peer, RecoveryConfiguration(blockedTrack));
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await SendAsync(peer, RecoveryConfiguration(readyTrack));
            var ready = await ReadTerminalAsync(peer);
            Assert.Equal((PacketType.StreamReady, readyTrack), (ready.Type, ready.Track));
            await SendAsync(peer, readyTrack == 1
                ? RecoveryVideo(0)
                : QueueAndTrackTests.Media(0, track: 2));
            await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(blockedTrack, factory.Playback.Configured);
            release.TrySetResult();
            ready = await ReadTerminalAsync(peer);
            Assert.Equal((PacketType.StreamReady, blockedTrack), (ready.Type, ready.Track));
            await SendAsync(peer, Packet.Control(PacketType.Stop, 1, new { reason = "startup test" }));
            Assert.Equal(PacketType.SessionEnd, (await ReadTerminalAsync(peer)).Type);
        }
        finally { release.TrySetResult(); }
    }

    private sealed class TestPlayback : IStreamRecoveryPlayback, IVideoPlaybackProgress
    {
        private long recoveryKey;
        public long? DecodedRecoveryKeyPtsUs { get; private set; }
        public long? FirstRecoverySourceAudioPtsUs { get; private set; }
        public long? PresentedRecoveryKeyPtsUs { get; private set; }
        public long? PresentedRecoverySourceAudioPtsUs { get; private set; }
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public void SetRecoveryKey(long keyPtsUs) => recoveryKey = keyPtsUs;
        public void SetAudioRecoveryCutoff(long cutoffPtsUs) { }
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) =>
            ConfigureAsync(configuration, token);
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) =>
            ValueTask.CompletedTask;
        public bool AffineMediaReaders { get; set; }
        public Func<uint, IDisposable?>? OnEnterReader { get; set; }
        public IDisposable? EnterMediaReader(uint track) => OnEnterReader?.Invoke(track);
        public TaskCompletionSource DisposalObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DisposeCalls;
        public bool Disposed { get; private set; }
        public bool SuppressCurrentPresentation { get; set; }
        public Func<Packet, CancellationToken, Task>? OnConfigure { get; set; }
        public bool HasPresentedVideo => !SuppressCurrentPresentation && !Presented.IsEmpty;
        public bool HasEverPresentedVideo => !Presented.IsEmpty;
        public Exception? HealthFailure { get; set; }
        public Func<ValueTask>? OnDispose { get; set; }
        public Func<Packet, CancellationToken, ValueTask>? OnPresent { get; set; }
        public Action<Packet>? OnReceived { get; set; }
        public ConcurrentQueue<long> Received { get; } = [];
        public ConcurrentQueue<long> Dequeued { get; } = [];
        public void ObserveReceived(Packet packet)
        {
            Received.Enqueue(packet.PtsUs);
            OnReceived?.Invoke(packet);
        }
        public void ObserveDequeued(Packet packet) => Dequeued.Enqueue(packet.PtsUs);
        public void CheckHealth()
        {
            if (HealthFailure is { } failure) throw failure;
        }
        public ConcurrentBag<uint> Configured { get; } = [];
        public ConcurrentQueue<long> Presented { get; } = [];
        public ConcurrentQueue<int> Rotations { get; } = [];
        public TaskCompletionSource TwoPresented { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken)
        {
            if (OnConfigure is { } callback) await callback(configuration, cancellationToken);
            Configured.Add(configuration.Track);
        }
        public async ValueTask PresentAsync(Packet media, CancellationToken cancellationToken)
        {
            if (OnPresent is not null) await OnPresent(media, cancellationToken);
            if (media.Track == 1) DecodedRecoveryKeyPtsUs = PresentedRecoveryKeyPtsUs = recoveryKey;
            else
            {
                FirstRecoverySourceAudioPtsUs ??= media.PtsUs;
                PresentedRecoverySourceAudioPtsUs ??= media.PtsUs;
            }
            Rotations.Enqueue(media.VideoRotationDegrees);
            Presented.Enqueue(media.PtsUs);
            if (Presented.Count == 2) TwoPresented.TrySetResult();
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            Disposed = true;
            DisposalObserved.TrySetResult();
            return OnDispose?.Invoke() ?? ValueTask.CompletedTask;
        }
    }
}
