using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class DiscoveryBroadcasterTests
{
    [Fact]
    public async Task DisplayedLanAddressesAreTheOnlyOfferSourcesAndSenderUsesIngressScope()
    {
        var candidates = new[]
        {
            (new ReceiverAddress(IPAddress.Parse("192.0.2.1"), "LAN", 12, true), NetworkInterfaceType.Ethernet),
            (new ReceiverAddress(IPAddress.Parse("fe80::1%12"), "LAN", 12, true), NetworkInterfaceType.Ethernet),
            (new ReceiverAddress(IPAddress.Parse("fd00::1"), "LAN", 12, true), NetworkInterfaceType.Ethernet)
        };
        var selected = ReceiverAddresses.SelectDisplayAddresses(candidates);
        if (!Socket.OSSupportsIPv6) return;
        await using var server = new ReceiverServer("Test", new UnavailablePlaybackFactory(), _ => { });
        server.Start(false);
        var sockets = new List<TestSocket>();
        using var broadcaster = new DiscoveryBroadcaster(_ => Assert.Fail("Unexpected failure"), source =>
        {
            var socket = new TestSocket(source);
            sockets.Add(socket);
            return socket;
        });
        await server.PublishAdvertisementAsync(broadcaster, selected);

        Assert.Equal(2, sockets.Count);
        var ipv6 = Assert.Single(sockets, socket => socket.Source.Address.IsIPv6LinkLocal);
        Assert.Equal(12, ipv6.Source.Address.ScopeId);
        Assert.Equal(12, Assert.Single(ipv6.Packets).Destination.Address.ScopeId);
        using var json = JsonDocument.Parse(ipv6.Packets[0].Payload);
        Assert.Equal(new[] { "192.0.2.1", "fe80::1" },
            json.RootElement.GetProperty("addresses").EnumerateArray().Select(value => value.GetString()));
        var context = new RedrainCast.Send.Core.DiscoveryContext("sender", 7, "sender LAN");
        var directory = new RedrainCast.Send.Core.ReceiverDirectory();
        var now = DateTimeOffset.UtcNow;
        Assert.True(RedrainCast.Send.Core.ReceiverDiscovery.ObserveDatagram(directory, ipv6.Packets[0].Payload,
            new(ipv6.Source.Address, 40000), ipv6.Packets[0].Destination.Address, context, now,
            ingressInterfaceIndex: 7));
        Assert.Equal(IPAddress.Parse("fe80::1%7"),
            Assert.Single(Assert.Single(directory.Snapshot(now)).Endpoints).Endpoint.Address);
    }

    [Fact]
    public async Task EveryRoundSendsTheFullSnapshotFromEverySourceAndReusesSockets()
    {
        var sources = Sources();
        var sockets = new List<TestSocket>();
        var payload = Discovery.Advertisement("Test", 27184, true, Guid.NewGuid().ToString("N"),
            addresses: sources.Select(item => item.Address).ToArray());
        var broadcaster = new DiscoveryBroadcaster(_ => Assert.Fail("Unexpected failure"), source =>
        {
            var socket = new TestSocket(source);
            sockets.Add(socket);
            return socket;
        });
        await broadcaster.PublishAsync(sources, payload, default);
        await broadcaster.PublishAsync(sources, payload, default);
        Assert.Equal(3, sockets.Count);
        Assert.All(sockets, socket =>
        {
            Assert.Equal(2, socket.Packets.Count);
            Assert.All(socket.Packets, packet => Assert.Same(payload, packet.Payload));
        });
        Assert.Equal(new IPEndPoint(Discovery.Ipv4MulticastAddress, Discovery.Port), sockets[0].Packets[0].Destination);
        Assert.All(sockets.Skip(1), socket =>
        {
            var destination = socket.Packets[0].Destination;
            Assert.Equal("ff12::d343:5243", new IPAddress(destination.Address.GetAddressBytes()).ToString());
            Assert.Equal(socket.Source.InterfaceIndex, destination.Address.ScopeId);
        });
        using var json = JsonDocument.Parse(payload);
        Assert.Equal(3, json.RootElement.GetProperty("addresses").GetArrayLength());
        broadcaster.Dispose();
        Assert.All(sockets, socket => Assert.True(socket.Disposed));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await broadcaster.PublishAsync(sources, payload, default));
    }

    [Fact]
    public async Task FailureDoesNotSkipOtherSourcesAndFailedSourceRetriesNextRound()
    {
        var sources = Sources();
        var failures = new List<SocketException>();
        var sockets = new List<TestSocket>();
        using var broadcaster = new DiscoveryBroadcaster(failures.Add, source =>
        {
            var socket = new TestSocket(source) { Fail = sockets.Count == 0 };
            sockets.Add(socket);
            return socket;
        });
        await broadcaster.PublishAsync(sources, [1], default);
        Assert.Single(failures);
        Assert.True(sockets[0].Disposed);
        Assert.All(sockets.Skip(1), socket => Assert.Single(socket.Packets));
        await broadcaster.PublishAsync(sources, [2], default);
        Assert.Equal(4, sockets.Count);
        Assert.Single(sockets[3].Packets);
        Assert.All(sockets.Skip(1).Take(2), socket => Assert.Equal(2, socket.Packets.Count));
    }

    [Fact]
    public async Task SocketCreationFailureDoesNotSkipOtherSources()
    {
        var sources = Sources();
        var failures = new List<SocketException>();
        var sockets = new List<TestSocket>();
        using var broadcaster = new DiscoveryBroadcaster(failures.Add, source =>
        {
            if (source == sources[0]) throw new SocketException((int)SocketError.AddressNotAvailable);
            var socket = new TestSocket(source);
            sockets.Add(socket);
            return socket;
        });
        await broadcaster.PublishAsync(sources, [1], default);
        Assert.Single(failures);
        Assert.Equal(2, sockets.Count);
        Assert.All(sockets, socket => Assert.Single(socket.Packets));
    }

    [Fact]
    public async Task OversizedSnapshotWarnsRetiresOffersAndRecoversOnTheNextValidSnapshot()
    {
        var notices = new List<ReceiverNotice>();
        await using var server = new ReceiverServer("Test", new UnavailablePlaybackFactory(), notices.Add,
            bindAddress: IPAddress.Any);
        server.Start(false);
        var sockets = new List<TestSocket>();
        using var broadcaster = new DiscoveryBroadcaster(_ => Assert.Fail("Unexpected failure"), source =>
        {
            var socket = new TestSocket(source);
            sockets.Add(socket);
            return socket;
        });
        var valid = new[] { new ReceiverAddress(IPAddress.Parse("192.0.2.1"), "Ethernet", 2, true) };
        await server.PublishAdvertisementAsync(broadcaster, valid);
        Assert.Single(sockets[0].Packets);
        var oversized = Enumerable.Range(1, 17)
            .Select(index => new ReceiverAddress(IPAddress.Parse($"192.0.2.{index}"), "Ethernet", 2, true)).ToArray();
        await server.PublishAdvertisementAsync(broadcaster, oversized);
        Assert.True(sockets[0].Disposed);
        Assert.Contains(notices, notice => notice.State == "Discovery warning" &&
            notice.Detail.Contains("16 addresses") && notice.Detail.Contains("Manual TCP"));
        Assert.DoesNotContain(notices, notice => notice.State == "Discovery failed");
        Assert.InRange(server.Port, 1, 65535);
        await server.PublishAdvertisementAsync(broadcaster, valid);
        Assert.Equal(2, sockets.Count);
        Assert.Single(sockets[1].Packets);
        using var json = JsonDocument.Parse(sockets[1].Packets[0].Payload);
        Assert.Equal(server.Port, json.RootElement.GetProperty("port").GetInt32());
        Assert.Equal("192.0.2.1", Assert.Single(json.RootElement.GetProperty("addresses").EnumerateArray()).GetString());
    }

    [Fact]
    public void JitteredOfferIntervalsStayNearTwoSecondsAndRecoverOneMissWithinFiveSeconds()
    {
        var random = new Random(14);
        var intervals = Enumerable.Range(0, 1000).Select(_ => Discovery.NextOfferInterval(random)).ToArray();
        Assert.True(intervals.Distinct().Count() > 1);
        Assert.All(intervals, interval => Assert.InRange(interval.TotalSeconds, 1.8, 2.2));
        Assert.All(intervals.Zip(intervals.Skip(1)), pair =>
            Assert.True((pair.First + pair.Second).TotalSeconds < 5));
    }

    [Fact]
    public async Task InterfaceReplacementAndRemovalRetireSockets()
    {
        var sockets = new List<TestSocket>();
        using var broadcaster = new DiscoveryBroadcaster(_ => Assert.Fail("Unexpected failure"), source =>
        {
            var socket = new TestSocket(source);
            sockets.Add(socket);
            return socket;
        });
        var source = Sources()[0];
        await broadcaster.PublishAsync([source], [1], default);
        await broadcaster.PublishAsync([source with { InterfaceIndex = 99 }], [1], default);
        Assert.True(sockets[0].Disposed);
        Assert.False(sockets[1].Disposed);
        await broadcaster.PublishAsync([], [], default);
        Assert.True(sockets[1].Disposed);
    }

    [Fact]
    public async Task OversizedOrCanceledOffersDoNotCreateSockets()
    {
        using var broadcaster = new DiscoveryBroadcaster(_ => Assert.Fail("Unexpected failure"),
            _ => throw new InvalidOperationException("Unexpected socket creation"));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await broadcaster.PublishAsync([], new byte[1025], default));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await broadcaster.PublishAsync(Enumerable.Repeat(Sources()[0], 17).ToArray(), [], default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await broadcaster.PublishAsync(Sources(), [], new CancellationToken(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeSocketIsSourceBoundWithOneHopAndBroadcastDisabled(bool ipv6)
    {
        if (ipv6 && !Socket.OSSupportsIPv6) return;
        var source = new ListenerAddress(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);
        using var socket = DiscoveryBroadcaster.CreateSocket(source);
        Assert.Equal(source.Address, ((IPEndPoint)socket.Client.LocalEndPoint!).Address);
        Assert.False(socket.EnableBroadcast);
        Assert.Equal(1, (int)socket.Client.GetSocketOption(ipv6 ? SocketOptionLevel.IPv6 : SocketOptionLevel.IP,
            SocketOptionName.MulticastTimeToLive)!);
    }

    private static ListenerAddress[] Sources() =>
    [
        new(IPAddress.Parse("192.0.2.1"), InterfaceIndex: 2),
        new(IPAddress.Parse("fd00::1"), InterfaceIndex: 3),
        new(IPAddress.Parse("2001:db8::1"), InterfaceIndex: 3)
    ];

    private sealed class TestSocket(ListenerAddress source) : DiscoveryBroadcaster.IOfferSocket
    {
        public ListenerAddress Source { get; } = source;
        public bool Disposed { get; private set; }
        public bool Fail { get; init; }
        public List<(byte[] Payload, IPEndPoint Destination)> Packets { get; } = [];
        public ValueTask SendAsync(byte[] payload, IPEndPoint destination, CancellationToken token)
        {
            if (Fail) throw new SocketException((int)SocketError.NetworkUnreachable);
            Packets.Add((payload, destination));
            return ValueTask.CompletedTask;
        }
        public void Dispose() => Disposed = true;
    }
}
