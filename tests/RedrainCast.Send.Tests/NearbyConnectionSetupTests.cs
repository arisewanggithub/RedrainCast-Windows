using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Diagnostics;
using System.Text;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class NearbyConnectionSetupTests
{
    [Fact]
    public async Task AutoUsesClickSnapshotSequentiallyUntilFirstTcpSuccess()
    {
        var candidates = new List<ReceiverCandidate> { Candidate(1), Candidate(2), Candidate(3) };
        using var setup = new NearbyConnectionSetup(Group(candidates), null);
        candidates.Clear();
        var attempts = new List<int>();
        var result = await setup.ConnectAsync(CancellationToken.None, (_, endpoint, _) =>
        {
            attempts.Add(endpoint.Port);
            if (endpoint.Port == 1) throw new SocketException((int)SocketError.ConnectionRefused);
            return ValueTask.CompletedTask;
        });
        using var client = result.Client;
        Assert.Equal([1, 2], attempts);
        Assert.Equal(2, result.Endpoint.Port);
    }

    [Fact]
    public async Task SourceValidationFailureAfterTcpSuccessDoesNotTryAnotherCandidate()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var setup = new NearbyConnectionSetup(Group([Candidate(1), Candidate(2)]), null);
        var attempts = 0;
        var connected = false;
        Socket? attempted = null;
        var error = await Assert.ThrowsAsync<IOException>(() => setup.ConnectAsync(limit.Token,
            async (client, _, token) =>
            {
                attempts++;
                attempted = client.Client;
                await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                connected = true;
            },
            (_, _) => new NearbyNetworkBinding(AddressFamily.InterNetwork, LoopbackIndex(),
                [IPAddress.Parse("192.0.2.1")], () => true)));
        Assert.True(connected);
        Assert.Contains("source is not on the selected network", error.Message);
        Assert.Equal(1, attempts);
        Assert.True(attempted!.SafeHandle.IsClosed);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1].AsMemory(), limit.Token));
    }

    [Fact]
    public async Task ExactAttemptsOnlySelectedCandidateWithoutFallback()
    {
        var candidates = new[] { Candidate(1), Candidate(2), Candidate(3) };
        using var setup = new NearbyConnectionSetup(Group(candidates), candidates[1]);
        var attempts = new List<int>();
        await Assert.ThrowsAsync<SocketException>(() => setup.ConnectAsync(CancellationToken.None,
            (_, endpoint, _) =>
            {
                attempts.Add(endpoint.Port);
                throw new SocketException((int)SocketError.ConnectionRefused);
            }));
        Assert.Equal([2], attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAtTcpCompletionPreventsHandoffAndLaterAttempts(bool connected)
    {
        using var stop = new CancellationTokenSource();
        using var setup = new NearbyConnectionSetup(Group([Candidate(1), Candidate(2)]), null);
        var attempts = 0;
        Socket? attempted = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.ConnectAsync(stop.Token,
            (client, _, token) =>
            {
                Assert.True(token.CanBeCanceled);
                attempted = client.Client;
                attempts++;
                stop.Cancel();
                if (!connected) throw new SocketException((int)SocketError.ConnectionRefused);
                return ValueTask.CompletedTask;
            }));
        Assert.Equal(1, attempts);
        Assert.True(attempted!.SafeHandle.IsClosed);
    }

    [Fact]
    public async Task EveryAttemptSharesOriginalDeadlineToken()
    {
        using var setupDeadline = new CancellationTokenSource();
        using var setup = new NearbyConnectionSetup(Group([Candidate(1), Candidate(2)]), null);
        var attempts = 0;
        CancellationToken? firstToken = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.ConnectAsync(setupDeadline.Token,
            (_, _, token) =>
            {
                firstToken ??= token;
                Assert.Equal(firstToken.Value, token);
                if (++attempts == 2) setupDeadline.Cancel();
                throw new SocketException((int)SocketError.ConnectionRefused);
            }));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task NetworkGenerationChangeDuringPickerInvalidatesOriginalSnapshot()
    {
        var candidates = new List<ReceiverCandidate> { Candidate(1), Candidate(2) };
        using var setup = new NearbyConnectionSetup(Group(candidates), candidates[1]);
        candidates[1] = candidates[1] with { Context = candidates[1].Context with { Generation = 2 } };
        setup.InvalidateNetwork();
        var attempts = 0;
        await Assert.ThrowsAsync<IOException>(() => setup.ConnectAsync(CancellationToken.None, (_, _, _) =>
        {
            attempts++;
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(0, attempts);
        Assert.Equal(2, setup.InitialEndpoint.Port);
    }

    [Fact]
    public async Task ExpiryDuringPickerPreventsConnection()
    {
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        var context = new DiscoveryContext("network", 1);
        Observe(directory, IPAddress.Loopback, context, 1);
        var group = Assert.Single(directory.Snapshot(DateTimeOffset.UnixEpoch));
        using var setup = new NearbyConnectionSetup(group, null, directory);
        clock.Elapsed = TimeSpan.FromSeconds(5);

        Assert.Throws<InvalidOperationException>(setup.ThrowIfUnavailable);
        var attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.ConnectAsync(CancellationToken.None, (_, _, _) =>
        {
            attempts++;
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(0, attempts);
    }

    [Fact]
    public async Task AutoSkipsExpiredOriginalButNeverAddsNewCandidateAndExactDoesNotFallback()
    {
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        var context = new DiscoveryContext("network", 1);
        var first = IPAddress.Parse("127.0.0.1");
        var second = IPAddress.Parse("127.0.0.2");
        var later = IPAddress.Parse("127.0.0.3");
        Observe(directory, first, context, 1);
        Observe(directory, second, context, 2);
        var group = Assert.Single(directory.Snapshot(DateTimeOffset.UnixEpoch));
        using var automatic = new NearbyConnectionSetup(group, null, directory);
        using var exact = new NearbyConnectionSetup(group, group.Endpoints.Single(item => item.Endpoint.Address.Equals(first)), directory);

        clock.Elapsed = TimeSpan.FromSeconds(1);
        Observe(directory, second, context, 2);
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Observe(directory, later, context, 3);
        var attempts = new List<IPAddress>();
        var result = await automatic.ConnectAsync(CancellationToken.None, (_, endpoint, _) =>
        {
            attempts.Add(endpoint.Address);
            return ValueTask.CompletedTask;
        });
        using var client = result.Client;
        Assert.Equal(new[] { second }, attempts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => exact.ConnectAsync(CancellationToken.None, (_, endpoint, _) =>
        {
            attempts.Add(endpoint.Address);
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(new[] { second }, attempts);
    }

    [Fact]
    public async Task ConflictDiscoveredDuringTcpConnectionDisposesItWithoutFallback()
    {
        var directory = new ReceiverDirectory();
        var context = new DiscoveryContext("network", 1);
        Observe(directory, IPAddress.Loopback, context, 1);
        Observe(directory, IPAddress.Parse("127.0.0.2"), context, 2);
        var group = Assert.Single(directory.Snapshot(DateTimeOffset.UnixEpoch));
        using var setup = new NearbyConnectionSetup(group, null, directory);
        Socket? attempted = null;
        var attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.ConnectAsync(CancellationToken.None, (client, endpoint, _) =>
        {
            attempted = client.Client;
            attempts++;
            Observe(directory, endpoint.Address, context, endpoint.Port, "fedcba9876543210fedcba9876543210");
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(1, attempts);
        Assert.True(attempted!.SafeHandle.IsClosed);
    }

    [Fact]
    public void SnapshotClonesMutableIpv6ScopeBeforePicker()
    {
        var address = new IPAddress(IPAddress.Parse("fe80::42").GetAddressBytes(), 9);
        var candidate = Candidate(1) with { Endpoint = Candidate(1).Endpoint with { Address = address } };
        using var setup = new NearbyConnectionSetup(Group([candidate]), candidate);
        address.ScopeId = 10;
        Assert.Equal(9, setup.InitialEndpoint.Address.ScopeId);
    }

    [Fact]
    public async Task NetworkLossCancelsPendingConnectWithoutTryingAnotherCandidate()
    {
        var index = LoopbackIndex();
        var current = true;
        using var network = new NearbyNetworkBinding(AddressFamily.InterNetwork, index, [IPAddress.Loopback], () => current);
        using var setup = new NearbyConnectionSetup(Group([Candidate(1), Candidate(2)]), null);
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = setup.ConnectAsync(limit.Token, async (_, _, token) =>
        {
            attempts++;
            connecting.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, (_, _) => network);
        await connecting.Task.WaitAsync(limit.Token);
        current = false;
        network.CheckNetwork();
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        Assert.Contains("network was lost", error.Message);
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public void DiscoveryContextCanCaptureAndBindItsCurrentNetwork(AddressFamily family)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().First(item =>
            item.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        var context = Assert.IsType<DiscoveryContext>(ReceiverDiscovery.CreateContext(adapter, family))
            with { Generation = 3 };
        using var network = NearbyNetworkBinding.Capture(context, family);
        using var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp);
        network.Configure(socket);
        var local = family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
        Assert.Equal(local, Assert.IsType<IPEndPoint>(socket.LocalEndPoint).Address);
        Assert.False(network.Lost.IsCancellationRequested);
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public void DiscoveryContextRejectsChangedIdentityIndexAndAddressFamily(AddressFamily family)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().First(item =>
            item.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        var context = Assert.IsType<DiscoveryContext>(ReceiverDiscovery.CreateContext(adapter, family));
        Assert.False(NearbyNetworkBinding.Matches(adapter,
            context with { NetworkId = context.NetworkId + ",192.0.2.1" }, family));
        Assert.False(NearbyNetworkBinding.Matches(adapter,
            context with { InterfaceIndex = context.InterfaceIndex + 1 }, family));
        var otherFamily = family == AddressFamily.InterNetwork
            ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        Assert.False(NearbyNetworkBinding.Matches(adapter, context, otherFamily));
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public async Task BindingPinsEveryConfiguredSocketAndRejectsChangedNetwork(AddressFamily family)
    {
        var index = LoopbackIndex(family);
        var local = family == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback;
        var wildcard = family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
        var level = family == AddressFamily.InterNetwork ? SocketOptionLevel.IP : SocketOptionLevel.IPv6;
        var current = true;
        var first = IPAddress.Parse(family == AddressFamily.InterNetwork ? "192.0.2.1" : "fe80::1");
        using var network = new NearbyNetworkBinding(family, index, [first, local], () => current);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(local, 0);
        listener.Start();
        using var control = new Socket(family, SocketType.Stream, ProtocolType.Tcp);
        network.Configure(control);
        Assert.Equal(wildcard, Assert.IsType<IPEndPoint>(control.LocalEndPoint).Address);
        Assert.Equal(index, (int)control.GetSocketOption(level, NearbyNetworkBinding.UnicastInterface)!);
        Assert.Throws<IOException>(() => network.CompleteConnection(control));
        var otherFamily = family == AddressFamily.InterNetwork ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        using var wrongFamily = new Socket(otherFamily, SocketType.Stream, ProtocolType.Tcp);
        Assert.Throws<InvalidOperationException>(() => network.Configure(wrongFamily));
        Assert.Null(wrongFamily.LocalEndPoint);
        await control.ConnectAsync(listener.LocalEndpoint, limit.Token);
        using var peer = await listener.AcceptSocketAsync(limit.Token);
        network.CompleteConnection(control);
        Assert.Equal(local, Assert.IsType<IPEndPoint>(control.LocalEndPoint).Address);
        Assert.Throws<InvalidOperationException>(() => network.CompleteConnection(control));
        foreach (var role in new[] { "video", "audio", "diagnostics" })
        {
            using var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp);
            network.Configure(socket);
            Assert.Equal(local, Assert.IsType<IPEndPoint>(socket.LocalEndPoint).Address);
            Assert.Equal(index, (int)socket.GetSocketOption(level, NearbyNetworkBinding.UnicastInterface)!);
            await socket.ConnectAsync(listener.LocalEndpoint, limit.Token);
            using var lanePeer = await listener.AcceptSocketAsync(limit.Token);
            Assert.Equal(Assert.IsType<IPEndPoint>(control.LocalEndPoint).Address,
                Assert.IsType<IPEndPoint>(socket.LocalEndPoint).Address);
            Assert.False(network.Lost.IsCancellationRequested, role);
        }
        current = false;
        network.CheckNetwork();
        Assert.True(network.Lost.IsCancellationRequested);
        Assert.ThrowsAny<OperationCanceledException>(() => network.CompleteConnection(control));
        using var later = new Socket(family, SocketType.Stream, ProtocolType.Tcp);
        Assert.ThrowsAny<OperationCanceledException>(() => network.Configure(later));
        Assert.Null(later.LocalEndPoint);
    }

    [Fact]
    public void SelectedSourceMustBelongToChosenInterfaceRatherThanFirstAddressOrAnotherInterface()
    {
        var first = IPAddress.Parse("192.0.2.1");
        var selected = IPAddress.Parse("198.51.100.1");
        var otherInterface = IPAddress.Parse("203.0.113.1");
        IPAddress[] selectedInterface = [first, selected];
        Assert.Equal(selected, NearbyNetworkBinding.ValidateSelectedAddress(selected,
            AddressFamily.InterNetwork, 7, selectedInterface));
        Assert.Throws<IOException>(() => NearbyNetworkBinding.ValidateSelectedAddress(otherInterface,
            AddressFamily.InterNetwork, 7, selectedInterface));
        Assert.Throws<IOException>(() => NearbyNetworkBinding.ValidateSelectedAddress(IPAddress.IPv6Loopback,
            AddressFamily.InterNetwork, 7, selectedInterface));
    }

    [Fact]
    public void Ipv6SelectedSourceRetainsGlobalAddressAndValidatesLinkLocalScope()
    {
        var linkLocal = IPAddress.Parse("fe80::1");
        var global = IPAddress.Parse("2001:db8:1::1");
        IPAddress[] selectedInterface = [linkLocal, global];
        Assert.Equal(global, NearbyNetworkBinding.ValidateSelectedAddress(global,
            AddressFamily.InterNetworkV6, 7, selectedInterface));
        var scoped = NearbyNetworkBinding.ValidateSelectedAddress(linkLocal,
            AddressFamily.InterNetworkV6, 7, selectedInterface);
        Assert.Equal(7, scoped.ScopeId);
        Assert.Equal(scoped, NearbyNetworkBinding.ValidateSelectedAddress(
            new IPAddress(linkLocal.GetAddressBytes(), 7), AddressFamily.InterNetworkV6, 7, selectedInterface));
        Assert.Throws<IOException>(() => NearbyNetworkBinding.ValidateSelectedAddress(
            new IPAddress(linkLocal.GetAddressBytes(), 8), AddressFamily.InterNetworkV6, 7, selectedInterface));
        Assert.Throws<IOException>(() => NearbyNetworkBinding.ValidateSelectedAddress(
            IPAddress.Parse("2001:db8:2::1"), AddressFamily.InterNetworkV6, 7, selectedInterface));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstTcpSuccessGetsOneHelloAndNeverFallsBack(bool validHello)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var fallback = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        fallback.Start();
        var candidates = new[] { LocalCandidate(((IPEndPoint)listener.LocalEndpoint).Port),
            LocalCandidate(((IPEndPoint)fallback.LocalEndpoint).Port) };
        ReceiverEndpoint? confirmed = null;
        using var setup = new NearbyConnectionSetup(Group(candidates), null);
        var run = new SenderSession
        {
            NearbySetup = setup,
            ReceiverConfirmed = endpoint => confirmed = endpoint
        }.RunAsync(setup.InitialEndpoint, new(EnableVideo: false, EnableAudio: true), null, _ => { },
            limit.Token, new UnusedAudio());
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(peer.GetStream(), limit.Token)).Type);
        var reply = validHello ? JsonData.Object(("role", "receiver"), ("name", "fixture"),
            ("versions", JsonData.Value(new[] { Wire.Version })),
            ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2),
            ("videoClockVersion", 1), ("audioOnlyVersion", 1),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue)) : JsonData.Object(("role", "invalid"));
        await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, 0, reply), limit.Token);
        if (validHello)
        {
            var request = await Wire.ReadAsync(peer.GetStream(), limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Reject, request.Session,
                JsonData.Object(("code", "NOT_READY"), ("message", "Fixture rejection."))), limit.Token);
        }
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        if (validHello)
        {
            Assert.NotNull(confirmed);
            Assert.Equal(candidates[0].Endpoint.Address, confirmed.Address);
            Assert.Equal(candidates[0].Endpoint.Port, confirmed.Port);
        }
        else Assert.Null(confirmed);
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1].AsMemory(), limit.Token));
        Assert.False(listener.Pending());
        Assert.False(fallback.Pending());
    }

    [Fact]
    public async Task RecoveryHandoffCannotRenewExpiredAbsoluteSetupDeadline()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, limit.Token);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => RecoverySender.RunWithIntakeObservationAsync(
            Candidate(((IPEndPoint)listener.LocalEndpoint).Port).Endpoint,
            new(EnableVideo: false, EnableAudio: true), null, new UnusedAudio(), _ => { }, 1,
            client.GetStream(), limit.Token, liveDiagnosticBridge: null,
            setupDeadlineTimestamp: Stopwatch.GetTimestamp() - Stopwatch.Frequency));
        Assert.Contains("setup exceeded 10 seconds", error.Message);
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1].AsMemory(), limit.Token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Ipv6ExactAndAutoFallbackPreserveOptionalDiagnosticsAndConsentAfterNetworkLoss(
        bool automatic, bool diagnosticsAllowed)
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-nearby-consent-");
        try
        {
            await using var reports = new TelemetryReportWorker(new(directory.FullName));
            var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true)
                .WithRemoteLiveConsent(true, diagnosticsAllowed);
            var registry = new LiveTelemetryRegistry();
            var permission = registry.Enable(settings.AllowRemoteLiveDiagnostics);
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
                listener.Start();
                var ipv6 = LocalCandidate(((IPEndPoint)listener.LocalEndpoint).Port, AddressFamily.InterNetworkV6);
                using var setup = new NearbyConnectionSetup(Group([
                    LocalCandidate(((IPEndPoint)unavailable.LocalEndPoint!).Port), ipv6]), automatic ? null : ipv6);
                ReceiverEndpoint? confirmed = null;
                var run = new SenderSession(reports, liveTelemetry: registry)
                {
                    NearbySetup = setup,
                    ReceiverConfirmed = endpoint => confirmed = endpoint
                }.RunAsync(setup.InitialEndpoint, settings, null, _ => { }, limit.Token, new UnusedAudio());
                using var peer = await listener.AcceptTcpClientAsync(limit.Token);
                var hello = await Wire.ReadAsync(peer.GetStream(), limit.Token);
                Assert.Equal(MessageType.Hello, hello.Type);
                Assert.True(SessionTelemetryV2.Negotiated(hello.Json()));
                Assert.False(hello.Json().TryGetProperty("diagProxy", out _));
                Assert.Equal(diagnosticsAllowed, Assert.IsType<LiveTelemetryRegistry.Session>(registry.Current)
                    .DiagnosticRecordsConsentCurrent);
                await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, 0,
                    JsonData.Object(("role", "receiver"), ("name", "fixture"),
                        ("versions", JsonData.Value(new[] { Wire.Version })),
                        ("streamRecovery", true), ("streamRecoveryVersion", 2),
                        ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1), ("audioOnlyVersion", 1),
                        ("sessionTelemetry", SessionTelemetryV2.Capability()),
                        ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue))), limit.Token);
                var request = await Wire.ReadAsync(peer.GetStream(), limit.Token);
                Assert.Equal(MessageType.SessionRequest, request.Type);
                Assert.False(request.Json().TryGetProperty("diagProxy", out _));
                Assert.NotNull(confirmed);
                Assert.Equal(ipv6.Endpoint.Address, confirmed.Address);
                Assert.Equal(ipv6.Endpoint.Port, confirmed.Port);
                setup.InvalidateNetwork();
                var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
                Assert.Contains("network", error.Message);
                Assert.Null(registry.Current);
                var next = Assert.IsType<LiveTelemetryRegistry.Session>(registry.Begin(100));
                Assert.Equal(diagnosticsAllowed, next.DiagnosticRecordsConsentCurrent);
                registry.Retire(next);
            }
            finally { registry.Revoke(permission); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static ReceiverCandidate LocalCandidate(int port, AddressFamily family = AddressFamily.InterNetwork)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().First(item =>
            item.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        return new(new(family == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback,
                port, "Receiver", false),
            Assert.IsType<DiscoveryContext>(ReceiverDiscovery.CreateContext(adapter, family)),
            DateTimeOffset.UnixEpoch);
    }

    private static int LoopbackIndex(AddressFamily family = AddressFamily.InterNetwork)
    {
        var properties = NetworkInterface.GetAllNetworkInterfaces().First(item =>
            item.NetworkInterfaceType == NetworkInterfaceType.Loopback).GetIPProperties();
        return family == AddressFamily.InterNetwork
            ? properties.GetIPv4Properties().Index : properties.GetIPv6Properties().Index;
    }

    private sealed class UnusedAudio : IAudioSource
    {
        public System.Text.Json.Nodes.JsonNode Configuration => throw new InvalidOperationException("Setup must not configure audio.");
        public void BeginTransmission() => throw new InvalidOperationException("Setup must not start audio capture.");
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Setup must not start audio capture.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ReceiverCandidate Candidate(int port) =>
        new(new(IPAddress.Loopback, port, "Receiver", false), new("network", 1), DateTimeOffset.UnixEpoch);

    private static void Observe(ReceiverDirectory directory, IPAddress address, DiscoveryContext context, int port,
        string instanceId = "0123456789abcdef0123456789abcdef")
    {
        var payload = JsonData.Object(("protocol", "screencopy"), ("version", Wire.Version),
            ("name", "Receiver"), ("port", port), ("state", "available"), ("instanceId", instanceId),
            ("addresses", JsonData.Value(new[] { address.ToString() })));
        Assert.True(directory.Observe(Encoding.UTF8.GetBytes(payload.ToJsonString()), address, context, DateTimeOffset.UnixEpoch));
    }

    private static ReceiverGroup Group(IReadOnlyList<ReceiverCandidate> candidates) =>
        new("0123456789abcdef0123456789abcdef", "Receiver", false, null, candidates);
}
