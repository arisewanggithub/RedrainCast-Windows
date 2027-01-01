using RedrainCast.Receive.Core;
using RedrainCast.Protocol;
using System.Diagnostics;

namespace RedrainCast.Receive.Media;

public sealed class AudioPlayback : IAsyncDisposable, IReceiverTelemetryPlayback, IReceiverTelemetryCausalPlayback
{
    private const int SessionStopRequested = 1;
    private const int OutputWriteInFlight = 2;
    private IReceiverMediaTelemetrySink? telemetry;
    private ReceiverTelemetryCheckpoint? inFlightOutputCall;
    private long inFlightOutputCallAtNs;
    private int inFlightOutputCallPublished;
    private int outputState;
    private uint installedGeneration;
    internal uint TelemetryGeneration => Volatile.Read(ref installedGeneration);
    private long inputAtNs = -1, inputPtsUs = -1, arrivals, maxArrivalGapNs = -1, maxPtsStepUs = -1;
    private long outputOperationId, zeroWrites, partialWrites, firstZeroNs = -1, firstPartialNs = -1;
    private long lastOutputCompleteNs = -1, lastOutputDurationNs = -1, maxOutputDurationNs = -1;
    private long audioObservedNs = -1;
    private bool audioMappingAttached;
    private ReceiverTelemetryCheckpoint Mapping(uint generation, ReceiverTelemetryMappingReason reason, long at,
        long oldPts = -1, long oldAt = -1, long pts = -1) =>
        ReceiverTelemetryCheckpoint.Mapping(generation, at, reason, -1, -1, -1, -1, -1, -1, -1, -1,
            -1, -1, pts, pts < 0 ? -1 : at, -1, 0, oldPts, oldAt, long.MinValue, long.MinValue, 0);
    public void AttachTelemetry(IReceiverMediaTelemetrySink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Volatile.Write(ref telemetry, sink);
    }
    private static long NowNs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);
    private void Observe(ReceiverTelemetryCheckpoint? checkpoint)
    {
        if (checkpoint is not null) Volatile.Read(ref telemetry)?.Checkpoint(checkpoint);
    }
    private ReceiverTelemetryCheckpoint OutputCheckpoint(uint generation, ReceiverTelemetryOutputBoundary boundary,
        long operation, long begin, long written, long presented, long observedNs, long atNs) =>
        ReceiverTelemetryCheckpoint.Output(generation, atNs, boundary, operation, 2, begin,
            lastOutputCompleteNs, lastOutputDurationNs, maxOutputDurationNs, zeroWrites, partialWrites,
            firstZeroNs, firstPartialNs, observedNs, written, -1, presented, -1, -1, -1, -1,
            lastOutputCompleteNs < 0 ? -1 : 2);
    internal Action<string>? ThreadDiagnostic { get; set; }
    private readonly string codec;
    private readonly PlaybackClock clock;
    private readonly bool estimatedAudioLed;
    private readonly bool windowsEstimatedAudioLed;
    private readonly ReceiverClockTestDiagnostics? clockTestDiagnostics;
    private readonly Func<long> presentationNowUs;
    internal AudioVideoAdmission PresentationAdmission { get; } = new();
    private AudioClockEpoch? audioClockEpoch;
    private int sourceTimingUsable;
    private int audioLost;
    private int terminalAudioLost;
    private int timingConfigured;
    public bool TimingUnavailable => Volatile.Read(ref timingConfigured) != 0 && !SourceTimingUsable;
    public PlayedAudioClock? PlayedSourceClock => PlayedSourceVideoClock?.Raw;
    internal AudioLedVideoClock? PlayedSourceVideoClock => SourceTimingUsable ? PresentationAdmission.VideoClock : null;
    public bool SourceTimingUsable => Volatile.Read(ref sourceTimingUsable) != 0 &&
        Volatile.Read(ref terminalAudioLost) == 0;
    public bool AudioLost => Volatile.Read(ref audioLost) != 0 || Volatile.Read(ref terminalAudioLost) != 0;
    public void MarkAudioLost()
    {
        Volatile.Write(ref terminalAudioLost, 1);
        FencePresentationClock();
    }
    public void FencePresentationClock()
    {
        PresentationAdmission.FenceAudio();
        clockTestDiagnostics?.ObserveAudio(AudioClockTestReason.RetiredEpoch, NativeAudioMappingRegion.NotObserved,
            null, null, 0, null, 0, false);
    }
    private bool recoveryCatchup;
    private long catchupPresentedStart;
    private int encodedQueueDepth;
    private volatile bool suspended;
    private bool recoveringEpoch;
    // Native decode/regulation belongs to the producer; the refill worker never takes this gate.
    private readonly object gate = new();
    // Generation publication, device writes/start and clock reads must retire atomically.
    private readonly object startGate = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private bool disposed;
    private WasapiOutput? output;
    private AudioDecoder? decoder;
    private AudioRegulator? regulator;
    private AudioPresentation? presentation;
    private sealed record SourceObservation(long ContentFrames, long? PtsUs, long? PresentedSourcePtsUs);
    private SourceObservation? cachedPosition;
    private AudioStatistics? cachedStatistics;
    public (long ContentFrames, long? PtsUs) CachedPosition =>
        Volatile.Read(ref cachedPosition) is { } position ? (position.ContentFrames, position.PtsUs) : (0, null);
    private CancellationTokenSource? outputCancellation;
    private AutoResetEvent? dataReady;
    private Task? outputTask;
    private sealed class OutputWorkerState
    {
        public Exception? CleanupFailure;
    }
    private OutputWorkerState? outputWorkerState;
    private Exception? recoveryCleanupFailure;
    private bool configuring;
    private int observationUsers;
    private TaskCompletionSource? observationsIdle;
    private long? firstInputAt;
    private long lastPts, receivedFrames;
    private long maximumGateWaitUs, maximumDecodePushUs, lastPacketAt, maximumPacketGapMs;
    private long maximumOutputLoopGapMs, maximumOutputWriteUs;
    private int requestedQ5ExtraRate;
    internal Func<long> Q5NowMs { get; set; } = () => Environment.TickCount64;
    private long recoveryCutoff = -1, firstRecoverySourcePts = -1;
    private TaskCompletionSource firstSourceSubmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public long? FirstRecoverySourcePtsUs => Interlocked.Read(ref firstRecoverySourcePts) is var pts && pts >= 0 ? pts : null;
    public long? PresentedRecoverySourcePtsUs => Volatile.Read(ref cachedPosition)?.PresentedSourcePtsUs;
    private bool IsSessionStopped => (Volatile.Read(ref outputState) & SessionStopRequested) != 0;

    private bool TryBeginOutputWrite()
    {
        while (true)
        {
            var state = Volatile.Read(ref outputState);
            if ((state & SessionStopRequested) != 0) return false;
            if ((state & OutputWriteInFlight) != 0)
                throw new InvalidOperationException("An audio output write is already admitted.");
            if (Interlocked.CompareExchange(ref outputState, state | OutputWriteInFlight, state) == state)
                return true;
        }
    }

    private void EndOutputWrite() => Interlocked.And(ref outputState, ~OutputWriteInFlight);

    private void PublishOutputCall(ReceiverTelemetryCheckpoint checkpoint)
    {
        if (Interlocked.Exchange(ref inFlightOutputCallPublished, 1) == 0) Observe(checkpoint);
    }

    public void FreezeCausal(uint generation, uint triggerTrack, long atNs)
    {
        if ((Volatile.Read(ref outputState) & OutputWriteInFlight) != 0 &&
            Volatile.Read(ref inFlightOutputCall) is { } call &&
            Volatile.Read(ref inFlightOutputCallAtNs) <= atNs)
            PublishOutputCall(call);
        Volatile.Read(ref telemetry)?.FreezeCausal(generation, triggerTrack, atNs);
    }

    public void SetRecoveryCutoff(long pts)
    {
        lock (startGate)
        {
            Interlocked.Exchange(ref recoveryCutoff, pts);
            if (firstRecoverySourcePts < 0)
            {
                recoveryCatchup = true;
                regulator?.Buffer.PreserveStartupSource(true);
            }
        }
    }
    public void SetEncodedQueueDepth(int packets) => Volatile.Write(ref encodedQueueDepth, packets);
    public void SetRecoveryBootstrap(bool initial)
    {
        lock (gate)
        {
            if (suspended || IsSessionStopped || decoder is null)
                throw new InvalidOperationException("Audio decoder is not available for recovery bootstrap.");
            decoder.SetRecoveryBootstrap(initial);
        }
    }
    public void SuspendForRecovery()
    {
        FencePresentationClock();
        ReceiverTelemetryCheckpoint? mapping = null;
        lock (startGate)
        {
            suspended = true;
            Volatile.Write(ref requestedQ5ExtraRate, 0);
            Volatile.Write(ref cachedStatistics, null);
            clock.BeginAudioRecovery();
            if (telemetry is not null)
                mapping = Mapping(installedGeneration, ReceiverTelemetryMappingReason.RecoveryBegin, NowNs(),
                    CachedPosition.PtsUs ?? -1, audioObservedNs);
        }
        Observe(mapping);
    }
    public void StopSession()
    {
        PresentationAdmission.Stop();
        Interlocked.Or(ref outputState, SessionStopRequested);
        Volatile.Write(ref requestedQ5ExtraRate, 0);
        Volatile.Write(ref cachedStatistics, null);
        Volatile.Read(ref audioClockEpoch)?.Retire();
    }

    public async ValueTask RetireRecoveryAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (gate)
            lock (startGate)
            {
                configuring = suspended = true;
                audioClockEpoch?.Retire();
                Volatile.Write(ref cachedStatistics, null);
            }
            await RetireAsync(false, CancellationToken.None, recovery: true);
        }
        finally { lifecycle.Release(); }
    }

    public (long ContentFrames, long? PtsUs) Position
    {
        get
        {
            lock (startGate)
                return configuring || output is null || presentation is null ? (0, null) : presentation.Current(output.PlayedFrames());
        }
    }
    public long PlayedFrames => Position.ContentFrames;
    public AudioStatistics? Statistics => Volatile.Read(ref cachedStatistics);
    public int TargetFrames { get { lock (startGate) return regulator?.Buffer.Target ?? AudioBuffer.TargetFrames; } }
    public (long Silence, long Dropped) Recovery
    {
        get { lock (startGate) { var snapshot = regulator?.Buffer.Snapshot; return (snapshot?.Silence ?? 0, snapshot?.Dropped ?? 0); } }
    }
    public string Diagnostics
    {
        get
        {
            long pts, frames, packetAt, packetGap, gateWait, decodePush;
            AudioRegulator? observedRegulator;
            WasapiOutput? observedOutput;
            lock (gate)
            {
                pts = lastPts;
                frames = receivedFrames;
                packetAt = lastPacketAt;
                packetGap = maximumPacketGapMs;
                gateWait = maximumGateWaitUs;
                decodePush = maximumDecodePushUs;
                lock (startGate)
                {
                    observedRegulator = regulator;
                    observedOutput = output;
                    if (observedRegulator is not null || observedOutput is not null) BeginObservation();
                }
            }
            try
            {
                return $"audio lastPts={pts}, decodedFrames={frames}, " +
                    $"packetIdleMs={(packetAt > 0 ? Environment.TickCount64 - packetAt : -1)}, packetGapMaxMs={packetGap}, " +
                    $"gateWaitMaxUs={gateWait}, decodePushMaxUs={decodePush}, " +
                    $"outputLoopGapMaxMs={Interlocked.Read(ref maximumOutputLoopGapMs)}, outputWriteMaxUs={Interlocked.Read(ref maximumOutputWriteUs)}; " +
                    $"{observedRegulator?.Diagnostics}; {observedOutput?.Diagnostics}";
            }
            finally
            {
                if (observedRegulator is not null || observedOutput is not null) EndObservation();
            }
        }
    }

    private void BeginObservation()
    {
        if (observationUsers++ == 0)
            observationsIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void EndObservation()
    {
        lock (startGate)
        {
            if (--observationUsers == 0)
            {
                observationsIdle!.TrySetResult();
                observationsIdle = null;
            }
        }
    }

    public AudioPlayback(string codec, PlaybackClock? clock = null, bool estimatedAudioLed = false,
        ReceiverClockTestDiagnostics? clockTestDiagnostics = null, bool windowsEstimatedAudioLed = false)
        : this(codec, static () => (long)Stopwatch.GetElapsedTime(0).TotalMicroseconds, clock,
            estimatedAudioLed, clockTestDiagnostics, windowsEstimatedAudioLed) { }

    internal AudioPlayback(string codec, Func<long> presentationNowUs, PlaybackClock? clock = null, bool estimatedAudioLed = false,
        ReceiverClockTestDiagnostics? clockTestDiagnostics = null, bool windowsEstimatedAudioLed = false)
    {
        this.codec = codec;
        this.presentationNowUs = presentationNowUs;
        this.windowsEstimatedAudioLed = windowsEstimatedAudioLed;
        this.clock = clock ?? new PlaybackClock(audioExpected: true);
        this.estimatedAudioLed = estimatedAudioLed;
        this.clockTestDiagnostics = clockTestDiagnostics;
        AudioDecoder.ValidateCodec(codec);
        using (WasapiOutput.AudioThread()) { }
        output = new WasapiOutput { ClockTestEnabled = clockTestDiagnostics is not null };
    }

    public async ValueTask ConfigureAsync(Packet packet, CancellationToken token, bool midstream = false)
    {
        await lifecycle.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (recoveryCleanupFailure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            await ConfigureCoreAsync(packet, token, midstream);
        }
        finally { lifecycle.Release(); }
    }

    private async ValueTask ConfigureCoreAsync(Packet packet, CancellationToken token, bool midstream)
    {
        var format = AudioFormat.Parse(packet.Object(), codec, estimatedAudioLed, windowsEstimatedAudioLed);
        long audioAdmissionRevision;
        lock (gate)
        lock (startGate)
        {
            configuring = true;
            audioClockEpoch?.Retire();
            audioAdmissionRevision = PresentationAdmission.AudioRevision;
            Volatile.Write(ref cachedStatistics, null);
        }
        try
        {
            if (decoder is not null) await RetireAsync(!midstream, token);
            AudioDecoder? nextDecoder = null;
            AudioRegulator? nextRegulator = null;
            WasapiOutput? nextOutput = null;
            CancellationTokenSource? nextStop = null;
            AutoResetEvent? nextSignal = null;
            var constructionFailures = new List<Exception>();
            try
            {
                nextDecoder = new AudioDecoder(format);
                if (midstream && format.Codec != "raw") nextDecoder.SetRecoveryBootstrap(false);
                nextRegulator = new AudioRegulator(mapWaveformSupport: estimatedAudioLed);
                nextRegulator.Buffer.PreserveStartupSource(midstream);
                nextOutput = output ?? new WasapiOutput();
                nextOutput.ClockTestEnabled = clockTestDiagnostics is not null;
                token.ThrowIfCancellationRequested();
                var stop = new CancellationTokenSource();
                var signal = new AutoResetEvent(false);
                nextStop = stop;
                nextSignal = signal;
                var position = new AudioPresentation(nativeTiming: estimatedAudioLed);
                AudioClockEpoch epoch;
                var ownedOutput = nextOutput;
                var ownedRegulator = nextRegulator;
                lock (gate)
                lock (startGate)
                {
                    token.ThrowIfCancellationRequested();
                    if (IsSessionStopped) throw new OperationCanceledException("Audio session has stopped.", token);
                    epoch = PresentationAdmission.BeginAudioEpoch(audioAdmissionRevision);
                    if (!epoch.Active) throw new OperationCanceledException("Audio configuration was retired.", token);
                    decoder = nextDecoder;
                    installedGeneration = packet.Generation;
                    inputAtNs = inputPtsUs = maxArrivalGapNs = maxPtsStepUs = -1; arrivals = 0;
                    zeroWrites = partialWrites = 0; firstZeroNs = firstPartialNs = -1;
                    lastOutputCompleteNs = lastOutputDurationNs = maxOutputDurationNs = -1;
                    audioObservedNs = -1; audioMappingAttached = false;
                    regulator = nextRegulator;
                    output = nextOutput;
                    presentation = position;
                    audioClockEpoch = epoch;
                    Volatile.Write(ref sourceTimingUsable, nextDecoder.SourceTimingUsable ? 1 : 0);
                    Volatile.Write(ref timingConfigured, 1);
                    Volatile.Write(ref audioLost, 0);
                    Volatile.Write(ref cachedPosition, null);
                    outputCancellation = stop;
                    dataReady = signal;
                    firstInputAt = null;
                    suspended = false;
                    recoveryCutoff = -1; firstRecoverySourcePts = -1;
                    recoveryCatchup = midstream; catchupPresentedStart = 0;
                    recoveringEpoch = midstream;
                    firstSourceSubmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var submitted = firstSourceSubmitted;
                    var workerState = outputWorkerState = new();
                    outputTask = Task.Factory.StartNew(() => RunOutput(ownedOutput, ownedRegulator.Buffer, position, signal, submitted,
                        packet.Session, packet.Generation, stop.Token, workerState, epoch),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                nextDecoder = null;
                nextRegulator = null;
                nextOutput = null;
                nextStop = null;
                nextSignal = null;
            }
            catch (Exception error) { constructionFailures.Add(error); }
            finally
            {
                void RetireUninstalled(Action retire, ReceiverTelemetryRetirementResource resource)
                {
                    try { retire(); }
                    catch (Exception error)
                    {
                        constructionFailures.Add(error);
                        telemetry?.ResourceRetirementFailed(2, packet.Generation, NowNs(), resource);
                    }
                }
                RetireUninstalled(() => nextDecoder?.Dispose(), ReceiverTelemetryRetirementResource.Decoder);
                RetireUninstalled(() => nextRegulator?.Dispose(), ReceiverTelemetryRetirementResource.Player);
                RetireUninstalled(() => { if (nextOutput is not null && nextOutput != output) nextOutput.Dispose(); },
                    ReceiverTelemetryRetirementResource.Output);
                RetireUninstalled(() => nextStop?.Dispose(), ReceiverTelemetryRetirementResource.Player);
                RetireUninstalled(() => nextSignal?.Dispose(), ReceiverTelemetryRetirementResource.Player);
            }
            if (constructionFailures.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(constructionFailures[0]).Throw();
            if (constructionFailures.Count > 1) throw new AggregateException("Audio construction and cleanup failed.", constructionFailures);
            if (telemetry is not null) Observe(ReceiverTelemetryCheckpoint.Build(packet.Generation, NowNs(), -1));
        }
        finally { lock (startGate) configuring = false; }
    }

    public async ValueTask PresentAsync(Packet packet, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (suspended || IsSessionStopped) return;
        while (true)
        {
            bool wait;
            lock (startGate)
            {
                CheckWorker();
                if (configuring || suspended || IsSessionStopped) return;
                wait = recoveryCatchup && regulator is { } current &&
                    current.Buffer.Frames >= current.Buffer.Target;
            }
            if (!wait) break;
            await Task.Delay(2, token);
        }
        MediaTiming.Record(MediaStage.DecodePushBegin, packet.Session, packet.Track, packet.Generation, packet.PtsUs);
        var waiting = Stopwatch.GetTimestamp();
        ReceiverTelemetryCheckpoint? input = null, trim = null;
        try
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (configuring || suspended || IsSessionStopped) return;
                var entered = Stopwatch.GetTimestamp();
                maximumGateWaitUs = Math.Max(maximumGateWaitUs, (long)Stopwatch.GetElapsedTime(waiting, entered).TotalMicroseconds);
                var now = Environment.TickCount64;
                if (lastPacketAt > 0) maximumPacketGapMs = Math.Max(maximumPacketGapMs, now - lastPacketAt);
                lastPacketAt = now;
                if (telemetry is not null)
                {
                    var at = NowNs();
                    var delta = inputAtNs < 0 ? -1 : at - inputAtNs;
                    var ptsDelta = inputPtsUs < 0 ? -1 : packet.PtsUs - inputPtsUs;
                    maxArrivalGapNs = Math.Max(maxArrivalGapNs, delta);
                    maxPtsStepUs = Math.Max(maxPtsStepUs, ptsDelta);
                    inputAtNs = at; inputPtsUs = packet.PtsUs;
                    input = ReceiverTelemetryCheckpoint.Input(packet.Generation, at, at, packet.PtsUs, delta, ptsDelta,
                        -1, -1, -1, maxPtsStepUs, maxArrivalGapNs, -1, ++arrivals, -1, -1, -1, -1);
                }
                try
                {
                    CheckWorker();
                    var currentDecoder = decoder ?? throw new InvalidOperationException("Audio is not configured.");
                    var currentRegulator = regulator ?? throw new InvalidOperationException("Audio regulation is not initialized.");
                    var decoded = currentDecoder.Decode(packet);
                    if (estimatedAudioLed && !currentDecoder.SourceTimingUsable)
                    {
                        lock (startGate)
                        {
                            audioClockEpoch?.Retire();
                            Volatile.Write(ref sourceTimingUsable, 0);
                            currentRegulator.Buffer.SetCatchUp(0, null);
                            Volatile.Write(ref requestedQ5ExtraRate, 0);
                            if (Volatile.Read(ref cachedStatistics) is { } statistics)
                                Interlocked.CompareExchange(ref cachedStatistics,
                                    statistics with { RequestedQ5ExtraRate = 0 }, statistics);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    if (suspended || IsSessionStopped) return;
                    if (Interlocked.Read(ref recoveryCutoff) is var cutoff && cutoff >= 0)
                    {
                        var rawPts = decoded.PtsUs;
                        var rawFrames = decoded.Data.Length / 4;
                        var skip = RecoveryAudio.Skip(decoded.PtsUs, cutoff, decoded.Data.Length / 4);
                        decoded = new(decoded.Data.AsSpan(skip * 4).ToArray(),
                            checked(decoded.PtsUs + skip * 1_000_000L / AudioFormat.Rate));
                        if (telemetry is not null && skip > 0)
                            trim = ReceiverTelemetryCheckpoint.Trim(packet.Generation, NowNs(), 1, rawPts, decoded.PtsUs,
                                cutoff, CachedPosition.PtsUs ?? -1, rawFrames, decoded.Data.Length / 4);
                    }
                    lastPts = packet.PtsUs;
                    receivedFrames += decoded.Data.Length / 4;
                    if (decoded.Data.Length == 0) return;
                    firstInputAt ??= Environment.TickCount64;
                    currentRegulator.Push(decoded);
                    dataReady!.Set();
                }
                catch (ProtocolException) { throw; }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    throw new ProtocolException($"Audio playback failed: {error.Message}", "AUDIO_FAILED");
                }
                finally
                {
                    if (MediaTiming.Enabled)
                        MediaTiming.Record(MediaStage.DecodePushEnd, packet.Session, packet.Track, packet.Generation,
                            packet.PtsUs, a: regulator?.Buffer.Frames ?? -1, b: regulator?.Buffer.Target ?? -1);
                    maximumDecodePushUs = Math.Max(maximumDecodePushUs, (long)Stopwatch.GetElapsedTime(entered).TotalMicroseconds);
                }
            }
        }
        finally { Observe(input); Observe(trim); }
    }

    private void RunOutput(WasapiOutput output, AudioBuffer buffer, AudioPresentation position,
        AutoResetEvent dataReady, TaskCompletionSource submitted, long session, uint generation, CancellationToken token,
        OutputWorkerState workerState, AudioClockEpoch epoch)
    {
        Exception? workerFailure = null;
        IDisposable? scheduling = null;
        try
        {
            scheduling = ThreadDiagnostic is { } diagnostic
                ? new MediaLaneScheduling("audio_output", "Audio", WasapiOutput.AudioThread, diagnostic)
                : WasapiOutput.AudioThread();
            var previousLoop = Environment.TickCount64;
            long traceSourcePts = -1, traceContentFrames = 0;
            long nativeContentFrames = 0;
            long? previousNativeFrames = null;
            var q5 = new AudioQ5CatchUp();
            long silenceEnd = 0;
            long? q5SourceEnd = null;
            bool Q5TimingAvailable(long nowUs) => !estimatedAudioLed || SourceTimingUsable &&
                    PresentationAdmission.VideoClock is { Native: not null } audioClock &&
                    ReferenceEquals(audioClock.Raw.Epoch, epoch) && audioClock.Position(nowUs) is not null;
            while (true)
            {
                var loopAt = Environment.TickCount64;
                var loopGapMs = loopAt - previousLoop;
                Interlocked.Exchange(ref maximumOutputLoopGapMs,
                    Math.Max(Interlocked.Read(ref maximumOutputLoopGapMs), loopGapMs));
                previousLoop = loopAt;
                token.ThrowIfCancellationRequested();
                if (suspended || IsSessionStopped) return;
                MediaTiming.Record(MediaStage.OutputWake, session, 2, generation,
                    traceSourcePts, a: traceContentFrames, b: traceContentFrames);
                var devicePlayed = output.PlayedFrames();
                var nativeSnapshot = output.NativeSnapshot;
                var native = nativeSnapshot.Clock;
                var deviceBracket = estimatedAudioLed &&
                    native is not null && PresentationAdmission.VideoClock?.Native is { } previousNative
                    ? position.CaptureDeviceBracket(previousNative, native) : null;
                var region = NativeAudioMappingRegion.NotObserved;
                long? nativeMappedPts = null;
                ConfirmedAudioRegion? continuity = null;
                var nativePlayed = estimatedAudioLed && native is not null
                    ? position.NativeCurrent(native.Frames, out region, out nativeMappedPts, out continuity) : default;
                if (estimatedAudioLed && native is null)
                    position.NativeCurrent(Math.Max(0, devicePlayed - AudioFormat.Rate / 10));
                var deviceObservedAt = Environment.TickCount64;
                var played = position.Current(devicePlayed, out var recoverySource);
                var playedObservedNs = NowNs();
                ReceiverTelemetryCheckpoint? mapping = null;
                var publication = AudioClockTestReason.NotCurrentOutput;
                var contentAdvance = native is null ? 0 : nativePlayed.ContentFrames - nativeContentFrames;
                lock (startGate)
                {
                    if (!token.IsCancellationRequested && !suspended && !IsSessionStopped &&
                        ReferenceEquals(this.output, output))
                    {
                        var old = CachedPosition.PtsUs ?? -1;
                        Volatile.Write(ref cachedPosition, new(played.ContentFrames, played.PtsUs,
                            played.ContentFrames > 0 ? FirstRecoverySourcePtsUs : null));
                        if (estimatedAudioLed && SourceTimingUsable)
                            publication = PresentationAdmission.ObserveNative(epoch, native, region, nativeMappedPts,
                                continuity, contentAdvance, presentationNowUs(),
                                deviceFrameTiming: true, bracket: deviceBracket);
                        else if (clockTestDiagnostics is not null)
                            publication = !epoch.Active ? AudioClockTestReason.RetiredEpoch :
                                AudioClockTestReason.TimingUnavailable;
                        nativeContentFrames = Math.Max(nativeContentFrames, nativePlayed.ContentFrames);
                        if (played.PtsUs is { } presentedPts)
                        {
                            clock.ObserveAudio(presentedPts, recoverySource);
                            var at = NowNs();
                            if (telemetry is not null)
                                mapping = Mapping(generation, audioMappingAttached ? ReceiverTelemetryMappingReason.Packet :
                                    ReceiverTelemetryMappingReason.AudioAttach, at, old, audioObservedNs, presentedPts);
                            audioMappingAttached = true;
                            audioObservedNs = at;
                        }
                    }
                    if (recoveryCatchup && Volatile.Read(ref encodedQueueDepth) == 0 &&
                        played.ContentFrames - catchupPresentedStart >= buffer.Target &&
                        buffer.Frames < buffer.Target)
                    {
                        recoveryCatchup = false;
                        buffer.PreserveStartupSource(false);
                    }
                }
                if (clockTestDiagnostics is not null)
                {
                    var nowUs = (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
                    clockTestDiagnostics.ObserveAudio(publication, region, nativeSnapshot, PlayedSourceClock, nowUs,
                        native is not null && previousNativeFrames is { } before ? native.Frames - before : null,
                        contentAdvance, epoch.Active, loopGapMs);
                    previousNativeFrames = native?.Frames;
                }
                Observe(mapping);
                traceSourcePts = played.PtsUs ?? -1;
                traceContentFrames = played.ContentFrames;
                MediaTiming.Record(MediaStage.OutputPosition, session, 2, generation, played.PtsUs ?? -1,
                    a: played.ContentFrames);
                if (!output.Started && buffer.Frames < buffer.Target && !buffer.Draining)
                {
                    if (WaitHandle.WaitAny([dataReady, token.WaitHandle], 250) == 1) token.ThrowIfCancellationRequested();
                    continue;
                }
                if (!output.Started && recoveryCutoff >= 0)
                {
                    var cutoff = Math.Max(Interlocked.Read(ref recoveryCutoff), clock.AudioRecoveryPositionUs ?? 0);
                    buffer.DiscardBefore(cutoff);
                    if (buffer.Frames < buffer.Target && !buffer.Draining)
                    {
                        if (WaitHandle.WaitAny([dataReady, token.WaitHandle], 250) == 1) token.ThrowIfCancellationRequested();
                        continue;
                    }
                }
                var padding = output.BufferedFrames;
                if (buffer.Draining && buffer.Frames == 0 && padding == 0) return;
                var available = checked((int)(output.Capacity - padding));
                var q5At = Q5NowMs();
                var nativeAgeUs = native is null ? -1 : presentationNowUs() - native.ObservedAtUs;
                var nativeAt = native is null ? -1 : nativeAgeUs < 0 ? q5At + 1 :
                    q5At - (nativeAgeUs + 999) / 1000;
                if (!Q5TimingAvailable(presentationNowUs()) || recoveryCatchup || !output.Started || buffer.Draining ||
                    q5SourceEnd is { } sourceEnd && buffer.HeadPtsUs is { } sourceStart &&
                        Math.Abs(sourceStart - sourceEnd) > 1 ||
                    (q5.ExtraRate > 0 || q5.SlowdownCap is not null) &&
                    !q5.CanApply(q5At, buffer.LastInputAt, native?.Frames, nativeAt,
                        output.Written, silenceEnd, (int)output.Capacity))
                {
                    q5.Reset();
                    buffer.SetCatchUp(0, null);
                    Volatile.Write(ref requestedQ5ExtraRate, 0);
                }
                if (available > 0)
                {
                    if (MediaTiming.Enabled)
                    {
                        var before = buffer.Snapshot;
                        MediaTiming.Record(MediaStage.OutputPullBegin, session, 2, generation,
                            a: available, b: before.Frames, c: padding, d: before.Target);
                    }
                    var block = buffer.Pull(available);
                    var q5SourceContinuous = block.Frames == available &&
                        block.Spans.Sum(span => span.Frames) == block.Frames &&
                        block.Spans.All(span => span.SourceRegion == buffer.SourceRegion) &&
                        (q5SourceEnd is null || block.Spans.Length > 0 &&
                            Math.Abs(block.Spans[0].FirstPtsUs - q5SourceEnd.Value) <= 1) &&
                        block.Spans.Zip(block.Spans.Skip(1)).All(pair =>
                            Math.Abs(pair.First.EndPtsUs - pair.Second.FirstPtsUs) <= 1);
                    if (MediaTiming.Enabled)
                    {
                        var content = 0;
                        var outputStart = output.Written;
                        foreach (var span in block.Spans)
                        {
                            content += span.Frames;
                            MediaTiming.Record(MediaStage.OutputSpan, session, 2, generation, span.FirstPtsUs,
                                span.EndPtsUs, outputStart + span.Offset, span.Frames);
                        }
                        MediaTiming.Record(MediaStage.OutputPullEnd, session, 2, generation,
                            block.Spans.Length > 0 ? block.Spans[0].FirstPtsUs : -1,
                            block.Spans.Length > 0 ? block.Spans[^1].EndPtsUs : -1,
                            block.Frames, content, block.Frames - content, outputStart);
                    }
                    if (block.Frames > 0)
                    {
                        var operation = ++outputOperationId;
                        var beginNs = NowNs();
                        var stepBeginNs = beginNs;
                        var writtenFrames = output.Written;
                        var boundary = ReceiverTelemetryOutputBoundary.CallEnd;
                        ReceiverTelemetryCheckpoint? callBegin = null, started = null;
                        var callStarted = false;
                        var writeAdmitted = false;
                        long? writeEndedNs = null;
                        if (telemetry is not null)
                            Observe(ReceiverTelemetryCheckpoint.Worker(generation, beginNs, -1, beginNs,
                                beginNs, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
                        try
                        {
                        lock (startGate)
                        {
                            if (suspended || IsSessionStopped || token.IsCancellationRequested) return;
                            var start = output.Written;
                            var writeStarted = Stopwatch.GetTimestamp();
                            beginNs = NowNs();
                            boundary = ReceiverTelemetryOutputBoundary.CallFailed;
                            if (telemetry is not null)
                            {
                                callBegin = OutputCheckpoint(generation, ReceiverTelemetryOutputBoundary.CallBegin,
                                    operation, beginNs, writtenFrames, played.ContentFrames, playedObservedNs, beginNs);
                                Volatile.Write(ref inFlightOutputCallPublished, 0);
                                Volatile.Write(ref inFlightOutputCallAtNs, beginNs);
                                Volatile.Write(ref inFlightOutputCall, callBegin);
                            }
                            writeAdmitted = TryBeginOutputWrite();
                            if (!writeAdmitted)
                            {
                                Volatile.Write(ref inFlightOutputCall, null);
                                return;
                            }
                            callStarted = true;
                            MediaTiming.Record(MediaStage.OutputWriteBegin, session, 2, generation,
                                a: start, b: block.Frames);
                            var written = output.Write(block.Data, 0, block.Frames);
                            writeEndedNs = NowNs();
                            writtenFrames = output.Written;
                            if (written == 0) { zeroWrites++; if (firstZeroNs < 0) firstZeroNs = NowNs(); }
                            else if (written < block.Frames) { partialWrites++; if (firstPartialNs < 0) firstPartialNs = NowNs(); }
                            MediaTiming.Record(MediaStage.OutputWriteEnd, session, 2, generation,
                                a: start, b: written);
                            Interlocked.Exchange(ref maximumOutputWriteUs, Math.Max(Interlocked.Read(ref maximumOutputWriteUs),
                                (long)Stopwatch.GetElapsedTime(writeStarted).TotalMicroseconds));
                            if (written != block.Frames) throw new IOException("WASAPI did not accept the reserved output block.");
                            boundary = ReceiverTelemetryOutputBoundary.CallEnd;
                            position.Submit(start, block);
                            var contentFrames = block.Spans.Sum(span => span.Frames);
                            if (contentFrames < block.Frames) silenceEnd = start + block.Frames;
                            q5SourceEnd = block.Spans.Length == 0 ? null : block.Spans[^1].EndPtsUs;
                            if (!IsSessionStopped && !suspended && !token.IsCancellationRequested)
                            {
                                if (!output.Started)
                                {
                                    buffer.Start(); output.Start();
                                    if (telemetry is not null)
                                        started = ReceiverTelemetryCheckpoint.Start(generation, NowNs(), operation, -1, -1,
                                            block.Spans.Length == 0 ? -1 : block.Spans[0].FirstPtsUs, played.PtsUs ?? -1,
                                            long.MinValue, -1, -1, -1, -1, -1, recoveryCutoff, recoveryCutoff < 0 ? 0 : 1);
                                }
                                if (!IsSessionStopped && !suspended && !token.IsCancellationRequested &&
                                    Environment.TickCount64 - deviceObservedAt <= 100)
                                    buffer.ObserveOutput(devicePlayed);
                                AudioQ5ReserveObservation? q5Evidence = null;
                                if (Q5TimingAvailable(presentationNowUs()) && !recoveryCatchup &&
                                    !buffer.Draining && q5SourceContinuous &&
                                    ReferenceEquals(this.output, output) && installedGeneration == generation && epoch.Active)
                                {
                                    var reserve = output.ObserveQ5Reserve() with { SilenceEndFrames = silenceEnd };
                                    q5Evidence = reserve;
                                    var decisionAt = Q5NowMs();
                                    var decisionUs = presentationNowUs();
                                    var freshNativeAgeUs = reserve.Native is { } fresh
                                        ? decisionUs - fresh.ObservedAtUs : -1;
                                    var freshNativeAt = freshNativeAgeUs < 0 ? decisionAt + 1 :
                                        decisionAt - (freshNativeAgeUs + 999) / 1000;
                                    if (AudioQ5OutputEvidence.HasFreshSource(reserve, decisionUs))
                                        q5.Observe(decisionAt, buffer.Frames,
                                            !suspended && !IsSessionStopped && !token.IsCancellationRequested && output.Started,
                                            buffer.LastInputAt, reserve.Native?.Frames, freshNativeAt, reserve.WrittenFrames,
                                            silenceEnd, (int)output.Capacity, buffer.Target);
                                    else q5.Reset();
                                }
                                else q5.Reset();
                                if (!buffer.SetCatchUp(q5.ExtraRate, q5.SlowdownCap,
                                    block.Spans.Length > 0 ? block.Spans[0].SourceRegion : null, q5Evidence))
                                    q5.Reset();
                                Volatile.Write(ref requestedQ5ExtraRate, q5.ExtraRate);
                                if (!IsSessionStopped && !suspended && !token.IsCancellationRequested &&
                                    ReferenceEquals(this.output, output) && block.Spans.Length > 0)
                                {
                                    Interlocked.CompareExchange(ref firstRecoverySourcePts, block.Spans[0].FirstPtsUs, -1);
                                    submitted.TrySetResult();
                                }
                            }
                        }
                        }
                        finally
                        {
                            var at = NowNs();
                            var callEndAt = writeEndedNs ?? at;
                            if (callStarted)
                            {
                                lastOutputCompleteNs = callEndAt;
                                lastOutputDurationNs = callEndAt - beginNs;
                                maxOutputDurationNs = Math.Max(maxOutputDurationNs, lastOutputDurationNs);
                            }
                            if (writeAdmitted)
                            {
                                try
                                {
                                    if (callBegin is not null) PublishOutputCall(callBegin);
                                }
                                finally
                                {
                                    Volatile.Write(ref inFlightOutputCall, null);
                                    EndOutputWrite();
                                }
                            }
                            if (telemetry is not null)
                            {
                                if (callStarted)
                                    Observe(OutputCheckpoint(generation, boundary, operation, beginNs,
                                        writtenFrames, played.ContentFrames, playedObservedNs, callEndAt));
                                Observe(started);
                                Observe(ReceiverTelemetryCheckpoint.Worker(generation, at, -1, stepBeginNs,
                                    stepBeginNs, at, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
                            }
                        }
                    }
                }
                PublishStatistics(output, buffer, token);
                MediaTiming.Record(MediaStage.OutputWaitBegin, session, 2, generation);
                var wake = -1;
                try { wake = output.WaitForBuffer(token); }
                finally
                {
                    MediaTiming.Record(MediaStage.OutputWaitEnd, session, 2, generation,
                        traceSourcePts, a: wake, b: traceContentFrames);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            workerFailure = error;
            epoch.Retire();
            Volatile.Write(ref audioLost, 1);
        }
        finally
        {
            Volatile.Write(ref requestedQ5ExtraRate, 0);
            buffer.SetCatchUp(0, null);
            void Cleanup(Action action)
            {
                try { action(); }
                catch (Exception error)
                {
                    workerState.CleanupFailure = workerState.CleanupFailure is { } previous
                        ? new AggregateException("Audio output owner cleanup failed.", previous, error) : error;
                }
            }
            Cleanup(() => scheduling?.Dispose());
            Cleanup(() => { if (suspended || IsSessionStopped) output.StopForRecovery(); });
            if (workerState.CleanupFailure is { } cleanupFailure)
                throw workerFailure is not null
                    ? new AggregateException("Audio output work and native cleanup failed.", workerFailure, cleanupFailure)
                    : cleanupFailure;
        }
        if (workerFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(workerFailure).Throw();
    }

    private void CheckWorker()
    {
        if (outputTask is { IsFaulted: true } failed)
            throw new ProtocolException($"Audio output worker failed: {failed.Exception!.GetBaseException().Message}", "AUDIO_FAILED");
    }

    private void PublishStatistics(WasapiOutput output, AudioBuffer buffer, CancellationToken token)
    {
        var device = output.CachedStatistics;
        var snapshot = buffer.Snapshot;
        lock (startGate)
        {
            if (configuring || suspended || IsSessionStopped || token.IsCancellationRequested ||
                !ReferenceEquals(this.output, output)) return;
            Volatile.Write(ref cachedStatistics, device is { } current
                ? new(snapshot.Frames, snapshot.Target, current.Padding, current.Played, snapshot.Silence, snapshot.Dropped,
                    buffer.Regulation.ExtraRate)
                : null);
        }
    }

    public void CheckHealth()
    {
        WasapiOutput? checkedOutput;
        AudioPresentation? checkedPresentation;
        long? startupAt;
        lock (gate)
        lock (startGate)
        {
            if (configuring) return;
            CheckWorker();
            checkedOutput = output;
            checkedPresentation = presentation;
            startupAt = recoveringEpoch ? null : firstInputAt;
            if (checkedOutput is not null)
                BeginObservation();
        }
        try
        {
            checkedOutput?.CheckHealth();
            if (startupAt is { } start && Environment.TickCount64 - start > 3000 &&
                (checkedOutput is null || checkedPresentation is null ||
                 checkedPresentation.Current(checkedOutput.PlayedFrames()).ContentFrames == 0))
            {
                lock (gate)
                lock (startGate)
                {
                    if (!configuring && ReferenceEquals(output, checkedOutput) && !recoveringEpoch && firstInputAt == startupAt)
                        throw new ProtocolException("Real source audio did not start playing within three seconds.", "AUDIO_FAILED");
                }
            }
        }
        catch (ProtocolException) { throw; }
        catch (Exception error) { throw new ProtocolException($"Audio output failed: {error.Message}", "AUDIO_FAILED"); }
        finally
        {
            if (checkedOutput is not null) EndObservation();
        }
    }

    private async Task RetireAsync(bool drain, CancellationToken token, bool recovery = false)
    {
        if (recoveryCleanupFailure is { } priorFailure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(priorFailure).Throw();
        WasapiOutput? ownedOutput = null;
        AudioDecoder? ownedDecoder = null;
        AudioRegulator? ownedRegulator = null;
        CancellationTokenSource? stop = null;
        AutoResetEvent? signal = null;
        Task? worker = null;
        OutputWorkerState? workerState = null;
        Task? health = null;
        var generation = installedGeneration;
        if (generation > 0) telemetry?.FreezeCausal(generation, 2, NowNs());
        var failures = new List<Exception>();
        var observations = new List<(ReceiverTelemetryRetirementResource Resource, long AtNs)>();
        var deferringFailures = true;
        ReceiverTelemetryCheckpoint? detachMapping = null;
        void FlushFailures()
        {
            foreach (var observation in observations)
                telemetry?.ResourceRetirementFailed(2, generation, observation.AtNs, observation.Resource);
            observations.Clear();
        }
        void Failed(Exception error, ReceiverTelemetryRetirementResource resource)
        {
            failures.Add(error);
            if (error is not OperationCanceledException)
            {
                observations.Add((resource, NowNs()));
                if (!deferringFailures) FlushFailures();
            }
        }
        void Retire(Action action, ReceiverTelemetryRetirementResource resource)
        {
            try { action(); }
            catch (Exception error) { Failed(error, resource); }
        }
        try
        {
            lock (gate)
            lock (startGate)
            {
                ownedOutput = output; output = null;
                ownedDecoder = decoder; decoder = null;
                ownedRegulator = regulator; regulator = null;
                stop = outputCancellation; outputCancellation = null;
                signal = dataReady; dataReady = null;
                worker = outputTask; outputTask = null;
                workerState = outputWorkerState; outputWorkerState = null;
                health = observationsIdle?.Task;
                var position = presentation; presentation = null;
                var oldPts = CachedPosition.PtsUs ?? -1;
                Volatile.Write(ref cachedPosition, null);
                Volatile.Write(ref cachedStatistics, null);
                firstInputAt = null;
                try
                {
                    if (!recovery && ownedOutput is not null && position is not null &&
                        position.Current(ownedOutput.PlayedFrames(), out var recoverySource).PtsUs is { } pts)
                        clock.ObserveAudio(pts, recoverySource);
                }
                catch (Exception error) { Failed(error, ReceiverTelemetryRetirementResource.Output); }
                Retire(() => clock.DetachAudio(), ReceiverTelemetryRetirementResource.Clock);
                if (telemetry is not null)
                    detachMapping = Mapping(generation, ReceiverTelemetryMappingReason.Detach, NowNs(), oldPts, audioObservedNs);
                if (!drain) Retire(() => stop?.Cancel(), ReceiverTelemetryRetirementResource.Player);
            }
            deferringFailures = false;
            FlushFailures();
            Observe(detachMapping);
            detachMapping = null;
            if (drain && failures.Count == 0) { ownedOutput?.BeginDrain(); ownedRegulator?.BeginDrain(); signal?.Set(); }
            else stop?.Cancel();
            if (worker is not null && !recovery) await worker.WaitAsync(TimeSpan.FromMilliseconds(500), token);
        }
        catch (Exception error)
        {
            deferringFailures = false;
            Failed(error, ReceiverTelemetryRetirementResource.Player);
            FlushFailures();
        }
        finally
        {
            Retire(() => stop?.Cancel(), ReceiverTelemetryRetirementResource.Player);
            Retire(() => signal?.Set(), ReceiverTelemetryRetirementResource.Player);
            try { if (worker is not null) await worker; }
            catch (Exception error)
            {
                // Recovery joins the real owner, but its already-reported playback fault is not a cleanup failure.
                var failure = recovery ? workerState?.CleanupFailure : error;
                if (failure is not null && !failures.Contains(failure))
                    Failed(failure, ReceiverTelemetryRetirementResource.Output);
            }
            if (health is not null) await health;
            Retire(() => ownedOutput?.Dispose(), ReceiverTelemetryRetirementResource.Output);
            Retire(() => ownedDecoder?.Dispose(), ReceiverTelemetryRetirementResource.Decoder);
            Retire(() => ownedRegulator?.Dispose(), ReceiverTelemetryRetirementResource.Player);
            Retire(() => signal?.Dispose(), ReceiverTelemetryRetirementResource.Player);
            Retire(() => stop?.Dispose(), ReceiverTelemetryRetirementResource.Player);
        }
        FlushFailures();
        Observe(detachMapping);
        if (recovery && failures.Count > 0)
            recoveryCleanupFailure = failures.Count == 1 ? failures[0] : new AggregateException("Audio retirement failed.", failures);
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException("Audio retirement failed.", failures);
    }

    public async ValueTask DisposeAsync()
    {
        StopSession();
        await lifecycle.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            lock (startGate)
            {
                configuring = true;
                Volatile.Write(ref cachedStatistics, null);
            }
            await RetireAsync(false, CancellationToken.None);
        }
        finally { lifecycle.Release(); }
    }
}
