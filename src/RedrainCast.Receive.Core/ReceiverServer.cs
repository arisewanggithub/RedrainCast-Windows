using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

public sealed record ReceiverNotice(string State, string Detail, IReadOnlyList<string>? ListeningEndpoints = null,
    IReadOnlyDictionary<string, string>? AdapterLabels = null, IReadOnlyList<IPAddress>? SelfAddresses = null);

public sealed class ReceiverServer : IAsyncDisposable
{
    public const int PreferredPort = 54321;

    internal sealed class ControlWriteRetiredException() :
        OperationCanceledException("Control frame belongs to a stopped session.", new CancellationToken(true));

    private static long nextVideoReadId;
    private readonly object gate = new();
    private readonly string name;
    private readonly string instanceId;
    private readonly IPlaybackFactory factory;
    private TcpListener listener;
    private readonly bool allowPortFallback;
    private readonly bool dualMode;
    private readonly int preferredPort;
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<Connection> connections = [];
    private readonly HashSet<Connection> retiringConnections = [];
    private readonly Action<ReceiverNotice> notify;
    private readonly Func<IDisposable?>? acquireSession;
    private readonly ILiveSummaryReceiverListener? liveSummaryListener;
    private readonly bool enableSessionTelemetry;
    private readonly int protocolVersion;
    private readonly DirectTelemetryObserver? directTelemetryObserver;
    private readonly ReceiverClockTestDiagnostics? clockTestDiagnostics;
    private readonly ReceiverDirectTelemetryProjection? directTelemetryProjection;
    private readonly ReceiverDirectTelemetryProjection? directControlWriteProjection;
    private readonly ReceiverDirectTelemetryOperations? controlWriteObservationProducers;
    private readonly Task controlWriteObservationCompletion = Task.CompletedTask;
    private readonly HashSet<Task> handshakeObservationProducers = [];
    private Task? failedHandshakeObservationProducer;
    private readonly TaskCompletionSource handshakeObservationCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Connection? active;
    private Task? acceptTask;
    private Task? discoveryTask;
    private Task? shutdownTask;
    private bool started;
    private bool stopped;
    private int boundPort;

    public ReceiverServer(string name, IPlaybackFactory factory, Action<ReceiverNotice> notify,
        int port = 0, IPAddress? bindAddress = null, Func<IDisposable?>? acquireSession = null, string? instanceId = null,
        ILiveSummaryReceiverListener? liveSummaryListener = null, bool enableSessionTelemetry = true,
        DirectTelemetryObserver? directTelemetryObserver = null, bool preferDefaultPort = false,
        ReceiverClockTestDiagnostics? clockTestDiagnostics = null)
        : this(Wire.Version, name, factory, notify, port, bindAddress, acquireSession, instanceId,
            liveSummaryListener, enableSessionTelemetry, directTelemetryObserver, preferDefaultPort,
            clockTestDiagnostics: clockTestDiagnostics)
    {
    }

    internal ReceiverServer(int protocolVersion, string name, IPlaybackFactory factory, Action<ReceiverNotice> notify,
        int port = 0, IPAddress? bindAddress = null, Func<IDisposable?>? acquireSession = null, string? instanceId = null,
        ILiveSummaryReceiverListener? liveSummaryListener = null, bool enableSessionTelemetry = true,
        DirectTelemetryObserver? directTelemetryObserver = null, bool preferDefaultPort = false,
        int preferredPort = PreferredPort, ReceiverClockTestDiagnostics? clockTestDiagnostics = null)
    {
        if (protocolVersion != Wire.Version)
            throw new ArgumentOutOfRangeException(nameof(protocolVersion));
        this.protocolVersion = protocolVersion;
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(preferredPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(preferredPort, 65535);
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Receiver name requires 1..80 characters without controls.", nameof(name));
        this.name = name;
        this.instanceId = instanceId is null ? Guid.NewGuid().ToString("N") :
            Guid.TryParse(instanceId, out var identity) ? identity.ToString("N") :
            throw new ArgumentException("Receiver instance ID must be a UUID.", nameof(instanceId));
        this.factory = factory;
        this.notify = notify;
        this.acquireSession = acquireSession;
        this.liveSummaryListener = liveSummaryListener;
        this.enableSessionTelemetry = enableSessionTelemetry;
        this.directTelemetryObserver = directTelemetryObserver;
        this.clockTestDiagnostics = clockTestDiagnostics;
        if (directTelemetryObserver is not null)
        {
            directTelemetryProjection = new(directTelemetryObserver);
            directControlWriteProjection = new(directTelemetryObserver);
            controlWriteObservationProducers = new();
            controlWriteObservationCompletion = Task.WhenAll(handshakeObservationCompletion.Task,
                controlWriteObservationProducers.Completion);
        }
        allowPortFallback = preferDefaultPort && port == 0;
        this.preferredPort = preferredPort;
        dualMode = bindAddress is null && Socket.OSSupportsIPv6;
        listener = CreateListener(bindAddress ?? (dualMode ? IPAddress.IPv6Any : IPAddress.Any),
            allowPortFallback ? preferredPort : port);
    }

    private TcpListener CreateListener(IPAddress address, int port)
    {
        var candidate = new TcpListener(address, port);
        try
        {
            candidate.ExclusiveAddressUse = true;
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                candidate.Server.DualMode = dualMode;
            return candidate;
        }
        catch { candidate.Stop(); throw; }
    }

    private static IPEndPoint NormalizeEndpoint(IPEndPoint endpoint) =>
        endpoint.Address.IsIPv4MappedToIPv6
            ? new(endpoint.Address.MapToIPv4(), endpoint.Port) : endpoint;

    public int Port
    {
        get
        {
            var port = Volatile.Read(ref boundPort);
            return port > 0 ? port : throw new InvalidOperationException("The listener has not bound a TCP port.");
        }
    }

    /// <summary>
    /// Completes after listener shutdown joins all observed connection tasks. This fences only
    /// handshake observation producers, not media/native cleanup or telemetry publication.
    /// Use a dedicated receiver-only observer for this server, not a sender's observer.
    /// The caller owns retirement and draining of the supplied observer.
    /// </summary>
    public Task HandshakeObservationCompletion => directTelemetryObserver is null
        ? Task.CompletedTask : handshakeObservationCompletion.Task;

    /// <summary>Latched observation failure or rejection; casting continues, but handshake evidence is incomplete.</summary>
    public bool HandshakeObservationFailed => directTelemetryProjection?.Failed ?? false;

    /// <summary>
    /// Joins handshake and actual telemetry write/observation producers after listener admission closes.
    /// Timed-out writes remain included until they settle. This does not fence native/media cleanup.
    /// The caller must also check ControlWriteObservationFailed before retiring/draining its receiver-only observer.
    /// </summary>
    public Task ControlWriteObservationCompletion => controlWriteObservationCompletion;

    /// <summary>Latched projection, wrapper, or transport failure; completion alone is not complete evidence.</summary>
    public bool ControlWriteObservationFailed => HandshakeObservationFailed ||
        directControlWriteProjection?.Failed == true || controlWriteObservationProducers?.Failed == true;
    public bool IsBusy { get { lock (gate) return active is not null || retiringConnections.Any(item => item.HasSessionResources); } }
    public ReceiverRecoveryState? RecoveryState
    {
        get
        {
            Connection? connection;
            lock (gate) connection = active;
            return connection?.RecoveryState;
        }
    }
    public string Diagnostics
    {
        get
        {
            Connection? connection;
            lock (gate) connection = active;
            return connection?.ProgressDiagnostics ?? "session=none";
        }
    }
#if DEBUG
    public DebugVideoCutSnapshot? VideoCutSnapshot
    {
        get { lock (gate) return active?.VideoCutSnapshot; }
    }
    public DebugVideoCutSnapshot SetVideoCut(DebugVideoCutSnapshot expected, DebugVideoCutMode mode, int leaseMs = 15000)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var supported = factory.OptionalFeatures;
        if (mode != DebugVideoCutMode.Normal && !(mode switch
        {
            DebugVideoCutMode.ReceiveDrop => supported.Supports(DiagnosticFeatureIds.ReceiveDrop),
            DebugVideoCutMode.QueueDrop => supported.Supports(DiagnosticFeatureIds.QueueDrop),
            DebugVideoCutMode.DecodeDrop => supported.Supports(DiagnosticFeatureIds.DecodeDrop),
            _ => false
        }))
            throw new NotSupportedException("This receiver does not support the requested diagnostic drop point.");
        Connection? connection;
        lock (gate) connection = active;
        return connection?.SetVideoCut(expected, mode, leaseMs) ??
            throw new InvalidOperationException("No active diagnostic-capable video session.");
    }
#endif
    public byte[] Advertisement
    {
        get
        {
            var addresses = ReceiverAddresses.Capture().Addresses.Select(item => item.Address).ToArray();
            return Discovery.Advertisement(name, Port, IsBusy, instanceId, factory.HdrCapabilities, addresses);
        }
    }
    public ReceiveStatistics? Statistics
    {
        get
        {
            Connection? connection;
            lock (gate) connection = active;
            return connection?.Statistics;
        }
    }

    public void Start(bool advertise = true)
    {
        SocketException? preferredPortFailure = null;
        lock (gate)
        {
            if (started || stopped) throw new InvalidOperationException("Create a fresh listener for each start.");
            try { listener.Start(32); }
            catch (SocketException error) when (allowPortFallback)
            {
                preferredPortFailure = error;
                var address = ((IPEndPoint)listener.LocalEndpoint).Address;
                listener.Stop();
                listener = CreateListener(address, 0);
                listener.Start(32);
            }
            boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            started = true;
            acceptTask = Task.Run(AcceptAsync);
            discoveryTask = advertise ? Task.Run(AdvertiseAsync) : Task.CompletedTask;
        }
        var fallbackDetail = preferredPortFailure is null ? "" :
            $"Preferred TCP port {preferredPort} unavailable ({preferredPortFailure.SocketErrorCode}); using an OS-assigned port. ";
        notify(new("Listening", $"{fallbackDetail}TCP listener bound to {listener.LocalEndpoint}. " +
            $"Address mode: {(dualMode ? "IPv4+IPv6 dual-stack" : listener.LocalEndpoint.AddressFamily.ToString())}. " +
            $"Displayed addresses are local candidates, not guaranteed reachable endpoints. {factory.Description}"));
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(lifetime.Token);
                client.NoDelay = true;
                Connection? connection = null;
                lock (gate)
                {
                    if (connections.Count < 32)
                    {
                        connection = new Connection(this, client);
                        connections.Add(connection);
                    }
                }
                if (connection is null)
                {
                    client.Dispose();
                    notify(new("Connection limit", "At most 32 TCP connections are allowed, including control and media."));
                    continue;
                }
                if (controlWriteObservationProducers is { } producers)
                    _ = producers.Track(() => connection.ControlWriteObservationCompletion);
                connection.Completion = RunConnectionAsync(connection);
                if (directTelemetryObserver is not null)
                {
                    lock (gate)
                    {
                        handshakeObservationProducers.RemoveWhere(task =>
                        {
                            if (!task.IsCompleted) return false;
                            if (!task.IsCompletedSuccessfully) failedHandshakeObservationProducer ??= task;
                            return true;
                        });
                        handshakeObservationProducers.Add(connection.Completion);
                    }
                }
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        catch (SocketException error)
        {
            notify(new("Listener failed", error.Message));
            lifetime.Cancel();
            listener.Stop();
        }
    }

    private async Task RunConnectionAsync(Connection connection)
    {
        try { await connection.RunAsync(); }
        finally
        {
            connection.Dispose();
            bool released;
            lock (gate)
            {
                released = active == connection;
                if (released) active = null;
                connections.Remove(connection);
            }
            if (released && !lifetime.IsCancellationRequested)
                notify(connection.ResourcesDisposed
                    ? new("Listening", "Cast resources released; ready for a new sender.")
                    : new("Cleanup pending", "Transport closed; receiver resources remain owned until retirement completes."));
        }
    }

    private bool Claim(Connection connection)
    {
        lock (gate)
        {
            if (active is not null || retiringConnections.Any(item => item.HasSessionResources)) return false;
            if (acquireSession is not null)
            {
                var lease = acquireSession();
                if (lease is null) return false;
                connection.SessionLease = lease;
            }

            active = connection;
            return true;
        }
    }

    /// <summary>
    /// State-only seam for a separately authorized probe responder after its own bounded parsing,
    /// dual-bucket admission and interface/policy checks. This method sends no probe response.
    /// </summary>
    public LiveSummaryProbeAdmission RegisterLiveSummaryProbe(IPEndPoint clientEndpoint,
        IPEndPoint serverEndpoint, string nonce)
    {
        lock (gate)
        {
            var matches = connections.Where(connection => connection.LiveTupleMatches(clientEndpoint, serverEndpoint))
                .Take(2).ToArray();
            if (matches.Length != 1) return LiveSummaryProbeAdmission.Unavailable;
            var connection = matches[0];
            var result = LiveSummaryProbeAdmission.Unavailable;
            WithLiveBinding(connection, ready =>
                result = connection.liveSummary.Register(nonce, ready, Environment.TickCount64));
            return result;
        }
    }

    /// <summary>
    /// State-only admission for an already-ready separate live listener. Its caller owns the
    /// diagnostic socket, bounded framing, ACK/ATTACH deadlines and diagnostic-only cleanup.
    /// </summary>
    public LiveSummaryLaneAdmission ReserveLiveSummaryLane(Packet hello, IPEndPoint localEndpoint,
        IPAddress remoteAddress, LiveSummaryDiagnosticConnection connection,
        out LiveSummaryReceiverLane.Reservation? reservation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (gate)
        {
            reservation = null;
            var target = active;
            if (target is null || !target.LiveSessionMatches(hello.Session) ||
                !target.LiveOwnerCurrent || !remoteAddress.Equals(target.remoteEndpoint.Address) ||
                !localEndpoint.Address.Equals(target.localEndpoint.Address))
                return LiveSummaryLaneAdmission.SessionEnded;
            var result = LiveSummaryLaneAdmission.SessionEnded;
            LiveSummaryReceiverLane.Reservation? admitted = null;
            WithLiveBinding(target, ready =>
            {
                if (localEndpoint.Port == ready.Port)
                    result = target.ReserveLiveLane(hello, connection, ready, out admitted);
            });
            reservation = admitted;
            return result;
        }
    }

    private void WithLiveBinding(Connection connection, Action<LiveSummaryReceiverBinding> admission)
    {
        if (liveSummaryListener is null || stopped || !connection.LiveOwnerCurrent ||
            connection.localEndpoint.AddressFamily != AddressFamily.InterNetwork ||
            connection.remoteEndpoint.AddressFamily != AddressFamily.InterNetwork) return;
        try
        {
            var invoked = false;
            liveSummaryListener.TryWithReadyBinding(connection.localEndpoint.Address, ready =>
            {
                if (invoked) { connection.liveSummary.Close(); return; }
                invoked = true;
                if (ready.Valid && ready.Port != connection.localEndpoint.Port) admission(ready);
                else connection.liveSummary.Close();
            });
            if (!invoked) connection.liveSummary.Close();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            connection.liveSummary.Close();
            notify(new("Live diagnostics unavailable", $"code=INTERNAL; type={error.GetType().Name}"));
        }
    }

    private async Task AdvertiseAsync()
    {
        using var timer = new PeriodicTimer(Discovery.NextOfferInterval(Random.Shared));
        using var broadcaster = new DiscoveryBroadcaster(error =>
            notify(new("Discovery warning", $"UDP advertisement failed: {error.SocketErrorCode}. Manual TCP connection remains available.")));
        string? network = null;
        string? addressDisplay = null;
        string? selfAddressSignature = null;
        try
        {
            do
            {
                var snapshot = ReceiverAddresses.Capture(error =>
                    notify(new("Discovery warning", $"Interface disappeared during hardware lookup " +
                        $"(code={error.NativeErrorCode}); skipped this snapshot. Address refresh and discovery will continue.")));
                var candidates = snapshot.Addresses;
                var addresses = ReceiverAddresses.OfferSources(candidates,
                    ((IPEndPoint)listener.LocalEndpoint).Address, dualMode);
                var signature = string.Join(",", snapshot.NetworkAddresses);
                var displaySignature = string.Join("\n", candidates.Select(item => $"{item.Address}\t{item.AdapterName}"));
                var selfSignature = string.Join("\n", snapshot.SelfAddresses);
                var changed = addressDisplay != displaySignature;
                var selfChanged = selfAddressSignature != selfSignature;
                var discoveryChanged = network != signature;
                if (network is not null && signature != network)
                {
                    notify(new("Network changed", "Current addresses changed; disconnecting the active cast."));
                    await DisconnectAsync("Receiver network changed");
                }
                network = signature;
                addressDisplay = displaySignature;
                selfAddressSignature = selfSignature;
                if (changed || discoveryChanged || selfChanged)
                {
                    notify(new("Listening", "Displayed local candidate addresses refreshed; reachability is not guaranteed. " +
                        "Listener bind, routing, and firewall rules determine connectivity.",
                        candidates.Select(item => Discovery.DisplayEndpoint(item.Address, Port)).ToArray(),
                        candidates.ToDictionary(item => Discovery.DisplayEndpoint(item.Address, Port), item => item.AdapterName),
                        snapshot.SelfAddresses));
                }
                if (discoveryChanged)
                {
                    notify(new("Listening", "UDP discovery targets: " +
                        string.Join(", ", addresses.Select(item =>
                            $"{item.Address} -> {(item.Address.AddressFamily == AddressFamily.InterNetwork
                                ? Discovery.Ipv4MulticastAddress : Discovery.Ipv6MulticastAddress)}:{Discovery.Port}"))));
                }
                await PublishAdvertisementAsync(broadcaster, candidates);
                timer.Period = Discovery.NextOfferInterval(Random.Shared);
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (NetworkInformationException error)
        {
            notify(new("Discovery failed", $"Network enumeration failed: {error.Message}. Stop and restart the listener."));
        }
    }

    internal async ValueTask PublishAdvertisementAsync(DiscoveryBroadcaster broadcaster,
        IReadOnlyList<ReceiverAddress> candidates)
    {
        byte[] bytes;
        try
        {
            bytes = Discovery.Advertisement(name, Port, IsBusy, instanceId, factory.HdrCapabilities,
                candidates.Select(item => item.Address).ToArray());
        }
        catch (ArgumentException error)
        {
            notify(new("Discovery warning", $"{error.Message} Manual TCP connection remains available; address refresh will continue."));
            await broadcaster.PublishAsync([], [], lifetime.Token);
            return;
        }
        var addresses = ReceiverAddresses.OfferSources(candidates,
            ((IPEndPoint)listener.LocalEndpoint).Address, dualMode);
        await broadcaster.PublishAsync(addresses, bytes, lifetime.Token);
    }

    public async Task DisconnectAsync(string reason = "user")
    {
        Connection? connection;
        lock (gate) connection = active;
        if (connection is not null) await connection.StopAsync(reason);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (shutdownTask is not null) return new(shutdownTask);
            stopped = true;
            shutdownTask = ShutdownAsync();
            return new(shutdownTask);
        }
    }

    private async Task ShutdownAsync()
    {
        try { await DisconnectAsync(); }
        finally
        {
            lifetime.Cancel();
            listener.Stop();
            if (acceptTask is not null) await acceptTask;
            if (controlWriteObservationProducers is { } controlProducers)
                _ = controlProducers.SealAndJoinAsync();
            Connection[] remaining;
            lock (gate) remaining = connections.ToArray();
            foreach (var connection in remaining) connection.Abort();
            await Task.WhenAll(remaining.Select(item => item.Completion));
            if (directTelemetryObserver is not null)
            {
                Task[] producers;
                lock (gate) producers = failedHandshakeObservationProducer is { } failed
                    ? handshakeObservationProducers.Append(failed).ToArray()
                    : handshakeObservationProducers.ToArray();
                await Task.WhenAll(producers);
                handshakeObservationCompletion.TrySetResult();
            }
            Connection[] retiring;
            lock (gate) retiring = retiringConnections.ToArray();
            foreach (var connection in retiring) connection.ReleaseForListenerDestruction();
            if (discoveryTask is not null) await discoveryTask;
            lifetime.Dispose();
        }
        notify(new("Stopped", "Listener and owned connections closed."));
    }

    private sealed class Connection : IDisposable
    {
        private sealed class MediaEofException(string message) : IOException(message);
        public IDisposable? SessionLease { get; set; }
        private bool videoRotation;
        private bool streamRecovery;
        private bool audioOnly, independentVideoClock, estimatedAudioLed, windowsEstimatedAudioLed, hasVideo;
        private uint[] enabledTracks = [];
        private OptionalFeatureCapabilities optionalFeatures = OptionalFeatureCapabilities.None;
        private ReceiverOptionCapabilities receiverOptions = ReceiverOptionCapabilities.None;
        private HdrReceiverCapabilities hdrCapabilities = HdrReceiverCapabilities.None;
        private readonly ReceiverServer owner;
        private readonly TcpClient client;
        private readonly NetworkStream stream;
        private readonly BoundaryReadStream input;
        private readonly CancellationTokenSource cancellation;
        private readonly CancellationTokenSource playbackCancellation;
        private readonly SemaphoreSlim writer = new(1, 1);
        private readonly object controlStartGate = new();
        private readonly ReceiverTelemetryWriter telemetryWriter;
        private readonly ReceiverTelemetryCollector telemetry;
        private readonly ReceiverTelemetryPublication telemetryPublication;
        private readonly ReceiverTelemetryRetirementFence retirementFence = new();
        public readonly LiveSummaryReceiverLane liveSummary = new();
        public readonly IPEndPoint localEndpoint, remoteEndpoint;
        private bool liveSummaryAckPending, liveSummaryAckWriting;
        public bool LiveOwnerCurrent => !disposed && !cancellation.IsCancellationRequested &&
            Volatile.Read(ref stopping) == 0 && mediaTrack == 0;
        public bool LiveTupleMatches(IPEndPoint remote, IPEndPoint local) => LiveOwnerCurrent &&
            local.Address.AddressFamily == AddressFamily.InterNetwork &&
            remote.Address.AddressFamily == AddressFamily.InterNetwork &&
            remoteEndpoint.Equals(remote) && localEndpoint.Equals(local);
        public bool LiveSessionMatches(long value) => accepted && value == session;
        public LiveSummaryLaneAdmission ReserveLiveLane(Packet hello, LiveSummaryDiagnosticConnection connection,
            LiveSummaryReceiverBinding ready,
            out LiveSummaryReceiverLane.Reservation? reservation) =>
            liveSummary.Reserve(hello, mediaToken, connection, ready, Environment.TickCount64, out reservation);
        private readonly object nativeRetirementGate = new();
        private readonly SemaphoreSlim terminalWriter = new(1, 1);
        private readonly TaskCompletionSource startupSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<Task>? retirePlayback;
        private Task? nativeRetirement;
        private Task? fatalTransaction;
        private readonly TaskCompletionSource fatalAdmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TelemetryTerminal? publishedTerminal;
        private PacketType publishedTerminalType;
        private bool telemetryNegotiated = false;
        private readonly long directConnectionOrdinal;
        private readonly ReceiverDirectTelemetryOperations? directWriteOperations;
        private readonly ReceiverDirectTelemetryOperations? directWriteRoots;
        private bool directControl;
        private DirectTelemetryStage? directValidationStage;
        private DirectTelemetryIssue directValidationIssue = DirectTelemetryIssue.OtherProtocolRejection;
        private DirectTelemetryCapabilitySnapshot? directHelloAcknowledgement;
        private DirectTelemetryCapabilitySnapshot? directRequest;
        private DirectTelemetryCapabilitySnapshot? directAcceptance;
        private readonly ReceiveDiagnostics receive = new();
        private readonly ControlLatency controlLatency = new();
        private readonly ReceiverActivity activity = new();
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource peerTerminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private MediaEofException? mediaEof;
        // Reserve the remaining encoded budget for in-progress packets on both media sockets.
        private ReceiveQueue queue = new(4 * 1024 * 1024);
        private readonly int wireVersion;
        private long session;
        private long lastInput = Environment.TickCount64;
        private long startup = Environment.TickCount64;
        private int tracksReady;
        private readonly int[] readyIncarnations = new int[2];
        private int expectedTracks;
        private bool accepted;
        private bool sessionClaimed;
        private bool disposed;
        private int stopping;
        private int failing;
        private int telemetryTerminalDecision;
        private long nextTelemetryOperation;
        private bool brokenWriter;
        private int controlInputEof;
        private bool eofTerminalDeliveryFailed;
        private Task<Packet>? pendingControlRead;
        private readonly HashSet<Task> pendingWrites = [];
        private Task retirementWorkers = Task.CompletedTask;
        private Task resourceDisposal = Task.CompletedTask;
        private bool resourcesDisposed;
        public bool HasSessionResources => mediaTrack == 0 &&
            (accepted || SessionLease is not null || playbackForMedia is not null);
        public bool ResourcesDisposed => Volatile.Read(ref resourcesDisposed);
        public ReceiverRecoveryState? RecoveryState => (Volatile.Read(ref playbackForMedia) as RecoveryPlayback)?.State;
#if DEBUG
        public DebugVideoCutSnapshot? VideoCutSnapshot => LiveOwnerCurrent
            ? (Volatile.Read(ref playbackForMedia) as RecoveryPlayback)?.VideoCutSnapshot : null;
        public DebugVideoCutSnapshot? SetVideoCut(DebugVideoCutSnapshot expected, DebugVideoCutMode mode, int leaseMs) =>
            LiveOwnerCurrent
                ? (Volatile.Read(ref playbackForMedia) as RecoveryPlayback)?.SetVideoCut(expected, mode, leaseMs)
                : throw new InvalidOperationException("The receiver session is stopping or retired.");
#endif
        private readonly string mediaToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        private readonly Connection?[] mediaChannels = new Connection?[2];
        private readonly TrackLaneIncarnations mediaIncarnations = new();
        private readonly HashSet<Connection> ownedMediaChannels = [];
        private int mediaIncarnation;
        private uint mediaTrack;
        private bool mediaConnection;
        private bool IsUnaffiliated => !sessionClaimed && !accepted && mediaTrack == 0;
        private IPlayback? playbackForMedia;
        public Task Completion { get; set; } = Task.CompletedTask;
        public Task ControlWriteObservationCompletion =>
            directWriteOperations?.Completion ?? Task.CompletedTask;

        public Connection(ReceiverServer owner, TcpClient client)
        {
            this.owner = owner;
            wireVersion = owner.protocolVersion;
            this.client = client;
            if (owner.directTelemetryProjection is { } projection)
                directConnectionOrdinal = projection.AllocateConnection();
            if (owner.controlWriteObservationProducers is { } producers)
            {
                directWriteOperations = new(producers.Fail);
                directWriteRoots = new(producers.Fail);
            }
            localEndpoint = NormalizeEndpoint((IPEndPoint)client.Client.LocalEndPoint!);
            remoteEndpoint = NormalizeEndpoint((IPEndPoint)client.Client.RemoteEndPoint!);
            stream = client.GetStream();
            input = new(stream);
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(owner.lifetime.Token);
            playbackCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            telemetry = new(retirementFailure: (_, _, _, _) => retirementFence.ResourceFailed());
            telemetryWriter = new ReceiverTelemetryWriter(
                (payload, token) => WriteTelemetryAsync(
                    new(PacketType.Status, session, 0, 0, -1, 0, payload), token),
                error =>
                {
                    directWriteOperations?.Fail();
                    NotifyCleanupFailure("telemetry-write", error);
                },
                Abort, telemetry.PublicationUnsent, cancellation.Token, writer);
            telemetryPublication = new(telemetry, telemetryWriter,
                error =>
                {
                    directWriteOperations?.Fail();
                    NotifyCleanupFailure("telemetry-publication", error);
                }, cancellation.Token);
        }

        private async Task WriteTelemetryAsync(Packet packet, CancellationToken token)
        {
            try
            {
                if (owner.directControlWriteProjection is { } projection && directWriteOperations is { } operations)
                    await projection.WriteTelemetryAsync(packet,
                        () => Wire.WriteAsync(stream, packet, token, wireVersion).AsTask(),
                        operations, directConnectionOrdinal);
                else
                    await Wire.WriteAsync(stream, packet, token, wireVersion);
            }
            catch (Exception error) when (Volatile.Read(ref controlInputEof) != 0 &&
                error is IOException or SocketException or ObjectDisposedException)
            {
                throw new ControlEofDeliveryException(error);
            }
        }

        private sealed class ControlEofDeliveryException(Exception inner)
            : IOException("Control delivery failed after input EOF.", inner);

        private Task TrackControlWriteRoot(Func<Task> start)
        {
            if (directWriteRoots is not { } roots) return start();
            lock (client)
            {
                if (disposed) return start();
                var task = RunAsync(roots.Begin());
                _ = task.ContinueWith(static completed => { _ = completed.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return task;
            }

            async Task RunAsync(ReceiverDirectTelemetryOperations.Operation? operation)
            {
                using (operation)
                {
                    try { await start(); }
                    catch (ControlWriteRetiredException) { throw; }
                    catch
                    {
                        roots.Fail();
                        throw;
                    }
                }
            }
        }

        private Connection AttachMedia(Packet hello)
        {
            var json = hello.Object();
            var kind = JsonObject.Text(json, "channel", 16);
            JsonObject.Require(kind is "video" or "audio", "Expected a video or audio channel.");
            var token = JsonObject.Text(json, "token", 64);
            var incarnation = JsonObject.Number(json, "incarnation");
            var fields = json.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
            JsonObject.Require(incarnation > 0 &&
                json.GetProperty("incarnation").GetRawText().IndexOfAny(['.', 'e', 'E']) < 0,
                "Media incarnation requires a positive signed-int32 integer.");
            JsonObject.Require(fields.SetEquals(["role", "channel", "token", "incarnation"]),
                "Invalid media HELLO fields.");
            Connection? previous;
            Connection target;
            lock (owner.gate)
            {
                var admitted = owner.active;
                if (admitted is null || !admitted.accepted || hello.Session != admitted.session || token != admitted.mediaToken)
                    throw new ProtocolException("Unknown or retired media session.");
                target = admitted;
                if (target.cancellation.IsCancellationRequested || Volatile.Read(ref target.stopping) != 0)
                    throw new ProtocolException("Receiver is ending this media session.", "SESSION_ENDED");
                var track = kind == "video" ? 1u : 2u;
                JsonObject.Require(target.enabledTracks.Contains(track), "Media track was not enabled.");
                var laneTrack = (MediaLaneTrack)track;
                JsonObject.Require(incarnation > target.mediaIncarnations.Current(laneTrack), "Stale media incarnation.");
                if (target.enabledTracks.Contains(track) && target.playbackForMedia is RecoveryPlayback recovery)
                    JsonObject.Require(recovery.BeginLane(track, incarnation), "Media lane is no longer current.", "SESSION_ENDED");
                JsonObject.Require(target.mediaIncarnations.TryAccept(laneTrack, incarnation), "Stale media incarnation.");
                previous = target.mediaChannels[track - 1];
                if (previous is not null && target.readyIncarnations[track - 1] == previous.mediaIncarnation)
                {
                    target.readyIncarnations[track - 1] = 0;
                    Interlocked.Decrement(ref target.tracksReady);
                }
                mediaTrack = track;
                mediaIncarnation = incarnation;
                target.mediaChannels[track - 1] = this;
                target.ownedMediaChannels.Add(this);
            }
            previous?.Abort();
            return target;
        }

        private bool IsCurrentMediaLane(Connection channel)
        {
            lock (owner.gate)
                return !channel.cancellation.IsCancellationRequested &&
                    ReferenceEquals(mediaChannels[channel.mediaTrack - 1], channel) &&
                    mediaIncarnations.Current((MediaLaneTrack)channel.mediaTrack) == channel.mediaIncarnation;
        }

        private Task SendAsync(Packet packet, CancellationToken extraCancellation = default, RecoveryPlayback? recovery = null)
        {
            lock (client)
            {
                if (disposed) return Task.FromException(new IOException("Receiver connection has retired."));
                var terminal = packet.Type is PacketType.Stop or PacketType.SessionEnd or PacketType.Reject ||
                    packet.Type == PacketType.Error && JsonObject.Boolean(packet.Object(), "fatal");
                if (!terminal && Volatile.Read(ref stopping) != 0)
                    return Task.FromException(new ControlWriteRetiredException());
                var reserved = telemetryNegotiated && terminal;
                ReceiverTelemetryWriter.Admission? admission = null;
                if (telemetryNegotiated && !reserved)
                {
                    try { admission = telemetryWriter.AdmitOrdinary(checked(40 + packet.Payload.Length)); }
                    catch (ProtocolException error)
                    {
                        directWriteRoots?.Fail();
                        owner.notify(new("Control congestion", error.Message));
                        return Task.FromException(error);
                    }
                }
                var peerReply = IsUnaffiliated;
                var sending = TrackControlWriteRoot(() =>
                    SendOwnedAsync(packet, extraCancellation, recovery, admission, terminal));
                pendingWrites.Add(sending);
                var reported = sending.ContinueWith(completed =>
                {
                    lock (client) pendingWrites.Remove(completed);
                    if (completed.Exception is { } failure)
                    {
                        var error = failure.GetBaseException();
                        if (peerReply && IsPeerTransportFailure(error))
                            owner.notify(new("Control reply failed", $"{packet.Type}: {error.GetType().Name}"));
                        else
                            NotifyCleanupFailure("control-write", error);
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                // Setup awaits each reply. Join its report before the caller can retire the connection.
                return peerReply ? AwaitPeerReplyAsync(sending, reported) : sending;
            }
        }

        private static async Task AwaitPeerReplyAsync(Task sending, Task reported)
        {
            try { await sending; }
            finally { await reported; }
        }

        private static bool IsPeerTransportFailure(Exception error) =>
            error is IOException and not ProtocolException or SocketException or ObjectDisposedException or
                ProtocolException { Code: "TIMEOUT" };

        private async Task SendOwnedAsync(Packet packet, CancellationToken extraCancellation, RecoveryPlayback? recovery,
            ReceiverTelemetryWriter.Admission? admission, bool terminal)
        {
            using var admitted = admission;
            // Keep epoch retirement distinct from caller cancellation and the write deadline.
            var readinessEpoch = packet.Type == PacketType.StreamReady && recovery is not null
                ? recovery.ReadinessToken(packet) : default;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellation.Token, extraCancellation, readinessEpoch, deadline.Token);
            var acquired = false;
            var started = false;
            try
            {
                if (!telemetryNegotiated) await telemetryWriter.WaitLegacyAsync(timeout.Token);
                else await (terminal ? telemetryWriter.WaitReservedAsync(timeout.Token) : telemetryWriter.WaitAsync(timeout.Token, admission));
                acquired = true;
                timeout.Token.ThrowIfCancellationRequested();
                if (brokenWriter) throw new IOException("Control writer is unusable.");
                activity.Begin(ReceiverOperation.Write, packet.Type.ToString());
                // Epoch/Stop cancellation may retire a queued frame, never truncate a started control frame.
                using var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                writing.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    Task Start()
                    {
                        if (liveSummaryAckPending && packet.Type == PacketType.Hello && packet.Session == 0)
                            packet = FenceLiveHello(packet);
                        // Serialize frame start with terminal admission, not with frame completion.
                        lock (controlStartGate)
                        {
                            if (!terminal && Volatile.Read(ref stopping) != 0)
                                throw new ControlWriteRetiredException();
                            started = true;
                            return Wire.WriteAsync(stream, packet, writing.Token, wireVersion).AsTask();
                        }
                    }
                    await (recovery is null ? Start() : recovery.StartControlWrite(packet, Start, timeout.Token));
                    ObserveHandshakeWrite(packet);
                    if (liveSummaryAckWriting && packet.Type == PacketType.Hello && packet.Session == 0)
                    {
                        var completed = false;
                        lock (owner.gate)
                            owner.WithLiveBinding(this, ready =>
                                completed = liveSummary.CompleteAck(ready, Environment.TickCount64));
                        liveSummaryAckWriting = false;
                        if (!completed) liveSummary.Close();
                    }
                }
                catch when (!started) { throw; }
                catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
                {
                    brokenWriter = true;
                    if (telemetryNegotiated) telemetryWriter.FailStartedFrame();
                    throw new ProtocolException($"Control writer exceeded its 10-second deadline: {error.GetType().Name}", "TIMEOUT");
                }
                catch
                {
                    brokenWriter = true;
                    if (telemetryNegotiated) telemetryWriter.FailStartedFrame();
                    throw;
                }
                finally { activity.Complete(ReceiverOperation.Write); }
            }
            catch (OperationCanceledException) when (!started && readinessEpoch.IsCancellationRequested &&
                !extraCancellation.IsCancellationRequested && !cancellation.IsCancellationRequested &&
                !deadline.IsCancellationRequested)
            {
                throw new ControlWriteRetiredException();
            }
            catch (OperationCanceledException) when (!started && recovery is not null &&
                !cancellation.IsCancellationRequested && !playbackCancellation.IsCancellationRequested &&
                Volatile.Read(ref stopping) == 0)
            {
                if (recovery.TryExpireQueuedControlWrite(packet) && !cancellation.IsCancellationRequested &&
                    !playbackCancellation.IsCancellationRequested && Volatile.Read(ref stopping) == 0)
                    throw new ControlWriteRetiredException();
                throw;
            }
            finally { if (acquired) telemetryWriter.Release(); }
        }

        private Packet FenceLiveHello(Packet packet)
        {
            int? port = null;
            lock (owner.gate)
                owner.WithLiveBinding(this, ready => port = liveSummary.AckPort(ready, Environment.TickCount64));
            liveSummaryAckPending = false;
            if (port is not null)
            {
                liveSummaryAckWriting = true;
                return packet;
            }
            liveSummary.Close();
            var body = System.Text.Json.Nodes.JsonNode.Parse(packet.Payload)!.AsObject();
            body.Remove("liveSummary");
            return Packet.Control(PacketType.Hello, 0, body);
        }

        private async Task<Packet> ReadAsync(CancellationToken token,
            Action<VideoReadObservation>? diagnostic = null, long readId = 0)
        {
            var begin = Environment.TickCount64;
            var bytes = input.BytesRead;
            activity.Begin(ReceiverOperation.Read, "header");
            try
            {
                var packet = await Wire.ReadAsync(input, token, activity.PayloadProgress,
                    diagnostic, readId, wireVersion);
                receive.Received(packet, Environment.TickCount64 - begin);
                Interlocked.Exchange(ref lastInput, Environment.TickCount64);
                return packet;
            }
            catch (EndOfStreamException) when (mediaTrack != 0 && input.BytesRead == bytes)
            {
                throw new MediaEofException($"{(mediaTrack == 1 ? "Video" : "Audio")} connection failed: Sender closed a media connection.");
            }
            finally { activity.Complete(ReceiverOperation.Read); }
        }

        private void ObserveHandshake(DirectTelemetryStage stage, DirectTelemetryDirection direction,
            DirectTelemetryPhase phase, DirectTelemetryControlType type,
            DirectTelemetryCapabilitySnapshot? capability = null, bool invalid = false)
        {
            if (owner.directTelemetryProjection is not { } projection || directConnectionOrdinal <= 0) return;
            var read = phase == DirectTelemetryPhase.ReadCompleted;
            projection.Record(() => new DirectTelemetryObservation(TelemetryEndpoint.Receiver, directConnectionOrdinal,
                ReceiverDirectTelemetryProjection.NowNs(), stage, direction, phase,
                read ? DirectTelemetryProvenance.UninspectedWire :
                    direction == DirectTelemetryDirection.Inbound ? DirectTelemetryProvenance.ReceivedValidated :
                    DirectTelemetryProvenance.LocalGeneratedValidated,
                type, invalid ? DirectTelemetryValidation.Invalid :
                    read ? DirectTelemetryValidation.Uninspected : DirectTelemetryValidation.Valid,
                invalid ? directValidationIssue : DirectTelemetryIssue.None, Capability: capability));
        }

        private void ObserveHandshakeWrite(Packet packet)
        {
            if (!directControl || owner.directTelemetryObserver is null) return;
            if (packet.Type == PacketType.Hello && packet.Session == 0 && directHelloAcknowledgement is { } hello)
                ObserveHandshake(DirectTelemetryStage.HelloAck, DirectTelemetryDirection.Outbound,
                    DirectTelemetryPhase.WriteCompleted, DirectTelemetryControlType.Hello, hello);
            else if (packet.Type == PacketType.SessionAccept && directAcceptance is { } acceptance)
                ObserveHandshake(DirectTelemetryStage.SessionAccept, DirectTelemetryDirection.Outbound,
                    DirectTelemetryPhase.WriteCompleted, DirectTelemetryControlType.SessionAccept, acceptance);
            else if (packet.Type == PacketType.Reject)
                ObserveHandshake(DirectTelemetryStage.Terminal, DirectTelemetryDirection.Outbound,
                    DirectTelemetryPhase.WriteCompleted, DirectTelemetryControlType.Reject);
        }

        private void ObserveHandshakeRejection()
        {
            if (!directControl || directValidationStage is not { } stage) return;
            ObserveHandshake(stage, DirectTelemetryDirection.Inbound, DirectTelemetryPhase.Validated,
                stage == DirectTelemetryStage.HelloOffer ? DirectTelemetryControlType.Hello :
                    DirectTelemetryControlType.SessionRequest, invalid: true);
            directValidationStage = null;
        }

        public async Task RunAsync()
        {
            IPlayback? playback = null;
            Task? pump = null;
            Task? watchdog = null;
            Task? trackWatchdogs = null;
            Task? playbackRetirement = null;
            long retirementStarted = 0;
            try
            {
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                setup.CancelAfter(TimeSpan.FromSeconds(10));
                var hello = await ReadAsync(setup.Token);
                JsonObject.Require(hello.Type == PacketType.Hello, "HELLO required first.");
                var json = hello.Object();
                if (JsonObject.Text(json, "role") == "media")
                {
                    mediaConnection = true;
                    liveSummary.Close();
                    session = hello.Session;
                    var target = AttachMedia(hello);
                    if (target.playbackForMedia is { AffineMediaReaders: true } mediaPlayback)
                        await TrackThread.Run(() => target.ReadMediaAsync(this, setup.Token),
                            () => mediaPlayback.EnterMediaReader(mediaTrack));
                    else
                        await target.ReadMediaAsync(this, setup.Token);
                    return;
                }
                JsonObject.Require(hello.Session == 0, "Control HELLO requires session zero.");
                JsonObject.Require(JsonObject.Text(json, "role") == "sender", "Sender role required.");
                if (owner.directTelemetryObserver is not null)
                {
                    directControl = true;
                    directValidationStage = DirectTelemetryStage.HelloOffer;
                    ObserveHandshake(DirectTelemetryStage.HelloOffer, DirectTelemetryDirection.Inbound,
                        DirectTelemetryPhase.ReadCompleted, DirectTelemetryControlType.Hello);
                }
                var peerName = JsonObject.Text(json, "name");
                JsonObject.Require(peerName.Length > 0 && !peerName.Any(char.IsControl), "Invalid sender name.");
                var versions = JsonObject.Member(json, "versions", JsonValueKind.Array);
                JsonObject.Require(versions.GetArrayLength() is >= 1 and <= 16 &&
                    versions.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Number &&
                        item.TryGetInt32(out _)), "Invalid version list.");
                JsonObject.Require(versions.GetArrayLength() == 1 && versions[0].GetInt32() == wireVersion,
                    "Header version was not offered exclusively.", "VERSION");
                try { StreamRecovery.RequireAudioCommitRevision(json); }
                catch (FormatException error) { throw new ProtocolException(error.Message, "VERSION"); }
                if (json.TryGetProperty("uncappedFps", out _)) _ = JsonObject.Boolean(json, "uncappedFps");
                if (owner.IsBusy)
                {
                    await SendAsync(Packet.Control(PacketType.Reject, 0, JsonData.Object(("code", "BUSY"), ("message", "Receiver already in use"))));
                    return;
                }
                var offersRotation = json.TryGetProperty("videoRotation", out _) && JsonObject.Boolean(json, "videoRotation");
                videoRotation = offersRotation && owner.factory.SupportsVideoRotation;
                var response = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { wireVersion })),
                    ("name", owner.name), ("uncappedFps", true));
                response["audioRecoveryCommitRevision"] = StreamRecovery.AudioCommitRevision;
                if (json.TryGetProperty("hdrVideoVersion", out _))
                {
                    var hdrVersion = JsonObject.Number(json, "hdrVideoVersion");
                    JsonObject.Require(hdrVersion > 0, "Invalid HDR negotiation version.");
                    if (hdrVersion == HdrVideoProtocol.Version)
                    {
                        hdrCapabilities = owner.factory.HdrCapabilities;
                        response["receiveCapabilities"] = hdrCapabilities.WireValue;
                        setup.CancelAfter(TimeSpan.FromSeconds(45));
                    }
                }
                if (videoRotation) response["videoRotation"] = true;
                try { receiverOptions = ReceiverOptionProtocol.Capabilities(json).Intersect(
                    owner.factory.ReceiverOptions with { VideoQueueLimitMs = true, AudioQueueLimitMs = true }); }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                if (receiverOptions.Any) response["receiverOptions"] = receiverOptions.WireValue;
                try
                {
                    optionalFeatures = OptionalFeatureProtocol.Capabilities(json).Intersect(owner.factory.OptionalFeatures);
                }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                if (json.TryGetProperty("optionalFeatures", out _))
                    response["optionalFeatures"] = optionalFeatures.WireValue;
                try { streamRecovery = StreamRecovery.Negotiated(json) && owner.factory.SupportsStreamRecovery; }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                JsonObject.Require(streamRecovery,
                    "Protocol v4 requires peer and playback support for independent recovery lanes.", "UNSUPPORTED_CONFIG");
                if (streamRecovery)
                {
                    response["streamRecovery"] = true;
                    response["streamRecoveryVersion"] = StreamRecovery.Version;
                }
                try
                {
                    audioOnly = TrackNegotiation.Capability(json, "audioOnlyVersion") && owner.factory.SupportsAudioOnly;
                    independentVideoClock = TrackNegotiation.Capability(json, "videoClockVersion") &&
                        streamRecovery && owner.factory.SupportsIndependentVideoClock;
                    estimatedAudioLed = VideoClockProtocol.EstimatedCapability(json) &&
                        independentVideoClock && owner.factory.SupportsEstimatedAudioLed;
                    windowsEstimatedAudioLed = VideoClockProtocol.WindowsEstimatedCapability(json) &&
                        independentVideoClock && owner.factory.SupportsWindowsEstimatedAudioLed;
                }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                if (audioOnly) response["audioOnlyVersion"] = TrackNegotiation.Version;
                if (independentVideoClock) response["videoClockVersion"] = TrackNegotiation.Version;
                if (estimatedAudioLed)
                    response["estimatedAudioLedPresentationVersion"] = VideoClockProtocol.EstimatedVersion;
                if (windowsEstimatedAudioLed)
                    response["windowsEstimatedAudioLedPresentationVersion"] = VideoClockProtocol.WindowsEstimatedVersion;
                bool telemetryOffered;
                try { telemetryOffered = SessionTelemetryV2.Negotiated(json); }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                telemetryOffered &= owner.enableSessionTelemetry;
                if (telemetryOffered) response["sessionTelemetry"] = SessionTelemetryV2.Capability();
                lock (owner.gate)
                {
                    int? livePort = null;
                    owner.WithLiveBinding(this, ready =>
                        livePort = liveSummary.CompleteHello(json, ready, Environment.TickCount64));
                    if (livePort is { } port)
                    {
                        response["liveSummary"] = JsonData.Object(("version", 1), ("port", port));
                        liveSummaryAckPending = true;
                    }
                    else
                        _ = liveSummary.CompleteHello(json, null, Environment.TickCount64);
                }
                if (owner.directTelemetryProjection is { } projection)
                {
                    if (projection.Project(() =>
                            ReceiverDirectTelemetryProjection.Capability(json, null)) is { } capability)
                        ObserveHandshake(DirectTelemetryStage.HelloOffer, DirectTelemetryDirection.Inbound,
                            DirectTelemetryPhase.Validated, DirectTelemetryControlType.Hello, capability);
                    directValidationStage = null;
                    directHelloAcknowledgement = projection.Project(() =>
                        ReceiverDirectTelemetryProjection.GeneratedCapability(telemetryOffered, null));
                }
                await SendAsync(Packet.Control(PacketType.Hello, 0, response), setup.Token);
                var requestPacket = await ReadAsync(setup.Token);
                while (requestPacket.Type != PacketType.SessionRequest)
                {
                    JsonObject.Require(requestPacket.Session == 0, "Setup control requires session zero.");
                    if (requestPacket.Type == PacketType.Ping)
                        await SendAsync(Packet.Control(PacketType.Pong, 0,
                            JsonData.Object(("nonce", JsonObject.Number(requestPacket.Object(), "nonce")))), setup.Token);
                    else if (requestPacket.Type == PacketType.Pong)
                        _ = JsonObject.Number(requestPacket.Object(), "nonce");
                    else if (requestPacket.Type == PacketType.Stop)
                    {
                        await SendAsync(Packet.Control(PacketType.SessionEnd, 0,
                            JsonData.Object(("reason", JsonObject.Text(requestPacket.Object(), "reason", 1024)))), setup.Token);
                        return;
                    }
                    else throw new ProtocolException("Expected SESSION_REQUEST or setup liveness/STOP.");
                    requestPacket = await ReadAsync(setup.Token);
                }
                if (owner.directTelemetryObserver is not null)
                {
                    directValidationStage = DirectTelemetryStage.SessionRequest;
                    ObserveHandshake(DirectTelemetryStage.SessionRequest, DirectTelemetryDirection.Inbound,
                        DirectTelemetryPhase.ReadCompleted, DirectTelemetryControlType.SessionRequest);
                }
                JsonObject.Require(requestPacket.Type == PacketType.SessionRequest && requestPacket.Session > 0,
                    "Positive SESSION_REQUEST required.");
                session = requestPacket.Session;
                if (!owner.Claim(this))
                {
                    await SendAsync(Packet.Control(PacketType.Reject, session, JsonData.Object(("code", "BUSY"), ("message", "Receiver already in use"))));
                    return;
                }
                sessionClaimed = true;
                CastRequest request;
                var requestJson = requestPacket.Object();
                try
                {
                    telemetryNegotiated = SessionTelemetryV2.Negotiated(requestJson);
                    if (telemetryNegotiated && !telemetryOffered)
                        directValidationIssue = DirectTelemetryIssue.Unnegotiated;
                    JsonObject.Require(!telemetryNegotiated || telemetryOffered,
                        "Unsolicited session telemetry selection.");
                    directValidationIssue = DirectTelemetryIssue.OtherProtocolRejection;
                    var currentHdr = owner.factory.HdrCapabilities;
                    var usableHdr = hdrCapabilities.CanReceiveHdr10 && currentHdr.CanReceiveHdr10
                        ? currentHdr : HdrReceiverCapabilities.None;
                    request = CastRequest.Parse(requestJson, receiverOptions, usableHdr, audioOnly, independentVideoClock,
                        estimatedAudioLed, windowsEstimatedAudioLed,
                        optionalFeatures.Intersect(owner.factory.OptionalFeatures));
                }
                catch (ProtocolException error)
                {
                    throw new ProtocolException(error.Message, "UNSUPPORTED_CONFIG");
                }
                catch (FormatException error)
                {
                    throw new ProtocolException(error.Message, "UNSUPPORTED_CONFIG");
                }
                if (owner.directTelemetryProjection is { } requestProjection)
                {
                    directRequest = requestProjection.Project(() =>
                        ReceiverDirectTelemetryProjection.Capability(requestJson, telemetryNegotiated));
                    if (directRequest is { } capability)
                        ObserveHandshake(DirectTelemetryStage.SessionRequest, DirectTelemetryDirection.Inbound,
                            DirectTelemetryPhase.Validated, DirectTelemetryControlType.SessionRequest, capability);
                    directValidationStage = null;
                }
                controlLatency.Valid(Environment.TickCount64);
                queue.Dispose();
                queue = new ReceiveQueue(ReceiveQueue.MaximumIndependentBytes, ReceiveQueue.AudioTrackBytes, true,
                    request.EffectiveOptions.VideoQueueLimitMs ?? 250, request.EffectiveOptions.AudioQueueLimitMs ?? 250);
                AttachTelemetry(queue);
                playback = await owner.factory.OpenAsync(request, setup.Token);
                playbackForMedia = playback;
                request.ValidateWindowsCombination(optionalFeatures.Intersect(playback.OptionalFeatures));
                if (streamRecovery)
                    playback = new RecoveryPlayback(owner.factory, request, playback, queue, session,
                        (packet, token) => SendAsync(packet, token,
                            packet.Type == PacketType.Error ? null : playbackForMedia as RecoveryPlayback),
                        detail => owner.notify(new("Recovery", detail)), playbackCancellation.Token,
                        clockTestDiagnostics: owner.clockTestDiagnostics);
                playbackForMedia = playback;
                retirePlayback = () => RetirePlaybackAsync(playbackForMedia);
                AttachTelemetry(playback);
                expectedTracks = request.Tracks.Length;
                enabledTracks = request.Tracks;
                hasVideo = request.HasVideo;
                accepted = true;
                if (owner.directTelemetryObserver is not null && directRequest is { } admittedCapability)
                    ObserveHandshake(DirectTelemetryStage.SessionRequest, DirectTelemetryDirection.Inbound,
                        DirectTelemetryPhase.Consumed, DirectTelemetryControlType.SessionRequest, admittedCapability);
                telemetry.State(0, new(1, 0, 0, 0, ReceiverTelemetryCollector.NowNs(), 0, []));
                telemetry.BuildIdentity(typeof(ReceiverServer).Assembly.GetName().Version?.ToString()
                    ?? throw new InvalidOperationException("Receiver build identity is unavailable."));
                var acceptance = JsonData.Object(("tracks", JsonData.Value(request.Tracks)), ("mediaToken", mediaToken));
                acceptance["receiverOptions"] = ReceiverOptionProtocol.WireValue(request.EffectiveOptions);
                if (optionalFeatures.Any)
                    acceptance["optionalFeatures"] = optionalFeatures.Intersect(playback.OptionalFeatures).WireValue;
                if (telemetryNegotiated) acceptance["sessionTelemetry"] = SessionTelemetryV2.Capability();
                HdrVideoProtocol.AddFormat(acceptance, request.ColorFormat);
                if (owner.directTelemetryProjection is { } acceptanceProjection)
                    directAcceptance = acceptanceProjection.Project(() =>
                        ReceiverDirectTelemetryProjection.GeneratedCapability(telemetryNegotiated, telemetryNegotiated));
                await SendAsync(Packet.Control(PacketType.SessionAccept, session, acceptance), setup.Token);
                owner.clockTestDiagnostics?.Negotiated(request, independentVideoClock, estimatedAudioLed, streamRecovery,
                    windowsEstimatedAudioLed);
                if (Volatile.Read(ref stopping) != 0) return;
                if (telemetryNegotiated) telemetryPublication.Start();
                if (playback is RecoveryPlayback preparing) preparing.BeginSetup();
                Interlocked.Exchange(ref startup, Environment.TickCount64);
                owner.notify(new("Initializing", $"{request.VideoCodec}, {request.AudioCodec ?? "audio off"}"));
                var trackState = new TrackState(request);
                var workerPlayback = playback;
                pump = Task.WhenAll(request.Tracks.Select(track =>
                    TrackThread.Run(() => PumpAsync(workerPlayback, trackState, track))));
                trackWatchdogs = Task.WhenAll((playback is RecoveryPlayback ? request.Tracks : [0u])
                    .Select(track => TrackThread.Run(() => TrackWatchdogAsync(workerPlayback, track))));
                watchdog = WatchdogAsync(workerPlayback);
                startupSettled.TrySetResult();
                while (!cancellation.IsCancellationRequested)
                {
                    pendingControlRead = ReadAsync(cancellation.Token);
                    if (await Task.WhenAny(pendingControlRead, retirement.Task) != pendingControlRead) return;
                    var packet = await pendingControlRead;
                    pendingControlRead = null;
                    JsonObject.Require(packet.Session == session, "Session mismatch.");
                    if (Volatile.Read(ref stopping) != 0 && packet.Type is not (PacketType.SessionEnd or PacketType.Stop))
                        continue;
                    switch (packet.Type)
                    {
                        case PacketType.StreamConfig:
                        case PacketType.VideoFrame:
                        case PacketType.AudioPacket:
                            throw new ProtocolException("Media and configuration require their dedicated connections.");
                        case PacketType.AudioRecoveryCommit:
                            JsonObject.Require(playback is RecoveryPlayback, "Audio recovery was not negotiated.");
                            var commitIncarnation = JsonObject.Number(packet.Object(), "incarnation");
                            JsonObject.Require(commitIncarnation > 0, "Invalid audio commit incarnation.");
                            var commitPlayback = (RecoveryPlayback)playback;
                            _ = await commitPlayback.AdmitAudioControlCommitAsync(packet, commitIncarnation, cancellation.Token);
                            AbortRetiredLane(2, commitPlayback.RetiredLaneIncarnation(2));
                            break;
                        case PacketType.Ping:
                            controlLatency.Valid(Environment.TickCount64);
                            try
                            {
                                await SendAsync(Packet.Control(PacketType.Pong, session, JsonData.Object(("nonce", JsonObject.Number(packet.Object(), "nonce")))));
                            }
                            catch (ControlWriteRetiredException) { }
                            break;
                        case PacketType.Pong:
                            controlLatency.Valid(Environment.TickCount64, JsonObject.Number(packet.Object(), "nonce"));
                            break;
                        case PacketType.Stop:
                            liveSummary.Close();
                            var reason = JsonObject.Text(packet.Object(), "reason", 1024);
                            peerTerminal.TrySetResult();
                            lock (controlStartGate)
                            {
                                if (telemetryNegotiated &&
                                    Interlocked.CompareExchange(ref telemetryTerminalDecision, 1, 0) == 2)
                                    return;
                                Interlocked.Exchange(ref stopping, 1);
                            }
                            retirementStarted = Environment.TickCount64;
                            playback = null;
                            playbackRetirement = BeginNativeRetirement();
                            if (telemetryNegotiated)
                            {
                                // The sender's two-second budget starts before this STOP reaches us.
                                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                                await AwaitTerminalRetirementAsync(deadline.Token, TimeSpan.FromMilliseconds(500));
                                await SendTelemetryTerminalAsync(PacketType.SessionEnd,
                                    JsonData.Object(("reason", reason)), deadline.Token);
                                owner.notify(new("Disconnected", "Sender stopped the cast."));
                                return;
                            }
                            try { await playbackRetirement.WaitAsync(TimeSpan.FromSeconds(2)); }
                            catch (TimeoutException)
                            {
                                throw new ProtocolException("Playback retirement exceeded its 2-second deadline.", "TIMEOUT");
                            }
                            RetireMedia();
                            await SendAsync(Packet.Control(PacketType.SessionEnd, session, JsonData.Object(("reason", reason))));
                            owner.notify(new("Disconnected", "Sender stopped the cast."));
                            return;
                        case PacketType.SessionEnd:
                            JsonObject.Require(Volatile.Read(ref stopping) != 0, "Unexpected SESSION_END without local STOP.");
                            _ = JsonObject.Text(packet.Object(), "reason", 1024);
                            owner.notify(new("Disconnected", "Sender ended the session."));
                            return;
                        case PacketType.Error:
                            var body = packet.Object();
                            if (streamRecovery && (body.TryGetProperty("track", out _) ||
                                body.TryGetProperty("generation", out _) || body.TryGetProperty("incarnation", out _)))
                            {
                                AudioTrackFailure trackFailure;
                                try { trackFailure = StreamRecovery.ParseAudioTrackFailure(body); }
                                catch (FormatException error) { throw new ProtocolException(error.Message); }
                                var recovery = (RecoveryPlayback)playback;
                                if (recovery.AcceptAudioTrackFailure(trackFailure))
                                    AbortRetiredLane(2, recovery.RetiredLaneIncarnation(2));
                                break;
                            }
                            var code = JsonObject.Text(body, "code");
                            JsonObject.Require(code is "VERSION" or "BUSY" or "UNSUPPORTED_CONFIG" or "PROTOCOL" or
                                "CAPTURE_FAILED" or "AUDIO_FAILED" or "DECODER_FAILED" or "TIMEOUT" or "CONGESTION" or "INTERNAL",
                                "Unknown sender error code.");
                            var message = JsonObject.Text(body, "message", 2048);
                            JsonObject.Require(message.Length > 0, "Invalid sender error message.");
                            var fatal = JsonObject.Boolean(body, "fatal");
                            owner.notify(new("Sender error", $"{code}: {message}; {DiagnosticSnapshot()}"));
                            if (fatal)
                            {
                                peerTerminal.TrySetResult();
                                if (telemetryNegotiated)
                                    await FailAsync(new ProtocolException(message, code), playback);
                                return;
                            }
                            break;
                        case PacketType.Status:
                            var status = JsonObject.Text(packet.Object(), "state");
                            if (status == "session-telemetry")
                            {
                                JsonObject.Require(telemetryNegotiated, "Session telemetry was not negotiated.");
                                try { _ = SessionTelemetryV2.Parse(packet.Payload, TelemetryEndpoint.Sender, true); }
                                catch (FormatException error) { throw new ProtocolException(error.Message); }
                                break;
                            }
                            _ = JsonObject.Text(packet.Object(), "message", 2048);
                            break;
                        default:
                            throw new ProtocolException("Unexpected sender packet.");
                    }
                    controlLatency.Valid(Environment.TickCount64);
                }
            }
            catch (ControlWriteRetiredException) { }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (EndOfStreamException) when (input.BytesRead == 0)
            {
                owner.notify(new("Control closed", "Peer disconnected before sending HELLO."));
            }
            catch (EndOfStreamException error)
            {
                Volatile.Write(ref controlInputEof, 1);
                await FailAsync(error, playback);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                if (error is ProtocolException) ObserveHandshakeRejection();
                var delivered = await FailAsync(error, playback);
                if (delivered && error is ProtocolException && !telemetryNegotiated)
                    await DrainRejectedInputAsync();
            }
            catch (Exception error)
            {
                // Backend failures must be visible and terminal, never converted into readiness.
                await FailAsync(new ProtocolException($"Unexpected receiver failure: {error.GetType().Name}: {error.Message}", "INTERNAL"), playback);
            }
            finally
            {
                liveSummary.Close();
                lock (controlStartGate) Interlocked.Exchange(ref stopping, 1);
                startupSettled.TrySetResult();
                _ = telemetryPublication.Stop();
                _ = telemetryWriter.Quiesce();
                peerTerminal.TrySetResult();
                if (retirementStarted == 0) retirementStarted = Environment.TickCount64;
                if (retirePlayback is null) retirePlayback = () => RetirePlaybackAsync(playback);
                var retiringResources = BeginNativeRetirement();
                retirementWorkers = retiringResources;
                if (telemetryNegotiated && accepted && Volatile.Read(ref failing) != 0)
                    await fatalAdmitted.Task;
                if (fatalTransaction is { } delivering)
                {
                    try { await delivering; }
                    catch (Exception error) { NotifyCleanupFailure("fatal-terminal", error); }
                }
                try
                {
                    var remaining = Math.Max(0, 2000 - (Environment.TickCount64 - retirementStarted));
                    await retiringResources.WaitAsync(TimeSpan.FromMilliseconds(remaining));
                    // SendAsync serializes whole frames; acquire after all producers have retired.
                    // A failed terminal write already retired the broken writer; its transaction has joined.
                    if (!eofTerminalDeliveryFailed)
                    {
                        using var flushing = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await telemetryWriter.WaitAsync(flushing.Token);
                        telemetryWriter.Release();
                    }
                }
                catch (Exception error)
                {
                    NotifyCleanupFailure("connection-retirement", error);
                }
                finally
                {
                    cancellation.Cancel();
                    client.Dispose();
                    if (pendingControlRead is not null)
                    {
                        try { await pendingControlRead; }
                        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                        pendingControlRead = null;
                    }
                    ended.TrySetResult();
                }
            }

            async Task RetirePlaybackAsync(IPlayback? retiring)
            {
                var channels = RetireMedia();
                try
                {
                    await Task.WhenAll(channels.Select(channel => channel.Completion)
                        .Concat(new[] { pump, watchdog, trackWatchdogs }.OfType<Task>()));
                }
                finally { if (retiring is not null) await retiring.DisposeAsync(); }
            }
        }

        private async Task ReadMediaAsync(Connection channel, CancellationToken setup)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, channel.cancellation.Token);
            try
            {
                var acknowledgement = JsonData.Object(("channel", channel.mediaTrack == 1 ? "video" : "audio"));
                acknowledgement["incarnation"] = channel.mediaIncarnation;
                await channel.SendAsync(Packet.Control(PacketType.Hello, session, acknowledgement), setup);
                while (true)
                {
                    if (!IsCurrentMediaLane(channel)) return;
                    var diagnostic = channel.mediaTrack == 1 ? playbackForMedia?.VideoReadDiagnostics : null;
                    var currentReadId = diagnostic is null ? 0 : Interlocked.Increment(ref nextVideoReadId);
                    var packet = await channel.ReadAsync(linked.Token, diagnostic, currentReadId);
                    if (!IsCurrentMediaLane(channel)) return;
                    if (Wire.IsMedia(packet.Type)) playbackForMedia?.ObserveReceived(packet);
                    MediaTiming.Record(MediaStage.SocketRead, packet.Session, packet.Track, packet.Generation,
                        packet.PtsUs, a: packet.Payload.Length);
                    if (Volatile.Read(ref stopping) != 0 || Volatile.Read(ref mediaEof) is not null) continue;
                    JsonObject.Require(packet.Session == session && packet.Track == channel.mediaTrack &&
                        (packet.Type == PacketType.StreamConfig ||
                         packet.Type == (channel.mediaTrack == 1 ? PacketType.VideoFrame : PacketType.AudioPacket)),
                        "Packet does not belong to this media channel.");
                    JsonObject.Require(enabledTracks.Contains(channel.mediaTrack), "Media track was not enabled.");
                    if (packet.Type == PacketType.StreamConfig)
                    {
                        var configuration = packet.Object();
                        var incarnation = JsonObject.Number(configuration, "incarnation");
                        JsonObject.Require(incarnation > 0 && incarnation == channel.mediaIncarnation &&
                            configuration.GetProperty("incarnation").GetRawText().IndexOfAny(['.', 'e', 'E']) < 0,
                            "Configuration incarnation does not match the media lane.");
                    }
                    if (telemetryNegotiated && packet.Generation <= int.MaxValue)
                        telemetry.State(8 + (int)packet.Track, new(packet.Track == 2 ? 4 : 7, 12,
                            (int)packet.Track, (int)packet.Generation, ReceiverTelemetryCollector.NowNs(),
                            packet.PtsUs, [packet.Payload.Length, -1, 0, 1, 0]));
                    var handlingAt = Environment.TickCount64;
                    var admission = diagnostic is null ? null : new VideoReadDiagnostic(currentReadId, diagnostic);
                    admission?.Header(packet);
                    admission?.Record("admission_begin");
                    var admissionOutcome = "error";
                    MediaTiming.Record(MediaStage.AdmissionBegin, packet.Session, packet.Track, packet.Generation, packet.PtsUs);
                    channel.activity.Begin(ReceiverOperation.Admission, packet, includeTrack: true);
                    try
                    {
                        JsonObject.Require(videoRotation || packet.Flags <= 1, "Video rotation was not negotiated.");
                        if (playbackForMedia is RecoveryPlayback recovery)
                        {
                            await recovery.WaitForReadyPublicationAsync(packet, channel.mediaIncarnation, linked.Token);
                            if (packet.Type == PacketType.AudioPacket &&
                                !await recovery.WaitForAudioCommitAsync(packet, channel.mediaIncarnation, linked.Token))
                            {
                                admissionOutcome = "recovery_filtered";
                                continue;
                            }
                            if (!recovery.Admit(packet, channel.mediaIncarnation))
                            {
                                admissionOutcome = "recovery_filtered";
                                AbortRetiredLane(channel.mediaTrack, recovery.RetiredLaneIncarnation(channel.mediaTrack));
                                continue;
                            }
                            try
                            {
                                if (!await recovery.EnqueueAsync(packet, linked.Token)) { admissionOutcome = "recovery_filtered"; continue; }
                            }
                            catch (ProtocolException error) when (error.Code == "CONGESTION" && Wire.IsMedia(packet.Type))
                            {
                                admissionOutcome = "recovery_pressure";
                                if (!recovery.Pressure(packet, channel.mediaIncarnation, error.Message))
                                    admissionOutcome = "recovery_filtered";
                                continue;
                            }
                        }

                        else await queue.AddAsync(packet, linked.Token);
                        if (Wire.IsMedia(packet.Type)) playbackForMedia?.Observe(packet);
                        admissionOutcome = "accepted";
                    }
                    catch (OperationCanceledException)
                    {
                        admissionOutcome = "cancelled";
                        throw;
                    }
                    finally
                    {
                        admission?.Record("admission_end", outcome: admissionOutcome);
                        MediaTiming.Record(MediaStage.AdmissionEnd, packet.Session, packet.Track, packet.Generation, packet.PtsUs);
                        channel.activity.Complete(ReceiverOperation.Admission);
                        channel.receive.Handled(Environment.TickCount64 - handlingAt);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!cancellation.IsCancellationRequested && Volatile.Read(ref stopping) == 0 &&
                    IsCurrentMediaLane(channel))
                {
                    if (error is ProtocolException audioWait && playbackForMedia is RecoveryPlayback admissionOwner &&
                        admissionOwner.IsAudioWaitAdmissionFailure(audioWait))
                    {
                        await FailAudioWaitAdmissionAsync(admissionOwner, audioWait, channel);
                        return;
                    }
                    if (error is TimeoutException && playbackForMedia is RecoveryPlayback timedOut)
                    {
                        try { timedOut.CheckRecoveryHealth(channel.mediaTrack); }
                        catch (ProtocolException protocolError)
                        {
                            await FailAsync(protocolError, playbackForMedia);
                            return;
                        }
                        AbortRetiredLane(channel.mediaTrack, timedOut.RetiredLaneIncarnation(channel.mediaTrack));
                        return;
                    }
                    // ProtocolException derives from IOException but must not become a transport retry.
                    if (playbackForMedia is RecoveryPlayback recovery &&
                        error is not ProtocolException &&
                        error is IOException or SocketException or OperationCanceledException)
                    {
                        if (recovery.RetireLane(channel.mediaTrack, channel.mediaIncarnation))
                            AbortRetiredLane(channel.mediaTrack, channel.mediaIncarnation);
                        owner.notify(new("Media lane retired",
                            $"track={channel.mediaTrack}; incarnation={channel.mediaIncarnation}; type={error.GetType().Name}"));
                        return;
                    }
                    if (error is MediaEofException eof)
                    {
                        Interlocked.CompareExchange(ref mediaEof, eof, null);
                        playbackCancellation.Cancel();
                        // Control is deliberately still readable while the peer finishes terminal reporting.
                        await Task.WhenAny(peerTerminal.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                        if (peerTerminal.Task.IsCompleted || cancellation.IsCancellationRequested) return;
                    }
                    var code = error is ProtocolException protocol ? protocol.Code :
                        error is OperationCanceledException or TimeoutException ? "TIMEOUT" :
                        error is IOException or SocketException ? "PROTOCOL" : "INTERNAL";
                    if (error is ProtocolException canonical &&
                        RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(canonical))
                    {
                        await FailAsync(canonical, playbackForMedia);
                        return;
                    }
                    await FailAsync(new ProtocolException(
                        $"{(channel.mediaTrack == 1 ? "Video" : "Audio")} connection failed: {error.Message}", code), playbackForMedia);
                }
            }
            finally
            {
                lock (owner.gate)
                {
                    ownedMediaChannels.Remove(channel);
                    if (ReferenceEquals(mediaChannels[channel.mediaTrack - 1], channel))
                        mediaChannels[channel.mediaTrack - 1] = null;
                }
            }
        }

        private string DiagnosticSnapshot()
        {
            string available;
            try { available = client.Client is { } socket ? socket.Available.ToString() : "closed"; }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                available = $"unavailable({error.GetType().Name})";
            }
            return $"socketAvailableBytes={available}; {TcpSocketDiagnostics.Read(client.Client)}; " +
                ProgressDiagnostics;
        }

        public string ProgressDiagnostics
        {
            get
            {
                Connection[] channels;
                lock (owner.gate) channels = mediaChannels.OfType<Connection>().ToArray();
                return $"session={session}; {activity.Diagnostics}; {receive.Diagnostics}; {queue.Diagnostics}" +
                    string.Concat(channels.Select(channel =>
                        $" channel={channel.mediaTrack} [{channel.activity.Diagnostics}; {channel.receive.Diagnostics}]"));
            }
        }

        public ReceiveStatistics? Statistics
        {
            get
            {
                if (!accepted || Volatile.Read(ref stopping) != 0 || disposed) return null;
                Connection? video, audio;
                lock (owner.gate) { video = mediaChannels[0]; audio = mediaChannels[1]; }
                var now = Environment.TickCount64;
                var latency = controlLatency.Snapshot(now);
                var result = new ReceiveStatistics(session,
                    video?.receive.Snapshot(1) ?? new(0, 0, null),
                    audio?.receive.Snapshot(2) ?? new(0, 0, null),
                    queue.Snapshot(1), queue.Snapshot(2), latency.RttMs, latency.AgeMs, RecoveryState, queue.MediaByteBudget,
                    queue.WaitingStatistics(1), queue.WaitingStatistics(2));
                return Volatile.Read(ref stopping) != 0 || disposed ? null : result;
            }
        }

        private Task<bool> FailAudioWaitAdmissionAsync(RecoveryPlayback recovery, ProtocolException error, Connection channel)
        {
            if (!recovery.TryClaimAudioWaitAdmissionFailure(error, channel.mediaIncarnation, TryClaimFailure, out var selectedFailure))
                return Task.FromResult(false);
            return FailClaimedAsync(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(selectedFailure) ? selectedFailure :
                new ProtocolException($"Video connection failed: {selectedFailure.Message}", selectedFailure.Code),
                playbackForMedia);
        }

        private bool TryClaimFailure() => Interlocked.CompareExchange(ref failing, 1, 0) == 0;

        private Task<bool> FailAsync(Exception error, IPlayback? playback = null) =>
            TryClaimFailure() ? FailClaimedAsync(error, playback) : Task.FromResult(false);

        private async Task<bool> FailClaimedAsync(Exception error, IPlayback? playback)
        {
            if (!telemetryNegotiated) error = Volatile.Read(ref mediaEof) ?? error;
            var code = error is ProtocolException protocol ? protocol.Code :
                error is OperationCanceledException ? "TIMEOUT" : "PROTOCOL";
            if (accepted)
                telemetry.SessionFailure(code);
            bool failureDuringStop;
            lock (controlStartGate)
            {
                failureDuringStop = telemetryNegotiated && accepted &&
                    Interlocked.CompareExchange(ref telemetryTerminalDecision, 2, 0) == 1;
                if (!failureDuringStop) Interlocked.Exchange(ref stopping, 1);
            }
            if (failureDuringStop)
            {
                fatalAdmitted.TrySetResult();
                owner.notify(new("Failure during stop", error.Message));
                return false;
            }
            liveSummary.Close();
            peerTerminal.TrySetResult();
            if (!telemetryNegotiated) _ = playbackCancellation.CancelAsync();
            if (accepted && telemetryNegotiated)
            {
                var terminalBody = JsonData.Object(("code", code),
                    ("message", error.Message[..Math.Min(2048, error.Message.Length)]), ("fatal", true));
                var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                fatalTransaction = TrackControlWriteRoot(() => Task.Run(async () =>
                {
                    using (deadline)
                    {
                        await AwaitTerminalRetirementAsync(deadline.Token, TimeSpan.FromSeconds(5));
                        await SendTelemetryTerminalAsync(PacketType.Error, terminalBody, deadline.Token);
                    }
                }));
                fatalAdmitted.TrySetResult();
                retirement.TrySetResult();
                owner.notify(new(code, error.Message));
                return false;
            }
            var detail = error.Message + " " + DiagnosticSnapshot();
            owner.notify(mediaConnection && !accepted
                ? new("Media connection rejected", $"{code}: {detail}")
                : IsUnaffiliated && code != "INTERNAL"
                ? new("Connection rejected", $"{code}: {detail}")
                : new(code, detail));
            var delivered = false;
            try
            {
                await SendAsync(accepted
                    ? Packet.Control(PacketType.Error, session, JsonData.Object(("code", code), ("message", error.Message[..Math.Min(2048, error.Message.Length)]), ("fatal", true)))
                    : Packet.Control(PacketType.Reject, session, JsonData.Object(("code", code), ("message", error.Message[..Math.Min(2048, error.Message.Length)]))));
                delivered = true;
            }
            catch (Exception sendError) when (sendError is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                owner.notify(new("Control closed", $"Could not deliver {code}: {sendError.GetType().Name}"));
            }
            finally { retirement.TrySetResult(); }
            return delivered;
        }

        private async Task DrainRejectedInputAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await telemetryWriter.WaitLegacyAsync(deadline.Token);
                try
                {
                    brokenWriter = true;
                    client.Client.Shutdown(SocketShutdown.Send);
                }
                finally { telemetryWriter.Release(); }
                var buffer = new byte[4096];
                var remaining = 65536 + Wire.HeaderSize;
                while (remaining > 0)
                {
                    var count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), deadline.Token);
                    if (count == 0) break;
                    remaining -= count;
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (Exception error) when (IsUnaffiliated && IsPeerTransportFailure(error))
            {
                owner.notify(new("Control closed", $"Could not drain rejected input: {error.GetType().Name}"));
            }
            catch (Exception error) when (error is IOException or SocketException or
                OperationCanceledException or ObjectDisposedException)
            {
                NotifyCleanupFailure("rejected-input-drain", error);
            }
        }

        private void AttachTelemetry(object source)
        {
            if (telemetryNegotiated && source is IReceiverTelemetryPlayback playback) playback.AttachTelemetry(telemetry);
        }

        private Task BeginNativeRetirement()
        {
            lock (nativeRetirementGate)
            {
                return nativeRetirement ??= Task.Run(async () =>
                {
                    var cancellationWork = playbackCancellation.CancelAsync();
                    try
                    {
                        await startupSettled.Task;
                        await cancellationWork;
                        if (retirePlayback is not null) await retirePlayback();
                        retirementFence.ResourceRetired();
                    }
                    catch (Exception error)
                    {
                        retirementFence.ResourceFailed();
                        telemetry.Event(new(1, 5, 0, 0, ReceiverTelemetryCollector.NowNs(), 10, [4]), failure: true);
                        NotifyCleanupFailure("native-retirement", error);
                        throw;
                    }
                });
            }
        }

        private async Task AwaitTerminalRetirementAsync(CancellationToken teardown, TimeSpan? cleanupBudget = null)
        {
            using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(teardown);
            cleanup.CancelAfter(cleanupBudget ?? TimeSpan.FromSeconds(StreamRecovery.StopAcknowledgementTimeoutSeconds - 1));
            try { await BeginNativeRetirement().WaitAsync(cleanup.Token); }
            catch (OperationCanceledException) when (!teardown.IsCancellationRequested)
            {
                owner.notify(new("Cleanup pending", "Native retirement remains owned; terminal reports unavailable final evidence."));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                NotifyCleanupFailure("terminal-retirement", error);
            }
        }

        private Task SendTelemetryTerminalAsync(PacketType type, System.Text.Json.Nodes.JsonObject body,
            CancellationToken teardown)
        {
            lock (client)
            {
                if (disposed) return Task.FromException(new IOException("Receiver connection has retired."));
                var task = TrackControlWriteRoot(() => SendTelemetryTerminalOwnedAsync(type, body, teardown));
                pendingWrites.Add(task);
                _ = task.ContinueWith(completed =>
                {
                    lock (client) pendingWrites.Remove(completed);
                    if (completed.Exception is { } failure) NotifyCleanupFailure("telemetry-terminal", failure.GetBaseException());
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            }
        }

        private async Task SendTelemetryTerminalOwnedAsync(PacketType type, System.Text.Json.Nodes.JsonObject body,
            CancellationToken teardown)
        {
            await terminalWriter.WaitAsync(teardown);
            try
            {
                using var reserved = telemetryWriter.ReserveTerminal();
                Task Write(TelemetryTerminal reference, CancellationToken token)
                {
                    body["finalSeq"] = reference.FinalSequence is { } sequence
                        ? sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                    body["cleanupSucceeded"] = reference.CleanupSucceeded
                        ?? throw new InvalidOperationException("Terminal cleanup outcome is unavailable.");
                    if (reference.FinalSkipReason is { } skip)
                        body["finalSkipReason"] = skip switch
                        {
                            TelemetryFinalSkipReason.PreparationTimeout => "PREPARATION_TIMEOUT",
                            TelemetryFinalSkipReason.PreparationFailed => "PREPARATION_FAILED",
                            TelemetryFinalSkipReason.Unavailable => "UNAVAILABLE",
                            TelemetryFinalSkipReason.WriteSkipped => "WRITE_SKIPPED",
                            _ => throw new InvalidOperationException("Invalid final skip reason.")
                        };
                    return WriteTelemetryAsync(Packet.Control(type, session, body), token);
                }
                if (publishedTerminal is { } previous)
                {
                    if (publishedTerminalType == PacketType.Stop && type == PacketType.SessionEnd)
                        await telemetryWriter.WriteTerminalReferenceAsync(previous, Write, teardown);
                    return;
                }
                _ = telemetryWriter.Quiesce();
                var publicationStopped = telemetryPublication.Stop();
                telemetry.State(0, new(1, 1, 0, 0, ReceiverTelemetryCollector.NowNs(), 0, []));
                var final = await ReceiverTelemetryFinal.PrepareAsync(telemetry,
                    retirementFence.ResourcesRetired, retirementFence.CleanupSucceeded, teardown,
                    error => NotifyCleanupFailure("telemetry-final-preparation", error),
                    timeout => owner.notify(new("Telemetry preparation timeout", timeout.Diagnostic)), publicationStopped);
                publishedTerminal = await telemetryWriter.WriteTerminalAsync(final, Write, teardown);
                publishedTerminalType = type;
            }
            catch (ControlEofDeliveryException error)
            {
                eofTerminalDeliveryFailed = true;
                owner.notify(new("Control closed", $"Could not deliver terminal telemetry: {error.InnerException!.GetType().Name}"));
            }
            catch (ReceiverTelemetryFinalWriteSkippedException)
            {
                owner.notify(new("Telemetry final skipped", "finalSeq=null; finalSkipReason=WRITE_SKIPPED; terminal delivery unavailable."));
                throw;
            }
            finally { terminalWriter.Release(); }
        }

        private Connection[] RetireMedia()
        {
            Connection[] channels;
            lock (owner.gate) channels = ownedMediaChannels.ToArray();
            foreach (var channel in channels) channel.Abort();
            return channels;
        }

        private void AbortRetiredLane(uint track, int incarnation)
        {
            if (incarnation <= 0) return;
            Connection[] channels;
            lock (owner.gate)
            {
                if (readyIncarnations[track - 1] == incarnation)
                {
                    readyIncarnations[track - 1] = 0;
                    Interlocked.Decrement(ref tracksReady);
                }
                channels = ownedMediaChannels.Where(channel =>
                    channel.mediaTrack == track && channel.mediaIncarnation == incarnation).ToArray();
            }
            foreach (var channel in channels) channel.Abort();
        }

        private void MarkLaneReady(RecoveryPlayback recovery, Packet packet)
        {
            var incarnation = JsonObject.Number(packet.Object(), "incarnation");
            lock (owner.gate)
            {
                if (!recovery.IsCurrentConfiguration(packet)) return;
                if (readyIncarnations[packet.Track - 1] == 0) Interlocked.Increment(ref tracksReady);
                readyIncarnations[packet.Track - 1] = incarnation;
            }
        }

        private async Task PumpAsync(IPlayback playback, TrackState state, uint track)
        {
            var ready = false;
            try
            {
                using var scheduling = playback.EnterTrack(track);
                while (true)
                {
                    var packet = await queue.TakeAsync(track, playbackCancellation.Token);
                    if (Wire.IsMedia(packet.Type)) playback.ObserveDequeued(packet);
                    var operation = track == 1 ? ReceiverOperation.Video : ReceiverOperation.Audio;
                    var telemetryOperation = telemetryNegotiated ? Interlocked.Increment(ref nextTelemetryOperation) : 0;
                    var telemetryOutcome = 1;
                    if (telemetryOperation > 0 && packet.Generation <= int.MaxValue)
                        telemetry.Operation(3 + (int)track, new(track == 2 ? 6 : 7, 3, (int)track,
                            (int)packet.Generation, ReceiverTelemetryCollector.NowNs(), packet.PtsUs,
                            [packet.Payload.Length, -1, 0, 3, telemetryOperation]));
                    activity.Begin(operation, packet);
                    try
                    {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(playbackCancellation.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    if (packet.Type == PacketType.StreamConfig)
                    {
                        if (ready && playback is not RecoveryPlayback)
                        {
                            if (playback is not RecoveryPlayback)
                                Interlocked.Exchange(ref startup, Environment.TickCount64);
                            Interlocked.Decrement(ref tracksReady);
                            ready = false;
                        }
                        if (playback is not RecoveryPlayback) state.Configure(packet);
                        try { await playback.ConfigureAsync(packet, timeout.Token); }
                        catch (TimeoutException) when (playback is RecoveryPlayback deadlineRecovery)
                        {
                            deadlineRecovery.CheckRecoveryHealth(track);
                            var incarnation = deadlineRecovery.RetiredLaneIncarnation(track);
                            if (incarnation == 0) throw;
                            AbortRetiredLane(track, incarnation);
                            continue;
                        }
                        if (playback is RecoveryPlayback recovering && !recovering.IsCurrentConfiguration(packet)) continue;
                        if (playback is not RecoveryPlayback) state.MarkReady(packet.Track);
                        if (playback is RecoveryPlayback recovered && !recovered.TryMarkReady(packet))
                        {
                            AbortRetiredLane(track, recovered.RetiredLaneIncarnation(track));
                            continue;
                        }
                        try
                        {
                            var readyPacket = playback is RecoveryPlayback lane
                                ? lane.CreateReady(packet)
                                : new Packet(PacketType.StreamReady, session, packet.Track, packet.Generation, -1, 0,
                                    JsonData.Bytes(JsonData.Object(("ok", true),
                                        ("incarnation", JsonObject.Number(packet.Object(), "incarnation")))));
                            await SendAsync(readyPacket, timeout.Token, playback as RecoveryPlayback);
                        }
                        catch (OperationCanceledException) when (playback is RecoveryPlayback retired &&
                            !retired.IsCurrentConfiguration(packet) && !playbackCancellation.IsCancellationRequested)
                        {
                            continue;
                        }
                        if (playback is RecoveryPlayback configured && !configured.IsCurrentConfiguration(packet)) continue;
                        if (playback is RecoveryPlayback initialized && !initialized.TryReadyWritten(packet))
                        {
                            AbortRetiredLane(track, initialized.RetiredLaneIncarnation(track));
                            continue;
                        }
                        if (playback is RecoveryPlayback readyRecovery) MarkLaneReady(readyRecovery, packet);
                        else
                        {
                            ready = true;
                            Interlocked.Increment(ref tracksReady);
                        }
                        if (telemetryNegotiated && packet.Generation <= int.MaxValue)
                            telemetry.State(14 + (int)track, new(2, 9, (int)track, (int)packet.Generation,
                                ReceiverTelemetryCollector.NowNs(), 0, []));
                    }
                    else
                    {
                        if (playback is not RecoveryPlayback) state.Media(packet);
                        try { await playback.PresentAsync(packet, timeout.Token); }
                        catch (TimeoutException) when (playback is RecoveryPlayback deadlineRecovery)
                        {
                            deadlineRecovery.CheckRecoveryHealth(track);
                            var incarnation = deadlineRecovery.RetiredLaneIncarnation(track);
                            if (incarnation == 0) throw;
                            AbortRetiredLane(track, incarnation);
                            continue;
                        }
                    }
                    telemetryOutcome = 4;
                    }
                    catch (RecoveryPlayback.NativeFailure error) when (playback is RecoveryPlayback failed)
                    {
                        telemetryOutcome = 5;
                        if (failed.RetireNativeFailure(packet, error))
                            AbortRetiredLane(track, failed.RetiredLaneIncarnation(track));
                        else
                            owner.notify(new("Retired native operation failed",
                                $"track={track}; {error.Message}"));
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        telemetryOutcome = 5;
                        throw;
                    }
                    finally
                    {
                        if (telemetryOperation > 0 && packet.Generation <= int.MaxValue)
                            telemetry.Operation(3 + (int)track, new(track == 2 ? 6 : 7,
                                telemetryOutcome, (int)track, (int)packet.Generation,
                                ReceiverTelemetryCollector.NowNs(), packet.PtsUs,
                                [packet.Payload.Length, -1, telemetryOutcome == 5 ? 9 : 0, 3, telemetryOperation]));
                        activity.Complete(operation);
                        queue.Complete(packet);
                    }
                }
            }
            catch (ControlWriteRetiredException) { }
            catch (OperationCanceledException) when (playbackCancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                await FailAsync(error is ProtocolException ? error :
                    new ProtocolException($"Playback failed: {error.Message}",
                        error is TimeoutException ? "TIMEOUT" : track == 2 ? "AUDIO_FAILED" : "DECODER_FAILED"), playback);
            }
        }

        private async Task WatchdogAsync(IPlayback playback)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            var nextPing = Environment.TickCount64 + 2000;
            var nextTransportProbe = Environment.TickCount64;
            try
            {
                while (await timer.WaitForNextTickAsync(playbackCancellation.Token))
                {
                    if (Volatile.Read(ref stopping) != 0) continue;
                    var now = Environment.TickCount64;
                    if (now >= nextTransportProbe && activity.ReadNoProgressMs >= 250)
                    {
                        activity.RecordTransport(TcpSocketDiagnostics.Read(client.Client));
                        nextTransportProbe = now + 250;
                    }
                    var tracksConfigured = Volatile.Read(ref tracksReady) == expectedTracks;
                    var generationStarted = Interlocked.Read(ref startup);
                    if (now - Interlocked.Read(ref lastInput) >= 10_000 ||
                        playback is not RecoveryPlayback && !tracksConfigured && now - generationStarted >= 10_000)
                        throw new ProtocolException("Session startup or incoming traffic timed out.", "TIMEOUT");
                    if (now >= nextPing)
                    {
                        if (controlLatency.Begin(now) is { } nonce)
                            await SendAsync(Packet.Control(PacketType.Ping, session, JsonData.Object(("nonce", nonce))));
                        nextPing = now + 2000;
                    }
                }
            }
            catch (ControlWriteRetiredException) { }
            catch (OperationCanceledException) when (playbackCancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                await FailAsync(error, playback);
            }
        }

        private async Task TrackWatchdogAsync(IPlayback playback, uint track)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            var presentationDeadline = new PresentationDeadline(Interlocked.Read(ref startup));
            var presentationSuspended = false;
            Task? nativeHealth = null;
            CancellationToken? nativeHealthEpoch = null;
            long healthStarted = 0;
            try
            {
                while (await timer.WaitForNextTickAsync(playbackCancellation.Token))
                {
                    if (Volatile.Read(ref stopping) != 0) continue;
                    var now = Environment.TickCount64;
                    var recovery = playback as RecoveryPlayback;
                    recovery?.CheckRecoveryHealth(track);
                    if (recovery is not null)
                        AbortRetiredLane(track, recovery.RetiredLaneIncarnation(track));
                    _ = recovery?.ScheduleProofPolling(track, playbackCancellation.Token);
                    if (nativeHealth is { IsCompleted: true })
                    {
                        var completed = nativeHealth;
                        var completedEpoch = nativeHealthEpoch;
                        nativeHealth = null;
                        nativeHealthEpoch = null;
                        try { await completed; }
                        catch (Exception error) when (recovery is not null && completedEpoch is { } observedEpoch)
                        {
                            if (recovery.RetireHealthFailure(track, observedEpoch, error))
                                AbortRetiredLane(track, recovery.RetiredLaneIncarnation(track));
                            else if (!recovery.IsCurrentPlaybackHealth(track, observedEpoch))
                                owner.notify(new("Retired health check failed",
                                    $"track={track}; type={error.GetType().Name}; {error.Message}"));
                            else throw;
                        }
                    }
                    if (nativeHealth is null)
                    {
                        nativeHealthEpoch = recovery?.CapturePlaybackHealthEpoch(track);
                        if (recovery is null || nativeHealthEpoch is not null)
                        {
                            healthStarted = now;
                            nativeHealth = recovery is not null
                                ? recovery.StartPlaybackHealth(track, nativeHealthEpoch!.Value)
                                : Task.Run(() =>
                                {
                                    if (Volatile.Read(ref stopping) == 0 && !playbackCancellation.IsCancellationRequested)
                                        playback.CheckHealth();
                                });
                        }
                    }
                    else if (now - healthStarted >= 10_000 &&
                        (recovery is null || nativeHealthEpoch is { } pendingEpoch && recovery.IsCurrentPlaybackHealth(track, pendingEpoch)))
                    {
                        var timeout = new TimeoutException($"Track {track} native health check did not finish within 10 seconds.");
                        if (recovery is null) throw timeout;
                        if (nativeHealthEpoch is { } epoch && recovery.RetireHealthFailure(track, epoch, timeout))
                            AbortRetiredLane(track, recovery.RetiredLaneIncarnation(track));
                    }

                    if (!hasVideo || track == 2) continue;
                    var configured = recovery is not null ? recovery.VideoReadyAtMilliseconds > 0 :
                        Volatile.Read(ref tracksReady) == expectedTracks;
                    var generationStarted = recovery?.VideoReadyAtMilliseconds ?? Interlocked.Read(ref startup);
                    var presentationEpoch = recovery?.CapturePlaybackHealthEpoch(track);
                    if ((recovery is null || !recovery.VideoRecovering) &&
                        playback is IVideoPlaybackProgress progress &&
                        presentationDeadline.HasExpired(now, generationStarted, configured, progress))
                    {
                        var timeout = new TimeoutException("Video presentation timed out.");
                        if (recovery is null) throw timeout;
                        if (presentationEpoch is { } epoch && recovery.RetireHealthFailure(track, epoch, timeout))
                            AbortRetiredLane(track, recovery.RetiredLaneIncarnation(track));
                    }
                    if (presentationSuspended != presentationDeadline.IsSuspended)
                    {
                        presentationSuspended = presentationDeadline.IsSuspended;
                        owner.notify(new("Video", presentationSuspended
                            ? "Receiver window is occluded; presentation deadline suspended while decoding and liveness continue."
                            : "Receiver window is visible; presentation deadline resumed."));
                    }
                }
            }
            catch (OperationCanceledException) when (playbackCancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                await FailAsync(error is ProtocolException ? error :
                    new ProtocolException($"Playback health failed: {error.Message}",
                        error is TimeoutException ? "TIMEOUT" : track == 2 ? "AUDIO_FAILED" : "DECODER_FAILED"), playback);
            }
            finally
            {
                // Cancellation retires admission, not an already-running native observation.
                if (nativeHealth is not null)
                {
                    try { await nativeHealth; }
                    catch (Exception error)
                    {
                        owner.notify(new("Health check failed during retirement",
                            $"track={track}; type={error.GetType().Name}; {error.Message}"));
                    }
                }
            }
        }

        public async Task StopAsync(string reason)
        {
            liveSummary.Close();
            lock (client)
            {
                if (disposed || ended.Task.IsCompleted) return;
                lock (controlStartGate)
                {
                    if (telemetryNegotiated &&
                        Interlocked.CompareExchange(ref telemetryTerminalDecision, 1, 0) == 2) return;
                    Interlocked.Exchange(ref stopping, 1);
                }
                _ = telemetryWriter.Quiesce();
                if (!telemetryNegotiated) _ = playbackCancellation.CancelAsync();
            }
            // Recovery drains started media/control frames before sending SESSION_END.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(
                streamRecovery ? StreamRecovery.StopAcknowledgementTimeoutSeconds : 2));
            try
            {
                if (accepted)
                {
                    if (telemetryNegotiated)
                    {
                        await AwaitTerminalRetirementAsync(deadline.Token);
                        await SendTelemetryTerminalAsync(PacketType.Stop, JsonData.Object(("reason", reason)), deadline.Token);
                    }
                    else
                        await SendAsync(Packet.Control(PacketType.Stop, session, JsonData.Object(("reason", reason))), deadline.Token).WaitAsync(deadline.Token);
                    if (streamRecovery)
                        deadline.CancelAfter(TimeSpan.FromSeconds(StreamRecovery.StopAcknowledgementTimeoutSeconds));
                    await ended.Task.WaitAsync(deadline.Token);
                }
            }
            catch (Exception error) when (error is TimeoutException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                owner.notify(new("Disconnect", $"Closing control connection: {error.GetType().Name}"));
            }
            finally
            {
                retirement.TrySetResult();
                try { await Completion.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { Abort(); }
            }
        }

        public void Abort()
        {
            liveSummary.Close();
            // Media retirement acquires the server gate; never nest it inside the client lock.
            RetireMedia();
            lock (client)
            {
                if (disposed) return;
                cancellation.Cancel();
                client.Dispose();
            }
        }

        public void Dispose()
        {
            liveSummary.Close();
            Task workers;
            lock (client)
            {
                if (disposed) return;
                disposed = true;
                client.Dispose();
                workers = Task.WhenAll(pendingWrites.Concat(
                    new[] { retirementWorkers, pendingControlRead, telemetryWriter.Quiesce(),
                        telemetryPublication.Stop(), telemetry.Quiesce(), fatalTransaction }.OfType<Task>()));
                if (directWriteRoots is { } roots && directWriteOperations is { } operations)
                    _ = operations.SealAfterAsync(roots.SealAndJoinAsync(),
                        telemetryPublication.Stop(), telemetryWriter.Quiesce());
            }
            lock (owner.gate) owner.retiringConnections.Add(this);
            resourceDisposal = DisposeResourcesAsync(workers);
        }

        private async Task DisposeResourcesAsync(Task workers)
        {
            var deferred = !workers.IsCompleted;
            var failed = false;
            try { await workers; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                failed = true;
                NotifyCleanupFailure("connection-workers", error);
            }
            foreach (var (resource, origin) in new (IDisposable?, string)[]
                { (queue, "queue"), (telemetryPublication, "telemetry-publication"),
                    (telemetryWriter, "telemetry-writer"), (writer, "control-writer"), (terminalWriter, "terminal-writer"),
                    (playbackCancellation, "playback-cancellation"), (cancellation, "transport-cancellation") })
            {
                try { resource?.Dispose(); }
                catch (Exception error)
                {
                    failed = true;
                    NotifyCleanupFailure(origin, error);
                }
            }
            retirementFence.ControlFinished();
            var released = ReleaseSessionLease();
            Volatile.Write(ref resourcesDisposed, released);
            if (released) lock (owner.gate) owner.retiringConnections.Remove(this);
            if (deferred && !failed && released)
                owner.notify(new("Cleanup complete", "origin=connection-retirement; receiver resources released."));
        }

        private void NotifyCleanupFailure(string origin, Exception error)
        {
            if (telemetryNegotiated && accepted && mediaTrack == 0 && error is not TimeoutException)
                retirementFence.CleanupFailed();
            var type = error.GetType().Name;
            owner.notify(new("Cleanup failed", $"origin={origin}; code=INTERNAL; type={type[..Math.Min(80, type.Length)]}"));
        }

        private bool ReleaseSessionLease(bool destroyingListener = false)
        {
            if (!retirementFence.ClaimRelease(destroyingListener)) return false;
            var lease = SessionLease;
            SessionLease = null;
            try { lease?.Dispose(); return true; }
            catch (Exception error) { NotifyCleanupFailure("session-lease", error); return false; }
        }

        public void ReleaseForListenerDestruction()
        {
            _ = ReleaseSessionLease(destroyingListener: true);
            lock (owner.gate) owner.retiringConnections.Remove(this);
        }
    }
}
