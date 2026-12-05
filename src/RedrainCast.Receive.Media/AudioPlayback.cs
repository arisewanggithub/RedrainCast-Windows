using RedrainCast.Receive.Core;
using RedrainCast.Protocol;
using System.Diagnostics;

namespace RedrainCast.Receive.Media;

public sealed class AudioPlayback : IAsyncDisposable, IReceiverTelemetryPlayback
{
    private IReceiverMediaTelemetrySink? telemetry;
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
    private bool recoveryCatchup;
    private long catchupPresentedStart;
    private int encodedQueueDepth;
    private volatile bool suspended;
    private bool recoveringEpoch;
    private volatile bool sessionStopped;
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
    private AudioPresentation? proofPresentation;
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
    private long recoveryCutoff = -1, firstRecoverySourcePts = -1;
    private TaskCompletionSource firstSourceSubmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public long? FirstRecoverySourcePtsUs => Interlocked.Read(ref firstRecoverySourcePts) is var pts && pts >= 0 ? pts : null;
    public long? PresentedRecoverySourcePtsUs => Volatile.Read(ref cachedPosition)?.PresentedSourcePtsUs;
    internal long? QualifiedOutputContentFrames
    {
        get
        {
            lock (startGate)
            {
                if (configuring || suspended || sessionStopped || output is null || proofPresentation is null ||
                    output.QualifiedPlayedFrames() is not { } frames) return null;
                return proofPresentation.Current(frames).ContentFrames;
            }
        }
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
    public void SuspendForRecovery()
    {
        ReceiverTelemetryCheckpoint? mapping = null;
        lock (startGate)
        {
            suspended = true;
            clock.BeginAudioRecovery();
            if (telemetry is not null)
                mapping = Mapping(installedGeneration, ReceiverTelemetryMappingReason.RecoveryBegin, NowNs(),
                    CachedPosition.PtsUs ?? -1, audioObservedNs);
        }
        Observe(mapping);
    }
    public void StopSession()
    {
        lock (startGate)
        {
            sessionStopped = true;
            suspended = true;
            clock.DetachAudio();
        }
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

    public AudioPlayback(string codec, PlaybackClock? clock = null)
    {
        this.codec = codec;
        this.clock = clock ?? new PlaybackClock(audioExpected: true);
        AudioDecoder.ValidateCodec(codec);
        using (WasapiOutput.AudioThread()) { }
        output = new WasapiOutput();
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
        var format = AudioFormat.Parse(packet.Object(), codec);
        if (midstream) format = format with { PreSkip = 0 };
        lock (gate)
        lock (startGate)
        {
            configuring = true;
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
                nextRegulator = new AudioRegulator();
                nextRegulator.Buffer.PreserveStartupSource(midstream);
                nextOutput = output ?? new WasapiOutput();
                token.ThrowIfCancellationRequested();
                var stop = new CancellationTokenSource();
                var signal = new AutoResetEvent(false);
                nextStop = stop;
                nextSignal = signal;
                var position = new AudioPresentation();
                var proofPosition = new AudioPresentation();
                var ownedOutput = nextOutput;
                var ownedRegulator = nextRegulator;
                lock (gate)
                lock (startGate)
                {
                    token.ThrowIfCancellationRequested();
                    if (sessionStopped) throw new OperationCanceledException("Audio session has stopped.", token);
                    decoder = nextDecoder;
                    installedGeneration = packet.Generation;
                    inputAtNs = inputPtsUs = maxArrivalGapNs = maxPtsStepUs = -1; arrivals = 0;
                    zeroWrites = partialWrites = 0; firstZeroNs = firstPartialNs = -1;
                    lastOutputCompleteNs = lastOutputDurationNs = maxOutputDurationNs = -1;
                    audioObservedNs = -1; audioMappingAttached = false;
                    regulator = nextRegulator;
                    output = nextOutput;
                    presentation = position;
                    proofPresentation = proofPosition;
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
                    outputTask = Task.Factory.StartNew(() => RunOutput(ownedOutput, ownedRegulator.Buffer, position, proofPosition, signal, submitted,
                        packet.Session, packet.Generation, stop.Token, workerState),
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
        if (suspended || sessionStopped) return;
        while (true)
        {
            bool wait;
            lock (startGate)
            {
                CheckWorker();
                if (configuring || suspended || sessionStopped) return;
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
                if (configuring || suspended || sessionStopped) return;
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
                    token.ThrowIfCancellationRequested();
                    if (suspended || sessionStopped) return;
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

    private void RunOutput(WasapiOutput output, AudioBuffer buffer, AudioPresentation position, AudioPresentation proofPosition,
        AutoResetEvent dataReady, TaskCompletionSource submitted, long session, uint generation, CancellationToken token,
        OutputWorkerState workerState)
    {
        Exception? workerFailure = null;
        IDisposable? scheduling = null;
        var proofAvailable = true;
        try
        {
            scheduling = ThreadDiagnostic is { } diagnostic
                ? new MediaLaneScheduling("audio_output", "Audio", WasapiOutput.AudioThread, diagnostic)
                : WasapiOutput.AudioThread();
            var previousLoop = Environment.TickCount64;
            long traceSourcePts = -1, traceContentFrames = 0;
            while (true)
            {
                var loopAt = Environment.TickCount64;
                Interlocked.Exchange(ref maximumOutputLoopGapMs,
                    Math.Max(Interlocked.Read(ref maximumOutputLoopGapMs), loopAt - previousLoop));
                previousLoop = loopAt;
                token.ThrowIfCancellationRequested();
                if (suspended || sessionStopped) return;
                MediaTiming.Record(MediaStage.OutputWake, session, 2, generation,
                    traceSourcePts, a: traceContentFrames, b: traceContentFrames);
                var played = position.Current(output.PlayedFrames());
                if (proofAvailable && output.QualifiedPlayedFrames() is { } proofFrames) _ = proofPosition.Current(proofFrames);
                var playedObservedNs = NowNs();
                ReceiverTelemetryCheckpoint? mapping = null;
                lock (startGate)
                {
                    if (!token.IsCancellationRequested && !suspended && !sessionStopped &&
                        ReferenceEquals(this.output, output))
                    {
                        var old = CachedPosition.PtsUs ?? -1;
                        Volatile.Write(ref cachedPosition, new(played.ContentFrames, played.PtsUs,
                            played.ContentFrames > 0 ? FirstRecoverySourcePtsUs : null));
                        if (played.PtsUs is { } presentedPts)
                        {
                            clock.ObserveAudio(presentedPts);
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
                if (available > 0)
                {
                    if (MediaTiming.Enabled)
                    {
                        var before = buffer.Snapshot;
                        MediaTiming.Record(MediaStage.OutputPullBegin, session, 2, generation,
                            a: available, b: before.Frames, c: padding, d: before.Target);
                    }
                    var block = buffer.Pull(available);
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
                        long? writeEndedNs = null;
                        if (telemetry is not null)
                            Observe(ReceiverTelemetryCheckpoint.Worker(generation, beginNs, -1, beginNs,
                                beginNs, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
                        try
                        {
                        lock (startGate)
                        {
                            if (suspended || sessionStopped || token.IsCancellationRequested) return;
                            var start = output.Written;
                            var writeStarted = Stopwatch.GetTimestamp();
                            beginNs = NowNs();
                            callStarted = true;
                            boundary = ReceiverTelemetryOutputBoundary.CallFailed;
                            if (telemetry is not null)
                                callBegin = OutputCheckpoint(generation, ReceiverTelemetryOutputBoundary.CallBegin,
                                    operation, beginNs, writtenFrames, played.ContentFrames, playedObservedNs, beginNs);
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
                            if (ReferenceEquals(proofPresentation, proofPosition))
                            {
                                if (proofPosition.PendingSpans + block.Spans.Length > AudioFormat.MaximumFrames)
                                {
                                    proofPresentation = null;
                                    proofAvailable = false;
                                }
                                else
                                    proofPosition.Submit(start, block);
                            }
                            if (!sessionStopped && !suspended && !token.IsCancellationRequested)
                            {
                                if (block.Spans.Length > 0)
                                {
                                    Interlocked.CompareExchange(ref firstRecoverySourcePts, block.Spans[0].FirstPtsUs, -1);
                                    submitted.TrySetResult();
                                }
                                if (!output.Started)
                                {
                                    buffer.Start(); output.Start();
                                    if (telemetry is not null)
                                        started = ReceiverTelemetryCheckpoint.Start(generation, NowNs(), operation, -1, -1,
                                            block.Spans.Length == 0 ? -1 : block.Spans[0].FirstPtsUs, played.PtsUs ?? -1,
                                            long.MinValue, -1, -1, -1, -1, -1, recoveryCutoff, recoveryCutoff < 0 ? 0 : 1);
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
                            if (telemetry is not null)
                            {
                                Observe(callBegin);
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
        catch (Exception error) { workerFailure = error; }
        finally
        {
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
            Cleanup(() => { if (suspended || sessionStopped) output.StopForRecovery(); });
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
            if (configuring || suspended || sessionStopped || token.IsCancellationRequested ||
                !ReferenceEquals(this.output, output)) return;
            Volatile.Write(ref cachedStatistics, device is { } current
                ? new(snapshot.Frames, snapshot.Target, current.Padding, current.Played, snapshot.Silence, snapshot.Dropped)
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
                proofPresentation = null;
                var oldPts = CachedPosition.PtsUs ?? -1;
                Volatile.Write(ref cachedPosition, null);
                Volatile.Write(ref cachedStatistics, null);
                firstInputAt = null;
                try
                {
                    if (!recovery && ownedOutput is not null && position?.Current(ownedOutput.PlayedFrames()).PtsUs is { } pts)
                        clock.ObserveAudio(pts);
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
