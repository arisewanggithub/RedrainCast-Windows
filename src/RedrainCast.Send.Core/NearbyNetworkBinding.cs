using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RedrainCast.Send.Core;

internal sealed class NearbyNetworkBinding : IDisposable
{
    // Windows IP_UNICAST_IF and IPV6_UNICAST_IF are both 31; .NET has no named enum member.
    internal const SocketOptionName UnicastInterface = (SocketOptionName)31;
    private readonly object gate = new();
    private readonly CancellationTokenSource lost = new();
    private readonly Func<bool> isCurrent;
    private readonly AddressFamily family;
    private readonly IPAddress[] interfaceAddresses;
    private readonly int interfaceIndex;
    private IPAddress? localAddress;
    private bool disposed;

    public CancellationToken Lost => lost.Token;

    internal NearbyNetworkBinding(AddressFamily family, int interfaceIndex,
        IEnumerable<IPAddress> interfaceAddresses, Func<bool> isCurrent)
    {
        this.family = family;
        this.interfaceIndex = interfaceIndex;
        this.interfaceAddresses = interfaceAddresses.ToArray();
        this.isCurrent = isCurrent;
        NetworkChange.NetworkAddressChanged += NetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
        CheckNetwork();
    }

    internal static NearbyNetworkBinding Capture(DiscoveryContext context, AddressFamily family)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item =>
            Matches(item, context, family));
        if (adapter is null) throw new InvalidOperationException("The selected Nearby network is no longer available.");
        var addresses = adapter.GetIPProperties().UnicastAddresses
            .Select(item => item.Address).Where(address => address.AddressFamily == family).ToArray();
        return new(family, context.InterfaceIndex, addresses, () => NetworkInterface.GetAllNetworkInterfaces()
            .Any(item => Matches(item, context, family)));
    }

    internal static bool Matches(NetworkInterface adapter, DiscoveryContext context, AddressFamily family)
    {
        if (adapter.OperationalStatus != OperationalStatus.Up ||
            !adapter.Supports(family == AddressFamily.InterNetwork
                ? NetworkInterfaceComponent.IPv4 : NetworkInterfaceComponent.IPv6)) return false;
        var current = ReceiverDiscovery.CreateContext(adapter, family);
        return current is not null && current.InterfaceIndex == context.InterfaceIndex &&
            current.NetworkId == context.NetworkId;
    }

    public void Configure(Socket socket)
    {
        CheckNetwork();
        Lost.ThrowIfCancellationRequested();
        if (socket.AddressFamily != family) throw new InvalidOperationException("The Nearby socket address family changed.");
        socket.SetSocketOption(socket.AddressFamily == AddressFamily.InterNetwork
                ? SocketOptionLevel.IP : SocketOptionLevel.IPv6,
            UnicastInterface, socket.AddressFamily == AddressFamily.InterNetwork
                ? IPAddress.HostToNetworkOrder(interfaceIndex) : interfaceIndex);
        IPAddress? source;
        lock (gate) source = localAddress;
        socket.Bind(new IPEndPoint(source ?? (family == AddressFamily.InterNetwork
            ? IPAddress.Any : IPAddress.IPv6Any), 0));
    }

    internal void CompleteConnection(Socket socket)
    {
        CheckNetwork();
        Lost.ThrowIfCancellationRequested();
        if (!socket.Connected || socket.AddressFamily != family || socket.LocalEndPoint is not IPEndPoint endpoint)
            throw new IOException("The Nearby control connection has no selected local address.");
        var source = ValidateSelectedAddress(endpoint.Address, family, interfaceIndex, interfaceAddresses);
        lock (gate)
        {
            Lost.ThrowIfCancellationRequested();
            if (localAddress is not null) throw new InvalidOperationException("The Nearby control source is already set.");
            localAddress = source;
        }
    }

    internal static IPAddress ValidateSelectedAddress(IPAddress address, AddressFamily family, int interfaceIndex,
        IReadOnlyList<IPAddress> interfaceAddresses)
    {
        if (address.AddressFamily != family ||
            !interfaceAddresses.Any(candidate => candidate.AddressFamily == family &&
                candidate.GetAddressBytes().AsSpan().SequenceEqual(address.GetAddressBytes())))
            throw new IOException("The Nearby control source is not on the selected network.");
        if (!address.IsIPv6LinkLocal) return address;
        if (address.ScopeId != 0 && address.ScopeId != interfaceIndex)
            throw new IOException("The Nearby control source has the wrong IPv6 scope.");
        return new IPAddress(address.GetAddressBytes(), interfaceIndex);
    }

    private void NetworkChanged(object? sender, EventArgs args) => CheckNetwork();
    private void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => CheckNetwork();

    internal void CheckNetwork()
    {
        lock (gate)
        {
            if (disposed || lost.IsCancellationRequested) return;
            try
            {
                if (isCurrent()) return;
            }
            catch (NetworkInformationException) { }
            lost.Cancel();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
            lost.Dispose();
        }
    }
}
