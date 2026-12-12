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
        Assert.Equal(candidates, ReceiverAddresses.SelectAddresses(candidates));
    }

    private static ReceiverAddress Candidate(string address, string adapter = "Ethernet") =>
        new(IPAddress.Parse(address), adapter);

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
