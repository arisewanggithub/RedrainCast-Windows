using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using Xunit;
using ReceiveWire = RedrainCast.Receive.Core.Wire;

namespace RedrainCast.Tests;

public sealed class DynamicReceiverTests
{
    [Fact]
    public async Task AssignedPortRemainsReadableDuringShutdown()
    {
        var server = new ReceiverServer("Shutdown", new UnavailablePlaybackFactory(), _ => { }, bindAddress: IPAddress.Loopback);
        Assert.Throws<InvalidOperationException>(() => server.Port);
        server.Start(false);
        var port = server.Port;
        await server.DisposeAsync();
        Assert.Equal(port, server.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-uuid")]
    public void MalformedIdentityIsRejectedExplicitly(string identity)
    {
        var packet = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = "screencopy", version = 4, name = "Invalid", port = 50432, state = "available",
            instanceId = identity, addresses = new[] { "192.0.2.1" }
        });
        Assert.Throws<RedrainCast.Send.Core.ProtocolException>(() =>
            new DiscoveryTable().Observe(packet, IPAddress.Parse("192.0.2.1"), DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task DefaultListenersHaveIndependentAssignedPortsAndAcceptConnections()
    {
        await using var first = new ReceiverServer("First", new UnavailablePlaybackFactory(), _ => { }, bindAddress: IPAddress.Loopback);
        await using var second = new ReceiverServer("Second", new UnavailablePlaybackFactory(), _ => { }, bindAddress: IPAddress.Loopback);
        first.Start(false);
        second.Start(false);
        Assert.InRange(first.Port, 1, 65535);
        Assert.InRange(second.Port, 1, 65535);
        Assert.NotEqual(first.Port, second.Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var server in new[] { first, second })
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            await ReceiveWire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0,
                new { role = "sender", versions = new[] { 4 }, name = "Dynamic port test", audioRecoveryCommitRevision = 2 }), timeout.Token);
            var response = await ReceiveWire.ReadAsync(client.GetStream(), timeout.Token);
            Assert.Equal(PacketType.Reject, response.Type);
            Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(response.Object(), "code"));
        }
    }

    [Fact]
    public async Task AdvertisementsUseActualPortsAndReplaceRetiredEndpointsByIdentity()
    {
        var id = Guid.NewGuid().ToString("N");
        await using var old = new ReceiverServer("Same instance", new UnavailablePlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback, instanceId: id);
        await using var current = new ReceiverServer("Same instance", new UnavailablePlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback, instanceId: id);
        old.Start(false);
        current.Start(false);
        var table = new DiscoveryTable();
        var now = DateTimeOffset.UtcNow;
        var source = IPAddress.Parse("192.0.2.1");
        byte[] Advertisement(int port) => RedrainCast.Receive.Core.Discovery.Advertisement(
            "Same instance", port, false, id, addresses: [source]);
        Assert.True(table.Observe(Advertisement(old.Port), source, now));
        Assert.Equal(old.Port, Assert.Single(table.Snapshot(now)).Port);
        Assert.True(table.Observe(Advertisement(current.Port), source, now));
        var endpoint = Assert.Single(table.Snapshot(now));
        Assert.Equal(current.Port, endpoint.Port);
        Assert.Equal(id, endpoint.InstanceId);
    }

    [Fact]
    public void IdentityUpdatesDoNotHideOtherInterfacesOrOtherLocalInstances()
    {
        var table = new DiscoveryTable();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid().ToString("N");
        var first = IPAddress.Parse("192.0.2.1");
        var second = IPAddress.Parse("192.0.2.2");
        byte[] Advertisement(string name, int port, string identity) =>
            RedrainCast.Receive.Core.Discovery.Advertisement(name, port, false, identity, addresses: [first, second]);
        table.Observe(Advertisement("First", 51000, id), first, now);
        table.Observe(Advertisement("First", 51000, id), second, now);
        table.Observe(Advertisement("Second", 52000, Guid.NewGuid().ToString("N")), first, now);
        table.Observe(Advertisement("First", 53000, id), first, now);
        var endpoints = table.Snapshot(now);
        Assert.Equal(3, endpoints.Count);
        Assert.Contains(endpoints, endpoint => endpoint.Address.Equals(second) && endpoint.Port == 51000);
        Assert.Contains(endpoints, endpoint => endpoint.Port == 52000);
        Assert.Contains(endpoints, endpoint => endpoint.Port == 53000);
    }

    [Fact]
    public void IndependentDirectoriesAcceptTheSameMulticastButNotBroadcast()
    {
        var source = IPAddress.Parse("192.0.2.1");
        var context = new DiscoveryContext("test-network", 7, "Ethernet");
        var now = DateTimeOffset.UnixEpoch;
        var packet = RedrainCast.Receive.Core.Discovery.Advertisement(
            "Receiver", 50000, false, Guid.NewGuid().ToString("N"), addresses: [source]);
        foreach (var directory in new[] { new ReceiverDirectory(), new ReceiverDirectory() })
        {
            Assert.False(ReceiverDiscovery.ObserveDatagram(directory, packet, new(source, 40000),
                IPAddress.Broadcast, context, now));
            Assert.Empty(directory.Snapshot(now));
            Assert.True(ReceiverDiscovery.ObserveDatagram(directory, packet, new(source, 40000),
                ReceiverDiscovery.IPv4Group, context, now));
            Assert.Equal(50000, Assert.Single(Assert.Single(directory.Snapshot(now)).Endpoints).Endpoint.Port);
        }
    }
}
