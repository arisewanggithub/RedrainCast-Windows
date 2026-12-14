using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using RedrainCast.Core;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class SessionTests
{
    [Theory]
    [InlineData(CastRole.Sending)]
    [InlineData(CastRole.Receiving)]
    public void SessionRolesAreExclusiveAndLeasesAreIdempotent(CastRole role)
    {
        var roles = new SessionRoles();
        var first = roles.TryAcquire(role);
        Assert.NotNull(first);
        Assert.Equal(role, roles.Role);
        Assert.Null(roles.TryAcquire(CastRole.Sending));
        Assert.Null(roles.TryAcquire(CastRole.Receiving));
        first.Dispose();
        Assert.Equal(CastRole.Idle, roles.Role);
        using var next = roles.TryAcquire(CastRole.Receiving);
        Assert.NotNull(next);
        first.Dispose();
        Assert.Equal(CastRole.Receiving, roles.Role);
    }

    [Fact]
    public async Task SimultaneousIncomingAndOutgoingAttemptsHaveExactlyOneWinner()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var roles = new SessionRoles();
            using var start = new ManualResetEventSlim();
            var send = Task.Run(() => { start.Wait(); return roles.TryAcquire(CastRole.Sending); });
            var receive = Task.Run(() => { start.Wait(); return roles.TryAcquire(CastRole.Receiving); });
            start.Set();
            var leases = await Task.WhenAll(send, receive);
            Assert.Single(leases.OfType<IDisposable>());
            foreach (var lease in leases) lease?.Dispose();
            Assert.Equal(CastRole.Idle, roles.Role);
        }
    }

    [Theory]
    [InlineData("192.168.1.42 : 27184", "192.168.1.42:27184")]
    [InlineData(" 192.168.1.42:27184 ", "192.168.1.42:27184")]
    [InlineData("[::1] : 27184", "[::1]:27184")]
    public void DisplayHasSpacesButCopyIsCanonical(string input, string canonical)
    {
        var endpoint = EndpointText.Parse(input);
        Assert.Equal(canonical, EndpointText.Format(endpoint.Address, endpoint.Port, false));
        Assert.Contains(" : ", EndpointText.Format(endpoint.Address, endpoint.Port));
    }

    [Theory]
    [InlineData("fe80::1%12", "[fe80::1] : 27184", "[fe80::1]:27184")]
    [InlineData("fe80::1%4294967295", "[fe80::1] : 27184", "[fe80::1]:27184")]
    [InlineData("2001:db8::1%12", "[2001:db8::1] : 27184", "[2001:db8::1]:27184")]
    [InlineData("fd00::1%12", "[fd00::1] : 27184", "[fd00::1]:27184")]
    [InlineData("fe80::1", "[fe80::1] : 27184", "[fe80::1]:27184")]
    [InlineData("::1", "[::1] : 27184", "[::1]:27184")]
    [InlineData("192.0.2.1", "192.0.2.1 : 27184", "192.0.2.1:27184")]
    public void LocalAddressDisplayAndCopyOmitScopeWithoutChangingInternalEndpoint(
        string input, string expectedDisplay, string expectedCopy)
    {
        var address = IPAddress.Parse(input);
        var canonical = EndpointText.Format(address, 27184, false);

        Assert.Equal(expectedDisplay, EndpointText.FormatLocalAddress(address, 27184));
        var copy = EndpointText.FormatLocalAddress(address, 27184, false);
        Assert.Equal(expectedCopy, copy);
        var copied = EndpointText.Parse(copy);
        Assert.Equal(address.GetAddressBytes(), copied.Address.GetAddressBytes());
        Assert.Equal(expectedDisplay, EndpointText.Format(copied.Address, copied.Port));
        Assert.Equal(input, address.ToString());
        Assert.Equal(canonical, EndpointText.Format(address, 27184, false));
        Assert.Equal(address, EndpointText.Parse(canonical).Address);
    }

    [Fact]
    public void IdenticalLocalAddressDisplaysKeepDistinctScopedIdentitiesAndAdapterLabels()
    {
        var first = IPAddress.Parse("fe80::1%12");
        var second = IPAddress.Parse("fe80::1%13");
        var firstKey = Discovery.DisplayEndpoint(first, 27184);
        var secondKey = Discovery.DisplayEndpoint(second, 27184);
        var state = new ReceiverUiState().Apply(new("Listening", "snapshot",
            [firstKey, secondKey, firstKey],
            new Dictionary<string, string> { [firstKey] = "Ethernet", [secondKey] = "Wi-Fi" }));

        Assert.Equal(2, state.Addresses.Count);
        Assert.Equal("Ethernet", state.AdapterLabels[firstKey]);
        Assert.Equal("Wi-Fi", state.AdapterLabels[secondKey]);
        Assert.Equal(EndpointText.FormatLocalAddress(first, 27184),
            EndpointText.FormatLocalAddress(second, 27184));
        Assert.NotEqual(firstKey, secondKey);
    }

    [Theory]
    [InlineData("2001:db8::1%12", "2001:db8::1", "2001:db8::1%73")]
    [InlineData("fd00::1%12", "fd00::1", "fd00::1%73")]
    [InlineData("fe80::1%12", "fe80::1", "fe80::1%73")]
    [InlineData("192.0.2.1", "192.0.2.1", "192.0.2.1")]
    public void DiscoveryWireOmitsReceiverScopeAndSenderMatchesSourceBytes(
        string receiverLiteral, string wireLiteral, string senderSourceLiteral)
    {
        var receiverAddress = IPAddress.Parse(receiverLiteral);
        var payload = Discovery.Advertisement("Test", 27184, false,
            "0123456789abcdef0123456789abcdef", addresses: [receiverAddress]);
        using var json = System.Text.Json.JsonDocument.Parse(payload);
        Assert.Equal(wireLiteral,
            Assert.Single(json.RootElement.GetProperty("addresses").EnumerateArray()).GetString());
        var source = IPAddress.Parse(senderSourceLiteral);
        var context = new RedrainCast.Send.Core.DiscoveryContext("sender-network", 7, "Sender adapter");
        var directory = new RedrainCast.Send.Core.ReceiverDirectory();
        var destination = source.AddressFamily == AddressFamily.InterNetwork
            ? RedrainCast.Send.Core.ReceiverDiscovery.IPv4Group : RedrainCast.Send.Core.ReceiverDiscovery.IPv6Group;

        Assert.True(RedrainCast.Send.Core.ReceiverDiscovery.ObserveDatagram(directory, payload,
            new IPEndPoint(source, 40000), destination, context, DateTimeOffset.UtcNow, ingressInterfaceIndex: 7));

        var candidate = Assert.Single(Assert.Single(directory.Snapshot(DateTimeOffset.UtcNow)).Endpoints);
        Assert.Equal(source.IsIPv6LinkLocal
            ? new IPAddress(source.GetAddressBytes(), context.InterfaceIndex) : source, candidate.Endpoint.Address);
        Assert.Equal(context, candidate.Context);
        Assert.Equal(receiverLiteral, receiverAddress.ToString());
    }

    [Fact]
    public void LinkLocalAdvertisementRequiresMatchingSourceAndHidesOwnIdentity()
    {
        var identity = "0123456789abcdef0123456789abcdef";
        var payload = Discovery.Advertisement("Test", 27184, false, identity,
            addresses: [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("fe80::1%12")]);
        var context = new RedrainCast.Send.Core.DiscoveryContext("sender-network", 7, "Sender adapter");
        var directory = new RedrainCast.Send.Core.ReceiverDirectory();
        var now = DateTimeOffset.UtcNow;
        Assert.True(RedrainCast.Send.Core.ReceiverDiscovery.ObserveDatagram(directory, payload,
            new IPEndPoint(IPAddress.Parse("fe80::1%12"), 40000),
            RedrainCast.Send.Core.ReceiverDiscovery.IPv6Group, context, now, ingressInterfaceIndex: 7));
        Assert.Equal(IPAddress.Parse("fe80::1%7"),
            Assert.Single(Assert.Single(directory.Snapshot(now)).Endpoints).Endpoint.Address);
        Assert.Throws<RedrainCast.Send.Core.ProtocolException>(() =>
            RedrainCast.Send.Core.ReceiverDiscovery.ObserveDatagram(directory, payload,
                new IPEndPoint(IPAddress.Parse("fe80::2%7"), 40000),
                RedrainCast.Send.Core.ReceiverDiscovery.IPv6Group, context, now, ingressInterfaceIndex: 7));
        var self = new RedrainCast.Send.Core.ReceiverDirectory(identity);
        Assert.False(RedrainCast.Send.Core.ReceiverDiscovery.ObserveDatagram(self, payload,
            new IPEndPoint(IPAddress.Parse("fe80::1%12"), 40000),
            RedrainCast.Send.Core.ReceiverDiscovery.IPv6Group, context, now, ingressInterfaceIndex: 7));
        Assert.Empty(self.Snapshot(now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.42")]
    [InlineData("hostname:27184")]
    [InlineData("192.168.1.42 : 0")]
    [InlineData("192.168.1.42 : 65536")]
    [InlineData("0.0.0.0:27184")]
    [InlineData("255.255.255.255:27184")]
    [InlineData("224.0.0.1:27184")]
    [InlineData("::1:27184")]
    public void InvalidManualDestinationsExplainTheProblem(string input) =>
        Assert.Throws<ArgumentException>(() => EndpointText.Parse(input));

    [Fact]
    public async Task RealReceiverRejectsIncomingRequestWhileOutgoingRoleIsReserved()
    {
        var roles = new SessionRoles();
        using var outgoing = roles.TryAcquire(CastRole.Sending);
        var opened = false;
        await using var receiver = new ReceiverServer("RedrainCast test", new TestFactory(() => opened = true), _ => { },
            0, IPAddress.Loopback, () => roles.TryAcquire(CastRole.Receiving));
        receiver.Start(false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, receiver.Port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0,
            new { role = "sender", versions = new[] { 4 }, name = "Other",
                streamRecovery = true, streamRecoveryVersion = 2, audioRecoveryCommitRevision = 2 }), deadline.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(stream, deadline.Token)).Type);
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, new { }), deadline.Token);
        var reply = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.Reject, reply.Type);
        Assert.Equal("BUSY", JsonObject.Text(reply.Object(), "code"));
        Assert.False(opened);
        Assert.Equal(CastRole.Sending, roles.Role);
    }

    [Fact]
    public async Task RejectedRecoveryPreflightLeavesIncomingRoleAvailable()
    {
        var roles = new SessionRoles();
        var notices = new System.Collections.Concurrent.ConcurrentQueue<ReceiverNotice>();
        await using var receiver = new ReceiverServer("RedrainCast test", new UnavailablePlaybackFactory(), notices.Enqueue,
            0, IPAddress.Loopback, () => roles.TryAcquire(CastRole.Receiving));
        receiver.Start(false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, receiver.Port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0,
            new { role = "sender", versions = new[] { 4 }, name = "Other", audioRecoveryCommitRevision = 2 }), deadline.Token);
        var response = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.Reject, response.Type);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(response.Object(), "code"));
        Assert.Equal(CastRole.Idle, roles.Role);
        using var sending = roles.TryAcquire(CastRole.Sending);
        Assert.NotNull(sending);
    }

    [Fact]
    public void HomeHasOneDevicePickerAndNoManualListenerOrRefreshControls()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "MainWindow.xaml"));
        var clicks = document.Descendants().Select(element => element.Attribute("Click")?.Value).OfType<string>().ToArray();
        Assert.DoesNotContain(clicks, value => value.Contains("Refresh", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("StopReceiving", StringComparison.Ordinal) || value.Contains("StartReceiving", StringComparison.Ordinal));
        Assert.DoesNotContain(document.Descendants(), element => element.Name.LocalName == "ToggleSwitch");
        var name = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var receivers = Assert.Single(document.Descendants(), element => element.Attribute(name)?.Value == "ReceiverList");
        var selector = Assert.Single(document.Descendants(), element => element.Name.LocalName == "ComboBox");
        Assert.Contains(selector, receivers.Descendants());
        Assert.Equal("{x:Bind AddressChoices, Mode=OneWay}", selector.Attribute("ItemsSource")?.Value);
        Assert.Contains(document.Descendants(), element => element.Attribute(name)?.Value == "ReadinessTitle" &&
            int.Parse(element.Attribute("FontSize")!.Value) >= 24);
    }

    private sealed class TestFactory(Action open) : IPlaybackFactory
    {
        public string Description => "Admission test";
        public bool SupportsStreamRecovery => true;
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken)
        {
            open();
            return ValueTask.FromException<IPlayback>(new InvalidOperationException("Should not be reached."));
        }
    }
}
