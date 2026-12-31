using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;
using LaneMonitor = System.Threading.Monitor;

namespace RedrainCast.Send.Core;

internal sealed class RecoverySender
{
    private readonly object gate = new();
    private readonly object audioWriteStartGate = new();
    private readonly CancellationTokenSource audioLifetime = new();
    private readonly CancellationTokenSource videoLifetime = new();
    private Task videoCapture = Task.CompletedTask, videoKeyRequest = Task.CompletedTask;
    private Task? videoCleanup;
    private bool videoCaptureStarted;
    private Task audioCapture = Task.CompletedTask, audioTransmission = Task.CompletedTask;
    private Task? audioCleanup;
    private Task? audioFailureNotification;
    private int configurationCount;
    private long configurationBytes;
    private readonly Queue<Message> video = new(), audio = new();
    private readonly SemaphoreSlim videoWake = new(0), audioWake = new(0), controlGate = new(1);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource laneRetirementAllowed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int failedTrackMask;
    private readonly CaptureSettings settings;
    private ReceiverOptions effectiveOptions = ReceiverOptions.None;
    private OptionalFeatureCapabilities optionalFeatures = OptionalFeatureCapabilities.None;
    private Action<OptionalFeatureCapabilities>? featuresDiscovered;
    private SetupControlReader? setupControls;
    private NearbyNetworkBinding? networkBinding;
    private long setupDeadlineTimestamp;
    private readonly IRecoverableVideoSource? source;
    private readonly IAudioSource? audioSource;
    private readonly Action<string> status;
    private readonly long session;
    private readonly NetworkStream control;
    private readonly SenderLocalTelemetry? telemetry;
    private readonly Action? ownerRetired;
    private Action? retireDiagnostics;
    private SenderLiveDiagnosticBridge? liveDiagnosticBridge;
    private VerifiedLiveDiagnosticsHello? liveDiagnosticsHello;
    private bool liveDiagnosticsNegotiated;
    private Task? liveDiagnosticWorker;
    private DirectTelemetryObserver? directObserver;
    private long directConnectionOrdinal;
    internal SenderPostAdmissionObservation? IntakeObservation { get; private set; }
    private LiveDiagnosticCollector? pairedDiagnostics;
    private LiveDiagnosticCollector.Claim? pairedClaim;
    private long pairedSetupDeadlineNs;
    private long pairedTerminalPhaseDeadlineNs;
    private long writeOperation;
    private readonly CancellationTokenSource transport = new(), media = new(), laneWrites = new();
    private byte[]? configuration;
    private enum RecoveryPhase { WaitReady, WaitSource, WaitProof, Active }
    private sealed class TrackRecovery
    {
        public readonly object Gate = new();
        public uint Generation = 1, Announced, ReadyGeneration;
        public int Incarnation, AnnouncedIncarnation, ReadyIncarnation;
        public volatile bool Failed;
        public int QueuedConfigurations;
        public long QueuedConfigurationBytes;
        public readonly Queue<Message> QueuedMedia = new();
        public long QueuedPayloadBytes, QueuedMediaBytes;
        public Message? QueuedTail, QueuedMediaTail;
        public List<Func<string>>? PendingStatus;
        public TaskCompletionSource? Ready;
        public volatile RecoveryPhase Phase = RecoveryPhase.WaitReady;
        public RecoveryDeadline Deadline = new();
        public long Cutoff, SentKey = -1, Completed = -1;
        public bool KeyProven;
        public Message? Writing;
        public bool WritingStarted;
        public Message? PendingReady;
        public volatile bool InitialReady;
        public bool AttemptRetired;
        public long AttemptDeadlineTimestamp;
        public CancellationToken AttemptCancellation;
        public CancellationToken AttemptEnded;
        public TaskCompletionSource? RestartLane;
    }
    private readonly TrackRecovery videoRecovery = new(), audioRecovery = new();
    private readonly List<(long Start, long End)> writtenAudio = [];
    private long? pendingAudioCompletion;
    private bool audioMediaWritten;
    private byte[]? audioConfiguration;
    private AudioPacketFormat audioFormat = new("raw");
    private bool WindowsSelectedTiming => settings.SyncVideoToAudio && settings.EnableVideo && settings.EnableAudio;
    private sealed class SelectedStopAdmissionException() : OperationCanceledException(
        "Selected sender admission lost to normal stop.");

    private bool StopOwnsCancellation(OperationCanceledException error) =>
        media.IsCancellationRequested || transport.IsCancellationRequested ||
        WindowsSelectedTiming && stopping && error is SelectedStopAdmissionException;
    private (long Origin, int Priming)? audioSourceMapping;
    private bool initialAudioReady;
    private long? communicatedAudioCutoff;
    private string? audioReadyNonce;
    private bool initialAudioCutoffPending;
    private bool audioWriteFailed;
    private volatile bool stopping;
    private long lastInput = Environment.TickCount64, lastSync = long.MinValue;
    private Func<long> recoveryNow = static () => Environment.TickCount64;
    private bool remoteStop;
    private volatile bool transmissionStarted;
    private string stopReason = "user";
    private readonly TerminalFailure terminal = new();
    private bool controlBroken;
    private AssociationRejectionException? retiringAssociation;
    private readonly TrackLaneIncarnations incarnations = new();
    private readonly LaneTiming videoTiming = new(), audioTiming = new();

    private readonly struct LaneScope : IDisposable
    {
        private readonly RecoverySender owner;
        private readonly TrackRecovery recovery;

        public LaneScope(RecoverySender owner, TrackRecovery recovery)
        {
            this.owner = owner;
            this.recovery = recovery;
            LaneMonitor.Enter(recovery.Gate);
        }

        public void Dispose()
        {
            LaneMonitor.Exit(recovery.Gate);
            if (Volatile.Read(ref recovery.PendingStatus) is not null && !LaneMonitor.IsEntered(recovery.Gate))
                owner.FlushStatus(recovery);
        }
    }

    private LaneScope EnterLane(TrackRecovery recovery) => new(this, recovery);

    private void ReportStatus(Func<string> describe)
    {
        var recovery = LaneMonitor.IsEntered(videoRecovery.Gate) ? videoRecovery :
            LaneMonitor.IsEntered(audioRecovery.Gate) ? audioRecovery : null;
        if (recovery is not null)
            (recovery.PendingStatus ??= []).Add(describe);
        else if (!stopping)
            status(describe());
    }

    private void FlushStatus(TrackRecovery recovery)
    {
        List<Func<string>>? pending;
        lock (recovery.Gate)
        {
            pending = recovery.PendingStatus;
            recovery.PendingStatus = null;
        }
        if (pending is null) return;
        foreach (var describe in pending)
        {
            if (stopping) break;
            status(describe());
        }
    }

    private sealed class AssociationRejectionException(string code, string message, long session, string channel)
        : IOException($"{code}: {message}")
    {
        public string Code { get; } = code;
        public long Session { get; } = session;
        public string Channel { get; } = channel;
    }

    private sealed class LaneTiming
    {
        public long Received, Written, LastReceiptUs, LastPtsUs, MaximumReceiptGapUs, MaximumGateWaitUs;
        public long WriteStartedUs, MaximumWriteUs;
        public LaneTiming Snapshot() => (LaneTiming)MemberwiseClone();
        public string Describe(int count, long bytes, long headPts, long tailPts, long now) =>
            $"queued={count}, bytes={bytes}, headPtsUs={headPts}, tailPtsUs={tailPts}, received={Received}, written={Written}, " +
            $"lastPtsUs={LastPtsUs}, receiptIdleUs={(LastReceiptUs > 0 ? now - LastReceiptUs : -1)}, " +
            $"receiptGapMaxUs={MaximumReceiptGapUs}, gateWaitMaxUs={MaximumGateWaitUs}, " +
            $"writeBusyUs={(WriteStartedUs > 0 ? now - WriteStartedUs : 0)}, writeMaxUs={MaximumWriteUs}";
        public void ReceivedAt(long pts, long receipt, long entered)
        {
            if (LastReceiptUs > 0) MaximumReceiptGapUs = Math.Max(MaximumReceiptGapUs, receipt - LastReceiptUs);
            MaximumGateWaitUs = Math.Max(MaximumGateWaitUs, entered - receipt);
            LastReceiptUs = receipt; LastPtsUs = pts; Received++;
        }
    }

    private Func<string> TransportTiming(uint track)
    {
        var now = QpcUs();
        var recovery = track == 1 ? videoRecovery : audioRecovery;
        var queue = track == 1 ? video : audio;
        var timing = (track == 1 ? videoTiming : audioTiming).Snapshot();
        var generation = recovery.Generation;
        var phase = recovery.Phase;
        var count = queue.Count;
        var bytes = recovery.QueuedPayloadBytes;
        var headPts = queue.TryPeek(out var head) ? head.PtsUs : -1;
        var tailPts = recovery.QueuedTail?.PtsUs ?? -1;
        return () => $"session={session}, track={track}, generation={generation}, phase={phase}; " +
            timing.Describe(count, bytes, headPts, tailPts, now);
    }

    internal sealed class VerifiedLiveDiagnosticsHello
    {
        private sealed record EndpointIdentity(IPAddress LocalAddress, int LocalPort,
            IPAddress RemoteAddress, int RemotePort);
        private readonly long session;
        private readonly NetworkStream control;
        private readonly Socket? socket;
        private readonly TcpClient? connectedClient;
        private readonly EndpointIdentity? endpoints;
        internal SenderLiveDiagnosticBridge Bridge { get; }

        private VerifiedLiveDiagnosticsHello(long session, NetworkStream control,
            LiveRecordStartCoverage coverage, Func<long> monotonicNanoseconds, TcpClient? connectedClient,
            Socket? socket, EndpointIdentity? endpoints)
        {
            this.session = session;
            this.control = control;
            this.socket = socket;
            this.connectedClient = connectedClient;
            this.endpoints = endpoints;
            Bridge = new SenderLiveDiagnosticBridge(session, true, coverage, monotonicNanoseconds);
        }

        internal static VerifiedLiveDiagnosticsHello? Verify(JsonElement offered, JsonElement echoed,
            long session, NetworkStream control, LiveRecordStartCoverage coverage, Func<long> monotonicNanoseconds,
            TcpClient? connectedClient = null)
        {
            if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
            ArgumentNullException.ThrowIfNull(control);
            try
            {
                Socket? socket = null;
                EndpointIdentity? endpoints = null;
                if (connectedClient is not null)
                {
                    if (!ReferenceEquals(connectedClient.GetStream(), control)) return null;
                    socket = connectedClient.Client;
                    if (!TryEndpoints(socket, out endpoints)) return null;
                }
                var offeredTelemetry = SessionTelemetryV2.Negotiated(offered);
                var echoedTelemetry = SessionTelemetryV2.Negotiated(echoed);
                if (echoedTelemetry && !offeredTelemetry)
                    throw new ProtocolException("Unsolicited receiver telemetry acknowledgement.");
                var offeredLive = ReadLiveDiagnostics(offered);
                var echoedLive = ReadLiveDiagnostics(echoed);
                if (!offeredTelemetry || !echoedTelemetry || !offeredLive || !echoedLive)
                    return null;
                return new(session, control, coverage, monotonicNanoseconds, connectedClient, socket, endpoints);
            }
            catch (FormatException error) { throw new ProtocolException(error.Message); }
            catch (Exception error) when (error is InvalidOperationException or SocketException)
            {
                return null;
            }
        }

        internal bool Matches(long session, NetworkStream control) =>
            this.session == session && ReferenceEquals(this.control, control);

        internal bool Matches(long session, NetworkStream control, Socket socket)
        {
            if (!Matches(session, control) || !ReferenceEquals(this.socket, socket) || connectedClient is null)
                return false;
            try
            {
                return ReferenceEquals(connectedClient.Client, socket) &&
                    ReferenceEquals(connectedClient.GetStream(), control) &&
                    TryEndpoints(socket, out var current) && Equals(endpoints, current);
            }
            catch (Exception error) when (error is InvalidOperationException or SocketException)
            {
                return false;
            }
        }

        private static bool TryEndpoints(Socket socket, out EndpointIdentity? endpoints)
        {
            if (socket.LocalEndPoint is IPEndPoint local && socket.RemoteEndPoint is IPEndPoint remote)
            {
                endpoints = new(local.Address, local.Port, remote.Address, remote.Port);
                return true;
            }
            endpoints = null;
            return false;
        }
    }

    internal sealed class AcceptedLiveDiagnostics
    {
        private readonly VerifiedLiveDiagnosticsHello hello;
        private readonly Socket socket;
        private readonly NetworkStream control;
        private readonly long session;

        private AcceptedLiveDiagnostics(VerifiedLiveDiagnosticsHello hello, Socket socket, NetworkStream control,
            long session)
        {
            this.hello = hello;
            this.socket = socket;
            this.control = control;
            this.session = session;
        }

        internal static AcceptedLiveDiagnostics? Verify(VerifiedLiveDiagnosticsHello? hello, JsonElement acceptance,
            bool telemetrySelected, bool telemetryAccepted, long session, NetworkStream control, Socket? socket,
            SenderLiveDiagnosticBridge? bridge)
        {
            if (hello is null || socket is null || bridge is null || !telemetrySelected ||
                !ReferenceEquals(hello.Bridge, bridge) || !hello.Matches(session, control, socket) ||
                !SessionTelemetryV2.Negotiated(acceptance) ||
                !ValidateLiveDiagnosticsAcceptance(acceptance, hello, telemetryAccepted))
                return null;
            return new(hello, socket, control, session);
        }

        internal bool Matches(long session, NetworkStream control, Socket socket, SenderLiveDiagnosticBridge bridge) =>
            this.session == session && ReferenceEquals(this.control, control) && ReferenceEquals(this.socket, socket) &&
            hello.Matches(session, control, socket) && ReferenceEquals(hello.Bridge, bridge);
    }

    private static bool ReadLiveDiagnostics(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new ProtocolException("Invalid live diagnostic handshake.");
        return json.TryGetProperty("liveDiagnostics", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var version) && version == 1;
    }

    internal static void SelectLiveDiagnostics(JsonObject request, VerifiedLiveDiagnosticsHello? hello,
        SenderLiveDiagnosticBridge? bridge, bool telemetrySelected, long session, NetworkStream control)
    {
        if (hello is null) return;
        if (!ReferenceEquals(hello.Bridge, bridge) || !telemetrySelected || !hello.Matches(session, control))
            throw new ProtocolException("Live diagnostics require a current HELLO, bridge, and selected session telemetry v2.");
        request["liveDiagnostics"] = 1;
    }

    internal static bool ValidateLiveDiagnosticsAcceptance(JsonElement acceptance,
        VerifiedLiveDiagnosticsHello? hello, bool telemetryAccepted)
    {
        var live = ReadLiveDiagnostics(acceptance);
        return live && hello is not null && telemetryAccepted;
    }

    internal static void ObserveDirectWrite(DirectTelemetryObserver? observer, long connectionOrdinal,
        DirectTelemetryStage stage, Message actualPacket)
        => ObserveDirectCapability(observer, connectionOrdinal, stage, actualPacket, inbound: false);

    internal static void ObserveDirectRead(DirectTelemetryObserver? observer, long connectionOrdinal,
        DirectTelemetryStage stage)
    {
        if (observer is null) return;
        observer.TryWrite(new(TelemetryEndpoint.Sender, connectionOrdinal, DirectNowNs(), stage,
            DirectTelemetryDirection.Inbound, DirectTelemetryPhase.ReadCompleted,
            DirectTelemetryProvenance.UninspectedWire, DirectControlType(stage),
            DirectTelemetryValidation.Uninspected, DirectTelemetryIssue.None));
    }

    internal static void ObserveDirectValidation(DirectTelemetryObserver? observer, long connectionOrdinal,
        DirectTelemetryStage stage, Message actualPacket, bool valid)
    {
        if (observer is null) return;
        if (valid)
            ObserveDirectCapability(observer, connectionOrdinal, stage, actualPacket, inbound: true);
        else
            observer.TryWrite(new(TelemetryEndpoint.Sender, connectionOrdinal, DirectNowNs(), stage,
                DirectTelemetryDirection.Inbound, DirectTelemetryPhase.Validated,
                DirectTelemetryProvenance.ReceivedValidated, DirectControlType(stage),
                DirectTelemetryValidation.Invalid, DirectTelemetryIssue.OtherProtocolRejection));
    }

    private static long DirectNowNs() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);

    private static DirectTelemetryControlType DirectControlType(DirectTelemetryStage stage) => stage switch
    {
        DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck => DirectTelemetryControlType.Hello,
        DirectTelemetryStage.SessionRequest => DirectTelemetryControlType.SessionRequest,
        DirectTelemetryStage.SessionAccept => DirectTelemetryControlType.SessionAccept,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static void ObserveDirectCapability(DirectTelemetryObserver? observer, long connectionOrdinal,
        DirectTelemetryStage stage, Message actualPacket, bool inbound)
    {
        if (observer is null) return;
        try
        {
            if (actualPacket.Payload.Length > 8192 ||
                (stage is DirectTelemetryStage.HelloOffer or DirectTelemetryStage.HelloAck) && actualPacket.Type != MessageType.Hello ||
                stage == DirectTelemetryStage.SessionRequest && actualPacket.Type != MessageType.SessionRequest ||
                stage == DirectTelemetryStage.SessionAccept && actualPacket.Type != MessageType.SessionAccept ||
                (inbound
                    ? stage is not (DirectTelemetryStage.HelloAck or DirectTelemetryStage.SessionAccept)
                    : stage is not (DirectTelemetryStage.HelloOffer or DirectTelemetryStage.SessionRequest)))
                throw new FormatException("Invalid direct observation packet.");
            var selection = stage is DirectTelemetryStage.SessionRequest or DirectTelemetryStage.SessionAccept;
            var json = actualPacket.Json();
            DirectTelemetryCapabilitySnapshot capability;
            if (!json.TryGetProperty("sessionTelemetry", out var value))
            {
                capability = new(DirectTelemetryCapabilityOutcome.Absent, default, default, default,
                    DirectTelemetryJsonKind.Missing, selection ? false : null);
            }
            else
            {
                var kind = DirectJsonKind(value);
                var version = DirectInteger(value, "version");
                var interval = DirectInteger(value, "intervalMs");
                var bytes = DirectInteger(value, "maxBatchBytes");
                DirectTelemetryCapabilityOutcome outcome;
                bool supported;
                try { supported = SessionTelemetryV2.Negotiated(json); }
                catch (FormatException) { supported = false; }
                if (supported) outcome = DirectTelemetryCapabilityOutcome.Supported;
                else if (kind == DirectTelemetryJsonKind.Object && version.Value is { } v &&
                    v != SessionTelemetryV2.Version)
                    outcome = DirectTelemetryCapabilityOutcome.UnsupportedVersion;
                else if (kind == DirectTelemetryJsonKind.Object && version.Value == SessionTelemetryV2.Version &&
                    interval.Value.HasValue && bytes.Value.HasValue &&
                    (interval.Value != SessionTelemetryV2.IntervalMs || bytes.Value != SessionTelemetryV2.MaximumBatchBytes))
                    outcome = DirectTelemetryCapabilityOutcome.UnsupportedParameters;
                else outcome = DirectTelemetryCapabilityOutcome.Invalid;
                capability = new(outcome, version, interval, bytes, kind,
                    selection && supported ? true : null);
            }
            var observation = new DirectTelemetryObservation(TelemetryEndpoint.Sender, connectionOrdinal,
                DirectNowNs(), stage,
                inbound ? DirectTelemetryDirection.Inbound : DirectTelemetryDirection.Outbound,
                inbound ? DirectTelemetryPhase.Validated : DirectTelemetryPhase.WriteCompleted,
                inbound ? DirectTelemetryProvenance.ReceivedValidated : DirectTelemetryProvenance.LocalGeneratedValidated,
                DirectControlType(stage),
                DirectTelemetryValidation.Valid, DirectTelemetryIssue.None, Capability: capability);
            observer.TryWrite(observation);
        }
        catch (Exception error) when (error is FormatException or ProtocolException)
        {
            observer.TryWrite(default);
        }
    }

    private static DirectTelemetryField<int> DirectInteger(JsonElement container, string name)
    {
        if (container.ValueKind != JsonValueKind.Object) return default;
        if (!container.TryGetProperty(name, out var value))
            return new(DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null);
        var kind = DirectJsonKind(value);
        if (kind == DirectTelemetryJsonKind.Null)
            return new(DirectTelemetryFieldState.Null, kind, null);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            if (number <= 0) throw new FormatException("Nonpositive capability value cannot be projected exactly.");
            return new(DirectTelemetryFieldState.Value, kind, number);
        }
        return new(DirectTelemetryFieldState.Invalid, kind, null);
    }

    private static DirectTelemetryJsonKind DirectJsonKind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => DirectTelemetryJsonKind.Null,
        JsonValueKind.Object => DirectTelemetryJsonKind.Object,
        JsonValueKind.Array => DirectTelemetryJsonKind.Array,
        JsonValueKind.String => DirectTelemetryJsonKind.String,
        JsonValueKind.Number => DirectTelemetryJsonKind.Number,
        JsonValueKind.True or JsonValueKind.False => DirectTelemetryJsonKind.Boolean,
        _ => throw new FormatException("Invalid capability JSON kind.")
    };

    private RecoverySender(CaptureSettings settings, IRecoverableVideoSource? source, IAudioSource? audioSource,
        Action<string> status, long session, NetworkStream control, SenderLocalTelemetry? telemetry, Action? ownerRetired)
    {
        this.settings = settings; this.source = source; this.audioSource = audioSource;
        this.status = status; this.session = session; this.control = control;
        this.telemetry = telemetry;
        this.ownerRetired = ownerRetired;
    }

    public static Task RunAsync(ReceiverEndpoint endpoint, CaptureSettings settings, IRecoverableVideoSource? source,
        IAudioSource? audio, Action<string> status, long session, NetworkStream control, CancellationToken stop,
        ReceiverOptions? effectiveOptions = null, SenderLocalTelemetry? telemetry = null, Action? ownerRetired = null,
        LiveDiagnosticCollector? pairedDiagnostics = null, LiveDiagnosticCollector.Claim? pairedClaim = null,
        long pairedSetupDeadlineNs = 0, Action? retireDiagnostics = null,
        OptionalFeatureCapabilities? optionalFeatures = null,
        Action<OptionalFeatureCapabilities>? featuresDiscovered = null) =>
        RunWithLiveDiagnosticBridgeAsync(endpoint, settings, source, audio, status, session, control, stop, null,
            effectiveOptions, telemetry, ownerRetired, pairedDiagnostics, pairedClaim, pairedSetupDeadlineNs,
            retireDiagnostics: retireDiagnostics, optionalFeatures: optionalFeatures,
            featuresDiscovered: featuresDiscovered);

    public static Task RunWithLiveDiagnosticBridgeAsync(ReceiverEndpoint endpoint, CaptureSettings settings,
        IRecoverableVideoSource? source, IAudioSource? audio, Action<string> status, long session,
        NetworkStream control, CancellationToken stop, SenderLiveDiagnosticBridge? liveDiagnosticBridge,
        ReceiverOptions? effectiveOptions = null, SenderLocalTelemetry? telemetry = null, Action? ownerRetired = null,
        LiveDiagnosticCollector? pairedDiagnostics = null, LiveDiagnosticCollector.Claim? pairedClaim = null,
        long pairedSetupDeadlineNs = 0, VerifiedLiveDiagnosticsHello? liveDiagnosticsHello = null,
        DirectTelemetryObserver? directObserver = null, long directConnectionOrdinal = 0,
        Action? retireDiagnostics = null, OptionalFeatureCapabilities? optionalFeatures = null,
        Action<OptionalFeatureCapabilities>? featuresDiscovered = null) =>
        RunWithIntakeObservationAsync(endpoint, settings, source, audio, status, session, control, stop,
            liveDiagnosticBridge, effectiveOptions, telemetry, ownerRetired, pairedDiagnostics, pairedClaim,
            pairedSetupDeadlineNs, liveDiagnosticsHello, directObserver, directConnectionOrdinal, retireDiagnostics,
            optionalFeatures: optionalFeatures, featuresDiscovered: featuresDiscovered);

    internal static async Task RunWithIntakeObservationAsync(ReceiverEndpoint endpoint, CaptureSettings settings,
        IRecoverableVideoSource? source, IAudioSource? audio, Action<string> status, long session,
        NetworkStream control, CancellationToken stop, SenderLiveDiagnosticBridge? liveDiagnosticBridge,
        ReceiverOptions? effectiveOptions = null, SenderLocalTelemetry? telemetry = null, Action? ownerRetired = null,
        LiveDiagnosticCollector? pairedDiagnostics = null, LiveDiagnosticCollector.Claim? pairedClaim = null,
        long pairedSetupDeadlineNs = 0, VerifiedLiveDiagnosticsHello? liveDiagnosticsHello = null,
        DirectTelemetryObserver? directObserver = null, long directConnectionOrdinal = 0,
        Action? retireDiagnostics = null, SenderPostAdmissionObservation? intakeObservation = null,
        OptionalFeatureCapabilities? optionalFeatures = null,
        Action<OptionalFeatureCapabilities>? featuresDiscovered = null, SetupControlReader? setupControls = null,
        NearbyNetworkBinding? networkBinding = null, long setupDeadlineTimestamp = 0)
    {
        var sender = new RecoverySender(settings, source, audio, status, session, control, telemetry, ownerRetired)
        {
            liveDiagnosticBridge = liveDiagnosticBridge,
            liveDiagnosticsHello = liveDiagnosticsHello,
            directObserver = directObserver,
            directConnectionOrdinal = directConnectionOrdinal,
            IntakeObservation = intakeObservation,
            retireDiagnostics = retireDiagnostics,
            pairedDiagnostics = pairedDiagnostics,
            pairedClaim = pairedClaim,
            pairedSetupDeadlineNs = pairedSetupDeadlineNs,
            optionalFeatures = optionalFeatures ?? OptionalFeatureCapabilities.None,
            featuresDiscovered = featuresDiscovered,
            setupControls = setupControls,
            networkBinding = networkBinding,
            setupDeadlineTimestamp = setupDeadlineTimestamp
        };
        sender.effectiveOptions = effectiveOptions ?? new ReceiverOptions(false,
            settings.EnableVideo ? settings.VideoQueueLimitMs : null, settings.EnableAudio ? settings.AudioQueueLimitMs : null);
        try { await sender.RunAsync(endpoint, stop); }
        catch
        {
            sender.IntakeObservation?.RecordFailure();
            throw;
        }
        finally
        {
            if (sender.IntakeObservation is { } observation)
            {
                try { control.Close(); }
                finally { await observation.SealAfterReaderAsync(); }
            }
        }
    }

    private async Task RunAsync(ReceiverEndpoint endpoint, CancellationToken stop)
    {
        var workers = new List<Task>();
        Task? reader = null, videoLane = null, audioLane = null;
        LiveDiagnosticProxyClient? diagnosticProxy = null;
        var accepted = false;
        Interlocked.Exchange(ref pairedTerminalPhaseDeadlineNs, pairedClaim is null ? 0 : pairedSetupDeadlineNs);
        using var registration = stop.Register(() => { ObservePairedTerminal(); StopMedia(); finished.TrySetResult(); });
        try
        {
            using var setup = pairedClaim is null
                ? CancellationTokenSource.CreateLinkedTokenSource(stop, transport.Token, media.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(stop, transport.Token, media.Token, pairedClaim.Lifetime);
            long diagnosticDeadline = 0;
            var setupTimeout = TimeSpan.FromSeconds(10);
            if (pairedClaim is not null)
            {
                var now = pairedDiagnostics!.MonotonicNow();
                diagnosticDeadline = Math.Min(pairedSetupDeadlineNs,
                    Math.Min(pairedClaim.ExpiresNs,
                        now > long.MaxValue - 5_000_000_000L ? long.MaxValue : now + 5_000_000_000L));
                Interlocked.Exchange(ref pairedTerminalPhaseDeadlineNs, diagnosticDeadline);
                var remaining = diagnosticDeadline - now;
                if (remaining < 1_000_000) throw new TimeoutException("Paired diagnostic setup expired.");
                setupTimeout = TimeSpan.FromTicks(remaining / 100);
            }
            if (setupDeadlineTimestamp != 0)
            {
                var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), setupDeadlineTimestamp);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("Nearby connection setup exceeded 10 seconds.");
                if (remaining < setupTimeout) setupTimeout = remaining;
            }
            setup.CancelAfter(setupTimeout);
            if (WindowsSelectedTiming)
            {
                try
                {
                    VideoClockProtocol.RequireWindowsCombination(settings.VideoCodec,
                        source?.ColorFormat ?? HdrVideoFormat.Sdr, optionalFeatures, optionalFeatures);
                }
                catch (FormatException error) { throw new VideoSyncNegotiationException(error.Message, error); }
            }
            var request = settings.Request(source?.EncoderName ?? "", effectiveOptions, source?.ColorFormat);
            if (telemetry?.ReceiverTelemetrySelected == true)
                request["sessionTelemetry"] = SessionTelemetryV2.Capability();
            SelectLiveDiagnostics(request, liveDiagnosticsHello, liveDiagnosticBridge,
                telemetry?.ReceiverTelemetrySelected == true, session, control);
            if (pairedClaim is not null) request["diagProxy"] = pairedDiagnostics!.CreateRequestIdentity(pairedClaim);
            var requestMessage = Message.Control(MessageType.SessionRequest, session, request);
            if (pairedClaim is null) await WriteAsync(control, requestMessage, setup.Token);
            else await pairedDiagnostics!.StartBindingWrite(pairedClaim, () =>
            {
                setup.Token.ThrowIfCancellationRequested();
                return new ValueTask(WriteAsync(control, requestMessage, setup.Token));
            });
            ObserveDirectWrite(directObserver, directConnectionOrdinal, DirectTelemetryStage.SessionRequest, requestMessage);
            Message acceptance;
            await using (var setupReader = setupControls ?? new SetupControlReader(control,
                (packet, token) => WriteAsync(control, packet, token), setup.Token))
            {
                acceptance = await setupReader.ReadReplyAsync(setup.Token);
            }
            if (acceptance.Type == MessageType.Reject) throw new IOException($"Receiver rejected recovery session: {acceptance.Json()}");
            if (acceptance.Type != MessageType.SessionAccept || acceptance.Session != session)
                throw new ProtocolException("Invalid recovery session acceptance.");
            ObserveDirectRead(directObserver, directConnectionOrdinal, DirectTelemetryStage.SessionAccept);
            string token;
            try
            {
                HdrVideoProtocol.RequireAcknowledgement(acceptance.Json(), source?.ColorFormat ?? HdrVideoFormat.Sdr);
                ReceiverOptionProtocol.RequireAcknowledgement(acceptance.Json(), effectiveOptions);
                TrackNegotiation.RequireTracks(acceptance.Json(), settings.EnableVideo, settings.EnableAudio);
                var sessionFeatures = OptionalFeatureProtocol.SessionCapabilities(acceptance.Json(), optionalFeatures);
                if (WindowsSelectedTiming)
                    VideoClockProtocol.RequireWindowsCombination(settings.VideoCodec,
                        source?.ColorFormat ?? HdrVideoFormat.Sdr, optionalFeatures, sessionFeatures);
                if (!settings.EnableVideo && sessionFeatures.Names.Any(DiagnosticFeatureIds.VideoDropPoints.Supports))
                    throw new FormatException("Audio-only sessions cannot advertise video drop points.");
                if (acceptance.Json().TryGetProperty("mediaTransport", out _))
                    throw new ProtocolException("Only custom TCP media is supported; transport overrides are not accepted.");
                var receiverTelemetry = SessionTelemetryV2.Negotiated(acceptance.Json());
                if (receiverTelemetry && telemetry?.ReceiverTelemetrySelected != true)
                    throw new FormatException("Unsolicited receiver telemetry acceptance.");
                liveDiagnosticsNegotiated = ValidateLiveDiagnosticsAcceptance(acceptance.Json(),
                    liveDiagnosticsHello, receiverTelemetry);
                if (receiverTelemetry) telemetry!.EnableReceiverTelemetry();
                token = StrictJson.String(acceptance.Json(), "mediaToken", 64);
                if (token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new ProtocolException("Invalid media token.");
                featuresDiscovered?.Invoke(sessionFeatures);
            }
            catch (Exception error) when (error is FormatException or ProtocolException)
            {
                ObserveDirectValidation(directObserver, directConnectionOrdinal,
                    DirectTelemetryStage.SessionAccept, acceptance, valid: false);
                if (error is FormatException) throw new ProtocolException(error.Message);
                throw;
            }
            ObserveDirectValidation(directObserver, directConnectionOrdinal,
                DirectTelemetryStage.SessionAccept, acceptance, valid: true);
            // Once accepted, only this reader owns terminal replies, including during media association.
            accepted = true;
            reader = Monitor(ReadControlsAsync(), "PROTOCOL");
            workers.Add(reader);
            workers.Add(Monitor(HeartbeatAsync(), "TIMEOUT"));
            if (pairedClaim is not null)
            {
                diagnosticProxy = await LiveDiagnosticProxyClient.ConnectAsync(pairedDiagnostics!, pairedClaim, endpoint,
                    acceptance, diagnosticDeadline, pairedDiagnostics!.MonotonicNow, _ => { },
                    setupCancellationToken: setup.Token,
                    configureSocket: networkBinding is null ? null : networkBinding.Configure);
                if (!pairedDiagnostics.TryCommitMediaStart(pairedClaim))
                    throw new ProtocolException("Paired diagnostic media admission is no longer current.");
                Interlocked.Exchange(ref pairedTerminalPhaseDeadlineNs, 0);
            }
            status("Initializing capture");
            if (source is not null)
            {
                videoLane = Monitor(RunLaneAsync(endpoint, token, 1), "PROTOCOL");
                workers.Add(videoLane);
            }
            if (audioSource is not null)
            {
                audioLane = Monitor(RunLaneAsync(endpoint, token, 2), "PROTOCOL");
                workers.Add(audioLane);
            }
            if (source is not null)
            {
                StartVideoCapture();
                workers.Add(videoCapture);
            }
            if (audioSource is not null)
            {
                lock (gate)
                    if (!stopping && audioCleanup is null)
                        audioCapture = Task.Run(() => MonitorTrack(CaptureAudioAsync(), 2, "AUDIO_FAILED"));
                workers.Add(audioCapture);
            }
            await finished.Task;

        }
        catch (AssociationRejectionException error) when (accepted && error.Code == "SESSION_ENDED" &&
            error.Session == session && error.Channel is "video" or "audio")
        {
            // A trusted association response is not STOP proof. Keep it out of first-error arbitration
            // until the sole control reader confirms retirement, so independent failures retain precedence.
            retiringAssociation = error;
        }
        catch (OperationCanceledException) when (media.IsCancellationRequested || stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            var observed = error is not (MediaEofException or EndOfStreamException) ? CapturePairedTerminal() : null;
            terminal.Record(error, error is ProtocolException ? "PROTOCOL" : "CAPTURE_FAILED");
            ObservePairedTerminal(observed);
        }
        finally
        {
            StopMedia();
            status("Stopping");
            try
            {
                if (terminal.IsProvisional && reader is not null)
                {
                    try { await reader.WaitAsync(terminal.DrainRemaining); }
                    catch (TimeoutException) { }
                }
                using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(retiringAssociation is null ? 10 : 2));
                if (retiringAssociation is not null && terminal.Error is null && !remoteStop)
                {
                    await SendControlAsync(Message.Control(MessageType.Stop, session, JsonData.Object(("reason", "user"))), stopping.Token);
                    try { await reader!.WaitAsync(stopping.Token); }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                    if (!remoteStop)
                    {
                        var observed = CapturePairedTerminal();
                        terminal.Record(retiringAssociation, "PROTOCOL");
                        ObservePairedTerminal(observed);
                    }
                }
                if (accepted && terminal.Error is { } failure && failure is not PeerFatalException)
                {
                    await SendControlAsync(Message.Control(MessageType.Error, session,
                        JsonData.Object(("code", failure is TimeoutException ? "TIMEOUT" : terminal.Code),
                            ("message", failure.Message[..Math.Min(2048, failure.Message.Length)]), ("fatal", true))), stopping.Token);
                    if (telemetry?.ReceiverNegotiated == true)
                        await reader!.WaitAsync(TimeSpan.FromMilliseconds(7500));
                }
                else if (accepted && terminal.Error is null && remoteStop)
                {
                    await SendControlAsync(Message.Control(MessageType.SessionEnd, session, JsonData.Object(("reason", stopReason))), stopping.Token);
                    retiringAssociation = null;
                }
                else if (accepted && terminal.Error is null)
                {
                    await SendControlAsync(Message.Control(MessageType.Stop, session, JsonData.Object(("reason", "user"))), stopping.Token);
                    // A crossed receiver Stop ends the reader without completing our SessionEnd promise.
                    await Task.WhenAny(ended.Task, reader!).WaitAsync(TimeSpan.FromSeconds(2));
                    if (terminal.Error is null && remoteStop)
                        await SendControlAsync(Message.Control(MessageType.SessionEnd, session, JsonData.Object(("reason", stopReason))), stopping.Token);
                }
            }
            catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or SocketException)
            {
                var previous = terminal.Error;
                var observed = previous is null && error is not EndOfStreamException ? CapturePairedTerminal() : null;
                terminal.Record(new IOException($"Recovery Stop acknowledgement failed: {error.Message}", error));
                ObservePairedTerminal(observed);
            }
            finally
            {
                // A local Stop must be acknowledged before a partial packet is abandoned.
                Task? notification;
                lock (gate) notification = audioFailureNotification;
                if (notification is not null) await notification;
                laneWrites.Cancel();
                laneRetirementAllowed.TrySetResult();
                transport.Cancel();
                control.Close();
                await Task.WhenAll(new[] { videoLane, audioLane }.OfType<Task>());
                foreach (var worker in workers)
                {
                    try { await worker; }
                    catch (OperationCanceledException) when (transport.IsCancellationRequested || media.IsCancellationRequested) { }
                }
                if (audioCleanup is not null) await audioCleanup;
                if (videoCleanup is not null) await videoCleanup;
                registration.Dispose();
                audioLifetime.Dispose();
                videoLifetime.Dispose();
                transport.Dispose(); media.Dispose(); laneWrites.Dispose();
                videoWake.Dispose(); audioWake.Dispose(); controlGate.Dispose();
                telemetry?.ReceiverControlLost();
                ownerRetired?.Invoke();
                if (pairedClaim is not null)
                {
                    try { pairedDiagnostics!.RetireSender(pairedClaim); }
                    catch (InvalidOperationException) { Trace.TraceError("Paired diagnostic retirement failed."); }
                }
                if (diagnosticProxy is not null) _ = DisposeDiagnosticProxyAsync(diagnosticProxy);
            }
        }

        if (retiringAssociation is not null)
        {
            var observed = CapturePairedTerminal();
            terminal.Record(retiringAssociation, "PROTOCOL");
            ObservePairedTerminal(observed);
        }
        telemetry?.RecordOutcome(terminal.Error, terminal.Error is TimeoutException ? "TIMEOUT" : terminal.Code);
        if (terminal.Error is { } terminalError)
        {
            telemetry?.RecordFailure(terminalError, code: terminal.Code);
            throw new IOException($"Negotiated stream recovery failed: {terminalError.Message}", terminalError);
        }
    }

    private static async Task DisposeDiagnosticProxyAsync(LiveDiagnosticProxyClient proxy)
    {
        try { await proxy.Completion.ConfigureAwait(false); }
        catch (Exception) { Trace.TraceError("Paired diagnostic reader failed."); }
        finally
        {
            try { await proxy.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { Trace.TraceError("Paired diagnostic cleanup failed."); }
        }
    }

    private async Task Monitor(Task work, string code = "CAPTURE_FAILED")
    {
        try { await work; }
        catch (OperationCanceledException error) when (StopOwnsCancellation(error)) { }
        catch (Exception error)
        {
            FailSession(error, code);
        }
    }

    private void FailSession(Exception error, string code)
    {
        var observed = error is not (MediaEofException or EndOfStreamException) ? CapturePairedTerminal() : null;
        terminal.Record(error, error is ProtocolException ? "PROTOCOL" : code);
        ObservePairedTerminal(observed);
        if (error is not MediaEofException)
            telemetry?.RecordFailure(error, code: error is ProtocolException ? "PROTOCOL" : code,
                observedOrigin: code == "PROTOCOL" ? SenderFailureOrigin.ReceiverRead : SenderFailureOrigin.Capture);
        StopMedia();
        finished.TrySetResult();
    }

    private async Task MonitorTrack(Task work, uint track, string code)
    {
        try { await work; }
        catch (OperationCanceledException error) when (StopOwnsCancellation(error) ||
            track == 1 && videoLifetime.IsCancellationRequested ||
            track == 2 && audioLifetime.IsCancellationRequested) { }
        catch (Exception error) when (track == 1 && WindowsSelectedTiming && VideoSyncEncoderException.Contains(error))
        {
            FailSession(error, "CAPTURE_FAILED");
        }
        catch (Exception error)
        {
            telemetry?.RecordFailure(error, code: error is ProtocolException ? "PROTOCOL" : code,
                observedOrigin: SenderFailureOrigin.Capture);
            FailLane(track, error, code);
        }
    }

    private async Task RunLaneAsync(ReceiverEndpoint endpoint, string token, uint track)
    {
        var channel = track == 1 ? "video" : "audio";
        var backoffMs = 100;
        while (!media.IsCancellationRequested)
        {
            if (Track(track).Failed) return;
            int incarnation;
            try { incarnation = PrepareLaneAttempt(track); }
            catch (OperationCanceledException error) when (StopOwnsCancellation(error)) { return; }
            catch (Exception error)
            {
                FailLane(track, error);
                return;
            }

            try
            {
                using var client = new TcpClient(endpoint.Address.AddressFamily) { NoDelay = true };
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(media.Token,
                    track == 1 ? videoLifetime.Token : audioLifetime.Token);
                const int attemptTimeoutSeconds = 10;
                var attemptTimeout = TimeSpan.FromSeconds(attemptTimeoutSeconds);
                if (!Track(track).InitialReady && setupDeadlineTimestamp != 0)
                {
                    var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), setupDeadlineTimestamp);
                    if (remaining <= TimeSpan.Zero) throw new TimeoutException("Nearby connection setup exceeded 10 seconds.");
                    if (remaining < attemptTimeout) attemptTimeout = remaining;
                }
                using var deadline = new CancellationTokenSource();
                using var deadlineRegistration = deadline.Token.Register(
                    () => CancelLaneAttemptOnTimeout(track, incarnation, attempt));
                using (EnterLane(Track(track)))
                    Track(track).AttemptDeadlineTimestamp = Stopwatch.GetTimestamp() + attemptTimeoutSeconds * Stopwatch.Frequency;
                deadline.CancelAfter(attemptTimeout);
                networkBinding?.Configure(client.Client);
                await client.ConnectAsync(endpoint.Address, endpoint.Port, attempt.Token);
                attempt.Token.ThrowIfCancellationRequested();
                var stream = client.GetStream();
                await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, session,
                    BuildMediaHello(channel, token, incarnation)), attempt.Token);
                var reply = await Wire.ReadAsync(stream, attempt.Token);
                if (reply.Type == MessageType.Reject)
                {
                    if (reply.Session != session) throw new ProtocolException("Recovery association rejection session changed.");
                    var json = reply.Json();
                    var code = StrictJson.String(json, "code", 80);
                    if (code is not ("VERSION" or "BUSY" or "UNSUPPORTED_CONFIG" or "PROTOCOL" or "SESSION_ENDED" or
                        "CAPTURE_FAILED" or "AUDIO_FAILED" or "DECODER_FAILED" or "TIMEOUT" or "CONGESTION" or "INTERNAL"))
                        throw new ProtocolException("Unknown receiver rejection code.");
                    var detail = StrictJson.String(json, "message", 2048);
                    if (detail.Length == 0) throw new ProtocolException("Invalid receiver rejection message.");
                    throw new AssociationRejectionException(code, detail, reply.Session, channel);
                }
                RequireLaneAcknowledgement(reply, session, channel, incarnation);
                await RunAttachedLaneAsync(track, incarnation, client, stream, attempt);
                if (!media.IsCancellationRequested && !Track(track).Failed)
                    throw new IOException($"Recovery {channel} media lane ended.");
            }
            catch (OperationCanceledException error) when (StopOwnsCancellation(error)) { return; }
            catch (OperationCanceledException) when (Track(track).Failed) { return; }
            catch (OperationCanceledException error)
            {
                if (!Track(track).InitialReady && setupDeadlineTimestamp != 0 &&
                    Stopwatch.GetTimestamp() >= setupDeadlineTimestamp)
                {
                    var timeout = new TimeoutException("Nearby connection setup exceeded 10 seconds.", error);
                    if (FailSelectedAudioSetup(track, incarnation, timeout)) return;
                    throw timeout;
                }
                status($"Recovery {channel} attachment attempt timed out: {error.Message}");
            }
            catch (AssociationRejectionException error) when (error.Code == "SESSION_ENDED")
            {
                lock (gate) retiringAssociation ??= error;
                finished.TrySetResult();
                return;
            }
            catch (AssociationRejectionException error) when (IsPermanentLaneRejection(error.Code) ||
                track == 2 && error.Code == "TIMEOUT")
            {
                FailLane(track, error);
                return;
            }
            catch (ProtocolException) { throw; }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException)
            {
                if (media.IsCancellationRequested || transport.IsCancellationRequested) return;
                if (!Track(track).InitialReady && setupDeadlineTimestamp != 0 &&
                    Stopwatch.GetTimestamp() >= setupDeadlineTimestamp)
                {
                    var timeout = new TimeoutException("Nearby connection setup exceeded 10 seconds.", error);
                    if (FailSelectedAudioSetup(track, incarnation, timeout)) return;
                    throw timeout;
                }
                status($"Recovery {channel} attachment failed; retrying: {error.Message}");
            }
            finally
            {
                using (EnterLane(Track(track)))
                {
                    var recovery = Track(track);
                    if (track == 1) recovery.Deadline = new();
                    else if (!recovery.Failed && !stopping && !media.IsCancellationRequested)
                        recovery.Deadline.Begin(Environment.TickCount64);
                }
            }

            if (Track(track).Failed || media.IsCancellationRequested) return;
            try { await WaitForLaneRetryAsync(backoffMs, Track(track).InitialReady, setupDeadlineTimestamp, media.Token); }
            catch (OperationCanceledException) when (media.IsCancellationRequested) { return; }
            catch (TimeoutException error)
            {
                if (FailSelectedAudioSetup(track, incarnation, error)) return;
                throw;
            }
            backoffMs = Math.Min(backoffMs * 2, 2000);
        }
    }

    private bool FailSelectedAudioSetup(uint track, int incarnation, TimeoutException error)
    {
        if (track != 2 || !WindowsSelectedTiming || settings.AudioCodec is not ("aac" or "opus") ||
            !videoRecovery.InitialReady || videoRecovery.Failed) return false;
        FailLaneAttempt(track, error, "TIMEOUT", null, incarnation);
        return true;
    }

    internal static async Task WaitForLaneRetryAsync(int backoffMs, bool initiallyAttached, long setupDeadlineTimestamp,
        CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (initiallyAttached || setupDeadlineTimestamp == 0)
        {
            await Task.Delay(backoffMs, stop);
            return;
        }

        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), setupDeadlineTimestamp);
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("Nearby connection setup exceeded 10 seconds.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(remaining);
        try { await Task.Delay(backoffMs, deadline.Token); }
        catch (OperationCanceledException error) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException("Nearby connection setup exceeded 10 seconds.", error);
        }
        stop.ThrowIfCancellationRequested();
        if (Stopwatch.GetTimestamp() >= setupDeadlineTimestamp)
            throw new TimeoutException("Nearby connection setup exceeded 10 seconds.");
    }

    private static bool IsPermanentLaneRejection(string code) =>
        code is "VERSION" or "UNSUPPORTED_CONFIG" or "PROTOCOL" or "CAPTURE_FAILED" or "AUDIO_FAILED" or "DECODER_FAILED";

    private void CancelLaneAttemptOnTimeout(uint track, int incarnation, CancellationTokenSource attempt)
    {
        using (EnterLane(Track(track)))
        {
            var recovery = Track(track);
            if (recovery.Incarnation != incarnation || recovery.AttemptRetired ||
                recovery.Ready?.Task.IsCompletedSuccessfully == true) return;
            recovery.AttemptRetired = true;
        }
        attempt.Cancel();
    }

    private async Task RunAttachedLaneAsync(uint track, int incarnation, TcpClient client, NetworkStream stream,
        CancellationTokenSource attempt)
    {
        Task? writer = null, watcher = null;
        var restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var attemptEnded = new CancellationTokenSource();
        Exception? primaryError = null;
        var siblingErrors = new List<Exception>();
        try
        {
            using (EnterLane(Track(track)))
            {
                if (Track(track).Incarnation != incarnation || Track(track).AttemptRetired)
                    throw new OperationCanceledException("Lane attempt was superseded.");
                Track(track).RestartLane = restart;
                Track(track).AttemptCancellation = attempt.Token;
            }
            writer = WriteLaneAttemptAsync(track, incarnation, stream, attemptEnded.Token);
            watcher = WatchLaneAsync(stream);
            Task ready;
            using (EnterLane(Track(track)))
            {
                var recovery = Track(track);
                if (recovery.Incarnation != incarnation || recovery.Ready is null)
                    throw new OperationCanceledException("Lane attempt was superseded.");
                ready = recovery.Ready.Task;
            }
            var readyWait = WaitForLaneReadyAsync(ready, attempt.Token);
            var first = await Task.WhenAny(readyWait, writer, watcher, restart.Task);
            if (first == readyWait)
            {
                await readyWait;
                if (attempt.IsCancellationRequested && !media.IsCancellationRequested)
                    throw new OperationCanceledException(attempt.Token);
                first = await Task.WhenAny(writer, watcher, restart.Task);
            }
            if (first == restart.Task)
            {
                await first;
            }
            else if (media.IsCancellationRequested)
            {
                try { await writer; }
                catch (OperationCanceledException) when (media.IsCancellationRequested) { }
            }
            else
            {
                await first;
                if (!Track(track).Failed && !media.IsCancellationRequested)
                    throw new IOException("Recovery media lane ended.");
            }
        }
        catch (Exception error) { primaryError = error; }
        finally
        {
            using (EnterLane(Track(track)))
            {
                var recovery = Track(track);
                if (recovery.Incarnation == incarnation)
                {
                    recovery.AttemptRetired = true;
                    if (ReferenceEquals(recovery.RestartLane, restart)) recovery.RestartLane = null;
                }
            }
            attempt.Cancel();
            attemptEnded.Cancel();
            // Attached media must not announce retirement before control STOP arbitration finishes.
            Exception? stopSiblingFailure = null;
            if (WindowsSelectedTiming && stopping && primaryError is SelectedStopAdmissionException)
            {
                stopSiblingFailure = await WaitForSelectedStopRetirementAsync(watcher);
                if (stopSiblingFailure is not null) siblingErrors.Add(stopSiblingFailure);
            }
            else if (media.IsCancellationRequested)
                await laneRetirementAllowed.Task;
            client.Close();
            foreach (var task in new[] { writer, watcher }.OfType<Task>())
            {
                if (ReferenceEquals(task, watcher) && stopSiblingFailure is not null) continue;
                try { await task; }
                catch (OperationCanceledException) when (attemptEnded.IsCancellationRequested ||
                    attempt.IsCancellationRequested || media.IsCancellationRequested) { }
                catch (ProtocolException error) { siblingErrors.Add(error); }
                catch (Exception error) when (attemptEnded.IsCancellationRequested &&
                    (error is IOException or SocketException or ObjectDisposedException)) { }
                catch (Exception error) { siblingErrors.Add(error); }
            }
        }
        if (primaryError is not null && siblingErrors.Count > 0)
            throw new AggregateException("Recovery lane and its sibling worker failed.",
                new[] { primaryError }.Concat(siblingErrors));
        if (primaryError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryError).Throw();
        if (siblingErrors.Count > 0) throw new AggregateException("Recovery lane worker failed during retirement.", siblingErrors);
    }

    private async Task<Exception?> WaitForSelectedStopRetirementAsync(Task? watcher)
    {
        if (watcher is not null)
        {
            await Task.WhenAny(laneRetirementAllowed.Task, watcher);
            if (watcher.IsCompleted)
            {
                try { await watcher; }
                catch (OperationCanceledException) when (media.IsCancellationRequested || transport.IsCancellationRequested) { }
                // Peer EOF remains provisional while the normal-stop control exchange settles.
                catch (MediaEofException) { }
                catch (Exception error) { return error; }
            }
        }
        await laneRetirementAllowed.Task;
        return null;
    }

    private static Task WaitForLaneReadyAsync(Task ready, CancellationToken deadline) => ready.WaitAsync(deadline);

    private static void RequireLaneAcknowledgement(Message reply, long session, string channel, int incarnation)
    {
        if (reply.Type != MessageType.Hello || reply.Session != session)
            throw new ProtocolException($"Recovery {channel} socket failed to attach.");
        var json = reply.Json();
        if (json.EnumerateObject().Count() != 2 ||
            StrictJson.String(json, "channel", 16) != channel ||
            StrictJson.Integer(json, "incarnation") != incarnation)
            throw new ProtocolException($"Recovery {channel} attachment acknowledgement did not match its incarnation.");
    }

    private static System.Text.Json.Nodes.JsonObject BuildMediaHello(string channel, string token, int incarnation) =>
        JsonData.Object(("role", "media"), ("channel", channel), ("token", token), ("incarnation", incarnation));

    private int PrepareLaneAttempt(uint track)
    {
        using (EnterLane(Track(track)))
        {
            if (WindowsSelectedTiming && stopping) throw new SelectedStopAdmissionException();
            if (stopping || media.IsCancellationRequested) throw new OperationCanceledException(media.Token);
            var recovery = Track(track);
            if (track == 2) CheckDeadline(track);
            var incarnation = incarnations.Next(track == 1 ? MediaLaneTrack.Video : MediaLaneTrack.Audio);
            recovery.Incarnation = incarnation;
            recovery.AnnouncedIncarnation = recovery.ReadyIncarnation = 0;
            recovery.Announced = 0;
            recovery.Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            recovery.Phase = RecoveryPhase.WaitReady;
            recovery.Completed = recovery.SentKey = -1;
            recovery.KeyProven = false;
            recovery.Writing = null;
            recovery.PendingReady = null;
            recovery.AttemptEnded = default;
            recovery.AttemptCancellation = default;
            recovery.AttemptRetired = false;
            recovery.AttemptDeadlineTimestamp = 0;
            if (track == 2)
            {
                audioRecovery.Cutoff = QpcUs();
                initialAudioCutoffPending = true;
                communicatedAudioCutoff = null;
                audioReadyNonce = null;
                writtenAudio.Clear();
                pendingAudioCompletion = null;
                audioMediaWritten = false;
                audioWriteFailed = false;
            }
            var queue = track == 1 ? video : audio;
            var wake = track == 1 ? videoWake : audioWake;
            ClearQueue(queue);
            if (track == 1 ? configuration is not null : audioConfiguration is not null)
                Enqueue(queue, wake, Configuration(track));
            else wake.Release();
            return incarnation;
        }
    }

    private void FailLane(uint track, Exception error, string? failureCode = null) =>
        FailLaneCore(track, error, failureCode, null);

    private void FailLaneCore(uint track, Exception error, string? failureCode, AudioTrackFailure? peerFailure)
        => FailLaneAttempt(track, error, failureCode, peerFailure, null);

    private void FailLaneAttempt(uint track, Exception error, string? failureCode, AudioTrackFailure? peerFailure,
        int? expectedIncarnation, uint? expectedGeneration = null, bool readyReceived = false)
    {
        var recovery = Track(track);
        var observed = error is not (MediaEofException or EndOfStreamException) ? CapturePairedTerminal() : null;
        bool allFailed;
        int notificationIncarnation = 0;
        uint notificationGeneration = 0;
        if (track == 2) LaneMonitor.Enter(audioWriteStartGate);
        try
        {
            lock (recovery.Gate)
            {
                if (expectedIncarnation is { } incarnation && recovery.Incarnation != incarnation) return;
                if (expectedGeneration is { } generation && recovery.Generation != generation) return;
                if (peerFailure is not null)
                {
                    if (peerFailure.Incarnation < recovery.Incarnation ||
                        peerFailure.Incarnation == recovery.Incarnation && peerFailure.Generation < recovery.Generation)
                        return;
                    if (peerFailure.Incarnation != recovery.Incarnation || peerFailure.Generation != recovery.Generation ||
                        !(recovery.AnnouncedIncarnation == recovery.Incarnation && recovery.Announced == recovery.Generation ||
                          recovery.WritingStarted && recovery.Writing is { Type: MessageType.StreamConfig } writing &&
                          writing.Generation == recovery.Generation))
                        throw new ProtocolException("Audio track failure identifies an unissued configuration.");
                }
                if (recovery.Failed) return;
                if (track == 2 && peerFailure is null &&
                    (recovery.ReadyIncarnation == recovery.Incarnation && recovery.ReadyGeneration == recovery.Generation ||
                     readyReceived &&
                     (recovery.AnnouncedIncarnation == recovery.Incarnation && recovery.Announced == recovery.Generation ||
                      recovery.WritingStarted && recovery.Writing is { Type: MessageType.StreamConfig } issued &&
                      issued.Generation == recovery.Generation)))
                {
                    notificationIncarnation = recovery.Incarnation;
                    notificationGeneration = recovery.Generation;
                }
                recovery.Failed = true;
                recovery.Phase = RecoveryPhase.WaitReady;
                ClearQueue(track == 1 ? video : audio);
                (track == 1 ? videoWake : audioWake).Release();
                var failed = Interlocked.Or(ref failedTrackMask, (int)track) | (int)track;
                allFailed = (source is null || (failed & 1) != 0) && (audioSource is null || (failed & 2) != 0);
                if (allFailed)
                    terminal.Record(error, error is ProtocolException ? "PROTOCOL" : failureCode ?? "CAPTURE_FAILED");
            }
        }
        finally { if (track == 2) LaneMonitor.Exit(audioWriteStartGate); }
        if (track == 1) RetireVideo();
        else RetireAudio();
        if (notificationIncarnation > 0 && !allFailed)
        {
            var code = error is TimeoutException || failureCode == "TIMEOUT" ? "TIMEOUT" : "AUDIO_FAILED";
            lock (gate)
                audioFailureNotification = Task.Run(() => NotifyAudioFailureAsync(code, notificationGeneration, notificationIncarnation));
        }
        if (allFailed) ObservePairedTerminal(observed);
        ReportStatus(() => $"Recovery track {track} permanently failed: {error.Message}");
        StreamingIfActive();
        if (allFailed) finished.TrySetResult();
    }

    private async Task NotifyAudioFailureAsync(string code, uint generation, int incarnation)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(StreamRecovery.WriteTimeoutSeconds));
        try
        {
            await SendControlAsync(Message.Control(MessageType.Error, session,
                JsonData.Object(("code", code), ("message", "Audio track recovery failed."), ("fatal", false),
                    ("track", 2), ("generation", checked((int)generation)), ("incarnation", incarnation))), limit.Token);
        }
        catch (Exception error) when (error is IOException or SocketException or TimeoutException or OperationCanceledException)
        {
            ReportStatus(() => $"Audio track failure notification could not be delivered: {error.Message}");
        }
    }

    private async Task WriteLaneAttemptAsync(uint track, int incarnation, NetworkStream stream, CancellationToken attemptEnded)
    {
        var queue = track == 1 ? video : audio;
        var wake = track == 1 ? videoWake : audioWake;
        var timing = track == 1 ? videoTiming : audioTiming;
        var recovery = Track(track);
        using (EnterLane(recovery))
        {
            if (recovery.Incarnation != incarnation) return;
            recovery.AttemptEnded = attemptEnded;
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(media.Token, attemptEnded);
        while (!media.IsCancellationRequested)
        {
            if (attemptEnded.IsCancellationRequested) return;
            Message? next;
            using (EnterLane(recovery))
            {
                if (stopping || recovery.Failed || recovery.Incarnation != incarnation) return;
                next = null;
                if (queue.TryPeek(out var head) &&
                    (head.Type == MessageType.StreamConfig
                        ? recovery.AnnouncedIncarnation != incarnation || recovery.Announced != head.Generation
                        : recovery.ReadyIncarnation == incarnation &&
                            recovery.ReadyGeneration == head.Generation &&
                            recovery.Phase is RecoveryPhase.WaitProof or RecoveryPhase.Active))
                {
                    next = Dequeue(queue);
                    ObserveQueue(queue);
                    recovery.Writing = next;
                    recovery.WritingStarted = false;
                    timing.WriteStartedUs = QpcUs();
                }
            }
            if (next is null)
            {
                try { await wake.WaitAsync(wait.Token); }
                catch (OperationCanceledException) when (attemptEnded.IsCancellationRequested && !media.IsCancellationRequested) { return; }
                continue;
            }
            wake.Wait(0);
            var started = QpcUs();
            try
            {
                var writing = track == 2 && next.Type == MessageType.AudioRecoveryCommit
                    ? WriteAudioCommitAsync(next, incarnation, attemptEnded)
                    : track == 2
                    ? StartAudioLaneWrite(stream, next, incarnation, attemptEnded)
                    : WriteAsync(stream, next, laneWrites.Token);
                if (writing is null)
                {
                    using (EnterLane(recovery))
                        if (stopping || media.IsCancellationRequested || attemptEnded.IsCancellationRequested ||
                            recovery.Failed || recovery.Incarnation != incarnation) return;
                    continue;
                }
                if (writing is Task<bool> commitWrite)
                {
                    if (!await commitWrite) return;
                }
                else await writing;
                Message? pendingReady = null;
                TimeoutException? writeFailure = null;
                using (EnterLane(recovery))
                {
                    if (!stopping && !media.IsCancellationRequested && !attemptEnded.IsCancellationRequested && !recovery.Failed &&
                        recovery.Incarnation == incarnation)
                    {
                        if (next.Type == MessageType.StreamConfig && next.Generation == recovery.Generation)
                        {
                            recovery.Announced = next.Generation;
                            recovery.AnnouncedIncarnation = incarnation;
                            if (track == 2) RecordAudioConfiguration(next);
                            pendingReady = recovery.PendingReady;
                        }
                        else if (next.Type != MessageType.StreamConfig)
                        {
                            try { WrittenCore(next); }
                            catch (TimeoutException error) { writeFailure = error; }
                        }
                    }
                    recovery.PendingReady = null;
                    recovery.Writing = null;
                    recovery.WritingStarted = false;
                    timing.Written++;
                }
                if (writeFailure is not null) FailLane(2, writeFailure, "TIMEOUT");
                if (pendingReady is not null) HandleReady(pendingReady, pendingReady.Json());
            }
            catch
            {
                if (track == 2 && next.Type == MessageType.AudioPacket)
                {
                    using (EnterLane(recovery))
                        if (recovery.Incarnation == incarnation)
                        {
                            audioWriteFailed = true;
                            pendingAudioCompletion = null;
                        }
                }
                throw;
            }
            finally
            {
                using (EnterLane(recovery))
                {
                    recovery.PendingReady = null;
                    recovery.Writing = null;
                    recovery.WritingStarted = false;
                    timing.MaximumWriteUs = Math.Max(timing.MaximumWriteUs, QpcUs() - started);
                    timing.WriteStartedUs = 0;
                }
            }
        }
    }

    private Task? StartAudioLaneWrite(NetworkStream stream, Message packet, int incarnation, CancellationToken attemptEnded)
    {
        TimeoutException? admissionFailure = null;
        lock (audioWriteStartGate)
        {
            lock (audioRecovery.Gate)
            {
                if (stopping || media.IsCancellationRequested || attemptEnded.IsCancellationRequested ||
                    audioRecovery.Failed || audioRecovery.Incarnation != incarnation ||
                    audioRecovery.Generation != packet.Generation) return null;
                if (WindowsSelectedTiming)
                    try { RequireSelectedAudioAdmission(); }
                    catch (TimeoutException error) { admissionFailure = error; }
                if (admissionFailure is null) audioRecovery.WritingStarted = true;
            }
            if (admissionFailure is null) return WriteAsync(stream, packet, laneWrites.Token);
        }
        FailLaneAttempt(2, admissionFailure, "TIMEOUT", null, incarnation);
        return null;
    }

    private async Task<bool> WriteAudioCommitAsync(Message packet, int incarnation, CancellationToken attemptEnded)
    {
        TimeoutException? admissionFailure = null;
        var checkingAdmission = false;
        await controlGate.WaitAsync(attemptEnded);
        try
        {
            Task writing;
            lock (audioWriteStartGate)
            lock (audioRecovery.Gate)
            {
                if (WindowsSelectedTiming && stopping) throw new SelectedStopAdmissionException();
                if (stopping || media.IsCancellationRequested || attemptEnded.IsCancellationRequested ||
                    audioRecovery.Failed || audioRecovery.Incarnation != incarnation ||
                    audioRecovery.Generation != packet.Generation)
                    throw new OperationCanceledException(attemptEnded);
                if (controlBroken) throw new IOException("Recovery control writer is unusable.");
                if (WindowsSelectedTiming)
                {
                    checkingAdmission = true;
                    RequireSelectedAudioAdmission();
                    checkingAdmission = false;
                    var commit = StreamRecovery.ParseAudioRecoveryCommit(packet.Json());
                    if (audioRecovery.ReadyIncarnation != incarnation ||
                        audioRecovery.ReadyGeneration != packet.Generation || commit.ReadyNonce != audioReadyNonce ||
                        commit.RecoveryPtsUs != audioRecovery.Cutoff)
                        throw new ProtocolException("Selected audio COMMIT no longer owns its READY bootstrap.");
                }
                writing = WriteAsync(control, packet, transport.Token);
            }
            try { await writing; }
            catch { controlBroken = true; throw; }
        }
        catch (TimeoutException error) when (checkingAdmission) { admissionFailure = error; }
        finally { controlGate.Release(); }
        if (admissionFailure is null) return true;
        FailLaneAttempt(2, admissionFailure, "TIMEOUT", null, incarnation);
        return false;
    }

    private void StopMedia()
    {
        retireDiagnostics?.Invoke();
        stopping = true;
        // Fence lane callbacks without ever holding both lane gates.
        lock (videoRecovery.Gate) { }
        lock (audioRecovery.Gate) { }
        media.Cancel();
        RetireVideo();
        RetireAudio();
    }

    private void StartVideoCapture()
    {
        using (EnterLane(videoRecovery))
        {
            if (videoCaptureStarted || stopping || media.IsCancellationRequested ||
                videoRecovery.Failed || videoCleanup is not null) return;
            videoCaptureStarted = true;
            videoCapture = Task.Run(() => MonitorTrack(CaptureVideoAsync(), 1, "CAPTURE_FAILED"));
        }
    }

    private void RequestVideoKeyFrame()
    {
        using (EnterLane(videoRecovery))
        {
            var now = Environment.TickCount64;
            if (stopping || media.IsCancellationRequested || videoRecovery.Failed || videoCleanup is not null ||
                source is null || videoRecovery.Phase != RecoveryPhase.WaitSource ||
                !videoKeyRequest.IsCompleted || lastSync != long.MinValue && now - lastSync < 500) return;
            videoKeyRequest = Task.Run(() => MonitorTrack(RequestVideoKeyFrameAsync(), 1, "CAPTURE_FAILED"));
        }
    }

    private async Task RequestVideoKeyFrameAsync()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(media.Token, videoLifetime.Token);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            await source!.RequestKeyFrameAsync(lifetime.Token);
        }
        finally
        {
            // Cadence is measured from actual completion, never from a stale heartbeat sample.
            using (EnterLane(videoRecovery)) lastSync = Environment.TickCount64;
        }
    }

    private void RetireVideo()
    {
        if (source is null) return;
        using (EnterLane(videoRecovery))
        {
            if (videoCleanup is not null) return;
            var capture = videoCapture;
            var keyRequest = videoKeyRequest;
            videoCleanup = Task.Run(async () =>
            {
                videoLifetime.Cancel();
                await Task.WhenAll(capture, keyRequest);
                try { await source.DisposeAsync(); }
                catch (Exception error)
                {
                    terminal.Record(error, "CAPTURE_FAILED");
                    telemetry?.RecordFailure(error, code: "CAPTURE_FAILED", cleanup: true);
                    status($"Video shutdown failed: {error.Message}");
                }
            });
        }
    }

    private void StartAudioTransmission()
    {
        lock (gate)
        {
            if (transmissionStarted || stopping || media.IsCancellationRequested || audioRecovery.Failed ||
                audioSource is null || audioCleanup is not null) return;
            transmissionStarted = true;
            audioTransmission = Task.Run(() =>
            {
                if (stopping || media.IsCancellationRequested || audioRecovery.Failed) return;
                try
                {
                    audioSource.BeginTransmission();
                    if (stopping || media.IsCancellationRequested || audioRecovery.Failed) RetireAudio();
                }
                catch (Exception error)
                {
                    telemetry?.RecordFailure(error, code: "AUDIO_FAILED", observedOrigin: SenderFailureOrigin.Capture);
                    FailLane(2, error, "AUDIO_FAILED");
                }
            });
        }
    }

    private void RetireAudio()
    {
        if (audioSource is null) return;
        lock (gate)
        {
            if (audioCleanup is not null) return;
            var setup = audioTransmission;
            var capture = audioCapture;
            audioCleanup = Task.Run(async () =>
            {
                audioLifetime.Cancel();
                await setup;
                await capture;
                try { await audioSource.DisposeAsync(); }
                catch (Exception error)
                {
                    terminal.Record(error, "AUDIO_FAILED");
                    telemetry?.RecordFailure(error, code: "AUDIO_FAILED", cleanup: true);
                    status($"Audio shutdown/restoration failed: {error.Message}");
                }
            });
        }
    }

    private (long ObservedAt, long? PhaseDeadline)? CapturePairedTerminal()
    {
        var collector = pairedDiagnostics;
        var claim = pairedClaim;
        if (collector is null || claim is null) return null;
        try
        {
            var phase = Interlocked.Read(ref pairedTerminalPhaseDeadlineNs);
            return (collector.MonotonicNow(), phase > 0 ? phase : null);
        }
        catch (InvalidOperationException) { Trace.TraceError("Paired diagnostic terminal observation failed."); }
        return null;
    }

    private void ObservePairedTerminal() => ObservePairedTerminal(CapturePairedTerminal());

    private void ObservePairedTerminal((long ObservedAt, long? PhaseDeadline)? observed)
    {
        if (observed is not { } stamp || pairedDiagnostics is null || pairedClaim is null) return;
        try { pairedDiagnostics.ObserveSenderTerminal(pairedClaim, stamp.ObservedAt, stamp.PhaseDeadline); }
        catch (InvalidOperationException) { Trace.TraceError("Paired diagnostic terminal observation failed."); }
    }

    private async Task WatchLaneAsync(NetworkStream stream)
    {
        var data = new byte[1];
        var count = await stream.ReadAsync(data, media.Token);
        if (count == 0) throw new MediaEofException("Receiver closed a recovery media socket.");
        throw new ProtocolException("Unexpected reverse media.");
    }

    private async Task WriteLaneAsync(Queue<Message> queue, SemaphoreSlim wake, NetworkStream stream)
    {
        var timing = ReferenceEquals(queue, audio) ? audioTiming : videoTiming;
        var recovery = ReferenceEquals(queue, audio) ? audioRecovery : videoRecovery;
        while (true)
        {
            media.Token.ThrowIfCancellationRequested();
            Message? next;
            using (EnterLane(recovery))
            {
                if (stopping) return;
                media.Token.ThrowIfCancellationRequested();
                next = null;
                if (queue.TryPeek(out var head) &&
                    (head.Type == MessageType.StreamConfig
                        ? recovery.Announced == recovery.ReadyGeneration
                        : recovery.ReadyGeneration == head.Generation &&
                            recovery.Phase is RecoveryPhase.WaitProof or RecoveryPhase.Active))
                {
                    next = Dequeue(queue);
                    ObserveQueue(queue);
                    if (next.Type == MessageType.StreamConfig) recovery.Announced = next.Generation;
                    recovery.Writing = next;
                    timing.WriteStartedUs = QpcUs();
                }
            }
            if (next is null) { await wake.WaitAsync(media.Token); continue; }
            wake.Wait(0);
            var started = QpcUs();
            try
            {
                await WriteAsync(stream, next, laneWrites.Token);
                TimeoutException? writeFailure = null;
                using (EnterLane(recovery))
                {
                    // Stop fences each lane's successful post-write callbacks.
                    if (!stopping && !media.IsCancellationRequested)
                    {
                        try { WrittenCore(next); }
                        catch (TimeoutException error) { writeFailure = error; }
                    }
                    recovery.Writing = null;
                    timing.Written++;
                }
                if (writeFailure is not null) FailLane(2, writeFailure, "TIMEOUT");
            }
            finally
            {
                using (EnterLane(recovery))
                {
                    recovery.Writing = null;
                    timing.MaximumWriteUs = Math.Max(timing.MaximumWriteUs, QpcUs() - started);
                    timing.WriteStartedUs = 0;
                }
            }
        }
    }

    private async Task WriteAsync(NetworkStream stream, Message packet, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(StreamRecovery.WriteTimeoutSeconds));
        var operation = Interlocked.Increment(ref writeOperation);
        try
        {
            if (packet.Track is 1 or 2)
                telemetry?.WriteObserved(packet.Track, packet.Generation, packet.PtsUs, packet.Payload.Length, operation, false);
            MediaTiming.Record(MediaStage.TcpWriteBegin, packet.Session, packet.Track, packet.Generation,
                packet.PtsUs, a: packet.Payload.Length);
            await Wire.WriteAsync(stream, packet, limit.Token);
            MediaTiming.Record(MediaStage.TcpWriteEnd, packet.Session, packet.Track, packet.Generation,
                packet.PtsUs, a: packet.Payload.Length);
            if (packet.Track is 1 or 2)
                telemetry?.WriteObserved(packet.Track, packet.Generation, packet.PtsUs, packet.Payload.Length, operation, true);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            var timeout = new TimeoutException("TCP writer exceeded its 10-second deadline.", error);
            telemetry?.RecordFailure(timeout, code: "TIMEOUT", observedOrigin: SenderFailureOrigin.ReceiverWrite);
            throw timeout;
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
            telemetry?.RecordFailure(error, observedOrigin: SenderFailureOrigin.ReceiverWrite);
            throw;
        }
    }

    private async Task SendControlAsync(Message packet, CancellationToken token)
    {
        await controlGate.WaitAsync(token);
        try
        {
            if (controlBroken) throw new IOException("Recovery control writer is unusable.");
            if (packet.Type == MessageType.Ping && media.IsCancellationRequested) return;
            // Caller cancellation can abandon a queued frame, not one already started.
            try { await WriteAsync(control, packet, transport.Token); }
            catch { controlBroken = true; throw; }
        }
        finally { controlGate.Release(); }
    }

    private void Enqueue(Queue<Message> queue, SemaphoreSlim wake, Message message)
    {
        if (message.Type == MessageType.StreamConfig)
        {
            var recovery = Track(message.Track);
            // Only infrequent CONFIG reservations share a session-wide budget.
            bool full;
            lock (gate)
            {
                full = Volatile.Read(ref configurationCount) >= 64 ||
                    Interlocked.Read(ref configurationBytes) + message.Payload.Length > 256 * 1024 ||
                    queue.Count >= 1024;
                if (!full)
                {
                    Interlocked.Increment(ref configurationCount);
                    Interlocked.Add(ref configurationBytes, message.Payload.Length);
                    recovery.QueuedConfigurations++;
                    recovery.QueuedConfigurationBytes += message.Payload.Length;
                }
            }
            if (full)
            {
                telemetry?.Pressure(message.Track, message.Generation, message.PtsUs, message.Payload.Length,
                    recovery.Cutoff, SenderPressureReason.Capacity);
                throw new IOException("CONGESTION: recovery configuration queue exceeded its control budget.");
            }
        }
        AppendQueued(queue, message);
        ObserveQueue(queue);
        wake.Release();
    }

    private Message Dequeue(Queue<Message> queue)
    {
        var packet = queue.Dequeue();
        var recovery = ReferenceEquals(queue, video) ? videoRecovery : audioRecovery;
        recovery.QueuedPayloadBytes -= packet.Payload.Length;
        if (queue.Count == 0) recovery.QueuedTail = null;
        if ((packet.Type is MessageType.VideoFrame or MessageType.AudioPacket) &&
            recovery.QueuedMedia.TryDequeue(out var mediaPacket))
        {
            recovery.QueuedMediaBytes -= mediaPacket.Payload.Length;
            if (recovery.QueuedMedia.Count == 0) recovery.QueuedMediaTail = null;
        }
        if (packet.Type == MessageType.StreamConfig && recovery.QueuedConfigurations > 0)
        {
            Interlocked.Decrement(ref configurationCount);
            Interlocked.Add(ref configurationBytes, -packet.Payload.Length);
            recovery.QueuedConfigurations--;
            recovery.QueuedConfigurationBytes -= packet.Payload.Length;
        }
        return packet;
    }

    private void ClearQueue(Queue<Message> queue)
    {
        queue.Clear();
        var recovery = ReferenceEquals(queue, video) ? videoRecovery : audioRecovery;
        ResetQueueAccounting(recovery);
        Interlocked.Add(ref configurationCount, -recovery.QueuedConfigurations);
        Interlocked.Add(ref configurationBytes, -recovery.QueuedConfigurationBytes);
        recovery.QueuedConfigurations = 0;
        recovery.QueuedConfigurationBytes = 0;
        ObserveQueue(queue);
    }

    private void AppendQueued(Queue<Message> queue, Message packet)
    {
        queue.Enqueue(packet);
        var recovery = ReferenceEquals(queue, video) ? videoRecovery : audioRecovery;
        recovery.QueuedPayloadBytes += packet.Payload.Length;
        recovery.QueuedTail = packet;
        if (packet.Type is not (MessageType.VideoFrame or MessageType.AudioPacket)) return;
        recovery.QueuedMedia.Enqueue(packet);
        recovery.QueuedMediaBytes += packet.Payload.Length;
        recovery.QueuedMediaTail = packet;
    }

    private static void ResetQueueAccounting(TrackRecovery recovery)
    {
        recovery.QueuedMedia.Clear();
        recovery.QueuedPayloadBytes = recovery.QueuedMediaBytes = 0;
        recovery.QueuedTail = recovery.QueuedMediaTail = null;
    }

    private void RebuildQueue(Queue<Message> queue, IEnumerable<Message> retained)
    {
        queue.Clear();
        ResetQueueAccounting(ReferenceEquals(queue, video) ? videoRecovery : audioRecovery);
        // Recovery/trim rebuilds retain all CONFIG reservations in their original order.
        foreach (var packet in retained) AppendQueued(queue, packet);
        ObserveQueue(queue);
    }

    private void ObserveQueue(Queue<Message> queue)
    {
        if (telemetry is null) return;
        var track = ReferenceEquals(queue, video) ? 1u : 2u;
        var recovery = track == 1 ? videoRecovery : audioRecovery;
        var count = recovery.QueuedMedia.Count;
        var span = recovery.QueuedMedia.TryPeek(out var first)
            ? Math.Max(0, recovery.QueuedMediaTail!.PtsUs - first.PtsUs) : 0;
        if (track == 2 && audioFormat.Codec == "opus" && count > 0)
            span = recovery.QueuedMedia.Max(packet => packet.PtsUs) - recovery.QueuedMedia.Min(packet => packet.PtsUs);
        telemetry.QueueChanged(track, recovery.Generation, count, recovery.QueuedMediaBytes, span);
    }

    private bool Full(Queue<Message> queue, Message incoming, int maximumBytes)
    {
        var recovery = ReferenceEquals(queue, video) ? videoRecovery : audioRecovery;
        if (ReferenceEquals(queue, audio) && audioFormat.Codec == "opus" && recovery.QueuedMedia.Count > 0)
        {
            var minimum = Math.Min(incoming.PtsUs, recovery.QueuedMedia.Min(packet => packet.PtsUs));
            var maximum = Math.Max(incoming.PtsUs, recovery.QueuedMedia.Max(packet => packet.PtsUs));
            return queue.Count >= 1024 ||
                recovery.QueuedMediaBytes + (recovery.Writing?.Payload.Length ?? 0) +
                    incoming.Payload.Length > maximumBytes || maximum - minimum > 500_000;
        }
        return queue.Count >= 1024 ||
            recovery.QueuedMediaBytes + (recovery.Writing?.Payload.Length ?? 0) +
                incoming.Payload.Length > maximumBytes ||
            recovery.QueuedMedia.TryPeek(out var first) &&
                (Math.Abs(incoming.PtsUs - first.PtsUs) > 500_000 ||
                    Math.Abs(incoming.PtsUs - recovery.QueuedMediaTail!.PtsUs) > 500_000);
    }

    private void CheckDeadline(uint track)
    {
        var recovery = Track(track);
        if (!recovery.Failed) recovery.Deadline.Check(recoveryNow());
    }

    private void BeginAttempt(uint track, string reason, SenderPressureReason? pressure = null,
        long incomingPts = -1, long attemptedBytes = -1)
    {
        CheckDeadline(track);
        var recovery = Track(track);
        if (track == 1 ? configuration is null : audioConfiguration is null)
            throw new ProtocolException("Recovery requested before track configuration.");
        if (track == 1 && recovery.Generation == int.MaxValue)
            throw new ProtocolException("Track recovery generation exhausted.");
        if (pressure is { } limit)
            telemetry?.Pressure(track, recovery.Generation, incomingPts, attemptedBytes, recovery.Cutoff, limit);
        var timing = TransportTiming(track);
        ReportStatus(() => $"Recovery pressure timing: reason={reason}; {timing()}");
        if (track == 1) recovery.Generation++;
        telemetry?.RecoveryObserved(track, recovery.Generation, 10, recovery.Cutoff);
        recovery.Deadline.Begin(Environment.TickCount64);
        recovery.Phase = RecoveryPhase.WaitReady;
        recovery.Announced = 0;
        recovery.AnnouncedIncarnation = recovery.ReadyIncarnation = 0;
        recovery.PendingReady = null;
        recovery.Completed = recovery.SentKey = -1;
        recovery.KeyProven = false;
        var queue = track == 1 ? video : audio;
        var wake = track == 1 ? videoWake : audioWake;
        var configurations = queue.Where(p => p.Type == MessageType.StreamConfig).ToArray();
        RebuildQueue(queue, configurations);
        if (track == 2)
        {
            audioRecovery.Cutoff = QpcUs();
            communicatedAudioCutoff = null;
            audioReadyNonce = null;
            initialAudioCutoffPending = false;
            writtenAudio.Clear();
            pendingAudioCompletion = null;
            audioMediaWritten = false;
            audioWriteFailed = false;
            ClearQueue(queue);
            (recovery.RestartLane ?? throw new IOException("Audio lane is unavailable for retirement.")).TrySetResult();
        }
        else Enqueue(queue, wake, Configuration(track));
        var generation = recovery.Generation;
        ReportStatus(() => $"Recovering track {track} generation {generation}: {reason}");
    }

    private Message Configuration(uint track = 1)
    {
        if (track == 2)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(audioConfiguration!)!.AsObject();
            json["incarnation"] = audioRecovery.Incarnation;
            if (audioFormat.Codec != "raw")
                json["audioRecovery"] = "deferred-v1";
            else if (initialAudioReady)
                json["recoveryPtsUs"] = StreamRecovery.Timestamp(audioRecovery.Cutoff);
            return new(MessageType.StreamConfig, session, 2, audioRecovery.Generation, -1, 0, JsonData.Bytes(json));
        }
        var value = JsonData.Object(("codec", settings.VideoCodec), ("width", source!.Width), ("height", source.Height),
            ("csd", JsonData.Value(new[] { Convert.ToBase64String(configuration!) })));
        value["incarnation"] = videoRecovery.Incarnation;
        HdrVideoProtocol.AddFormat(value, source.ColorFormat);
        return new(MessageType.StreamConfig, session, 1, videoRecovery.Generation, -1, 0, JsonData.Bytes(value));
    }

    private async Task CaptureVideoAsync()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(media.Token, videoLifetime.Token);
        long previous = -1;
        await foreach (var frame in source!.ReadFramesAsync(lifetime.Token))
        {
            var receipt = QpcUs();
            if (frame.PtsUs < 0 || frame.PtsUs < previous) throw new ProtocolException("Recovery capture timestamps are invalid or moved backwards.");
            previous = frame.PtsUs;
            var csd = frame.Configuration.Length > 0
                ? VideoBitstream.Configuration(settings.VideoCodec, frame.Configuration)
                : configuration ?? VideoBitstream.Configuration(settings.VideoCodec, frame.Data);
            VideoBitstream.ValidateConfiguration(settings.VideoCodec, csd, source.Width, source.Height, source.ColorFormat);
            var key = VideoBitstream.IsKeyFrame(settings.VideoCodec, frame.Data, csd);
            VideoBitstream.ValidateFrame(settings.VideoCodec, frame.Data, csd);
            using (EnterLane(videoRecovery))
            {
                if (stopping || media.IsCancellationRequested || videoRecovery.Failed) return;
                CheckDeadline(1);
                telemetry?.SourceObserved(1, videoRecovery.Generation, frame.PtsUs, frame.Data.Length);
                videoTiming.ReceivedAt(frame.PtsUs, receipt, QpcUs());
                if (configuration is null)
                {
                    if (!key) throw new ProtocolException("Initial capture configuration requires a real keyframe.");
                    configuration = csd;
                    Enqueue(video, videoWake, Configuration());
                }
                if (!configuration.AsSpan().SequenceEqual(csd))
                    throw new ProtocolException("Encoder changed recovery configuration without a declared generation.");
                if (videoRecovery.Phase == RecoveryPhase.WaitReady) continue;
                if (videoRecovery.Phase == RecoveryPhase.WaitSource)
                {
                    var now = QpcUs();
                    if (!key || !FreshKeyTimestamp(frame.PtsUs, videoRecovery.Cutoff, now)) continue;
                }
                var packet = new Message(MessageType.VideoFrame, session, 1, videoRecovery.Generation, frame.PtsUs, key ? 1u : 0u, frame.Data);
                if (Full(video, packet, 8 * 1024 * 1024))
                {
                    BeginAttempt(1, "unsent video queue pressure", SenderPressureReason.Pressure, packet.PtsUs,
                        videoRecovery.QueuedPayloadBytes +
                        (videoRecovery.Writing?.Payload.Length ?? 0) + packet.Payload.Length);
                    continue;
                }
                Enqueue(video, videoWake, packet);
                if (videoRecovery.Phase == RecoveryPhase.WaitSource)
                {
                    videoRecovery.Phase = RecoveryPhase.WaitProof;
                    videoRecovery.SentKey = frame.PtsUs;
                    var generation = videoRecovery.Generation;
                    ReportStatus(() => $"Recovery admitted KEY: track=1, generation={generation}, keyPtsUs={frame.PtsUs}");
                }
            }
        }
        if (!lifetime.IsCancellationRequested) throw new IOException("Capture ended during recovery.");
    }

    private async Task CaptureAudioAsync()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(media.Token, audioLifetime.Token);
        var token = lifetime.Token;
        var config = JsonData.Bytes(audioSource!.Configuration);
        var json = StrictJson.Parse(config);
        var format = AudioPacketFormat.Parse(json, settings.AudioCodec);
        if (WindowsSelectedTiming && format.Codec == "raw" &&
            new[] { "estimatedSourcePcmOriginUs", "sourcePrimingFrames", "sourceClockQualified",
                "sourcePcmOriginUs", "sourceTiming", "audioOrigin", "audioOriginEpoch" }
                .Any(field => json.TryGetProperty(field, out _)))
            throw new ProtocolException("AUDIO_FAILED: selected RAW must retain native packet anchors without coded origin metadata.");
        var fencedConfiguration = WindowsSelectedTiming && format.Codec != "raw";
        using (EnterLane(audioRecovery))
        {
            if (stopping || media.IsCancellationRequested || audioRecovery.Failed) return;
            audioFormat = format;
            if (!fencedConfiguration)
            {
                if (WindowsSelectedTiming) RequireSelectedAudioAdmission();
                audioConfiguration = config;
                Enqueue(audio, audioWake, Configuration(2));
            }
        }
        long previous = -1;
        long expectedOrdinal = 0;
        var encodedAccessUnitSeen = false;
        await foreach (var packet in audioSource.ReadPacketsAsync(token))
        {
            if (format.Codec != "raw")
            {
                if (packet.EncoderEpochFirstAccessUnit is null)
                    throw new IOException("AUDIO_FAILED: encoded audio epoch start is unknown.");
                if (encodedAccessUnitSeen && packet.EncoderEpochFirstAccessUnit == true)
                    throw new IOException("AUDIO_FAILED: a new encoder epoch requires a new session.");
                if (WindowsSelectedTiming)
                {
                    var timing = packet.CodedTiming ??
                        throw new IOException("AUDIO_FAILED: selected coded audio has no verified source mapping.");
                    timing.Validate(format.Codec);
                    if (timing.Ordinal != expectedOrdinal ||
                        packet.EncoderEpochFirstAccessUnit != (expectedOrdinal == 0) ||
                        timing.Frames != format.Frames(packet.Data) || packet.PtsUs != timing.WirePtsUs)
                        throw new IOException("AUDIO_FAILED: selected coded audio changed its encoder source timeline.");
                    if (!encodedAccessUnitSeen)
                    {
                        config = JsonData.Bytes(audioSource.Configuration);
                        json = StrictJson.Parse(config);
                        var finalFormat = AudioPacketFormat.Parse(json, settings.AudioCodec);
                        if (finalFormat != format)
                            throw new IOException("AUDIO_FAILED: encoder format changed before initial CONFIG.");
                        audioSourceMapping = CodedAudioTiming.Configuration(json, format);
                    }
                    if (audioSourceMapping != (timing.OriginUs, timing.PrimingFrames))
                        throw new IOException("AUDIO_FAILED: coded source origin or priming changed within a source epoch.");
                    expectedOrdinal = checked(expectedOrdinal + timing.Frames);
                }
                encodedAccessUnitSeen = true;
            }
            else if (WindowsSelectedTiming && (!packet.PcmDiscontinuityChecked || packet.PcmFramePosition.HasValue))
                throw new IOException("AUDIO_FAILED: selected RAW requires validated Process_Loopback packet timing.");
            var receipt = QpcUs();
            if (packet.PtsUs < 0 || format.Codec != "opus" && packet.PtsUs < previous)
                throw new ProtocolException("Source audio timestamps are invalid or moved backwards.");
            previous = packet.PtsUs;
            foreach (var part in format.Packets(packet))
            {
                var frames = format.Frames(part.Data);
                if (format.Codec == "raw")
                    MediaTiming.Record(MediaStage.SourcePcm, session, 2, 1, part.PtsUs,
                        RecoveryAudio.End(part.PtsUs, frames), frames);
                if (format.Codec != "opus" && part.PtsUs < previous)
                    throw new ProtocolException("Source audio timestamps moved backwards.");
                previous = part.PtsUs;
                using (EnterLane(audioRecovery))
                {
                    if (stopping || media.IsCancellationRequested || audioRecovery.Failed) return;
                    CheckDeadline(2);
                    if (WindowsSelectedTiming)
                    {
                        if (audioConfiguration is not null && SelectedAudioAttemptRevoked) continue;
                        RequireSelectedAudioAdmission();
                        token.ThrowIfCancellationRequested();
                        if (audioConfiguration is null)
                        {
                            audioConfiguration = config;
                            Enqueue(audio, audioWake, Configuration(2));
                        }
                    }
                    telemetry?.SourceObserved(2, audioRecovery.Generation, part.PtsUs, part.Data.Length);
                    audioTiming.ReceivedAt(part.PtsUs, receipt, QpcUs());
                    var message = new Message(MessageType.AudioPacket, session, 2, audioRecovery.Generation, part.PtsUs, 0, part.Data)
                    {
                        EncoderEpochFirstAccessUnit = part.EncoderEpochFirstAccessUnit,
                        CodedTiming = part.CodedTiming
                    };
                    if (audioRecovery.ReadyIncarnation == audioRecovery.Incarnation &&
                        audioRecovery.ReadyGeneration == audioRecovery.Generation && initialAudioCutoffPending)
                    {
                        initialAudioCutoffPending = false;
                    }
                    if (audioRecovery.Phase is RecoveryPhase.WaitProof or RecoveryPhase.Active &&
                        Full(audio, message, 512 * 1024))
                    {
                        BeginAttempt(2, "unsent source audio queue pressure", SenderPressureReason.Pressure, message.PtsUs,
                            audioRecovery.QueuedPayloadBytes +
                            (audioRecovery.Writing?.Payload.Length ?? 0) + message.Payload.Length);
                        continue;
                    }
                    // Initial/recovering audio retains bounded latest source packets, not an obsolete backlog.
                    while (Full(audio, message, 512 * 1024))
                    {
                        telemetry?.Pressure(2, audioRecovery.Generation, message.PtsUs, message.Payload.Length,
                            audioRecovery.Cutoff, SenderPressureReason.Capacity);
                        var retained = audio.Where(p => p.Type != MessageType.AudioPacket).ToArray();
                        var packets = audio.Where(p => p.Type == MessageType.AudioPacket).Skip(1).ToArray();
                        if (packets.Length + retained.Length == audio.Count)
                            throw new IOException("CONGESTION: source audio recovery buffer exhausted.");
                        RebuildQueue(audio, retained.Concat(packets));
                    }
                    Enqueue(audio, audioWake, message);
                    ReleaseAudio();
                }
            }
        }
        if (!media.IsCancellationRequested) throw new IOException("Audio capture ended during recovery.");
    }

    private void ReleaseAudio()
    {
        if (audioRecovery.Phase != RecoveryPhase.WaitSource || initialAudioCutoffPending) return;
        // A retired lane can retain WaitSource and staged audio until the next transport attempt.
        if (WindowsSelectedTiming && SelectedAudioAttemptRevoked) return;
        if (audioFormat.Codec != "raw")
        {
            ReleaseCompressedAudio();
            return;
        }
        if ((audioRecovery.Generation > 1 || audioRecovery.Incarnation > 1) && audio.Count > 1)
        {
            var newest = audio.LastOrDefault(packet => packet.Type == MessageType.AudioPacket);
            if (newest is not null)
            {
                var configurations = audio.Where(packet => packet.Type == MessageType.StreamConfig).ToArray();
                RebuildQueue(audio, configurations.Append(newest));
            }
        }
        while (audio.TryPeek(out var packet) && packet.Type == MessageType.AudioPacket)
        {
            _ = RecoveryAudio.Frames("raw", packet.Payload);
            if (packet.PtsUs < audioRecovery.Cutoff)
            {
                Dequeue(audio);
                ObserveQueue(audio);
                continue;
            }
            var pts = packet.PtsUs;
            if (pts - audioRecovery.Cutoff > 250_000)
            {
                BeginAttempt(2, $"source PCM starts {pts - audioRecovery.Cutoff}us beyond audio cutoff",
                    SenderPressureReason.WindowGap, pts, packet.Payload.Length);
                return;
            }
            initialAudioReady = true;
            audioRecovery.Phase = RecoveryPhase.WaitProof;
            var generation = audioRecovery.Generation;
            ReportStatus(() => $"Recovery audio released: track=2, generation={generation}, firstSourceSamplePtsUs={pts}");
            StreamingIfActive();
            audioWake.Release();
            return;
        }
    }

    private void ReleaseCompressedAudio()
    {
        var packets = audio.Where(packet => packet.Type == MessageType.AudioPacket).ToArray();
        if (packets.Length == 0) return;
        if (WindowsSelectedTiming)
        {
            RequireSelectedAudioAdmission();
            var selected = CodedAudioTiming.SelectBootstrap(packets.Select(packet => packet.CodedTiming ??
                throw new IOException("AUDIO_FAILED: selected recovery audio lacks source coverage.")).ToArray(),
                audioFormat.Codec, audioRecovery.Cutoff);
            if (selected < 0) return;
            packets = packets[selected..];
        }
        else
        {
            var warmupUs = RecoveryAudio.PrerollUs(audioFormat.Codec, audioFormat.SamplesPerFrame);
            long bufferedUs = 0;
            var first = packets.Length;
            while (first > 0 && bufferedUs < warmupUs)
            {
                first--;
                bufferedUs += audioFormat.Frames(packets[first].Payload) * 1_000_000L / RecoveryAudio.Rate;
            }
            if (first > 0) packets = packets[first..];
            if (packets[0].EncoderEpochFirstAccessUnit == false && bufferedUs < warmupUs) return;
        }
        var bootstrap = packets[0].EncoderEpochFirstAccessUnit switch
        {
            true => "initial",
            false => "midstream",
            null => throw new IOException("AUDIO_FAILED: encoded audio epoch start is unknown.")
        };
        var nonce = audioReadyNonce ?? throw new ProtocolException("Compressed audio READY lacked its nonce.");
        if (WindowsSelectedTiming)
        {
            RequireSelectedAudioAdmission();
            if (audioRecovery.ReadyIncarnation != audioRecovery.Incarnation ||
                audioRecovery.ReadyGeneration != audioRecovery.Generation ||
                !StreamRecovery.IsAudioReadyNonce(nonce))
                throw new ProtocolException("Selected audio bootstrap lacks current READY ownership.");
        }
        audioRecovery.Cutoff = packets[0].PtsUs;
        var commit = new Message(MessageType.AudioRecoveryCommit, session, 2, audioRecovery.Generation, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", audioRecovery.Incarnation),
                ("readyNonce", nonce), ("recoveryPtsUs", StreamRecovery.Timestamp(audioRecovery.Cutoff)),
                ("bootstrap", bootstrap))));
        var configurations = audio.Where(packet => packet.Type == MessageType.StreamConfig).ToArray();
        RebuildQueue(audio, configurations.Append(commit).Concat(packets));
        initialAudioReady = true;
        audioRecovery.Phase = RecoveryPhase.WaitProof;
        var generation = audioRecovery.Generation;
        ReportStatus(() => $"Recovery audio released: track=2, generation={generation}, firstPacketPtsUs={packets[0].PtsUs}");
        StreamingIfActive();
        audioWake.Release();
    }

    private void RequireSelectedAudioAdmission()
    {
        var recovery = audioRecovery;
        if (stopping) throw new SelectedStopAdmissionException();
        if (media.IsCancellationRequested || audioLifetime.IsCancellationRequested ||
            recovery.Failed || recovery.Incarnation <= 0 || SelectedAudioAttemptRevoked)
            throw new OperationCanceledException("Selected audio lane admission was retired.");
        CheckDeadline(2);
        var now = Stopwatch.GetTimestamp();
        if ((!recovery.InitialReady && setupDeadlineTimestamp != 0 && now >= setupDeadlineTimestamp) ||
            (recovery.Ready?.Task.IsCompletedSuccessfully != true && recovery.AttemptDeadlineTimestamp != 0 &&
                now >= recovery.AttemptDeadlineTimestamp))
            throw new TimeoutException("Selected audio configuration/bootstrap missed its existing lane deadline.");
    }

    private bool SelectedAudioAttemptRevoked => audioRecovery.AttemptRetired ||
        audioRecovery.AttemptEnded.IsCancellationRequested ||
        audioRecovery.AttemptCancellation.IsCancellationRequested ||
        audioRecovery.RestartLane?.Task.IsCompleted == true;

    private Task ReadControlsAsync() => IntakeObservation is { } observation
        ? observation.RunReaderAsync(ReadControlsOwnedAsync, directConnectionOrdinal)
        : ReadControlsOwnedAsync();

    private void AcceptReceiver(Message packet)
    {
        if (telemetry?.AcceptReceiver(packet) == true)
            IntakeObservation?.ObserveAccepted(packet, directConnectionOrdinal);
    }

    private async Task ReadControlsOwnedAsync()
    {
        Channel<byte[]>? diagnostics = null;
        if (liveDiagnosticsNegotiated && liveDiagnosticBridge is { } bridge)
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            diagnostics = channel;
            liveDiagnosticWorker = Task.Run(async () =>
            {
                try
                {
                    await foreach (var payload in channel.Reader.ReadAllAsync())
                        bridge.Accept(payload);
                }
                catch (Exception error)
                {
                    Trace.TraceError("Live diagnostic STATUS worker failed: {0}", error);
                }
            });
        }
        try { await ReadControlsCoreAsync(diagnostics?.Writer); }
        finally { diagnostics?.Writer.TryComplete(); }
    }

    private async Task ReadControlsCoreAsync(ChannelWriter<byte[]>? diagnostics)
    {
        while (true)
        {
            var packet = await Wire.ReadAsync(control, transport.Token);
            Interlocked.Exchange(ref lastInput, Environment.TickCount64);
            if (packet.Session != session) throw new ProtocolException("Recovery control session changed.");
            var json = packet.Json();
            if (media.IsCancellationRequested && packet.Type is not (MessageType.Error or MessageType.Stop or MessageType.SessionEnd or MessageType.Ping or MessageType.Pong or MessageType.Status))
                continue;
            switch (packet.Type)
            {
                case MessageType.StreamReady:
                    try
                    {
                        HandleReady(packet, json);
                    }
                    catch (TimeoutException error)
                    {
                        FailLane(packet.Track, error, "TIMEOUT");
                    }
                    break;
                case MessageType.Status:
                    var state = StrictJson.String(json, "state", 80);
                    var message = StrictJson.String(json, "message", 2048);
                    if (state == "session-live-diagnostic" && message == "metadata")
                    {
                        if (packet.Payload.Length <= SenderLiveDiagnosticBridge.MaximumStatusBytes)
                            diagnostics?.TryWrite(packet.Payload);
                        break;
                    }
                    if (state == "session-telemetry")
                    {
                        if (telemetry is null) throw new ProtocolException("Unnegotiated receiver telemetry.");
                        AcceptReceiver(packet);
                        break;
                    }
                    if (media.IsCancellationRequested) break;
                    if (state is not (StreamRecovery.Request or StreamRecovery.Key or StreamRecovery.Complete)) break;
                    HandleProof(state, json);
                    break;
                case MessageType.Ping:
                    await SendControlAsync(Message.Control(MessageType.Pong, session,
                        JsonData.Object(("nonce", StrictJson.Integer(json, "nonce")))), transport.Token);
                    break;
                case MessageType.Pong: _ = StrictJson.Integer(json, "nonce"); break;
                case MessageType.Stop:
                    stopReason = StrictJson.String(json, "reason", 1024);
                    AcceptReceiver(packet);
                    ObservePairedTerminal();
                    remoteStop = true;
                    terminal.RemoteStop();
                    StopMedia();
                    finished.TrySetResult(); return;
                case MessageType.SessionEnd:
                    _ = StrictJson.String(json, "reason", 1024);
                    if (!media.IsCancellationRequested) throw new ProtocolException("Unexpected recovery SESSION_END.");
                    AcceptReceiver(packet);
                    ObservePairedTerminal();
                    ended.TrySetResult(); return;
                case MessageType.Error:
                    if (json.TryGetProperty("track", out _) || json.TryGetProperty("generation", out _) ||
                        json.TryGetProperty("incarnation", out _))
                    {
                        AudioTrackFailure failure;
                        try { failure = StreamRecovery.ParseAudioTrackFailure(json); }
                        catch (FormatException error) { throw new ProtocolException(error.Message); }
                        FailLaneCore(2, new IOException($"{failure.Code}: {failure.Message}"), failure.Code, failure);
                        break;
                    }
                    var peerError = TerminalFailure.PeerError(json);
                    ObservePairedTerminal();
                    if (peerError is PeerFatalException)
                    {
                        AcceptReceiver(packet);
                        telemetry?.RecordFailure(peerError, code: StrictJson.String(json, "code", 80));
                        throw peerError;
                    }
                    status($"Receiver warning: {peerError.Message}");
                    break;
                default: throw new ProtocolException("Unexpected recovery control packet.");
            }
        }
    }

    private void HandleReady(Message packet, JsonElement json)
    {
        try { HandleReadyCore(packet, json); }
        catch (TimeoutException error) when (WindowsSelectedTiming && packet.Track == 2)
        {
            FailLaneAttempt(2, error, "TIMEOUT", null, StrictJson.Integer(json, "incarnation"),
                packet.Generation, readyReceived: true);
        }
    }

    private void HandleReadyCore(Message packet, JsonElement json)
    {
        if (!StrictJson.Boolean(json, "ok")) throw new ProtocolException("Recovery readiness failed.");
        var readyIncarnation = StrictJson.Integer(json, "incarnation");
        if (readyIncarnation <= 0) throw new ProtocolException("Invalid recovery readiness incarnation.");
        var startAudio = false;
        using (EnterLane(Track(packet.Track)))
        {
            if (stopping || media.IsCancellationRequested) return;
            var recovery = Track(packet.Track);
            if (recovery.Failed || recovery.AttemptRetired || recovery.RestartLane?.Task.IsCompleted == true ||
                recovery.AttemptEnded.IsCancellationRequested ||
                recovery.AttemptCancellation.IsCancellationRequested) return;
            if (packet.Generation > recovery.Generation || readyIncarnation > recovery.Incarnation)
                throw new ProtocolException("Recovery readiness is ahead of the current lane lifecycle.");
            if (WindowsSelectedTiming && packet.Track == 2 &&
                (readyIncarnation < recovery.Incarnation || packet.Generation < recovery.Generation)) return;
            CheckDeadline(packet.Track);
            if (readyIncarnation == recovery.Incarnation && packet.Generation == recovery.Generation &&
                recovery.Writing is { Type: MessageType.StreamConfig } writing &&
                writing.Generation == packet.Generation &&
                (recovery.AnnouncedIncarnation != readyIncarnation || recovery.Announced != packet.Generation))
            {
                // READY can arrive on control after the peer reads CONFIG but before the lane write completes locally.
                recovery.PendingReady = packet;
                return;
            }
            if (readyIncarnation != recovery.Incarnation ||
                readyIncarnation != recovery.AnnouncedIncarnation ||
                packet.Generation != recovery.Announced ||
                packet.Generation != recovery.Generation)
                return;
            if (recovery.ReadyIncarnation == readyIncarnation) return;
            var readyTimestamp = Stopwatch.GetTimestamp();
            if (!recovery.InitialReady && setupDeadlineTimestamp != 0 &&
                readyTimestamp >= setupDeadlineTimestamp)
            {
                recovery.Ready?.TrySetException(new TimeoutException("Nearby connection setup exceeded 10 seconds."));
                return;
            }
            if (recovery.Ready?.Task.IsCompletedSuccessfully != true && recovery.AttemptDeadlineTimestamp != 0 &&
                readyTimestamp >= recovery.AttemptDeadlineTimestamp)
            {
                recovery.Ready?.TrySetException(new TimeoutException("Recovery media lane attachment attempt timed out."));
                return;
            }
            recovery.InitialReady = true;
            recovery.ReadyIncarnation = readyIncarnation;
            recovery.ReadyGeneration = packet.Generation;
            recovery.Ready?.TrySetResult();
            telemetry?.RecoveryObserved(packet.Track, packet.Generation, 9, -1);
            if (packet.Track == 2)
            {
                var first = audio.FirstOrDefault(p => p.Type == MessageType.AudioPacket);
                initialAudioCutoffPending = first is null;
                if (audioFormat.Codec != "raw")
                {
                    audioReadyNonce = StrictJson.String(json, "readyNonce", 32);
                    if (!StreamRecovery.IsAudioReadyNonce(audioReadyNonce))
                        throw new ProtocolException("Invalid compressed audio READY nonce.");
                }
                if (audioFormat.Codec == "raw")
                    audioRecovery.Cutoff = Math.Max(QpcUs(), first?.PtsUs ?? 0);
                if (packet.Generation == 1 && !transmissionStarted)
                    startAudio = true;
            }
            recovery.Phase = RecoveryPhase.WaitSource;
            recovery.Deadline.Begin(Environment.TickCount64);
            if (packet.Track == 1) recovery.Cutoff = QpcUs();
            if (packet.Track == 2) ReleaseAudio();
            videoWake.Release();
            audioWake.Release();
        }
        if (startAudio) StartAudioTransmission();
    }

    private void HandleProof(string state, JsonElement json)
    {
        uint track = 0;
        try
        {
            var trackValue = StrictJson.Integer(json, "track");
            if (trackValue is not (1 or 2)) throw new ProtocolException("Invalid recovery track.");
            track = (uint)trackValue;
            var proofIncarnation = StrictJson.Integer(json, "incarnation");
            if (proofIncarnation <= 0) throw new ProtocolException("Invalid recovery proof incarnation.");
            var proofGeneration = StreamRecovery.Generation(json);
            if (track == 1 && json.TryGetProperty("audioPtsUs", out _) ||
                track == 2 && json.TryGetProperty("keyPtsUs", out _) ||
                state == StreamRecovery.Request && (json.TryGetProperty("keyPtsUs", out _) || json.TryGetProperty("audioPtsUs", out _)) ||
                state == StreamRecovery.Key && track != 1)
                throw new ProtocolException("Recovery proof has an incompatible track timestamp.");
            var pts = state == StreamRecovery.Request ? -1 :
                StreamRecovery.Timestamp(json, track == 1 ? "keyPtsUs" : "audioPtsUs");
            using (EnterLane(Track(track)))
            {
                if (stopping || media.IsCancellationRequested) return;
                var recovery = Track(track);
                if (recovery.Failed) return;
                if (proofIncarnation < recovery.Incarnation) return;
                if (proofIncarnation > recovery.Incarnation)
                    throw new ProtocolException("Future recovery proof incarnation.");
                if (proofGeneration > recovery.Generation) throw new ProtocolException("Future recovery proof generation.");
                if (proofGeneration < recovery.Generation) return;
                if (track == 2 && audioFormat.Codec != "raw" &&
                    (audioWriteFailed || recovery.AttemptEnded.IsCancellationRequested ||
                    recovery.RestartLane?.Task.IsCompleted == true)) return;
                if (state == StreamRecovery.Request)
                {
                    CheckDeadline(track);
                    if (recovery.Phase == RecoveryPhase.WaitReady) return;
                    BeginAttempt(track, "receiver requested epoch recovery"); return;
                }
                if (track == 1 && (pts != recovery.SentKey || recovery.SentKey < 0) ||
                    track == 2 && audioFormat.Codec == "raw" && pts < AudioProofCutoff)
                    throw new ProtocolException("Recovery proof does not match the track source window.");
                if (track == 2 && audioFormat.Codec != "raw" && state == StreamRecovery.Complete &&
                    (json.EnumerateObject().Count() != 7 ||
                     communicatedAudioCutoff is not { } marker || pts != marker ||
                     StrictJson.String(json, "readyNonce", 32) != audioReadyNonce ||
                     StrictJson.String(json, "message", 2048) != "Independent track recovery"))
                    throw new ProtocolException("Audio completion does not match the current recovery commit.");
                if (state == StreamRecovery.Key)
                {
                    if (recovery.Phase is not (RecoveryPhase.WaitProof or RecoveryPhase.Active))
                        throw new ProtocolException("Unexpected decoded-key proof.");
                    CheckDeadline(track);
                    if (!recovery.KeyProven)
                    {
                        var generation = recovery.Generation;
                        var age = QpcUs() - pts;
                        ReportStatus(() => $"Recovery decoded KEY: generation={generation}, keyPtsUs={pts}, sourceAgeUs={age}, track=1");
                    }
                    recovery.KeyProven = true;
                }
                else
                {
                    Complete(track, proofGeneration, pts);
                }
            }
        }
        catch (TimeoutException error) when (track is 1 or 2)
        {
            FailLane(track, error, "TIMEOUT");
        }
        catch (FormatException error) { throw new ProtocolException(error.Message); }
    }

    private TrackRecovery Track(uint track) => track switch
    {
        1 when source is not null => videoRecovery,
        2 when audioSource is not null => audioRecovery,
        _ => throw new ProtocolException("Recovery track is not enabled.")
    };

    private void Complete(uint track, uint proofGeneration, long pts)
    {
        var recovery = Track(track);
        if (recovery.Phase == RecoveryPhase.Active)
        {
            if (recovery.Completed != pts) throw new ProtocolException("Conflicting recovery completion proof.");
            return;
        }
        if (recovery.Phase != RecoveryPhase.WaitProof || track == 1 && !recovery.KeyProven)
            throw new ProtocolException("Recovery COMPLETE lacks decoded-key/source-audio proof.");
        if (track == 2)
        {
            if (pendingAudioCompletion is { } pending && pending != pts)
                throw new ProtocolException("Conflicting in-flight audio completion proof.");
            if (audioFormat.Codec != "raw")
            {
                if (!audioMediaWritten)
                {
                    if (recovery.Writing is not { Type: MessageType.AudioPacket } writing ||
                        writing.Generation != proofGeneration || !recovery.WritingStarted)
                        throw new ProtocolException("Audio completion has no current media write.");
                    pendingAudioCompletion = pts;
                    return;
                }
                pendingAudioCompletion = null;
            }
            else
            {
            if (!writtenAudio.Any(interval => pts >= interval.Start && pts < interval.End))
            {
                var writing = recovery.Writing;
                if (writing is null || writing.Type != MessageType.AudioPacket || writing.Generation != proofGeneration ||
                    pts < Math.Max(writing.PtsUs, AudioProofCutoff) || pts >= AudioEnd(writing))
                    throw new ProtocolException("Audio completion does not match successfully written source audio.");
                pendingAudioCompletion = pts;
                return;
            }
            pendingAudioCompletion = null;
            writtenAudio.Clear();
            }
        }
        recovery.Deadline.Complete(Environment.TickCount64);
        recovery.Completed = pts;
        recovery.Phase = RecoveryPhase.Active;
        telemetry?.RecoveryObserved(track, proofGeneration, 4, pts);
        ReportStatus(() => $"Recovery COMPLETE: track={track}, generation={proofGeneration}, ptsUs={pts}");
        StreamingIfActive();
    }

    private void StreamingIfActive()
    {
        var anyEnabled = source is not null || audioSource is not null;
        var videoFailed = videoRecovery.Failed;
        var audioFailed = audioRecovery.Failed;
        var allFailed = (source is null || videoFailed) && (audioSource is null || audioFailed);
        var anyFailed = videoFailed || audioFailed;
        var videoActive = source is not null && !videoFailed && videoRecovery.Phase == RecoveryPhase.Active;
        var audioActive = audioSource is not null && !audioFailed && audioRecovery.Phase == RecoveryPhase.Active;
        var anyActive = videoActive || audioActive;
        var allRemainingActive =
            (source is null || videoFailed || videoActive) &&
            (audioSource is null || audioFailed || audioActive);
        if (!anyEnabled) return;
        if (allFailed) ReportStatus(() => "Recovery unavailable: all enabled tracks failed");
        else if (anyActive && allRemainingActive)
            ReportStatus(() => anyFailed ? "Streaming; a track is unavailable" : "Streaming");
        else ReportStatus(() => "Recovery lanes unavailable: waiting for track readiness");
    }

    private long AudioEnd(Message packet) =>
        RecoveryAudio.End(packet.PtsUs, audioFormat.Frames(packet.Payload));

    private long AudioProofCutoff => Math.Max(audioRecovery.Cutoff, communicatedAudioCutoff ?? 0);

    private static bool FreshKeyTimestamp(long pts, long readyPts, long now) =>
        pts >= readyPts && now - pts <= StreamRecovery.MaximumKeyAgeUs && pts <= now + 50_000;

    private void Written(Message packet)
    {
        try { WrittenCore(packet); }
        catch (TimeoutException error)
        {
            FailLane(2, error, "TIMEOUT");
        }
    }

    private void WrittenCore(Message packet)
    {
        if (packet.Type == MessageType.StreamConfig && packet.Track == 2 &&
            packet.Generation == audioRecovery.Generation)
            RecordAudioConfiguration(packet);
        if (packet.Type == MessageType.AudioRecoveryCommit && packet.Track == 2 &&
            packet.Generation == audioRecovery.Generation)
            communicatedAudioCutoff = StreamRecovery.Timestamp(packet.Json(), "recoveryPtsUs");
        if (packet.Type != MessageType.AudioPacket) return;
        if (audioSource is null || packet.Track != 2 || packet.Session != session ||
            packet.Generation > audioRecovery.Generation)
            throw new ProtocolException("Invalid audio write completion.");
        if (packet.Generation != audioRecovery.Generation ||
            audioRecovery.Phase != RecoveryPhase.WaitProof) return;
        CheckDeadline(2);
        if (audioFormat.Codec != "raw")
        {
            audioMediaWritten = true;
            if (pendingAudioCompletion is { } completion) Complete(2, packet.Generation, completion);
            return;
        }
        var start = Math.Max(packet.PtsUs, AudioProofCutoff);
        var end = AudioEnd(packet);
        if (start >= end) return;
        var index = 0;
        while (index < writtenAudio.Count && writtenAudio[index].End < start) index++;
        while (index < writtenAudio.Count && writtenAudio[index].Start <= end)
        {
            var merged = writtenAudio[index];
            start = Math.Min(start, merged.Start);
            end = Math.Max(end, merged.End);
            writtenAudio.RemoveAt(index);
        }
        if (writtenAudio.Count >= 4096)
        {
            BeginAttempt(2, "audio written-proof capacity exceeded 4096 disjoint intervals",
                SenderPressureReason.ProofCapacity, packet.PtsUs, packet.Payload.Length);
            return;
        }
        writtenAudio.Insert(index, (start, end));
        if (pendingAudioCompletion is { } pts) Complete(2, packet.Generation, pts);
    }

    private void RecordAudioConfiguration(Message packet)
    {
        var json = packet.Json();
        communicatedAudioCutoff = json.TryGetProperty("recoveryPtsUs", out _)
            ? StreamRecovery.Timestamp(json, "recoveryPtsUs") : null;
    }

    private async Task HeartbeatAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        var nextPing = Environment.TickCount64 + 2000;
        var nextTiming = Environment.TickCount64 + 5000;
        while (await timer.WaitForNextTickAsync(media.Token))
        {
            var now = Environment.TickCount64;
            TimeoutException? videoTimeout = null, audioTimeout = null;
            IOException? audioSourceFailure = null;
            Func<string>? videoDescription = null, audioDescription = null;
            using (EnterLane(videoRecovery))
            {
                if (stopping || media.IsCancellationRequested) return;
                if (source is not null && !videoRecovery.Failed)
                    try { CheckDeadline(1); } catch (TimeoutException error) { videoTimeout = error; }
                if (now >= nextTiming) videoDescription = TransportTiming(1);
            }
            using (EnterLane(audioRecovery))
            {
                if (stopping || media.IsCancellationRequested) return;
                if (audioSource is not null && !audioRecovery.Failed)
                {
                    try { CheckDeadline(2); } catch (TimeoutException error) { audioTimeout = error; }
                    if (audioTimeout is null)
                        try { ReleaseAudio(); }
                        catch (TimeoutException error) { audioTimeout = error; }
                        catch (IOException error) { audioSourceFailure = error; }
                }
                if (now >= nextTiming) audioDescription = TransportTiming(2);
            }
            if (videoDescription is not null)
            {
                nextTiming = now + 5000;
                ReportStatus(() => $"Recovery transport timing: {videoDescription!()}; {audioDescription!()}");
            }
            if (videoTimeout is not null) FailLane(1, videoTimeout);
            if (audioTimeout is not null) FailLane(2, audioTimeout);
            if (audioSourceFailure is not null) FailLane(2, audioSourceFailure, "AUDIO_FAILED");
            RequestVideoKeyFrame();
            if (now - Interlocked.Read(ref lastInput) >= 10_000) throw new TimeoutException("Receiver recovery liveness timed out.");
            if (now >= nextPing)
            {
                nextPing = now + 2000;
                await SendControlAsync(Message.Control(MessageType.Ping, session, JsonData.Object(("nonce", unchecked((int)now)))), transport.Token);
            }
        }
    }

    private static long QpcUs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
}
