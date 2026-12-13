using System.Net;
using System.Net.Sockets;

namespace RedrainCast.Receive.Core;

public sealed class DiscoveryBroadcaster : IDisposable
{
    internal interface IOfferSocket : IDisposable
    {
        ValueTask SendAsync(byte[] payload, IPEndPoint destination, CancellationToken token);
    }

    private sealed class OfferSocket(ListenerAddress source) : IOfferSocket
    {
        private readonly UdpClient socket = CreateSocket(source);
        public async ValueTask SendAsync(byte[] payload, IPEndPoint destination, CancellationToken token) =>
            await socket.SendAsync(payload, destination, token);
        public void Dispose() => socket.Dispose();
    }

    private readonly Action<SocketException> onFailure;
    private readonly Func<ListenerAddress, IOfferSocket> createSocket;
    private readonly Dictionary<(IPAddress Address, int InterfaceIndex), IOfferSocket> sockets = [];
    private bool disposed;

    public DiscoveryBroadcaster(Action<SocketException> onFailure)
        : this(onFailure, source => new OfferSocket(source)) { }

    internal DiscoveryBroadcaster(Action<SocketException> onFailure,
        Func<ListenerAddress, IOfferSocket> createSocket)
    {
        this.onFailure = onFailure;
        this.createSocket = createSocket;
    }

    internal static UdpClient CreateSocket(ListenerAddress source)
    {
        var socket = new UdpClient(source.Address.AddressFamily);
        try
        {
            socket.Client.Bind(new IPEndPoint(source.Address, 0));
            if (source.Address.AddressFamily == AddressFamily.InterNetwork)
            {
                socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                    source.Address.GetAddressBytes());
                socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            }
            else
            {
                socket.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface,
                    source.InterfaceIndex);
                socket.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive, 1);
            }
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    internal static IPEndPoint Destination(ListenerAddress source) =>
        new(source.Address.AddressFamily == AddressFamily.InterNetwork ? Discovery.Ipv4MulticastAddress :
            new IPAddress(Discovery.Ipv6MulticastAddress.GetAddressBytes(), source.InterfaceIndex), Discovery.Port);

    public async ValueTask PublishAsync(IReadOnlyList<ListenerAddress> addresses, byte[] payload, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (payload.Length > 1024) throw new ArgumentException("Discovery payload exceeds 1024 bytes.", nameof(payload));
        if (addresses.Count > 16) throw new ArgumentException("Discovery source list exceeds 16 entries.", nameof(addresses));
        var current = addresses.Select(item => (item.Address, item.InterfaceIndex)).ToHashSet();
        foreach (var key in sockets.Keys.Where(key => !current.Contains(key)).ToArray())
        {
            sockets[key].Dispose();
            sockets.Remove(key);
        }
        foreach (var address in addresses)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (address.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                    throw new ArgumentException("Discovery sources must use IPv4 or IPv6.", nameof(addresses));
                var key = (address.Address, address.InterfaceIndex);
                if (!sockets.TryGetValue(key, out var socket))
                {
                    socket = createSocket(address);
                    sockets.Add(key, socket);
                }
                await socket.SendAsync(payload, Destination(address), token);
            }
            catch (SocketException error)
            {
                if (sockets.Remove((address.Address, address.InterfaceIndex), out var broken)) broken.Dispose();
                onFailure(error);
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var socket in sockets.Values) socket.Dispose();
        sockets.Clear();
    }
}
