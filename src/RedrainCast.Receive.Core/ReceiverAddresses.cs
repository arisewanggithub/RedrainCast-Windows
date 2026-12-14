using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RedrainCast.Receive.Core;

public sealed record ReceiverAddress(IPAddress Address, string AdapterName, int InterfaceIndex = 0,
    bool SupportsMulticast = false);

internal sealed record ReceiverAddressSnapshot(IReadOnlyList<ReceiverAddress> Addresses,
    IReadOnlyList<IPAddress> SelfAddresses, IReadOnlyList<IPAddress> NetworkAddresses);

public static class ReceiverAddresses
{
    public static IReadOnlyList<ReceiverAddress> LocalCandidates(
        Action<NetworkInformationException>? onInterfaceDisappeared = null) =>
        Capture(onInterfaceDisappeared).Addresses;

    internal static ReceiverAddressSnapshot Capture(
        Action<NetworkInformationException>? onInterfaceDisappeared = null)
    {
        var candidates = new List<(ReceiverAddress Address, NetworkInterfaceType Type)>();
        var networkAddresses = new List<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var properties = adapter.GetIPProperties();
            var unicast = properties.UnicastAddresses.ToArray();
            // Preserve IPv4-only network-change teardown, including non-display adapters.
            networkAddresses.AddRange(unicast.Select(item => item.Address).Where(address =>
                address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address)));
            if (!IsDisplayAdapter(adapter, IsHardwareInterface, onInterfaceDisappeared)) continue;
            var ipv4Index = adapter.Supports(NetworkInterfaceComponent.IPv4)
                ? properties.GetIPv4Properties()?.Index ?? 0 : 0;
            var ipv6Index = adapter.Supports(NetworkInterfaceComponent.IPv6)
                ? properties.GetIPv6Properties()?.Index ?? 0 : 0;
            candidates.AddRange(unicast.Select(item => (new ReceiverAddress(item.Address, adapter.Name,
                item.Address.AddressFamily == AddressFamily.InterNetwork ? ipv4Index : ipv6Index,
                adapter.SupportsMulticast), adapter.NetworkInterfaceType)));
        }
        var display = SelectDisplayAddresses(candidates);
        var selfAddresses = SelectSelfAddresses(candidates, display);
        return new(display, selfAddresses,
            networkAddresses.Distinct()
            .OrderBy(address => address.ToString(), StringComparer.Ordinal).ToArray());
    }

    internal static IReadOnlyList<ListenerAddress> OfferSources(IReadOnlyList<ReceiverAddress> addresses,
        IPAddress listenerAddress, bool dualMode) =>
        addresses.Where(item => item.SupportsMulticast && item.InterfaceIndex > 0 &&
            (listenerAddress.Equals(IPAddress.Any)
                ? item.Address.AddressFamily == AddressFamily.InterNetwork
                : listenerAddress.Equals(IPAddress.IPv6Any)
                    ? dualMode || item.Address.AddressFamily == AddressFamily.InterNetworkV6
                    : listenerAddress.Equals(item.Address)))
            .Select(item => new ListenerAddress(item.Address.IsIPv6LinkLocal
                    ? new IPAddress(item.Address.GetAddressBytes(), item.InterfaceIndex) : item.Address,
                AdapterName: item.AdapterName,
                InterfaceIndex: item.InterfaceIndex)).ToArray();

    internal static bool IsDisplayAdapter(NetworkInterface adapter, Func<NetworkInterface, bool> isHardwareInterface,
        Action<NetworkInformationException>? onInterfaceDisappeared = null)
    {
        if (adapter.OperationalStatus != OperationalStatus.Up ||
            adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or
                NetworkInterfaceType.Ppp) return false;
        try { return isHardwareInterface(adapter); }
        catch (NetworkInformationException error) when (error.NativeErrorCode == 2)
        {
            // A snapshot's interface can disappear before its native hardware metadata lookup.
            onInterfaceDisappeared?.Invoke(error);
            return false;
        }
    }

    internal static IReadOnlyList<ReceiverAddress> SelectDisplayAddresses(
        IEnumerable<(ReceiverAddress Address, NetworkInterfaceType Type)> addresses) =>
        OrderAddresses(addresses.Where(item => IsEligibleAddress(item.Address.Address, item.Type))
            .Select(item => item.Address));

    internal static IReadOnlyList<IPAddress> SelectSelfAddresses(
        IEnumerable<(ReceiverAddress Address, NetworkInterfaceType Type)> candidates,
        IReadOnlyList<ReceiverAddress> display) =>
        SelectAdvertisementAddresses(SelectAddresses(candidates.Select(item => item.Address)).Concat(display))
            .Select(item => item.Address).ToArray();

    internal static IReadOnlyList<ReceiverAddress> SelectAddresses(IEnumerable<ReceiverAddress> addresses) =>
        OrderAddresses(addresses.Where(item => IsEligibleAddress(item.Address, null)));

    internal static IReadOnlyList<ReceiverAddress> SelectAdvertisementAddresses(IEnumerable<ReceiverAddress> addresses) =>
        OrderAddresses(addresses.Where(item => IsEligibleAddress(item.Address, null) ||
            item.Address.AddressFamily == AddressFamily.InterNetworkV6 && item.Address.IsIPv6LinkLocal));

    private static IReadOnlyList<ReceiverAddress> OrderAddresses(IEnumerable<ReceiverAddress> addresses) =>
        addresses
            .DistinctBy(item => item.Address)
            .OrderBy(item => item.Address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ThenBy(item => item.Address.ToString(), StringComparer.Ordinal)
            .ToArray();

    private static bool IsEligibleAddress(IPAddress address, NetworkInterfaceType? type) =>
        !IPAddress.IsLoopback(address) &&
        (address.AddressFamily == AddressFamily.InterNetwork && IsDisplayIpv4(address) ||
         address.AddressFamily == AddressFamily.InterNetworkV6 &&
         (type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or
             NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or
             NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211
             ? address.IsIPv6LinkLocal : !address.IsIPv6LinkLocal) &&
         !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any));

    private static bool IsDisplayIpv4(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes[0] == 0 || bytes[0] >= 224) return false;
        // RFC 7335's non-routed continuity /29 (including CLAT), plus IANA dummy/discovery addresses.
        // Do not exclude the whole protocol-assignment /24: .9 and .10 are globally usable exceptions.
        return !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0 &&
            (bytes[3] <= 8 || bytes[3] is 170 or 171));
    }

    private static bool IsHardwareInterface(NetworkInterface adapter)
    {
        const int errorInvalidParameter = 87;
        if (!Guid.TryParse(adapter.Id, out var interfaceId))
            throw new NetworkInformationException(errorInvalidParameter);
        var error = ConvertInterfaceGuidToLuid(in interfaceId, out var luid);
        if (error != 0) throw new NetworkInformationException(checked((int)error));
        var row = new InterfaceRow { InterfaceLuid = luid };
        error = GetIfEntry2(ref row);
        if (error != 0) throw new NetworkInformationException(checked((int)error));
        // Windows reports hardware/filter status independently of Ethernet-like virtual adapter types and names.
        return (row.InterfaceAndOperStatusFlags & 3) == 1;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid interfaceGuid, out ulong interfaceLuid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct InterfaceRow
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        public string? Alias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        public string? Description;
        public uint PhysicalAddressLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[]? PhysicalAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[]? PermanentPhysicalAddress;
        public uint Mtu;
        public uint Type;
        public uint TunnelType;
        public uint MediaType;
        public uint PhysicalMediumType;
        public uint AccessType;
        public uint DirectionType;
        public byte InterfaceAndOperStatusFlags;
        public uint OperStatus;
        public uint AdminStatus;
        public uint MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed;
        public ulong ReceiveLinkSpeed;
        public ulong InOctets;
        public ulong InUcastPkts;
        public ulong InNUcastPkts;
        public ulong InDiscards;
        public ulong InErrors;
        public ulong InUnknownProtos;
        public ulong InUcastOctets;
        public ulong InMulticastOctets;
        public ulong InBroadcastOctets;
        public ulong OutOctets;
        public ulong OutUcastPkts;
        public ulong OutNUcastPkts;
        public ulong OutDiscards;
        public ulong OutErrors;
        public ulong OutUcastOctets;
        public ulong OutMulticastOctets;
        public ulong OutBroadcastOctets;
        public ulong OutQLen;
    }
}
