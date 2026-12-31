using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public sealed class UncappedFpsUnavailableException() : NotSupportedException(
    "Uncapped capture FPS requires an updated receiver. Update the receiver or select a positive FPS cap in Sharing settings.");

public interface ILiveSummaryCastOfferGate
{
    ValueTask<LiveSummaryProbeOffer?> TryGetOfferAsync(TcpClient connectedControlClient, CancellationToken setupToken);
}

public sealed class LiveSummaryProbeOffer
{
    public string ProbeNonce { get; }

    public LiveSummaryProbeOffer(string probeNonce)
    {
        ArgumentNullException.ThrowIfNull(probeNonce);
        if (probeNonce.Length != 32 || !probeNonce.All(value => value is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("Probe nonce must be 32 lowercase hexadecimal characters.", nameof(probeNonce));
        ProbeNonce = probeNonce;
    }
}

public sealed class SenderSession(TelemetryReportWorker? reports = null,
    Func<ReceiverEndpoint, ILiveSummaryCastOfferGate?>? liveSummaryCastOfferGateFactory = null,
    LiveTelemetryRegistry? liveTelemetry = null, OptionalFeatureCapabilities? supportedFeatures = null)
{
    public OptionalFeatureCapabilities ReceiverFeatures { get; private set; } = OptionalFeatureCapabilities.None;
    public NearbyConnectionSetup? NearbySetup { get; init; }
    public Action<ReceiverEndpoint>? ReceiverConfirmed { get; init; }
    internal LiveDiagnosticCollector? PairedDiagnostics { get; init; }
    internal DirectTelemetryObserver? ControlObserver { get; init; }
    internal SenderPostAdmissionObservation? IntakeObservation { get; init; }

    private sealed class PairedSetupLifecycle(LiveDiagnosticCollector collector, LiveDiagnosticCollector.Claim claim)
    {
        private readonly object gate = new();
        private long? phaseDeadlineNs;
        private bool delegated;

        public void SetPhaseDeadline(long deadlineNs)
        {
            lock (gate) phaseDeadlineNs = deadlineNs;
        }

        public void Handoff()
        {
            lock (gate) delegated = true;
        }

        public void ObserveFailure(Exception error)
        {
            if (error is MediaEofException or EndOfStreamException ||
                error is IOException { InnerException: MediaEofException or EndOfStreamException }) return;
            ObserveTerminal();
        }

        public void ObserveTerminal()
        {
            lock (gate)
            {
                if (delegated) return;
                try
                {
                    var observed = collector.MonotonicNow();
                    collector.ObserveSenderTerminal(claim, observed, phaseDeadlineNs);
                }
                catch (InvalidOperationException)
                {
                    Trace.TraceError("Paired diagnostic setup terminal observation failed.");
                }
            }
        }
    }

    private sealed class ReceiverRejectionException(string code, string message, long session) : IOException($"{code}: {message}")
    {
        public string Code { get; } = code;
        public long Session { get; } = session;
    }

    public async Task RunAsync(ReceiverEndpoint endpoint, CaptureSettings settings, IVideoSource? source,
        Action<string> state, CancellationToken stopToken, IAudioSource? audio = null,
        (SenderLiveAuthority Authority, SenderLiveAuthority.CastToken CastToken)? liveCast = null)
    {
        ReceiverFeatures = OptionalFeatureCapabilities.None;
        Exception? failure = null;
        var intakeObservation = IntakeObservation;
        var session = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var telemetry = reports is null ? null : new ReceiverTelemetryIntake(session, negotiated: false);
        SenderLocalTelemetry? localTelemetry = null;
        var liveSession = telemetry is null ? null : liveTelemetry?.Begin(session);
        void RetireDiagnostics()
        {
            if (liveSession is not null) liveTelemetry!.RetireDiagnostics(liveSession);
        }
        using var diagnosticStop = stopToken.Register(RetireDiagnostics);
        liveSession?.ObserveDiagnosticSessionStarted();
        LiveDiagnosticCollector.Claim? pairedClaim = null;
        PairedSetupLifecycle? pairedLifecycle = null;
        CancellationTokenRegistration pairedStop = default;
        var ownerRetired = 0;
        var recoveryOwnsSources = false;
        void State(string value)
        {
            localTelemetry?.State(value);
            state(value);
        }
        try
        {
            if (liveCast is { } supplied && (supplied.Authority is null || supplied.CastToken is null))
                throw new ArgumentException("Live cast authority and cast token must both be supplied.", nameof(liveCast));
            pairedClaim = PairedDiagnostics?.ClaimNextCast(session);
            if (pairedClaim is not null)
            {
                pairedLifecycle = new(PairedDiagnostics!, pairedClaim);
                pairedStop = stopToken.Register(pairedLifecycle.ObserveTerminal);
            }
            if (pairedClaim is not null && (liveCast is not null || source is IHdrVideoSource { NativeHdrEligible: true }))
                throw new NotSupportedException("Paired diagnostics are unavailable for this cast setup.");
            if (telemetry is not null) localTelemetry = new SenderLocalTelemetry(telemetry, settings, reports: reports,
                live: liveSession);
            // Keep the constructor seam source-compatible, but never execute an unfenced probe offer.
            _ = liveSummaryCastOfferGateFactory;
            await RunOwnedAsync(endpoint, settings, source, State, stopToken, audio, session,
                () =>
                {
                    if (liveSession is not null) liveTelemetry!.Retire(liveSession);
                    Interlocked.Exchange(ref ownerRetired, 1);
                }, localTelemetry, liveCast, PairedDiagnostics, pairedClaim, pairedLifecycle, ControlObserver,
                RetireDiagnostics, intakeObservation, () => recoveryOwnsSources = true,
                capabilities => ReceiverFeatures = capabilities,
                supportedFeatures ?? DiagnosticFeatureIds.VideoDropPoints, NearbySetup, ReceiverConfirmed);
        }
        catch (Exception error)
        {
            intakeObservation?.RecordFailure();
            pairedLifecycle?.ObserveFailure(error);
            failure = error;
            localTelemetry?.RecordFailure(error);
        }
        finally
        {
            ReceiverFeatures = OptionalFeatureCapabilities.None;
            pairedStop.Dispose();
            if (pairedClaim is not null)
            {
                try
                {
                    PairedDiagnostics!.AbortSetup(pairedClaim);
                    PairedDiagnostics.RetireSender(pairedClaim);
                }
                catch (InvalidOperationException error)
                {
                    failure ??= new IOException("Paired diagnostic cleanup failed.", error);
                }
            }
            if (liveSession is not null) liveTelemetry!.Retire(liveSession);
            if (liveCast is { } supplied && supplied.Authority is not null && supplied.CastToken is not null)
                supplied.Authority.RetireCast(supplied.CastToken);
        }
        var cleanupFailures = new List<Exception>();
        try { if (!recoveryOwnsSources && audio != null) await audio.DisposeAsync(); }
        catch (Exception error) { cleanupFailures.Add(error); localTelemetry?.RecordFailure(error, cleanup: true); }
        try { if (!recoveryOwnsSources && source is not null) await source.DisposeAsync(); }
        catch (Exception error) { cleanupFailures.Add(error); localTelemetry?.RecordFailure(error, cleanup: true); }
        if (cleanupFailures.Count > 0)
            localTelemetry?.RecordOutcome(cleanupFailures[0], "INTERNAL", cleanup: true);
        if (telemetry is not null)
        {
            try
            {
                if (localTelemetry is not null)
                    await localTelemetry.FinishAsync(cleanupFailures.Count > 0 ? false :
                        Volatile.Read(ref ownerRetired) != 0 ? true : null);
                else
                {
                    telemetry.MarkLocalFailure(TelemetryLocalFailure.Startup, TelemetryNowNs());
                    if (telemetry.FinishSnapshot(TelemetryNowNs()) is { } snapshot)
                        reports!.PersistInBackground(snapshot);
                }
            }
            catch (Exception error)
            {
                cleanupFailures.Add(new IOException("Automatic telemetry report could not be saved.", error));
            }
        }
        if (cleanupFailures.Count > 0)
        {
            intakeObservation?.RecordFailure();
            if (failure != null) cleanupFailures.Insert(0, failure);
            throw new AggregateException("Casting/audio restoration cleanup failed.", cleanupFailures);
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task RunOwnedAsync(ReceiverEndpoint endpoint, CaptureSettings settings, IVideoSource? source,
        Action<string> state, CancellationToken stopToken, IAudioSource? audio, long session, Action ownerRetired,
        SenderLocalTelemetry? telemetry,
        (SenderLiveAuthority Authority, SenderLiveAuthority.CastToken CastToken)? liveCast,
        LiveDiagnosticCollector? pairedDiagnostics, LiveDiagnosticCollector.Claim? pairedClaim,
        PairedSetupLifecycle? pairedLifecycle, DirectTelemetryObserver? controlObserver, Action retireDiagnostics,
        SenderPostAdmissionObservation? intakeObservation, Action transferRecoverySources,
        Action<OptionalFeatureCapabilities> featuresDiscovered, OptionalFeatureCapabilities understoodFeatures,
        NearbyConnectionSetup? nearbySetup, Action<ReceiverEndpoint>? receiverConfirmed)
    {
        settings.Validate();
        var windowsAudioLed = settings.SyncVideoToAudio && settings.EnableVideo && settings.EnableAudio;
        if (settings.EnableVideo != (source is not null))
            throw new NotSupportedException("Enabled video requires a video source; disabled video must not start capture.");
        if (settings.EnableVideo && source is not IRecoverableVideoSource { SupportsStreamRecovery: true })
            throw new NotSupportedException("SCPY sending requires a recovery-capable video source.");
        if (settings.EnableAudio != (audio != null))
            throw new NotSupportedException("Enabled audio requires a receiver-only audio source; audio cannot silently disappear.");
        var client = new TcpClient(endpoint.Address.AddressFamily) { NoDelay = true };
        using var videoClient = new TcpClient(endpoint.Address.AddressFamily) { NoDelay = true };
        using var audioClient = new TcpClient(endpoint.Address.AddressFamily) { NoDelay = true };
        using var lifetime = new CancellationTokenSource();
        using var networkLost = new CancellationTokenSource();
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(stopToken, lifetime.Token, networkLost.Token,
            nearbySetup?.NetworkChanged ?? CancellationToken.None);
        NearbyNetworkBinding? networkBinding = null;
        CancellationTokenRegistration networkRegistration = default;
        using var pairedStop = pairedLifecycle is null ? default :
            stopToken.Register(pairedLifecycle.ObserveTerminal);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(capture.Token);
        using var mediaWrites = new CancellationTokenSource();
        using var writeGate = new SemaphoreSlim(1);
        NetworkStream? stream = null;
        NetworkStream? videoStream = null, audioStream = null;
        var videoReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long lastRead = Stopwatch.GetTimestamp();
        Task? reader = null, heartbeat = null, audioPump = null, controlPump = null, videoMonitor = null, audioMonitor = null;
        Task? videoWrite = null, audioWrite = null;
        var controls = Channel.CreateBounded<Message>(new BoundedChannelOptions(64)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        var terminal = new TerminalFailure();
        var accepted = false;
        var brokenWrite = false;
        var configurationSent = 0;
        var readyMask = 0;
        var expectedMask = (settings.EnableVideo ? 2 : 0) | (settings.EnableAudio ? 4 : 0);
        var remoteReason = "user";
        var remoteStopping = 0;
        var localStopping = 0;
        var mediaAssociated = false;
        Exception? associationFailure = null;
        var recoveryDelegated = false;
        var recoveryRetired = false;
        long writeOperation = 0;
        SenderLiveAuthority.ConnectionToken? liveConnection = null;
        long controlConnectionOrdinal = 0;
        void AcceptReceiver(Message message)
        {
            if (telemetry?.AcceptReceiver(message) == true)
                intakeObservation?.ObserveAccepted(message, controlConnectionOrdinal);
        }
        Message? pendingHelloObservation = null;

        void ObserveHelloValidation(bool valid)
        {
            if (pendingHelloObservation is not { } hello) return;
            pendingHelloObservation = null;
            RecoverySender.ObserveDirectValidation(controlObserver, controlConnectionOrdinal,
                DirectTelemetryStage.HelloAck, hello, valid);
        }

        static SenderLiveAuthority.EndpointTuple ConnectedTuple(Socket socket)
        {
            if (socket.LocalEndPoint is not IPEndPoint local || socket.RemoteEndPoint is not IPEndPoint remote)
                throw new ProtocolException("The connected control socket has no exact endpoint tuple.");
            return new(local.Address.ToString(), local.Port, remote.Address.ToString(), remote.Port);
        }

        void RetireLiveConnection()
        {
            if (liveCast is { } supplied && liveConnection is { } connection)
            {
                supplied.Authority.RetireConnection(connection);
                liveConnection = null;
            }
        }

        async Task Send(Message message, CancellationToken token, Action? admitHello = null, bool pairedHello = false)
        {
            var media = message.Type is MessageType.StreamConfig or MessageType.VideoFrame or MessageType.AudioPacket;
            if (media)
            {
                token.ThrowIfCancellationRequested();
                // Each producer awaits its lane; cancellation detaches only that await, not the native write.
                var pending = WriteMedia(message);
                if (message.Track == 1) videoWrite = pending;
                else audioWrite = pending;
                await pending.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                return;
            }
            var destination = stream!;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await writeGate.WaitAsync(deadline.Token);
            try
            {
                // Session control frames outlive Stop's short ACK timeout; Nearby HELLO is setup-owned.
                using var writing = message.Type == MessageType.Hello && nearbySetup is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token)
                    : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                writing.CancelAfter(TimeSpan.FromSeconds(10));
                MediaTiming.Record(MediaStage.TcpWriteBegin, message.Session, message.Track, message.Generation,
                    message.PtsUs, a: message.Payload.Length);
                if (admitHello is not null)
                {
                    token.ThrowIfCancellationRequested();
                    capture.Token.ThrowIfCancellationRequested();
                    admitHello();
                }
                try
                {
                    var writtenMessage = message;
                    if (pairedHello)
                    {
                        await pairedDiagnostics!.StartHelloWrite(pairedClaim!, offer =>
                        {
                            token.ThrowIfCancellationRequested();
                            var fields = JsonNode.Parse(message.Payload)!.AsObject();
                            fields["diagProxy"] = offer;
                            writtenMessage = Message.Control(MessageType.Hello, 0, fields);
                            return Wire.WriteAsync(destination, writtenMessage, Wire.Version, writing.Token);
                        });
                    }
                    else await Wire.WriteAsync(destination, message, Wire.Version, writing.Token);
                    if (controlObserver is not null && writtenMessage.Type == MessageType.Hello)
                        RecoverySender.ObserveDirectWrite(controlObserver, controlConnectionOrdinal,
                            DirectTelemetryStage.HelloOffer, writtenMessage);
                    MediaTiming.Record(MediaStage.TcpWriteEnd, message.Session, message.Track, message.Generation,
                        message.PtsUs, a: message.Payload.Length);
                }
                catch (Exception error)
                {
                    pairedLifecycle?.ObserveFailure(error);
                    brokenWrite = true;
                    if (error is OperationCanceledException && !token.IsCancellationRequested && !lifetime.IsCancellationRequested)
                    {
                        var timeout = new TimeoutException("TCP writer exceeded its 10-second deadline.", error);
                        telemetry?.RecordFailure(timeout, code: "TIMEOUT", observedOrigin: SenderFailureOrigin.ReceiverWrite);
                        throw timeout;
                    }
                    if (error is not OperationCanceledException)
                        telemetry?.RecordFailure(error, observedOrigin: SenderFailureOrigin.ReceiverWrite);
                    throw;
                }
            }
            finally { writeGate.Release(); }
        }

        async Task WriteMedia(Message message)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(mediaWrites.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var operation = Interlocked.Increment(ref writeOperation);
            try
            {
                telemetry?.WriteObserved(message.Track, message.Generation, message.PtsUs, message.Payload.Length, operation, false);
                MediaTiming.Record(MediaStage.TcpWriteBegin, message.Session, message.Track, message.Generation,
                    message.PtsUs, a: message.Payload.Length);
                await Wire.WriteAsync(message.Track == 1 ? videoStream! : audioStream!, message, Wire.Version, deadline.Token);
                MediaTiming.Record(MediaStage.TcpWriteEnd, message.Session, message.Track, message.Generation,
                    message.PtsUs, a: message.Payload.Length);
                telemetry?.WriteObserved(message.Track, message.Generation, message.PtsUs, message.Payload.Length, operation, true);
            }
            catch (OperationCanceledException) when (mediaWrites.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                pairedLifecycle?.ObserveFailure(error);
                // Observe failures even after the producer stopped awaiting; an ACK never erases a real write error.
                var failure = error is OperationCanceledException
                    ? new TimeoutException("TCP writer exceeded its 10-second deadline.", error) : error;
                terminal.Record(failure,
                    message.Track == 1 ? "CAPTURE_FAILED" : "AUDIO_FAILED");
                telemetry?.RecordFailure(failure, observedOrigin: SenderFailureOrigin.ReceiverWrite);
                if (liveCast is { } supplied)
                    supplied.Authority.RetireCast(supplied.CastToken);
                capture.Cancel();
                throw;
            }
        }

        async Task RetireMedia(Task? pending)
        {
            if (pending == null) return;
            try { await pending; }
            catch (OperationCanceledException) when (mediaWrites.IsCancellationRequested) { }
            catch (Exception error) { terminal.Record(error); }
        }

        async Task<NetworkStream> ConnectMedia(TcpClient mediaClient, string channel, string token, CancellationToken cancellation)
        {
            await mediaClient.ConnectAsync(endpoint.Address, endpoint.Port, cancellation);
            var mediaStream = mediaClient.GetStream();
            await Wire.WriteAsync(mediaStream, Message.Control(MessageType.Hello, session,
                JsonData.Object(("role", "media"), ("channel", channel), ("token", token))), cancellation);
            var reply = await Wire.ReadAsync(mediaStream, cancellation);
            if (reply.Type == MessageType.Reject) ThrowRejected(reply);
            if (reply.Type != MessageType.Hello || reply.Session != session ||
                StrictJson.String(reply.Json(), "channel", 16) != channel)
                throw new ProtocolException($"Receiver did not attach the {channel} connection.");
            return mediaStream;
        }

        async Task WatchMedia(NetworkStream mediaStream, string channel)
        {
            var buffer = new byte[1];
            var count = await mediaStream.ReadAsync(buffer, capture.Token);
            if (count == 0) throw new MediaEofException($"Receiver closed the {channel} connection.");
            throw new IOException($"Unexpected data on the receiver's {channel} connection.");
        }

        async Task ReadControls()
        {
            while (!lifetime.IsCancellationRequested)
            {
                var message = await Wire.ReadAsync(stream!, lifetime.Token);
                Interlocked.Exchange(ref lastRead, Stopwatch.GetTimestamp());
                if (message.Session != session) throw new ProtocolException("Receiver changed the session.");
                var json = message.Json();
                switch (message.Type)
                {
                    case MessageType.StreamReady:
                        var trackBit = 1 << (int)message.Track;
                        if ((Volatile.Read(ref configurationSent) & trackBit) == 0 || (expectedMask & trackBit) == 0 ||
                            message.Generation != 1 || !StrictJson.Boolean(json, "ok"))
                            throw new ProtocolException("Unexpected stream readiness.");
                        var previous = Interlocked.Or(ref readyMask, trackBit);
                        if ((previous & trackBit) != 0) throw new ProtocolException("Duplicate stream readiness.");
                        if (capture.IsCancellationRequested) break;
                        telemetry?.RecoveryObserved(message.Track, message.Generation, 9, -1);
                        if (message.Track == 1) videoReady.SetResult();
                        else { audio?.BeginTransmission(); audioReady.SetResult(); }
                        if ((previous | trackBit) == expectedMask)
                        {
                            if (capture.IsCancellationRequested) break;
                            startup.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                        break;
                    case MessageType.Ping:
                        QueueControl(Message.Control(MessageType.Pong, session,
                            JsonData.Object(("nonce", StrictJson.Integer(json, "nonce")))));
                        break;
                    case MessageType.Pong:
                        _ = StrictJson.Integer(json, "nonce");
                        break;
                    case MessageType.Status:
                        var receiverState = StrictJson.String(json, "state", 80);
                        _ = StrictJson.String(json, "message", 2048);
                        if (receiverState == "session-telemetry")
                        {
                            if (telemetry is null) throw new ProtocolException("Unnegotiated receiver telemetry.");
                            AcceptReceiver(message);
                            break;
                        }
                        if (receiverState is StreamRecovery.Request or StreamRecovery.Key or StreamRecovery.Complete)
                            throw new ProtocolException("Stream recovery STATUS was not negotiated.");
                        break;
                    case MessageType.Error:
                        var peerError = TerminalFailure.PeerError(json);
                        if (peerError is PeerFatalException)
                        {
                            pairedLifecycle?.ObserveTerminal();
                            AcceptReceiver(message);
                            telemetry?.RecordFailure(peerError, code: StrictJson.String(json, "code", 80));
                            throw peerError;
                        }
                        state($"Receiver warning: {peerError.Message}");
                        break;
                    case MessageType.Stop:
                        remoteReason = StrictJson.String(json, "reason", 1024);
                        AcceptReceiver(message);
                        pairedLifecycle?.ObserveTerminal();
                        Interlocked.Exchange(ref remoteStopping, 1);
                        terminal.RemoteStop();
                        if (liveCast is { } supplied)
                            supplied.Authority.RetireCast(supplied.CastToken);
                        capture.Cancel();
                        mediaWrites.Cancel();
                        // Let the owner retire media writes before closing their sockets.
                        return;
                    case MessageType.SessionEnd:
                        _ = StrictJson.String(json, "reason", 1024);
                        if (Volatile.Read(ref localStopping) == 0) throw new ProtocolException("Unexpected SESSION_END.");
                        AcceptReceiver(message);
                        pairedLifecycle?.ObserveTerminal();
                        ended.TrySetResult();
                        return;
                    default:
                        throw new ProtocolException("Unexpected receiver control message.");
                }
            }
        }

        void QueueControl(Message message)
        {
            if (capture.IsCancellationRequested) return;
            if (!controls.Writer.TryWrite(message))
                throw new IOException("CONGESTION: pending liveness controls exceeded the 64-message bound.");
        }

        async Task WriteControls()
        {
            await foreach (var message in controls.Reader.ReadAllAsync(capture.Token))
            {
                if (capture.IsCancellationRequested) return;
                // Finish any control frame already being written before acknowledging Stop.
                await Send(message, lifetime.Token);
            }
        }

        async Task Heartbeat()
        {
            var nonce = 0;
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), lifetime.Token);
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastRead)) >= TimeSpan.FromSeconds(10))
                    throw new TimeoutException("Receiver sent no traffic for 10 seconds.");
                QueueControl(Message.Control(MessageType.Ping, session, JsonData.Object(("nonce", ++nonce))));
            }
        }

        async Task Monitor(Task work, string code = "CAPTURE_FAILED")
        {
            try { await work; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested || capture.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (ended.Task.IsCompletedSuccessfully) return;
                pairedLifecycle?.ObserveFailure(error);
                terminal.Record(error, code);
                if (error is not MediaEofException)
                    telemetry?.RecordFailure(error, code: code,
                        observedOrigin: code == "PROTOCOL" ? SenderFailureOrigin.ReceiverRead : SenderFailureOrigin.Capture);
                if (liveCast is { } supplied)
                    supplied.Authority.RetireCast(supplied.CastToken);
                capture.Cancel();
            }
        }

        async Task SendAudio()
        {
            if (audio == null) return;
            var configuration = audio.Configuration;
            var format = AudioPacketFormat.Parse(StrictJson.Parse(JsonData.Bytes(configuration)), settings.AudioCodec);
            Interlocked.Or(ref configurationSent, 4);
            await Send(new(MessageType.StreamConfig, session, 2, 1, -1, 0,
                JsonData.Bytes(configuration)), startup.Token);
            await audioReady.Task.WaitAsync(startup.Token);
            long previousPts = -1;
            var streaming = false;
            await foreach (var packet in audio.ReadPacketsAsync(capture.Token))
            {
                if (packet.PtsUs < previousPts) throw new ProtocolException("Audio timestamps moved backwards.");
                previousPts = packet.PtsUs;
                foreach (var part in format.Packets(packet))
                {
                    if (format.Codec == "raw")
                        MediaTiming.Record(MediaStage.SourcePcm, session, 2, 1, part.PtsUs,
                            RecoveryAudio.End(part.PtsUs, format.Frames(part.Data)), format.Frames(part.Data));
                    telemetry?.SourceObserved(2, 1, part.PtsUs, part.Data.Length);
                    await Send(new(MessageType.AudioPacket, session, 2, 1, part.PtsUs, 0, part.Data), capture.Token);
                    if (!streaming) { streaming = true; state("Streaming"); }
                }
            }
            if (!capture.IsCancellationRequested) throw new IOException("AUDIO_FAILED: audio capture ended unexpectedly.");
        }

        async Task PrepareCapture(CancellationToken token)
        {
            state("Preparing capture");
            using (var preparation = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                preparation.CancelAfter(CaptureWorkerHandshake.PreparationTimeout);
                try { if (source is not null) await source.PrepareAsync(preparation.Token); }
                catch (OperationCanceledException error) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Capture preparation exceeded 30 seconds; capture was not started.", error);
                }
            }
        }

        try
        {
            var hdrSource = source as IHdrVideoSource;
            if (windowsAudioLed)
                understoodFeatures = new(understoodFeatures.Names.Concat(VideoClockProtocol.WindowsCombinations.Names)
                    .Distinct(StringComparer.Ordinal).ToArray());
            var deferPreparation = hdrSource?.NativeHdrEligible == true;
            if (!deferPreparation && !windowsAudioLed && source is not null)
            {
                if (hdrSource is not null) await hdrSource.ConfigureHdrAsync(false, capture.Token);
                await PrepareCapture(capture.Token);
            }
            state("Connecting");
            var nearbyDeadline = nearbySetup is null ? 0 :
                Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            var setup = pairedClaim is null ? CancellationTokenSource.CreateLinkedTokenSource(capture.Token) :
                CancellationTokenSource.CreateLinkedTokenSource(capture.Token, pairedClaim.Lifetime);
            long pairedSetupDeadlineNs = 0;
            SetupControlReader? setupControls = null;
            SenderLiveAuthority.SetupArmToken? liveSetupArm = null;
            void CompleteLiveSetupArm()
            {
                if (liveCast is not { } supplied) return;
                if (liveSetupArm is null || !supplied.Authority.CompleteSetupArm(liveSetupArm, setup, setup.Token))
                {
                    setup.Token.ThrowIfCancellationRequested();
                    capture.Token.ThrowIfCancellationRequested();
                    throw new ProtocolException("The live cast setup arm is no longer current.");
                }
            }
            void ExtendDirectSetup()
            {
                if (liveCast is { } extended)
                    liveSetupArm = extended.Authority.BeginSetupArm(extended.CastToken, setup, 45_000);
                setup.CancelAfter(TimeSpan.FromSeconds(45));
                if (liveCast is not null) CompleteLiveSetupArm();
            }
            try
            {
                if (liveCast is { } initial)
                    liveSetupArm = initial.Authority.BeginSetupArm(initial.CastToken, setup, 10_000);
                var setupTimeout = TimeSpan.FromSeconds(10);
                if (pairedClaim is not null)
                {
                    var now = pairedDiagnostics!.MonotonicNow();
                    pairedSetupDeadlineNs = Math.Min(pairedClaim.ExpiresNs,
                        now > long.MaxValue - 10_000_000_000L ? long.MaxValue : now + 10_000_000_000L);
                    pairedLifecycle?.SetPhaseDeadline(pairedSetupDeadlineNs);
                    var remaining = pairedSetupDeadlineNs - now;
                    if (remaining < 1_000_000) throw new TimeoutException("Paired diagnostic setup expired.");
                    setupTimeout = TimeSpan.FromTicks(remaining / 100);
                }
                if (nearbyDeadline != 0)
                {
                    var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), nearbyDeadline);
                    if (remaining <= TimeSpan.Zero) throw new TimeoutException("Nearby connection setup exceeded 10 seconds.");
                    if (remaining < setupTimeout) setupTimeout = remaining;
                }
                setup.CancelAfter(setupTimeout);
                if (liveCast is not null) CompleteLiveSetupArm();
                var helloFields = JsonData.Object(("role", "sender"), ("versions", JsonData.Value(new[] { Wire.Version })),
                    ("name", "RedrainCast"), ("uncappedFps", true));
                helloFields["audioRecoveryCommitRevision"] = StreamRecovery.AudioCommitRevision;
                if (telemetry is not null) helloFields["sessionTelemetry"] = SessionTelemetryV2.Capability();
                helloFields["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
                helloFields["optionalFeatures"] = understoodFeatures.WireValue;
                if (!settings.EnableVideo) helloFields["audioOnlyVersion"] = TrackNegotiation.Version;
                if (source is IHdrVideoSource) helloFields["hdrVideoVersion"] = HdrVideoProtocol.Version;
                if (!settings.EnableVideo || source is IRecoverableVideoSource { SupportsStreamRecovery: true })
                {
                    helloFields["streamRecovery"] = true;
                    helloFields["streamRecoveryVersion"] = StreamRecovery.Version;
                    helloFields["videoClockVersion"] = TrackNegotiation.Version;
                }
                if (windowsAudioLed)
                    helloFields["windowsEstimatedAudioLedPresentationVersion"] = VideoClockProtocol.WindowsEstimatedVersion;
                async Task<Message> ConnectHello()
                {
                    if (nearbySetup is null)
                        await client.ConnectAsync(endpoint.Address, endpoint.Port, setup.Token);
                    else
                    {
                        client.Dispose();
                        (client, endpoint, networkBinding) = await nearbySetup.ConnectAsync(setup.Token);
                        if (networkBinding is not null)
                            networkRegistration = networkBinding.Lost.Register(networkLost.Cancel);
                    }
                    setup.Token.ThrowIfCancellationRequested();
                    if (controlObserver is not null || intakeObservation is not null) controlConnectionOrdinal++;
                    stream = client.GetStream();
                    Action? admitHello = () => setup.Token.ThrowIfCancellationRequested();
                    if (liveCast is { } supplied)
                    {
                        var arm = liveSetupArm ?? throw new ProtocolException("The live cast setup arm is unavailable.");
                        var connection = supplied.Authority.BindConnection(supplied.CastToken, arm,
                            client.Client, ConnectedTuple(client.Client), capture.Token);
                        liveConnection = connection;
                        var context = supplied.Authority.CaptureContext(connection, arm);
                        admitHello = () =>
                        {
                            var result = supplied.Authority.TryAdmitOrdinaryHello(context, client.Client,
                                ConnectedTuple(client.Client));
                            if (result.Decision != SenderLiveAuthority.Decision.Ordinary ||
                                result.Admission is not { } admission || !ReferenceEquals(admission.Connection, connection))
                            {
                                setup.Token.ThrowIfCancellationRequested();
                                capture.Token.ThrowIfCancellationRequested();
                                throw new ProtocolException($"Control HELLO authority denied admission: {result.Decision}.");
                            }
                        };
                    }
                    var connectionHelloFields = liveCast is null && pairedClaim is null
                        ? helloFields : helloFields.DeepClone().AsObject();
                    await Send(Message.Control(MessageType.Hello, 0, connectionHelloFields), setup.Token, admitHello,
                        pairedHello: pairedClaim is not null);
                    var reply = await Wire.ReadAsync(stream, Wire.Version, setup.Token);
                    if (reply.Type == MessageType.Reject) ThrowRejected(reply);
                    if (reply.Type != MessageType.Hello || reply.Session != 0)
                        throw new ProtocolException("Expected receiver HELLO.");
                    RecoverySender.ObserveDirectRead(controlObserver, controlConnectionOrdinal,
                        DirectTelemetryStage.HelloAck);
                    if (controlObserver is not null) pendingHelloObservation = reply;
                    try
                    {
                        ValidateHello(reply.Json(), Wire.Version, windowsAudioLed);
                        VideoSyncNegotiationException.RequireAcknowledgement(reply.Json(), windowsAudioLed);
                        var uncappedFps = reply.Json().TryGetProperty("uncappedFps", out _) &&
                            StrictJson.Boolean(reply.Json(), "uncappedFps");
                        if (settings.EnableVideo && settings.MaxFps == 0 && !uncappedFps) throw new UncappedFpsUnavailableException();
                    }
                    catch (Exception error) when (error is ProtocolException or VideoSyncNegotiationException)
                    {
                        ObserveHelloValidation(valid: false);
                        throw;
                    }
                    return reply;
                }

                var hello = await ConnectHello();
                var selectedHdr = false;
                if (windowsAudioLed)
                {
                    var capabilities = HdrVideoProtocol.Capabilities(hello.Json());
                    var selectedExtendedSetup = hello.Json().TryGetProperty("receiveCapabilities", out var selectedPayload) &&
                        selectedPayload.GetProperty("version").GetInt32() == HdrVideoProtocol.Version;
                    selectedHdr = deferPreparation && selectedExtendedSetup && capabilities.CanReceiveHdr10;
                    VideoSyncNegotiationException.RequireCombination(hello.Json(), settings.VideoCodec,
                        new(selectedHdr), understoodFeatures);
                }
                if (windowsAudioLed)
                {
                    if (source is not IWindowsSenderTimingSource videoTiming ||
                        audio is not IWindowsSenderTimingSource audioTiming)
                        throw new VideoSyncNegotiationException(
                            "Selected Windows timing requires validated WGC and Process_Loopback sources.");
                    videoTiming.EnableWindowsEstimatedTiming();
                    audioTiming.EnableWindowsEstimatedTiming();
                }
                if (windowsAudioLed && !deferPreparation)
                {
                    if (hdrSource is not null)
                    {
                        try { _ = HdrVideoProtocol.Capabilities(hello.Json()); }
                        catch (FormatException error) { throw new ProtocolException(error.Message); }
                        if (nearbySetup is null && pairedClaim is null &&
                            hello.Json().TryGetProperty("receiveCapabilities", out var preparationAck) &&
                            preparationAck.GetProperty("version").GetInt32() == HdrVideoProtocol.Version)
                            ExtendDirectSetup();
                    }
                    state(settings.VideoCodec == "av1"
                        ? "Selected sync AUTO: AV1 Profile 0 8-bit SDR source/output; HDR-source AV1 remains unsupported."
                        : "Selected sync AUTO: SDR output; any HDR source will be sender tone-mapped before encoding. Native HDR was not initially eligible.");
                    if (hdrSource is not null) await hdrSource.ConfigureHdrAsync(false, setup.Token);
                    setupControls = new(stream!, (packet, token) => Send(packet, token), capture.Token);
                    await setupControls.PrepareAsync(PrepareCapture, setup.Token);
                }
                if (pairedClaim is not null)
                {
                    try { pairedDiagnostics!.RequireReceiverCapability(pairedClaim, hello.Json()); }
                    catch (FormatException error) { throw new ProtocolException(error.Message); }
                }
                if (deferPreparation && hdrSource is not null)
                {
                    HdrReceiverCapabilities hdrCapabilities;
                    try { hdrCapabilities = HdrVideoProtocol.Capabilities(hello.Json()); }
                    catch (FormatException error) { throw new ProtocolException(error.Message); }
                    // Only a validated v1 payload acknowledges the receiver's extended setup deadline.
                    var extendedSetup = hello.Json().TryGetProperty("receiveCapabilities", out var hdrPayload) &&
                        hdrPayload.GetProperty("version").GetInt32() == HdrVideoProtocol.Version;
                    var useHdr = windowsAudioLed ? selectedHdr : extendedSetup && hdrCapabilities.CanReceiveHdr10;
                    if (windowsAudioLed)
                        state(useHdr ? "Selected sync AUTO: native HEVC Main10 HDR10; receiver accepts HDR transport."
                            : "Selected sync AUTO: receiver has no usable HDR10 playback mode; sender HDR-to-SDR tone mapping selected before preparation.");
                    // Nearby keeps its original setup budget and never repeats a successful TCP/HELLO.
                    if (extendedSetup && nearbySetup is null)
                    {
                        ExtendDirectSetup();
                    }
                    else if (nearbySetup is null && !windowsAudioLed)
                    {
                        // A legacy peer's ten-second setup budget cannot include cold capture preparation.
                        if (liveCast is not null) RetireLiveConnection();
                        stream!.Dispose();
                        stream = null;
                        client.Dispose();
                        client = new TcpClient(endpoint.Address.AddressFamily) { NoDelay = true };
                    }
                    async Task PrepareHdr(CancellationToken token)
                    {
                        await hdrSource.ConfigureHdrAsync(useHdr, token);
                        await PrepareCapture(token);
                    }
                    if (extendedSetup || nearbySetup is not null || windowsAudioLed)
                    {
                        setupControls = new(stream!, (packet, token) => Send(packet, token), capture.Token);
                        await setupControls.PrepareAsync(PrepareHdr, setup.Token);
                    }
                    else await PrepareHdr(capture.Token);
                    if (hdrSource.ColorFormat.Hdr10 != useHdr)
                        throw new ProtocolException("Capture source did not honor the negotiated HDR mode.");
                    if (useHdr) state("Native HDR10 negotiated: HEVC Main10, BT.2020/PQ.");
                    else
                        state("Receiver has no usable HDR10 playback mode; casting continues with HDR-to-SDR conversion.");
                    if (!extendedSetup && nearbySetup is null && !windowsAudioLed)
                    {
                        setup.Dispose();
                        setup = CancellationTokenSource.CreateLinkedTokenSource(capture.Token);
                        if (liveCast is { } replacement)
                            liveSetupArm = replacement.Authority.BeginSetupArm(replacement.CastToken, setup, 10_000);
                        setup.CancelAfter(TimeSpan.FromSeconds(10));
                        if (liveCast is not null) CompleteLiveSetupArm();
                        // The preflight connection never claimed a session. Renegotiate on the final connection,
                        // retaining prepared SDR resources even if its HELLO now offers HDR.
                        state("Connecting");
                        hello = await ConnectHello();
                        try { _ = HdrVideoProtocol.Capabilities(hello.Json()); }
                        catch (FormatException error) { throw new ProtocolException(error.Message); }
                    }
                }
                if (windowsAudioLed && source!.ColorFormat.Hdr10 != selectedHdr)
                    throw new VideoSyncEncoderException("Capture preparation changed the selected output color. No fallback is permitted.");
                bool recovery;
                ReceiverOptions effectiveOptions;
                OptionalFeatureCapabilities optionalFeatures;
                try
                {
                    var receiverTelemetry = SessionTelemetryV2.Negotiated(hello.Json());
                    if (receiverTelemetry && telemetry is null)
                        throw new FormatException("Unsolicited receiver telemetry capability.");
                    if (receiverTelemetry) telemetry!.SelectReceiverTelemetry();
                    recovery = StreamRecovery.Negotiated(hello.Json(), acknowledgement: true);
                    if (!recovery)
                        throw new FormatException("SCPY v4 sending requires receiver streamRecovery v2 acknowledgement.");
                    var audioOnly = TrackNegotiation.Capability(hello.Json(), "audioOnlyVersion",
                        offered: !settings.EnableVideo, acknowledgement: true);
                    if (!settings.EnableVideo && !audioOnly) throw new FormatException("Audio-only requires audioOnlyVersion 1 acknowledgement. Update the receiver.");
                    var clock = TrackNegotiation.Capability(hello.Json(), "videoClockVersion",
                        offered: true, acknowledgement: true);
                    if (clock && !recovery) throw new FormatException("videoClock requires streamRecovery v2.");
                    if (settings.EnableVideo && settings.EnableAudio && !clock)
                        throw new FormatException("Dual-track casting requires negotiated independent videoClock v1. Update the receiver.");
                    var capabilities = ReceiverOptionProtocol.Capabilities(hello.Json())
                        .Intersect(ReceiverOptionCapabilities.Implemented);
                    effectiveOptions = capabilities.Select(settings.ShowPlaybackStatistics, settings.EnableVideo,
                        settings.EnableAudio, settings.VideoQueueLimitMs, settings.AudioQueueLimitMs);
                    optionalFeatures = OptionalFeatureProtocol.Capabilities(hello.Json())
                        .Intersect(understoodFeatures);
                }
                catch (Exception error) when (error is FormatException or ProtocolException)
                {
                    ObserveHelloValidation(valid: false);
                    if (error is FormatException) throw new ProtocolException(error.Message);
                    throw;
                }
                if (recovery)
                {
                    if (settings.EnableVideo && source is not IRecoverableVideoSource { SupportsStreamRecovery: true })
                    {
                        ObserveHelloValidation(valid: false);
                        throw new ProtocolException("Unrequested recovery acknowledgement.");
                    }
                    ObserveHelloValidation(valid: true);
                    setup.Token.ThrowIfCancellationRequested();
                    receiverConfirmed?.Invoke(endpoint);
                    if (settings.ShowPlaybackStatistics && !effectiveOptions.PlaybackStats)
                        state("Receiver option unavailable: Playback statistics require a compatible receiver; casting continues without the overlay.");
                    recoveryDelegated = true;
                    transferRecoverySources();
                    pairedLifecycle?.Handoff();
                    if (liveCast is not null) RetireLiveConnection();
                    await RecoverySender.RunWithIntakeObservationAsync(endpoint, settings,
                        source as IRecoverableVideoSource, audio, state, session, stream!,
                        nearbySetup is null ? stopToken : capture.Token,
                        liveDiagnosticBridge: null, effectiveOptions: effectiveOptions, telemetry: telemetry,
                        ownerRetired: () => recoveryRetired = true, pairedDiagnostics: pairedDiagnostics,
                        pairedClaim: pairedClaim, pairedSetupDeadlineNs: pairedSetupDeadlineNs,
                        directObserver: controlObserver, directConnectionOrdinal: controlConnectionOrdinal,
                        retireDiagnostics: retireDiagnostics, intakeObservation: intakeObservation,
                        optionalFeatures: optionalFeatures, featuresDiscovered: featuresDiscovered,
                        setupControls: setupControls, networkBinding: networkBinding,
                        setupDeadlineTimestamp: nearbyDeadline);
                    if (networkLost.IsCancellationRequested || nearbySetup?.NetworkChanged.IsCancellationRequested == true)
                        throw new IOException("The selected Nearby network was lost.");
                    return;
                }
                state("Negotiating");
                if (settings.ShowPlaybackStatistics && !effectiveOptions.PlaybackStats)
                    state("Receiver option unavailable: Playback statistics require a compatible receiver; casting continues without the overlay.");
                await Send(Message.Control(MessageType.SessionRequest, session,
                    settings.Request(source?.EncoderName ?? "", effectiveOptions, source?.ColorFormat)), setup.Token);
                var accept = await Wire.ReadAsync(stream!, setup.Token);
                if (accept.Session != session) throw new ProtocolException("Acceptance has the wrong session.");
                if (accept.Type == MessageType.Reject) ThrowRejected(accept);
                if (accept.Type != MessageType.SessionAccept) throw new ProtocolException("Expected SESSION_ACCEPT.");
                var json = accept.Json();
                try
                {
                    HdrVideoProtocol.RequireAcknowledgement(json, source?.ColorFormat ?? HdrVideoFormat.Sdr);
                    ReceiverOptionProtocol.RequireAcknowledgement(json, effectiveOptions);
                    TrackNegotiation.RequireTracks(json, settings.EnableVideo, settings.EnableAudio);
                    featuresDiscovered(OptionalFeatureProtocol.SessionCapabilities(json, optionalFeatures));
                }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                if (json.TryGetProperty("mediaTransport", out _))
                    throw new ProtocolException("Only custom TCP media is supported; transport overrides are not accepted.");
                var mediaToken = StrictJson.String(json, "mediaToken", 64);
                if (mediaToken.Length != 64 || !mediaToken.All(Uri.IsHexDigit))
                    throw new ProtocolException("Invalid media connection token.");
                accepted = true;
                Interlocked.Exchange(ref lastRead, Stopwatch.GetTimestamp());
                controlPump = Monitor(WriteControls(), "INTERNAL");
                reader = Monitor(intakeObservation is null ? ReadControls() :
                    intakeObservation.RunReaderAsync(ReadControls, controlConnectionOrdinal), "PROTOCOL");
                heartbeat = Monitor(Heartbeat());
                videoStream = await ConnectMedia(videoClient, "video", mediaToken, setup.Token);
                audioStream = await ConnectMedia(audioClient, "audio", mediaToken, setup.Token);
                mediaAssociated = true;
            }
            catch (Exception failure)
            {
                if (setupControls is not null)
                {
                    try { await setupControls.DisposeAsync(); }
                    catch (Exception retirement) { throw new AggregateException(failure, retirement); }
                }
                throw;
            }
            finally
            {
                if (liveCast is not null) RetireLiveConnection();
                try
                {
                    if (setupControls is not null) await setupControls.DisposeAsync();
                }
                finally { setup.Dispose(); }
            }
            videoMonitor = Monitor(WatchMedia(videoStream!, "video"), "PROTOCOL");
            audioMonitor = Monitor(WatchMedia(audioStream!, "audio"), "PROTOCOL");
            capture.Token.ThrowIfCancellationRequested();
            state("Initializing capture");
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            var configured = false;
            var streaming = false;
            byte[] activeConfiguration = [];
            long lastPts = -1;
            if (audio != null) audioPump = Monitor(SendAudio(), "AUDIO_FAILED");
            if (source is null)
            {
                await audioPump!;
                capture.Token.ThrowIfCancellationRequested();
                throw new IOException("Audio capture ended unexpectedly.");
            }
            await foreach (var frame in source.ReadFramesAsync(startup.Token)
                               .WithCancellation(startup.Token))
            {
                if (frame.PtsUs < lastPts) throw new ProtocolException("Encoder timestamps moved backwards.");
                lastPts = frame.PtsUs;
                telemetry?.SourceObserved(1, 1, frame.PtsUs, frame.Data.Length);
                if (!configured)
                {
                    var csd = frame.Configuration.Length > 0
                        ? VideoBitstream.Configuration(settings.VideoCodec, frame.Configuration)
                        : VideoBitstream.Configuration(settings.VideoCodec, frame.Data);
                    activeConfiguration = csd;
                    if (!VideoBitstream.IsKeyFrame(settings.VideoCodec, frame.Data, csd))
                        throw new ProtocolException("First hardware encoder output is not a real random-access picture.");
                    var configuration = JsonData.Object(
                        ("codec", settings.VideoCodec), ("width", source.Width), ("height", source.Height),
                        ("csd", JsonData.Value(new[] { Convert.ToBase64String(csd) })));
                    HdrVideoProtocol.AddFormat(configuration, source.ColorFormat);
                    var payload = JsonData.Bytes(configuration);
                    Interlocked.Or(ref configurationSent, 2);
                    await Send(new Message(MessageType.StreamConfig, session, 1, 1, -1, 0, payload), startup.Token);
                    await videoReady.Task.WaitAsync(startup.Token);
                    configured = true;
                }
                await Send(new Message(MessageType.VideoFrame, session, 1, 1, frame.PtsUs,
                    VideoBitstream.IsKeyFrame(settings.VideoCodec, frame.Data, activeConfiguration) ? 1u : 0u, frame.Data), capture.Token);
                if (!streaming) { streaming = true; state("Streaming"); }
            }
            if (!capture.IsCancellationRequested) throw new IOException("Capture ended unexpectedly.");
        }
        catch (OperationCanceledException) when (capture.IsCancellationRequested)
        {
            if (networkLost.IsCancellationRequested || nearbySetup?.NetworkChanged.IsCancellationRequested == true)
                terminal.Record(new IOException("The selected Nearby network was lost."));
        }
        catch (OperationCanceledException error)
        {
            pairedLifecycle?.ObserveFailure(error);
            terminal.Record(new TimeoutException("Capture/decoder startup exceeded 10 seconds.", error));
        }
        catch (Exception error)
        {
            pairedLifecycle?.ObserveFailure(error);
            if (accepted && !mediaAssociated && error is IOException or SocketException)
                associationFailure = error;
            terminal.Record(error);
        }
        finally
        {
            try
            {
                if (liveCast is { } supplied)
                    supplied.Authority.RetireCast(supplied.CastToken);
                state("Stopping");
                controls.Writer.TryComplete();
                capture.Cancel();
                if (audioPump != null) await audioPump;
                if (videoMonitor != null) await videoMonitor;
                if (audioMonitor != null) await audioMonitor;
                if (terminal.IsProvisional && reader != null)
                {
                    try { await reader.WaitAsync(terminal.DrainRemaining); }
                    catch (TimeoutException) { }
                }
                if (Volatile.Read(ref remoteStopping) != 0 && reader != null) await reader;
                if (controlPump != null) await controlPump;
                if (accepted && stream != null && !brokenWrite && !ended.Task.IsCompleted &&
                    !lifetime.IsCancellationRequested && terminal.Error is not PeerFatalException)
                {
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(
                            telemetry?.ReceiverNegotiated == true && terminal.Error is not null ? 10 : 2));
                        if (Volatile.Read(ref remoteStopping) != 0)
                        {
                            await Send(Message.Control(MessageType.SessionEnd, session, JsonData.Object(("reason", remoteReason))), deadline.Token);
                            ended.TrySetResult();
                        }
                        else if (terminal.Error is { } failure && associationFailure is null)
                        {
                            await Send(Message.Control(MessageType.Error, session,
                                JsonData.Object(("code", terminal.Code), ("message", failure.Message[..Math.Min(failure.Message.Length, 2048)]), ("fatal", true))),
                                deadline.Token);
                            if (telemetry?.ReceiverNegotiated == true)
                                await reader!.WaitAsync(TimeSpan.FromMilliseconds(7500));
                        }
                        else
                        {
                            Interlocked.Exchange(ref localStopping, 1);
                            await Send(Message.Control(MessageType.Stop, session,
                                JsonData.Object(("reason", associationFailure is null ? "user" : "Media association failed"))), deadline.Token);
                            await Task.WhenAny(ended.Task, reader!).WaitAsync(deadline.Token);
                            if (Volatile.Read(ref remoteStopping) != 0)
                            {
                                await Send(Message.Control(MessageType.SessionEnd, session, JsonData.Object(("reason", remoteReason))), deadline.Token);
                                ended.TrySetResult();
                            }
                        }
                    }
                    catch (Exception error) when (error is IOException or OperationCanceledException or SocketException or TimeoutException)
                    {
                        terminal.Record(new IOException($"Stop acknowledgement failed: {error.Message}", error));
                    }
                }
                // Local Stop must be admitted/acknowledged before a partial media packet can be abandoned.
                mediaWrites.Cancel();
                await RetireMedia(videoWrite);
                await RetireMedia(audioWrite);
                videoClient.Close();
                audioClient.Close();
                lifetime.Cancel();
                client.Dispose();
                if (reader != null) await reader;
                if (heartbeat != null) await heartbeat;
                if (audioPump != null) await audioPump;
                if (controlPump != null) await controlPump;
                if (videoMonitor != null) await videoMonitor;
                if (audioMonitor != null) await audioMonitor;
                telemetry?.ReceiverControlLost();
                if (!recoveryDelegated || recoveryRetired) ownerRetired();
            }
            catch
            {
                intakeObservation?.RecordFailure();
                throw;
            }
            finally
            {
                networkRegistration.Dispose();
                networkBinding?.Dispose();
                if (!recoveryDelegated && intakeObservation is not null)
                {
                    try { lifetime.Cancel(); }
                    finally
                    {
                        try { client.Dispose(); }
                        finally { await intakeObservation.SealAfterReaderAsync(); }
                    }
                }
            }
        }
        // Only an explicit rejection of this ending session can race a normal receiver Stop.
        var terminalError = terminal.Error;
        if (terminalError is ReceiverRejectionException { Code: "SESSION_ENDED" } rejection && rejection.Session == session &&
            ReferenceEquals(terminalError, associationFailure) && Volatile.Read(ref remoteStopping) != 0 &&
            ended.Task.IsCompletedSuccessfully)
            terminalError = null;
        if (!recoveryDelegated) telemetry?.RecordOutcome(terminalError, terminalError is TimeoutException ? "TIMEOUT" : terminal.Code);
        if (terminalError is UncappedFpsUnavailableException) ExceptionDispatchInfo.Capture(terminalError).Throw();
        if (terminalError != null) throw new IOException(terminalError.Message, terminalError);
    }

    private static void ValidateHello(JsonElement json, int version, bool windowsAudioLed = false)
    {
        if (StrictJson.String(json, "role", 80) != "receiver" || StrictJson.String(json, "name", 80).Length == 0 ||
            !json.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array ||
            versions.GetArrayLength() != 1 ||
            versions[0].ValueKind != JsonValueKind.Number ||
            !versions[0].TryGetInt32(out var selected) || selected != version)
            throw new ProtocolException("Invalid receiver HELLO.");
        if (!windowsAudioLed)
        {
            try { StreamRecovery.RequireAudioCommitRevision(json); }
            catch (FormatException error) { throw new ProtocolException(error.Message); }
        }
    }

    private static long TelemetryNowNs() =>
        checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency));

    private static void ThrowRejected(Message message)
    {
        var json = message.Json();
        throw new ReceiverRejectionException(StrictJson.String(json, "code", 80),
            StrictJson.String(json, "message", 2048), message.Session);
    }
}
