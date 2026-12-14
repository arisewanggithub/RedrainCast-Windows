using System.Net;
using System.Net.NetworkInformation;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverAddressTests
{
    [Fact]
    public void DisappearedHardwareLookupDoesNotDiscardHealthyAdapters()
    {
        var removed = new TestAdapter(NetworkInterfaceType.Ethernet, OperationalStatus.Up);
        var healthy = new TestAdapter(NetworkInterfaceType.Wireless80211, OperationalStatus.Up);
        var warnings = new List<NetworkInformationException>();
        var selected = new NetworkInterface[] { removed, healthy }.Where(adapter =>
            ReceiverAddresses.IsDisplayAdapter(adapter, current =>
                ReferenceEquals(current, removed) ? throw new NetworkInformationException(2) : true,
                warnings.Add)).ToArray();

        Assert.Same(healthy, Assert.Single(selected));
        Assert.Equal(2, Assert.Single(warnings).NativeErrorCode);
        Assert.True(ReceiverAddresses.IsDisplayAdapter(removed, _ => true, warnings.Add));
        Assert.Single(warnings);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(87)]
    public void UnexpectedHardwareLookupErrorsRemainVisible(int errorCode)
    {
        var adapter = new TestAdapter(NetworkInterfaceType.Ethernet, OperationalStatus.Up);
        var warnings = new List<NetworkInformationException>();

        var error = Assert.Throws<NetworkInformationException>(() =>
            ReceiverAddresses.IsDisplayAdapter(adapter, _ => throw new NetworkInformationException(errorCode), warnings.Add));

        Assert.Equal(errorCode, error.NativeErrorCode);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, OperationalStatus.Up, true, true)]
    [InlineData(NetworkInterfaceType.Wireless80211, OperationalStatus.Up, true, true)]
    [InlineData(NetworkInterfaceType.Wwanpp, OperationalStatus.Up, true, true)]
    [InlineData(NetworkInterfaceType.Wwanpp2, OperationalStatus.Up, true, true)]
    [InlineData(NetworkInterfaceType.Ethernet, OperationalStatus.Up, false, false)]
    [InlineData(NetworkInterfaceType.Wireless80211, OperationalStatus.Down, true, false)]
    [InlineData(NetworkInterfaceType.Loopback, OperationalStatus.Up, true, false)]
    [InlineData(NetworkInterfaceType.Tunnel, OperationalStatus.Up, true, false)]
    [InlineData(NetworkInterfaceType.Ppp, OperationalStatus.Up, true, false)]
    public void DisplayRequiresActiveHardwareAndExcludesTunnels(NetworkInterfaceType type,
        OperationalStatus status, bool hardware, bool expected)
    {
        var adapter = new TestAdapter(type, status);
        Assert.Equal(expected, ReceiverAddresses.IsDisplayAdapter(adapter, _ => hardware));
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet)]
    [InlineData(NetworkInterfaceType.Ethernet3Megabit)]
    [InlineData(NetworkInterfaceType.FastEthernetT)]
    [InlineData(NetworkInterfaceType.FastEthernetFx)]
    [InlineData(NetworkInterfaceType.GigabitEthernet)]
    [InlineData(NetworkInterfaceType.Wireless80211)]
    public void LanDisplayShowsOnlyLinkLocalIpv6WithoutChangingIpv4(NetworkInterfaceType type)
    {
        var ipv4 = Candidate("192.0.2.1");
        var linkLocal = Candidate("fe80::1%12");
        var addresses = new[] { ipv4, linkLocal, Candidate("2001:db8::1"), Candidate("fd00::1"),
            Candidate("::"), Candidate("::1"), Candidate("ff02::1"), Candidate("224.0.0.1") };

        var selected = ReceiverAddresses.SelectDisplayAddresses(addresses.Select(address => (address, type)));

        Assert.Equal(new[] { ipv4, linkLocal }, selected);
        Assert.Equal("[fe80::1%12] : 27184", Discovery.DisplayEndpoint(selected[1].Address, 27184));
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Wwanpp)]
    [InlineData(NetworkInterfaceType.Wwanpp2)]
    [InlineData(NetworkInterfaceType.Unknown)]
    public void OtherInterfaceTypesKeepPreviousIpv6Policy(NetworkInterfaceType type)
    {
        var addresses = new[] { Candidate("fe80::1%12"), Candidate("fd00::1"),
            Candidate("2001:db8::1"), Candidate("192.0.2.1") };

        Assert.Equal(ReceiverAddresses.SelectAddresses(addresses),
            ReceiverAddresses.SelectDisplayAddresses(addresses.Select(address => (address, type))));
    }

    [Fact]
    public void DisplayFiltersBeforeDeduplicatingAcrossInterfaceTypes()
    {
        var address = Candidate("2001:db8::1", "LAN");
        var cellular = address with { AdapterName = "Cellular" };

        Assert.Equal(new[] { cellular }, ReceiverAddresses.SelectDisplayAddresses(new[]
        {
            (address, NetworkInterfaceType.Ethernet), (cellular, NetworkInterfaceType.Wwanpp)
        }));
    }

    [Fact]
    public void AdvertisementUsesLanDisplaySelectionButSelfCheckRetainsHiddenAddresses()
    {
        var ipv4 = Candidate("192.0.2.1");
        var linkLocal = Candidate("fe80::1%12") with { InterfaceIndex = 12, SupportsMulticast = true };
        var ula = Candidate("fd00::1");
        var cellular = Candidate("2001:db8::1");
        var candidates = new[] { (ipv4, NetworkInterfaceType.Ethernet),
            (linkLocal, NetworkInterfaceType.Wireless80211), (ula, NetworkInterfaceType.Ethernet),
            (cellular, NetworkInterfaceType.Wwanpp) };

        var discovery = ReceiverAddresses.SelectDisplayAddresses(candidates);
        Assert.Equal(new[] { ipv4, cellular, linkLocal }, discovery);
        Assert.Contains(ula.Address, ReceiverAddresses.SelectSelfAddresses(candidates, discovery));
        Assert.Contains(linkLocal.Address, ReceiverAddresses.SelectSelfAddresses(candidates, discovery));
        using var advertisement = System.Text.Json.JsonDocument.Parse(Discovery.Advertisement(
            "Test", 27184, false, addresses: discovery.Select(item => item.Address).ToArray()));
        Assert.Equal(new[] { "192.0.2.1", "2001:db8::1", "fe80::1" },
            advertisement.RootElement.GetProperty("addresses").EnumerateArray().Select(item => item.GetString()));
        var sources = ReceiverAddresses.OfferSources(discovery, IPAddress.IPv6Any, true);
        Assert.Equal(linkLocal.Address, Assert.Single(sources).Address);
        Assert.Equal(12, sources[0].InterfaceIndex);
    }

    [Fact]
    public void KeepsOtherUnicastAddressesWithIpv4FirstAndStableLabels()
    {
        var addresses = new[]
        {
            Candidate("2001:db8::2", "Wi-Fi"),
            Candidate("fd00::1", "Ethernet"),
            Candidate("192.0.2.2", "Ethernet"),
            Candidate("169.254.1.2", "Ethernet"),
            Candidate("2001:db8::1", "Wi-Fi"),
            Candidate("192.0.2.1", "Wi-Fi"),
            Candidate("192.0.2.2", "Duplicate")
        };

        var selected = ReceiverAddresses.SelectAddresses(addresses);

        Assert.Equal(new[]
        {
            addresses[3], addresses[5], addresses[2], addresses[4], addresses[0], addresses[1]
        }, selected);
        Assert.Equal("[fd00::1] : 27184", Discovery.DisplayEndpoint(selected[^1].Address, 27184));
    }

    [Fact]
    public void HidesIpv6LinkLocalLoopbackAndUnspecifiedAddresses()
    {
        var selected = ReceiverAddresses.SelectAddresses(new[]
        {
            Candidate("fe80::1%12"), Candidate("fe80::2"), Candidate("::1"),
            Candidate("127.0.0.1"), Candidate("0.0.0.0"), Candidate("::"),
            Candidate("ff02::1"), Candidate("2001:db8::1234")
        });

        Assert.Equal(new[] { Candidate("2001:db8::1234") }, selected);
    }

    [Theory]
    [InlineData("0.0.0.1")]
    [InlineData("0.255.255.255")]
    [InlineData("192.0.0.0")]
    [InlineData("192.0.0.1")]
    [InlineData("192.0.0.2")]
    [InlineData("192.0.0.7")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.0.170")]
    [InlineData("192.0.0.171")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.255")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    public void HidesNonReceiverSpecialUseIpv4WithoutDiscardingUsableAddresses(string address)
    {
        var usable = Candidate("10.20.30.40");

        Assert.Equal(new[] { usable },
            ReceiverAddresses.SelectAddresses(new[] { Candidate(address), usable }));
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("10.20.30.40")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("169.254.1.2")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.2")]
    [InlineData("192.0.0.9")]
    [InlineData("192.0.0.10")]
    [InlineData("192.0.0.11")]
    [InlineData("192.0.0.169")]
    [InlineData("192.0.0.172")]
    [InlineData("192.0.0.255")]
    [InlineData("192.0.1.2")]
    [InlineData("192.31.196.1")]
    [InlineData("192.52.193.1")]
    [InlineData("192.175.48.1")]
    [InlineData("223.255.255.254")]
    public void KeepsNormalIpv4AndSpecialUseExceptionsRegardlessOfAdapterLabel(string address)
    {
        var candidate = Candidate(address, "IMS cellular Internet");

        Assert.Equal(new[] { candidate }, ReceiverAddresses.SelectAddresses(new[] { candidate }));
    }

    [Fact]
    public void DoesNotInferIpv6PrivacyOrServiceFromAddressShapePrefixOrAdapterLabel()
    {
        var addresses = new[]
        {
            Candidate("2001:db8:1::1", "Cellular IMS"),
            Candidate("2001:db8:1::abcd", "Cellular IMS"),
            Candidate("2001:db8:2::1234", "Cellular IMS"),
            Candidate("fd00::1234", "Cellular IMS"),
            Candidate("2001:db8:1::5678", "Other interface")
        };

        var selected = ReceiverAddresses.SelectAddresses(addresses);

        Assert.Equal(addresses.Length, selected.Count);
        Assert.All(addresses, address => Assert.Contains(address, selected));
        Assert.Equal(new[] { addresses[1] }, ReceiverAddresses.SelectAddresses(new[] { addresses[1] }));
    }

    [Fact]
    public void WindowsHardwareEnumerationProducesOnlyEligibleLocalCandidates()
    {
        if (!OperatingSystem.IsWindows()) return;

        var candidates = ReceiverAddresses.LocalCandidates();
        var local = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses.Select(item => item.Address))
            .ToHashSet();
        Assert.All(candidates, candidate => Assert.Contains(candidate.Address, local));
        Assert.Equal(candidates.Count, candidates.Select(candidate => candidate.Address).Distinct().Count());
    }

    private static ReceiverAddress Candidate(string address, string adapter = "Ethernet") =>
        new(IPAddress.Parse(address), adapter);

    [Fact]
    public void OfferSourcesRespectListenerCoverageAndMulticastWithoutChangingDisplayPolicy()
    {
        var candidates = ReceiverAddresses.SelectAddresses(new[]
        {
            Candidate("192.0.2.1") with { InterfaceIndex = 2, SupportsMulticast = true },
            Candidate("fd00::1") with { InterfaceIndex = 3, SupportsMulticast = true },
            Candidate("2001:db8::1") with { InterfaceIndex = 3, SupportsMulticast = true },
            Candidate("192.0.2.2"),
            Candidate("fe80::1") with { InterfaceIndex = 3, SupportsMulticast = true }
        });
        Assert.Equal(4, candidates.Count);
        Assert.Single(ReceiverAddresses.OfferSources(candidates, IPAddress.Any, false));
        Assert.Equal(2, ReceiverAddresses.OfferSources(candidates, IPAddress.IPv6Any, false).Count);
        Assert.Equal(3, ReceiverAddresses.OfferSources(candidates, IPAddress.IPv6Any, true).Count);
        Assert.Single(ReceiverAddresses.OfferSources(candidates, IPAddress.Parse("fd00::1"), false));
        Assert.Empty(ReceiverAddresses.OfferSources(candidates, IPAddress.Loopback, false));
    }

    [Theory]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%99")]
    public void LinkLocalOfferSourceUsesItsOwnInterfaceScope(string address)
    {
        var source = Candidate(address) with { InterfaceIndex = 12, SupportsMulticast = true };
        var offer = Assert.Single(ReceiverAddresses.OfferSources([source], IPAddress.IPv6Any, true));
        Assert.Equal(IPAddress.Parse("fe80::1%12"), offer.Address);
        Assert.Equal(12, offer.InterfaceIndex);
    }

    private sealed class TestAdapter(NetworkInterfaceType type, OperationalStatus status) : NetworkInterface
    {
        public override NetworkInterfaceType NetworkInterfaceType => type;
        public override OperationalStatus OperationalStatus => status;
        public override string Name => "Name does not identify hardware";
        public override string Description => Name;
        public override string Id => Name;
        public override bool IsReceiveOnly => false;
        public override long Speed => 0;
        public override bool SupportsMulticast => true;
        public override IPInterfaceProperties GetIPProperties() => throw new NotSupportedException();
        public override IPv4InterfaceStatistics GetIPv4Statistics() => throw new NotSupportedException();
        public override PhysicalAddress GetPhysicalAddress() => throw new NotSupportedException();
        public override bool Supports(NetworkInterfaceComponent networkInterfaceComponent) => throw new NotSupportedException();
    }
}
