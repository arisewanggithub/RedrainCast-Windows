using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class ReceiverDirectoryTests
{
    private const string Identity = "0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly DiscoveryContext Context = new("network", 7, "Ethernet");
    private static readonly IPAddress Source = IPAddress.Parse("192.0.2.1");

    private static JsonObject Packet(string identity = Identity, int port = 50000) => new()
    {
        ["protocol"] = "screencopy", ["version"] = 4, ["name"] = "Receiver",
        ["port"] = port, ["state"] = "available", ["instanceId"] = identity,
        ["addresses"] = new JsonArray("192.0.2.1", "2001:db8::1")
    };

    private static byte[] Bytes(JsonObject packet) => Encoding.UTF8.GetBytes(packet.ToJsonString());

    [Theory]
    [InlineData("protocol")]
    [InlineData("version")]
    [InlineData("name")]
    [InlineData("port")]
    [InlineData("state")]
    [InlineData("instanceId")]
    [InlineData("addresses")]
    public void RequiredFieldsCannotBeOmitted(string field)
    {
        var packet = Packet();
        packet.Remove(field);
        Assert.Throws<ProtocolException>(() => new ReceiverDirectory().Observe(Bytes(packet), Source, Context, Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("{01234567-89ab-cdef-0123-456789abcdef}")]
    public void IdentityMustUseWireGuidFormat(string identity) =>
        Assert.Throws<ProtocolException>(() =>
            new ReceiverDirectory().Observe(Bytes(Packet(identity)), Source, Context, Now));

    [Fact]
    public void GuidGroupingNormalizesCaseAndHidesSelfAcrossAddresses()
    {
        var directory = new ReceiverDirectory();
        directory.Observe(Bytes(Packet(Identity.ToUpperInvariant())), Source, Context, Now);
        directory.Observe(Bytes(Packet()), IPAddress.Parse("2001:db8::1"), Context, Now);
        var group = Assert.Single(directory.Snapshot(Now));
        Assert.Equal(Identity, group.InstanceId);
        Assert.Equal(2, group.Endpoints.Count);
        var self = new ReceiverDirectory(Identity.ToUpperInvariant());
        Assert.False(self.Observe(Bytes(Packet()), Source, Context, Now));
        Assert.Empty(self.Snapshot(Now));
    }

    [Fact]
    public void StandardAndHyphenatedGuidsAreEquivalentForGroupingAndSelfHide()
    {
        var hyphenated = Guid.ParseExact(Identity, "N").ToString("D").ToUpperInvariant();
        var directory = new ReceiverDirectory();
        directory.Observe(Bytes(Packet(hyphenated)), Source, Context, Now);
        directory.Observe(Bytes(Packet()), IPAddress.Parse("2001:db8::1"), Context, Now);
        var group = Assert.Single(directory.Snapshot(Now));
        Assert.Equal(Identity, group.InstanceId);
        Assert.Equal(2, group.Endpoints.Count);
        Assert.All(group.Endpoints, item => Assert.Equal(Identity, item.Endpoint.InstanceId));
        var self = new ReceiverDirectory(hyphenated);
        Assert.False(self.Observe(Bytes(Packet()), Source, Context, Now));
        Assert.False(self.Observe(Bytes(Packet(hyphenated)), Source, Context, Now));
        Assert.Empty(self.Snapshot(Now));
    }

    [Fact]
    public void OnlyObservedSourceCreatesCandidateAndItMustBelongToAddressList()
    {
        var directory = new ReceiverDirectory();
        Assert.Throws<ProtocolException>(() => directory.Observe(Bytes(Packet()),
            IPAddress.Parse("192.0.2.2"), Context, Now));
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        var candidate = Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints);
        Assert.Equal(Source, candidate.Endpoint.Address);
        Assert.Equal(Context.NetworkId, candidate.Endpoint.NetworkKey);
        Assert.Equal(Context.InterfaceName, candidate.Endpoint.InterfaceName);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.1")]
    [InlineData("2001:db8::1%7")]
    [InlineData(" 192.0.2.1")]
    public void EveryAdvertisedAddressMustBeZoneFreeNumericLiteral(string invalid)
    {
        var packet = Packet();
        packet["addresses"] = new JsonArray("192.0.2.1", invalid);
        Assert.Throws<ProtocolException>(() => new ReceiverDirectory().Observe(Bytes(packet), Source, Context, Now));
    }

    [Fact]
    public void OrderingIsIpv4ThenIpv6AndStableAcrossContexts()
    {
        var directory = new ReceiverDirectory();
        directory.Observe(Bytes(Packet()), IPAddress.Parse("2001:db8::1"), Context, Now);
        directory.Observe(Bytes(Packet()), Source, Context with { NetworkId = "z" }, Now);
        directory.Observe(Bytes(Packet()), Source, Context with { NetworkId = "a" }, Now);
        var endpoints = Assert.Single(directory.Snapshot(Now)).Endpoints;
        Assert.Equal(new[] { "a", "z", "network" }, endpoints.Select(item => item.Context.NetworkId));
        Assert.Equal(IPAddress.Parse("2001:db8::1"), endpoints[2].Endpoint.Address);
    }

    [Fact]
    public void TtlRefreshAndPortReplacementAreScopedToSourceAndContext()
    {
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        directory.Observe(Bytes(Packet()), Source, Context with { InterfaceIndex = 8 }, Now);
        var old = Assert.Single(directory.Snapshot(Now)).Endpoints[0];
        clock.Elapsed = TimeSpan.FromSeconds(1);
        directory.Observe(Bytes(Packet(port: 50001)), Source, Context, Now.AddSeconds(1));
        var updated = Assert.Single(directory.Snapshot(Now)).Endpoints;
        Assert.Equal(2, updated.Count);
        Assert.Contains(updated, item => item.Endpoint.Port == 50001);
        Assert.False(old.Matches(updated.Single(item => item.Endpoint.Port == 50001)));
        clock.Elapsed = TimeSpan.FromMilliseconds(4999);
        Assert.Equal(2, Assert.Single(directory.Snapshot(Now.AddMilliseconds(4999))).Endpoints.Count);
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.Equal(50001, Assert.Single(Assert.Single(directory.Snapshot(Now.AddSeconds(5))).Endpoints).Endpoint.Port);
        clock.Elapsed = TimeSpan.FromSeconds(6);
        Assert.Empty(directory.Snapshot(Now.AddSeconds(6)));
        Assert.Equal(2, updated.Count);
    }

    [Fact]
    public void RemovingContextPreservesOtherNetwork()
    {
        var directory = new ReceiverDirectory();
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        var other = Context with { NetworkId = "other" };
        directory.Observe(Bytes(Packet()), Source, other, Now);
        directory.RemoveContext(Context);
        Assert.Equal(other, Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints).Context);
        Assert.False(directory.Observe(Bytes(Packet()), Source, Context, Now));
    }

    [Fact]
    public void ExpiryUsesOnlyMonotonicTimeEvenWhenWallClockJumps()
    {
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        Assert.Single(directory.Snapshot(Now.AddYears(10)));
        clock.Elapsed = TimeSpan.FromMilliseconds(4999);
        Assert.Single(directory.Snapshot(Now.AddYears(-10)));
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.Empty(directory.Snapshot(Now.AddYears(-10)));
    }

    [Fact]
    public void LiveValidationRejectsExpiredChangedAndBusyObservations()
    {
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        var candidate = Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints);
        Assert.True(directory.IsCurrentAvailable(Identity, candidate));

        var busy = Packet();
        busy["state"] = "busy";
        directory.Observe(Bytes(busy), Source, Context, Now);
        Assert.False(directory.IsCurrentAvailable(Identity, candidate));
        directory.Observe(Bytes(Packet(port: 50001)), Source, Context, Now);
        Assert.False(directory.IsCurrentAvailable(Identity, candidate));

        directory.Observe(Bytes(Packet()), Source, Context, Now);
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.False(directory.IsCurrentAvailable(Identity, candidate));
    }

    [Fact]
    public void LiveValidationRejectsConflictingIdentityUntilItsObservationExpires()
    {
        const string other = "fedcba9876543210fedcba9876543210";
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        var candidate = Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints);
        directory.Observe(Bytes(Packet(other)), Source, Context, Now);
        Assert.False(directory.IsCurrentAvailable(Identity, candidate));

        clock.Elapsed = TimeSpan.FromSeconds(1);
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.True(directory.IsCurrentAvailable(Identity, candidate));
        Assert.False(directory.IsCurrentAvailable(other, candidate));
    }

    [Fact]
    public void LiveValidationRequiresOriginalContextAndDoesNotConfuseOtherPortsOrNetworks()
    {
        const string other = "fedcba9876543210fedcba9876543210";
        var directory = new ReceiverDirectory();
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        var candidate = Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints);
        directory.Observe(Bytes(Packet(other, port: 50001)), Source, Context, Now);
        directory.Observe(Bytes(Packet(other)), Source, Context with { InterfaceIndex = 8 }, Now);
        Assert.True(directory.IsCurrentAvailable(Identity, candidate));
        Assert.False(directory.IsCurrentAvailable(Identity,
            candidate with { Context = candidate.Context with { Generation = 1 } }));
        directory.RemoveContext(Context);
        Assert.False(directory.IsCurrentAvailable(Identity, candidate));
    }

    [Fact]
    public void NetworkLossAndReactivationFenceOldContextsAndPendingUpdates()
    {
        var map = new DiscoveryInterfaceMap();
        var directory = new ReceiverDirectory();
        Assert.True(map.Update([Context], false, _ => { }));
        var first = map.Contexts[Context.InterfaceIndex];
        directory.UpdateContexts(map.Contexts.Values);
        directory.Observe(Bytes(Packet()), Source, first, Now);
        var snapshot = directory.Snapshot(Now);

        Assert.True(map.Update([], false, _ => { }));
        directory.UpdateContexts(map.Contexts.Values);
        Assert.Empty(directory.Snapshot(Now));
        Assert.False(directory.Observe(Bytes(Packet()), Source, first, Now));
        Assert.Single(snapshot);

        Assert.True(map.Update([Context], false, _ => { }));
        var replacement = map.Contexts[Context.InterfaceIndex];
        directory.UpdateContexts(map.Contexts.Values);
        Assert.NotEqual(first, replacement);
        Assert.False(directory.Observe(Bytes(Packet()), Source, first, Now));
        Assert.True(directory.Observe(Bytes(Packet()), Source, replacement, Now));
        Assert.False(snapshot[0].Endpoints[0].Matches(directory.Snapshot(Now)[0].Endpoints[0]));
    }

    [Fact]
    public void AmbiguousIndexRetiresItsCandidateWithoutHidingOtherInterfaces()
    {
        var map = new DiscoveryInterfaceMap();
        var directory = new ReceiverDirectory();
        var other = Context with { InterfaceIndex = 8 };
        var warnings = new List<string>();
        map.Update([Context, other], false, warnings.Add);
        directory.UpdateContexts(map.Contexts.Values);
        var original = map.Contexts[7];
        directory.Observe(Bytes(Packet()), Source, original, Now);
        directory.Observe(Bytes(Packet()), Source, map.Contexts[8], Now);
        map.Update([Context, Context with { NetworkId = "ambiguous" }, other], false, warnings.Add);
        directory.UpdateContexts(map.Contexts.Values);
        Assert.Single(warnings);
        Assert.False(map.Contexts.ContainsKey(7));
        Assert.False(directory.Observe(Bytes(Packet()), Source, original, Now));
        Assert.Equal(8, Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints).Context.InterfaceIndex);
        Assert.True(directory.Observe(Bytes(Packet()), Source, map.Contexts[8], Now));
        Assert.Equal(8, Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints).Context.InterfaceIndex);
    }

    [Fact]
    public void IdenticalInterfaceMetadataStillGetsNewGenerationAfterNetworkEvent()
    {
        var map = new DiscoveryInterfaceMap();
        map.Update([Context], false, _ => { });
        var first = map.Contexts[7];
        Assert.False(map.Update([Context], false, _ => { }));
        Assert.True(map.Update([Context], true, _ => { }));
        Assert.NotEqual(first.Generation, map.Contexts[7].Generation);
    }

    [Fact]
    public void ChangedNetworkSignatureFencesOnlyThatInterface()
    {
        var map = new DiscoveryInterfaceMap();
        var other = Context with { InterfaceIndex = 8 };
        map.Update([Context, other], false, _ => { });
        var first = map.Contexts[7];
        var unchanged = map.Contexts[8];
        map.Update([Context with { NetworkId = "new-network" }, other], false, _ => { });
        Assert.NotEqual(first.Generation, map.Contexts[7].Generation);
        Assert.Equal(unchanged, map.Contexts[8]);
    }

    [Fact]
    public void RetiredNetworkCannotSupplyGroupMetadataOrRefreshTtl()
    {
        var clock = new DiscoveryTestClock();
        var directory = new ReceiverDirectory(timeProvider: clock);
        var other = Context with { NetworkId = "other" };
        directory.UpdateContexts([Context, other]);
        directory.Observe(Bytes(Packet()), Source, Context, Now);
        clock.Elapsed = TimeSpan.FromSeconds(1);
        var busy = Packet();
        busy["state"] = "busy";
        directory.Observe(Bytes(busy), Source, other, Now);
        Assert.True(Assert.Single(directory.Snapshot(Now)).Busy);
        directory.UpdateContexts([Context]);
        Assert.False(directory.Observe(Bytes(busy), Source, other, Now));
        Assert.False(Assert.Single(directory.Snapshot(Now)).Busy);
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.Empty(directory.Snapshot(Now));
    }

    [Fact]
    public void SourceMembershipTreatsIpv4OctetsAsDecimalAndIpv6AsAddressBytes()
    {
        var packet = Packet();
        packet["addresses"] = new JsonArray("192.000.002.010", "2001:0db8:0:0:0:0:0:1");
        var directory = new ReceiverDirectory();
        Assert.True(directory.Observe(Bytes(packet), IPAddress.Parse("192.0.2.10"), Context, Now));
        Assert.True(directory.Observe(Bytes(packet), IPAddress.Parse("2001:db8::1"), Context, Now));
        Assert.Equal(2, Assert.Single(directory.Snapshot(Now)).Endpoints.Count);
    }

    [Fact]
    public void LinkLocalSourceScopeComesOnlyFromIngressContext()
    {
        var packet = Packet();
        packet["addresses"] = new JsonArray("fe80::1");
        var directory = new ReceiverDirectory();
        Assert.True(directory.Observe(Bytes(packet), IPAddress.Parse("fe80::1%99"), Context, Now));
        Assert.Equal(Context.InterfaceIndex,
            Assert.Single(Assert.Single(directory.Snapshot(Now)).Endpoints).Endpoint.Address.ScopeId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void PacketInformationMustMatchReceivingInterface(int ingressIndex)
    {
        var directory = new ReceiverDirectory();
        Assert.False(ReceiverDiscovery.ObserveDatagram(directory, Bytes(Packet()),
            new(Source, 40000), ReceiverDiscovery.IPv4Group, Context, Now,
            ingressInterfaceIndex: ingressIndex));
        Assert.Empty(directory.Snapshot(Now));
    }

    [Fact]
    public void LegacyEnvelopesUnicastAndBroadcastDoNotEnterDirectory()
    {
        var directory = new ReceiverDirectory();
        var packet = Packet();
        packet["version"] = 3;
        Assert.False(directory.Observe(Bytes(packet), Source, Context, Now));
        packet = Packet();
        packet.Remove("addresses");
        Assert.Throws<ProtocolException>(() => directory.Observe(Bytes(packet), Source, Context, Now));
        foreach (var destination in new[] { Source, IPAddress.Broadcast })
            Assert.False(ReceiverDiscovery.ObserveDatagram(directory, Bytes(Packet()),
                new(Source, 40000), destination, Context, Now));
        Assert.Empty(directory.Snapshot(Now));
        Assert.True(ReceiverDiscovery.ObserveDatagram(directory, Bytes(Packet()),
            new(Source, 40000), ReceiverDiscovery.IPv4Group, Context, Now));
        Assert.True(ReceiverDiscovery.ObserveDatagram(directory, Bytes(Packet()),
            new(IPAddress.Parse("2001:db8::1"), 40000), ReceiverDiscovery.IPv6Group, Context, Now));
    }

}

internal sealed class DiscoveryTestClock : TimeProvider
{
    public TimeSpan Elapsed { get; set; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Elapsed.Ticks;
}
