using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RedrainCast.Send.Core;

public sealed class ReceiverDiscovery
{
    public const int Port = 27183;
    public static readonly IPAddress IPv4Group = IPAddress.Parse("239.255.83.67");
    public static readonly IPAddress IPv6Group = IPAddress.Parse("ff12::d343:5243");
    private readonly ReceiverDirectory? suppliedDirectory;

    public ReceiverDiscovery() { }

    public ReceiverDiscovery(ReceiverDirectory directory) =>
        suppliedDirectory = directory ?? throw new ArgumentNullException(nameof(directory));

    internal static DiscoveryContext? CreateContext(NetworkInterface adapter, AddressFamily family)
    {
        var properties = adapter.GetIPProperties();
        var addresses = properties.UnicastAddresses.Where(item => item.Address.AddressFamily == family)
            .Select(item => item.Address.ToString()).Order(StringComparer.Ordinal).ToArray();
        if (addresses.Length == 0) return null;
        var index = family == AddressFamily.InterNetwork
            ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index;
        return index is > 0
            ? new($"{adapter.Id}|{family}|{string.Join(",", addresses)}", index.Value, adapter.Name)
            : null;
    }

    public Task RunAsync(Action<IReadOnlyList<ReceiverEndpoint>> changed, Action<string> diagnostic,
        CancellationToken cancellationToken, int port = Port) =>
        RunDirectoryAsync(groups => changed(groups.SelectMany(group =>
            group.Endpoints.Select(candidate => candidate.Endpoint)).ToArray()),
            diagnostic, cancellationToken, port: port);

    public async Task RunDirectoryAsync(Action<IReadOnlyList<ReceiverGroup>> changed, Action<string> diagnostic,
        CancellationToken cancellationToken, string? ownInstanceId = null, int port = Port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        if (suppliedDirectory is not null && ownInstanceId is not null)
            throw new ArgumentException("Configure the local identity on the supplied directory.", nameof(ownInstanceId));
        var directory = suppliedDirectory ?? new ReceiverDirectory(ownInstanceId);
        var listeners = new List<Listener>();
        var topologyGate = new object();
        long topologyVersion = 0, appliedTopologyVersion = -1;
        void Invalidate()
        {
            lock (topologyGate)
            {
                ++topologyVersion;
                directory.UpdateContexts([]);
            }
        }
        NetworkAddressChangedEventHandler addressChanged = (_, _) => Invalidate();
        NetworkAvailabilityChangedEventHandler availabilityChanged = (_, _) => Invalidate();
        var lastWarning = 0L;
        void Warn(string message)
        {
            if (lastWarning != 0 && Stopwatch.GetElapsedTime(lastWarning) < TimeSpan.FromSeconds(1)) return;
            lastWarning = Stopwatch.GetTimestamp();
            diagnostic(message);
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        NetworkChange.NetworkAddressChanged += addressChanged;
        NetworkChange.NetworkAvailabilityChanged += availabilityChanged;
        try
        {
            foreach (var family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
            {
                if (family == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6) continue;
                listeners.Add(new(family, port));
            }
            var anyAvailable = false;
            foreach (var listener in listeners) anyAvailable |= listener.TryOpen(diagnostic);
            if (!anyAvailable) throw new IOException("No discovery receive socket is available.");
            async Task Reconcile(bool retryJoins = false)
            {
                long version;
                lock (topologyGate) version = topologyVersion;
                var adapters = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var listener in listeners)
                    await listener.Reconcile(adapters, version != appliedTopologyVersion, retryJoins, Warn, lifetime.Token, diagnostic);
                lock (topologyGate)
                {
                    if (version != topologyVersion) return;
                    directory.UpdateContexts(listeners.SelectMany(listener => listener.Contexts.Values));
                    appliedTopologyVersion = version;
                }
            }
            await Reconcile();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
            while (true)
            {
                await Task.WhenAny(listeners.Select(listener => listener.Pending).OfType<Task>().Append(tick));
                cancellationToken.ThrowIfCancellationRequested();
                await Reconcile(tick.IsCompleted);
                foreach (var listener in listeners)
                {
                    if (listener.Pending is not { IsCompleted: true }) continue;
                    SocketReceiveMessageFromResult packet;
                    try { packet = await listener.Pending; }
                    catch (SocketException error) when (error.SocketErrorCode == SocketError.MessageSize)
                    {
                        Warn("Ignored oversized discovery datagram.");
                        listener.Receive(lifetime.Token);
                        continue;
                    }
                    lock (topologyGate)
                    {
                        if (appliedTopologyVersion == topologyVersion &&
                            listener.Contexts.TryGetValue(packet.PacketInformation.Interface, out var context))
                        {
                            try
                            {
                                ObserveDatagram(directory, listener.Buffer.AsSpan(0, packet.ReceivedBytes),
                                    (IPEndPoint)packet.RemoteEndPoint, packet.PacketInformation.Address,
                                    context, DateTimeOffset.UtcNow, (packet.SocketFlags & SocketFlags.Truncated) != 0,
                                    packet.PacketInformation.Interface);
                            }
                            catch (ProtocolException error) { Warn($"Ignored invalid discovery: {error.Message}"); }
                        }
                        else Warn("Ignored discovery without a current, unambiguous ingress interface.");
                    }
                    listener.Receive(lifetime.Token);
                }
                if (tick.IsCompleted)
                {
                    if (!await tick) break;
                    lock (topologyGate) changed(directory.Snapshot(DateTimeOffset.UtcNow));
                    tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
                }
            }
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= addressChanged;
            NetworkChange.NetworkAvailabilityChanged -= availabilityChanged;
            lifetime.Cancel();
            foreach (var listener in listeners) listener.Dispose();
            foreach (var listener in listeners)
            {
                if (listener.Pending is null) continue;
                try { await listener.Pending; }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (SocketException) when (lifetime.IsCancellationRequested) { }
                catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { }
            }
        }
    }

    public static bool ObserveDatagram(ReceiverDirectory directory, ReadOnlySpan<byte> payload,
        IPEndPoint source, IPAddress destination, DiscoveryContext context, DateTimeOffset now,
        bool truncated = false, int? ingressInterfaceIndex = null)
    {
        if (truncated || payload.Length > 1024) throw new ProtocolException("Discovery packet exceeds 1024 bytes.");
        if (ingressInterfaceIndex is { } index && (index <= 0 || index != context.InterfaceIndex)) return false;
        var group = source.AddressFamily == AddressFamily.InterNetwork ? IPv4Group : IPv6Group;
        if (destination.AddressFamily != group.AddressFamily ||
            !destination.GetAddressBytes().AsSpan().SequenceEqual(group.GetAddressBytes())) return false;
        return directory.Observe(payload, source.Address, context, now);
    }

    internal interface IDiscoverySocket : IDisposable
    {
        Task<SocketReceiveMessageFromResult> Receive(byte[] buffer, CancellationToken token);
        void Join(int index);
    }

    private sealed class DiscoverySocket : IDiscoverySocket
    {
        private readonly Socket socket;
        private readonly AddressFamily family;

        public DiscoverySocket(AddressFamily family, int port)
        {
            this.family = family;
            var result = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                result.ExclusiveAddressUse = false;
                result.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                if (family == AddressFamily.InterNetworkV6) result.DualMode = false;
                result.SetSocketOption(Level, SocketOptionName.PacketInformation, true);
                result.Bind(new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, port));
                socket = result;
            }
            catch { result.Dispose(); throw; }
        }

        private SocketOptionLevel Level => family == AddressFamily.InterNetwork ? SocketOptionLevel.IP : SocketOptionLevel.IPv6;

        public Task<SocketReceiveMessageFromResult> Receive(byte[] buffer, CancellationToken token) =>
            socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None,
                new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0), token).AsTask();

        public void Join(int index)
        {
            if (family == AddressFamily.InterNetwork)
                socket.SetSocketOption(Level, SocketOptionName.AddMembership, new MulticastOption(IPv4Group, index));
            else socket.SetSocketOption(Level, SocketOptionName.AddMembership, new IPv6MulticastOption(IPv6Group, index));
        }

        public void Dispose() => socket.Dispose();
    }

    internal sealed class Listener : IDisposable
    {
        private IDiscoverySocket? socket;
        private readonly AddressFamily family;
        private readonly Func<IDiscoverySocket> openSocket;
        private bool openAttempted;
        private CancellationTokenSource? receiveStop;
        private readonly DiscoveryInterfaceMap interfaces = new();
        private readonly Dictionary<int, DiscoveryContext> contexts = [];
        public readonly byte[] Buffer = new byte[1025];
        public IReadOnlyDictionary<int, DiscoveryContext> Contexts => contexts;
        public Task<SocketReceiveMessageFromResult>? Pending;

        public Listener(AddressFamily family, int port) : this(family, () => new DiscoverySocket(family, port)) { }

        internal Listener(AddressFamily family, Func<IDiscoverySocket> openSocket)
        {
            this.family = family;
            this.openSocket = openSocket;
        }

        internal bool TryOpen(Action<string> diagnostic)
        {
            if (socket is not null) return true;
            openAttempted = true;
            try { socket = openSocket(); return true; }
            catch (SocketException error)
            {
                diagnostic($"Discovery {family} unavailable: {error.Message}");
                return false;
            }
        }

        public void Receive(CancellationToken token)
        {
            receiveStop ??= CancellationTokenSource.CreateLinkedTokenSource(token);
            Pending = socket!.Receive(Buffer, receiveStop.Token);
        }

        public Task Reconcile(NetworkInterface[] adapters, bool invalidate, bool retryJoins,
            Action<string> diagnostic, CancellationToken token, Action<string>? socketDiagnostic = null)
        {
            var current = new List<DiscoveryContext>();
            foreach (var adapter in adapters)
            {
                try
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.SupportsMulticast) continue;
                    if (CreateContext(adapter, family) is { } context) current.Add(context);
                }
                catch (NetworkInformationException error) { diagnostic($"Discovery interface lookup failed: {error.Message}"); }
            }
            return Reconcile(current, invalidate, retryJoins, diagnostic, token, socketDiagnostic);
        }

        internal async Task Reconcile(IEnumerable<DiscoveryContext> current, bool invalidate, bool retryJoins,
            Action<string> diagnostic, CancellationToken token, Action<string>? socketDiagnostic = null)
        {
            token.ThrowIfCancellationRequested();
            var changed = interfaces.Update(current, invalidate, diagnostic);
            if (socket is null && openAttempted && !retryJoins) return;
            if (socket is null && !TryOpen(socketDiagnostic ?? diagnostic)) return;
            if (!changed && Pending is not null)
            {
                if (!retryJoins) return;
                var joined = false;
                foreach (var index in interfaces.Contexts.Keys.Where(index => !contexts.ContainsKey(index)))
                {
                    try { socket!.Join(index); joined = true; }
                    catch (SocketException error) { diagnostic($"Discovery multicast join failed: {error.Message}"); }
                }
                if (!joined) return;
            }
            // A new membership map must never inherit datagrams queued under an old interface incarnation.
            if (Pending is not null)
            {
                receiveStop!.Cancel();
                socket!.Dispose();
                try { await Pending; }
                catch (OperationCanceledException) when (receiveStop.IsCancellationRequested) { }
                catch (SocketException) when (receiveStop.IsCancellationRequested) { }
                catch (ObjectDisposedException) when (receiveStop.IsCancellationRequested) { }
                receiveStop.Dispose();
                receiveStop = null;
                Pending = null;
                socket = null;
                token.ThrowIfCancellationRequested();
                if (!TryOpen(socketDiagnostic ?? diagnostic))
                {
                    foreach (var (index, context) in contexts)
                        if (interfaces.Contexts.TryGetValue(index, out var currentContext) && currentContext == context)
                            interfaces.Retire(index);
                    contexts.Clear();
                    return;
                }
            }
            var previousContexts = contexts.ToDictionary(item => item.Key, item => item.Value);
            contexts.Clear();
            foreach (var (index, context) in interfaces.Contexts.ToArray())
            {
                try { socket!.Join(index); contexts.Add(index, context); }
                catch (SocketException error)
                {
                    if (previousContexts.TryGetValue(index, out var previous) && previous == context)
                        interfaces.Retire(index);
                    diagnostic($"Discovery multicast join failed: {error.Message}");
                }
            }
            Receive(token);
        }

        public void Dispose()
        {
            receiveStop?.Cancel();
            socket?.Dispose();
            receiveStop?.Dispose();
        }
    }
}

internal sealed class DiscoveryInterfaceMap
{
    private long generation;
    public IReadOnlyDictionary<int, DiscoveryContext> Contexts => contexts;
    private Dictionary<int, DiscoveryContext> contexts = [];

    public bool Update(IEnumerable<DiscoveryContext> available, bool invalidate, Action<string> diagnostic)
    {
        var current = new Dictionary<int, DiscoveryContext>();
        foreach (var group in available.GroupBy(context => context.InterfaceIndex))
        {
            if (group.Key <= 0 || group.Count() != 1)
            {
                diagnostic("Discovery ignored an ambiguous or missing ingress interface index.");
                continue;
            }
            current.Add(group.Key, group.Single() with { Generation = 0 });
        }
        if (!invalidate && current.Count == contexts.Count &&
            current.All(item => contexts.TryGetValue(item.Key, out var old) && old with { Generation = 0 } == item.Value))
            return false;
        ++generation;
        contexts = current.ToDictionary(item => item.Key, item =>
            !invalidate && contexts.TryGetValue(item.Key, out var old) && old with { Generation = 0 } == item.Value
                ? old : item.Value with { Generation = generation });
        return true;
    }

    public void Retire(int index) => contexts[index] = contexts[index] with { Generation = ++generation };
}
