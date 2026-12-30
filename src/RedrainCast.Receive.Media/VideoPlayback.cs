using System.Text.Json;
using System.Diagnostics;
using RedrainCast.Receive.Core;
using RedrainCast.Protocol;

namespace RedrainCast.Receive.Media;

public sealed partial class VideoPlayback : IPlayback, IVideoPlaybackProgress, IStreamRecoveryPlayback,
    IReceiverTelemetryPlayback, IReceiverTelemetryCausalPlayback
{
    private IReceiverMediaTelemetrySink? telemetry;
    public void AttachTelemetry(IReceiverMediaTelemetrySink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Volatile.Write(ref telemetry, sink);
        audio?.AttachTelemetry(sink);
    }
    public void FreezeCausal(uint generation, uint triggerTrack, long atNs)
    {
        if (audio is not null) audio.FreezeCausal(generation, triggerTrack, atNs);
        else Volatile.Read(ref telemetry)?.FreezeCausal(generation, triggerTrack, atNs);
    }
    private static long TelemetryNow() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);
    private readonly GpuPresenter presenter;
    private HardwareDecoder decoder;
    private bool decoderRetired;
    private readonly Func<ValueTask> detach;
    private readonly Func<string, ValueTask> diagnosticStatus;
    private readonly VideoFrameTrace trace;
    private readonly AudioPlayback? audio;
    private readonly PlaybackClock clock;
    private readonly VideoPresentationTimeline videoTimeline = new();
    private readonly bool estimatedAudioLed;
    private readonly AudioVideoAdmission? presentationAdmission;
    private object? videoAdmissionOwner;
    private readonly ReceiverClockTestDiagnostics? clockTestDiagnostics;
    private sealed record AudioLedPresentation(object VideoOwner, AudioClockEpoch AudioEpoch, ConfirmedAudioRegion? Continuity);
    private AudioLedPresentation? followingAudio;
    public VideoClockStatus VideoClock => !estimatedAudioLed ? VideoClockStatus.Independent :
        audio?.AudioLost == true ? VideoClockStatus.AudioLost :
        audio?.TimingUnavailable == true ? VideoClockStatus.AudioTimingUnavailable :
        Volatile.Read(ref followingAudio) is { } followed &&
            presentationAdmission?.IsCurrentVideoOwner(followed.VideoOwner) == true &&
            audio?.PlayedSourceVideoClock is { } current && ReferenceEquals(followed.AudioEpoch, current.Raw.Epoch) &&
            ReferenceEquals(followed.Continuity, current.Continuity) && current.Position(videoTimeline.Now) is not null
            ? VideoClockStatus.FollowingAudio : VideoClockStatus.WaitingForAudio;
    public bool IsVideoWaitingForAudio => estimatedAudioLed &&
        Volatile.Read(ref heldFrame) is { } held &&
        !AudioLedVideoClock.Due(held.PtsUs, held.Protected, audio?.PlayedSourceVideoClock, videoTimeline.Now);
    public void FenceVideoAdmission()
    {
        presentationAdmission?.FenceVideo();
        Volatile.Write(ref followingAudio, null);
        videoSuspended = true;
    }
    public void FenceAudioPresentation() => audio?.FencePresentationClock();
    public void MarkAudioLost() => audio?.MarkAudioLost();
    private volatile bool videoSuspended;
    private volatile bool sessionStopped;
    private readonly string codecName;
    private readonly HdrVideoFormat expectedFormat;
    public OptionalFeatureCapabilities OptionalFeatures =>
#if DEBUG
        new(VideoClockProtocol.WindowsCombinations.Names.Concat(DiagnosticFeatureIds.VideoDropPoints.Names).ToArray());
#else
        VideoClockProtocol.WindowsCombinations;
#endif
    private int rendered;
    private int decodedCurrentGeneration;
    // Order for lifecycle changes: decoderGate -> renderGate -> mailbox/device lock.
    // Neither lane acquires the other's gate during ordinary decoding/presentation.
    private readonly object decoderGate = new();
    private readonly object renderGate = new();
    private readonly object renderLifecycleGate = new();
    // Publication tracing may race consumer retirement; cache metadata before transferring ownership.
    private sealed record VideoFrame(HardwareFrame Surface, long Session, uint Generation,
        bool Protected, object? AdmissionOwner) : IDisposable
    {
        public long PtsUs { get; } = Surface.PtsUs;
        public void Dispose() => Surface.Dispose();
    }
    private VideoFrame? lastFrame;
    private VideoFrame? heldFrame;
    private long heldRevision;
    private long protectedRecoveryPicturePts = -1;
    private readonly VideoFrameMailbox<VideoFrame> mailbox;
    private readonly AutoResetEvent renderWake = new(false);
    private readonly CancellationTokenSource renderCancellation = new();
    private Task renderTask;
    private readonly PlaybackAwake awake = new(() => new PlaybackPowerRequest());
    private Exception? renderFailure;
    private Exception? renderInfrastructureFailure;
    private Exception? reportedRenderFailure;
    private Exception? resizeFailure;
    private bool disposed;
    private long maximumAvSkewUs;
    private long timingSession;
    private int avMeasurements;
    private long maximumSteadySkewUs;
    private AvTimingSample? lastAvTiming;
    private AvTimingSample? maximumAvTiming;
    private uint configuredGeneration;
    private sealed record StatisticsConfiguration(uint Generation, int Width, int Height);
    private StatisticsConfiguration? statisticsConfiguration;
    private DecodedVideoStatistics? statisticsVideo;
    private long statisticsPeakSkewUs;
    public PlaybackStatistics? Statistics(long epoch)
    {
        var configuration = Volatile.Read(ref statisticsConfiguration);
        if (Volatile.Read(ref disposed) || renderCancellation.IsCancellationRequested || configuration is null) return null;
        var result = new PlaybackStatistics(epoch, configuration.Generation,
            Interlocked.Read(ref receivedVideoPackets), DecodedFrames, presenter.PresentedFrames, SkippedFrames,
            configuration.Width, configuration.Height, LastPresentedRotationDegrees,
            IsPresentationSuspended, audio?.Statistics, LastAvTiming, Interlocked.Read(ref statisticsPeakSkewUs),
            Volatile.Read(ref statisticsVideo), presenter.Statistics, VideoClock);
        return Volatile.Read(ref disposed) || renderCancellation.IsCancellationRequested ||
            !ReferenceEquals(configuration, Volatile.Read(ref statisticsConfiguration))
            ? null : result;
    }
    public AvTimingSample? LastAvTiming => Volatile.Read(ref lastAvTiming);
    public Action<VideoReadObservation>? VideoReadDiagnostics => trace.ReadsActive
        ? observation => trace.ReadObservation(Interlocked.Read(ref timingSession), observation) : null;
    public void RecordStatisticsSample(long session, PlaybackStatistics sample, long sampledAtMs, bool baselineReset) =>
        trace.StatisticsSample(session, sample, sampledAtMs, baselineReset);
    public AvTimingSample? MaximumAvTiming => Volatile.Read(ref maximumAvTiming);
    private long? firstVideoPresentationPts;
    private long receivedVideoPackets, decodedVideoPackets, decodedFrames, skippedFrames;
    private long maximumDecodeUs, maximumGateWaitUs, totalDecodeUs;
    public long DecodedFrames => Interlocked.Read(ref decodedFrames);
    public long SkippedFrames => Interlocked.Read(ref skippedFrames);
    public long LastPresentedPtsUs => Interlocked.Read(ref lastVideoPts);
    private long recoveryKey = -1, decodedRecoveryKey = -1, presentedRecoveryKey = -1;
    public long? DecodedRecoveryKeyPtsUs => Interlocked.Read(ref decodedRecoveryKey) is var pts && pts >= 0 ? pts : null;
    public long? FirstRecoverySourceAudioPtsUs => audio?.FirstRecoverySourcePtsUs;
    public long? PresentedRecoveryKeyPtsUs => Interlocked.Read(ref presentedRecoveryKey) is var pts && pts >= 0 ? pts : null;
    public long? PresentedRecoverySourceAudioPtsUs => audio?.PresentedRecoverySourcePtsUs;
    public long? SourcePositionUs => clock.CurrentUs;
    public long? AudioRecoveryPositionUs => clock.AudioRecoveryPositionUs;
    public void SetRecoveryKey(long keyPtsUs)
    {
        Interlocked.Exchange(ref recoveryKey, keyPtsUs);
    }
    public void SetAudioRecoveryCutoff(long cutoffPtsUs)
    {
        if (audio is null) throw new ProtocolException("Audio recovery was not requested.");
        audio.SetRecoveryCutoff(cutoffPtsUs);
    }
    public void SetAudioRecoveryBootstrap(bool initial)
    {
        if (audio is null) throw new ProtocolException("Audio recovery was not requested.");
        audio.SetRecoveryBootstrap(initial);
    }
    public void UpdateEncodedQueueDepth(uint track, int packets)
    {
        if (track == 2) audio?.SetEncodedQueueDepth(packets);
    }
    public void BeginTrackRecovery(uint track)
    {
        if (track == 1)
        {
            lock (decoderGate)
            lock (renderGate)
            {
                FenceVideoAdmission();
                mailbox.Reset("lane_retired");
                heldFrame?.Dispose();
                heldFrame = null;
                Interlocked.Exchange(ref decodedRecoveryKey, -1);
                Interlocked.Exchange(ref presentedRecoveryKey, -1);
            }
        }
        else audio?.SuspendForRecovery();
    }
    public void BeginSessionStop()
    {
        presentationAdmission?.Stop();
        sessionStopped = true;
        FenceVideoAdmission();
        audio?.StopSession();
    }
    public void CheckTrackHealth(uint track)
    {
        if (track == 1) CheckVideoHealth(terminalDisplayFailure: true);
        else audio?.CheckHealth();
    }
    public async ValueTask RetireRecoveryTrackAsync(uint track)
    {
        if (track == 2)
        {
            if (audio is null) throw new ProtocolException("Audio recovery was not requested.");
            await audio.RetireRecoveryAsync();
            return;
        }
        JsonObject.Require(track == 1, "Unknown recovery track.");
        // Operational failure must not prevent retirement; actual release failures still propagate.
        lock (decoderGate)
        lock (renderGate)
        {
            videoSuspended = true;
            mailbox.Reset("native_retirement");
            heldFrame?.Dispose(); heldFrame = null;
            lastFrame?.Dispose(); lastFrame = null;
            if (!decoderRetired)
            {
                decoder.Dispose();
                decoderRetired = true;
            }
            Interlocked.Exchange(ref decodedRecoveryKey, -1);
            Interlocked.Exchange(ref presentedRecoveryKey, -1);
        }
        if (Volatile.Read(ref renderFailure) is not null)
            await ObserveRenderTaskAsync(renderTask, requireReported: false);
    }
    public async ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token)
    {
        if (configuration.Track == 2)
        {
            if (audio is null) throw new ProtocolException("Audio recovery was not requested.");
            await audio.ConfigureAsync(configuration, token, midstream);
            return;
        }
        await RestartFailedRendererAsync(token, StartRenderTask);
        if (midstream || decoderRetired)
        {
            FreezeCausal(configuredGeneration, 1, TelemetryNow());
            var retirementComplete = false;
            var retirementStarted = false;
            var resource = ReceiverTelemetryRetirementResource.Output;
            try
            {
            lock (decoderGate)
            lock (renderGate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed || renderCancellation.IsCancellationRequested, this);
                ThrowIfDisplayFailed(terminal: true);
                retirementStarted = true;
                presentationAdmission?.FenceVideo();
                mailbox.Reset("recovery_reset");
                heldFrame?.Dispose(); heldFrame = null;
                lastFrame?.Dispose(); lastFrame = null;
                resource = ReceiverTelemetryRetirementResource.Decoder;
                if (!decoderRetired) decoder.Dispose();
                decoderRetired = true;
                retirementComplete = true;
                decoder = new HardwareDecoder(presenter.Device, codecName, expectedFormat);
                decoderRetired = false;
            }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (retirementStarted && !retirementComplete)
                    telemetry?.ResourceRetirementFailed(1, configuredGeneration, TelemetryNow(), resource);
                throw;
            }
        }
        Interlocked.Exchange(ref recoveryKey, -1);
        Interlocked.Exchange(ref decodedRecoveryKey, -1);
        Interlocked.Exchange(ref presentedRecoveryKey, -1);
        Interlocked.Exchange(ref protectedRecoveryPicturePts, -1);
        await ConfigureAsync(configuration, token);
        lock (decoderGate)
        {
            token.ThrowIfCancellationRequested();
            if (sessionStopped) throw new OperationCanceledException("Video session has stopped.", token);
            videoSuspended = false;
        }
    }
    public async ValueTask ConfigureRecoveryAsync(Packet video, Packet? audioConfiguration, bool midstream, CancellationToken token)
    {
        if (audioConfiguration is not null)
        {
            if (audio is null) throw new ProtocolException("Recovery audio was not requested.");
            await audio.ConfigureAsync(audioConfiguration, token, midstream);
        }
        await ConfigureAsync(video, token);
        token.ThrowIfCancellationRequested();
    }
    public int LastPresentedRotationDegrees => presenter.LastPresentedRotationDegrees;
    public string DecoderDiagnostics => decoder.Diagnostics;
    public int HardwareSurfaceCount => decoder.HardwareSurfaceCount;
    public int MinimumHardwareSurfaces => decoder.MinimumHardwareSurfaces;
    public (long Silence, long Dropped) AudioRecovery => audio?.Recovery ?? (0, 0);
    public int AudioTargetFrames => audio?.TargetFrames ?? 0;
    public bool KeepsDisplayAwake => awake.IsActive;
    public bool HasPresentedVideo => Volatile.Read(ref rendered) != 0;
    public bool HasEverPresentedVideo => presenter.PresentedFrames > 0;
    public bool HasDecodedVideo => Volatile.Read(ref decodedCurrentGeneration) != 0;
    public bool IsPresentationSuspended => presenter.IsOccluded;
    public long MaximumAvSkewUs => Interlocked.Read(ref maximumAvSkewUs);
    public int AvMeasurements => Volatile.Read(ref avMeasurements);
    public long MaximumSteadySkewUs => Interlocked.Read(ref maximumSteadySkewUs);
    public void Observe(Packet packet)
    {
        if (packet.Track == 1) Interlocked.Increment(ref receivedVideoPackets);
    }
    public void ObserveReceived(Packet packet)
    {
        if (packet.Track == 1) trace.Record("receive", packet.Session, packet.Generation, packet.PtsUs);
    }
    public void ObserveDequeued(Packet packet)
    {
        if (packet.Track == 1) trace.Stage("queue_take", packet.Session, packet.Generation, packet.PtsUs);
    }
    private long lastVideoPts;
    public string Diagnostics => $"video received={Interlocked.Read(ref receivedVideoPackets)}, decoded={DecodedFrames}, rendered={presenter.PresentedFrames}, skipped={SkippedFrames}, lastPts={Interlocked.Read(ref lastVideoPts)}, maxSkewUs={MaximumAvSkewUs}, decodeMaxUs={Interlocked.Read(ref maximumDecodeUs)}, decodeAvgUs={Interlocked.Read(ref totalDecodeUs) / Math.Max(1, Interlocked.Read(ref decodedVideoPackets))}, gateWaitMaxUs={Interlocked.Read(ref maximumGateWaitUs)}; {decoder.Diagnostics}; {presenter.Diagnostics}; {audio?.Diagnostics}";

    public long PlayedAudioFrames => audio?.PlayedFrames ?? 0;
    public bool AffineMediaReaders { get; } =
        MediaLaneScheduling.IsEnabled(Environment.GetEnvironmentVariable("REDRAIN_MEDIA_MMCSS_LANES"));
    private void ThreadDiagnostic(string message) => diagnosticStatus(message).AsTask().GetAwaiter().GetResult();
    public IDisposable? EnterTrack(uint track) => track == 2 && audio is not null
        ? new MediaLaneScheduling("audio_decode", "Audio", WasapiOutput.AudioThread, ThreadDiagnostic)
        : track == 1 && AffineMediaReaders
            ? PlaybackLane("video_decode")
            : null;
    public IDisposable? EnterMediaReader(uint track) =>
        MediaLaneScheduling.EnterReader(track, true, audio is not null, WasapiOutput.AudioThread, ThreadDiagnostic);
    private IDisposable PlaybackLane(string lane) => new MediaLaneScheduling(lane, "Playback",
        () => new RedrainCast.Media.MediaThreadScheduling(RedrainCast.Media.MediaThreadTask.Playback, null),
        ThreadDiagnostic);
    public VideoPlayback(GpuPresenter presenter, HardwareDecoder decoder, Func<ValueTask> detach, Func<string, ValueTask> status,
        AudioPlayback? audio, string codecName = "h264", HdrVideoFormat? color = null, PlaybackClock? clock = null,
        Func<string, ValueTask>? diagnosticStatus = null, bool estimatedAudioLed = false,
        ReceiverClockTestDiagnostics? clockTestDiagnostics = null)
    {
        this.presenter = presenter;
        this.decoder = decoder;
        this.detach = detach;
        this.diagnosticStatus = diagnosticStatus ?? status;
        trace = new VideoFrameTrace(status);
        mailbox = new VideoFrameMailbox<VideoFrame>(() => renderWake.Set(), ReleasePending,
            frame => trace.Stage("pending", frame.Session, frame.Generation, frame.PtsUs));
        this.audio = audio;
        if (estimatedAudioLed && audio is null)
            throw new ArgumentException("Audio-led presentation requires audio.", nameof(audio));
        this.estimatedAudioLed = estimatedAudioLed;
        presentationAdmission = estimatedAudioLed ? audio!.PresentationAdmission : null;
        this.clockTestDiagnostics = clockTestDiagnostics;
        if (audio is not null) audio.ThreadDiagnostic = ThreadDiagnostic;
        this.clock = clock ?? new PlaybackClock(audioExpected: audio is not null);
        this.codecName = codecName;
        expectedFormat = color ?? HdrVideoFormat.Sdr;
        expectedFormat.Validate(codecName);
        renderTask = StartRenderTask();
    }

    private Task StartRenderTask() =>
        Task.Factory.StartNew(RenderLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private async Task ObserveRenderTaskAsync(Task task, bool requireReported)
    {
        try { await task; }
        catch (Exception error) when (Volatile.Read(ref renderInfrastructureFailure) is null &&
            ReferenceEquals(error, Volatile.Read(ref renderFailure)) &&
            (!requireReported || ReferenceEquals(error, Volatile.Read(ref reportedRenderFailure)))) { }
    }

    private async Task RestartFailedRendererAsync(CancellationToken token, Func<Task> start)
    {
        token.ThrowIfCancellationRequested();
        Task oldTask;
        lock (renderLifecycleGate)
        {
            ThrowIfDisplayFailed(terminal: true);
            if (Volatile.Read(ref renderFailure) is not { } failure) return;
            if (!ReferenceEquals(failure, Volatile.Read(ref reportedRenderFailure)))
                CheckVideoHealth(terminalDisplayFailure: true);
            oldTask = renderTask;
        }
        await ObserveRenderTaskAsync(oldTask, requireReported: false);
        lock (decoderGate)
        lock (renderLifecycleGate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed || renderCancellation.IsCancellationRequested, this);
            if (sessionStopped) throw new OperationCanceledException("Video session has stopped.", token);
            if (!ReferenceEquals(oldTask, renderTask)) return;
            ThrowIfDisplayFailed(terminal: true);
            var oldFailure = Interlocked.Exchange(ref renderFailure, null);
            var oldReported = Interlocked.Exchange(ref reportedRenderFailure, null);
            try { renderTask = start(); }
            catch
            {
                Interlocked.CompareExchange(ref renderFailure, oldFailure, null);
                Interlocked.CompareExchange(ref reportedRenderFailure, oldReported, null);
                throw;
            }
        }
    }

    private void ReleasePending(VideoFrame frame, string reason)
    {
        try { trace.Record("skip", frame.Session, frame.Generation, frame.PtsUs, reason); }
        finally
        {
            try { DisposeRenderFrame(frame); }
            finally { Interlocked.Increment(ref skippedFrames); }
        }
    }

    private void DisposeRenderFrame(VideoFrame frame)
    {
        try { frame.Dispose(); }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref renderInfrastructureFailure, error, null);
            throw;
        }
    }

    public static void Validate(CastRequest request)
    {
        _ = request.VideoProcessingFramesPerSecond;
        request.ValidateWindowsCombination(VideoClockProtocol.WindowsCombinations);
    }

    public void CheckHealth()
    {
        CheckVideoHealth();
        audio?.CheckHealth();
    }
    private void ThrowIfDisplayFailed(bool terminal)
    {
        if (Volatile.Read(ref resizeFailure) is not { } failure) return;
        var message = $"GPU resize/presentation failed: {failure.Message}";
        if (!terminal) throw new IOException(message, failure);
        static string Summary(Exception error)
        {
            var detail = error.Message;
            return $"{error.GetType().Name}: {detail[..Math.Min(detail.Length, 512)]}";
        }
        message = $"GPU resize/presentation failed: {Summary(failure)}";
        var renderError = Volatile.Read(ref renderFailure);
        if (renderError is not null)
        {
            message += $"; GPU renderer also failed: {Summary(renderError)}";
            Interlocked.Exchange(ref reportedRenderFailure, renderError);
        }
        // INTERNAL is terminal to independent-lane recovery and is an existing wire code.
        var error = new ProtocolException(message, "INTERNAL");
        error.Data["DisplayFailure"] = failure;
        if (renderError is not null) error.Data["RenderFailure"] = renderError;
        throw error;
    }

    private void CheckVideoHealth(bool terminalDisplayFailure = false)
    {
        ThrowIfDisplayFailed(terminalDisplayFailure);
        if (Volatile.Read(ref renderFailure) is { } renderError)
        {
            Interlocked.Exchange(ref reportedRenderFailure, renderError);
            throw new IOException($"GPU renderer failed: {renderError.Message}", renderError);
        }
    }

    public void Resize(int width, int height, float scaleX, float scaleY)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        try
        {
            if (presenter.SetViewport(width, height, scaleX, scaleY))
            {
                renderWake.Set();
            }
        }
        catch (Exception error) { Interlocked.CompareExchange(ref resizeFailure, error, null); }
    }

    public void RefreshDisplay(HdrDisplayPolicy policy)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        if (!presenter.SetDisplayPolicy(policy)) return;
        renderWake.Set();
    }

    public void SetMonitorSize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        if (presenter.SetMonitorSize(width, height)) renderWake.Set();
    }

    public void FailDisplay(Exception error) => Interlocked.CompareExchange(ref resizeFailure, error, null);

    public async ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (configuration.Track == 2)
        {
            if (audio is null) throw new ProtocolException("Audio was not requested.");
            await audio.ConfigureAsync(configuration, cancellationToken);
            await diagnosticStatus("Audio decoder and WASAPI output initialized.");
            return;
        }
        var json = configuration.Object();
        JsonObject.Require(HdrVideoProtocol.Format(json) == expectedFormat,
            "STREAM_CONFIG videoColor differs from the negotiated video format.", "UNSUPPORTED_CONFIG");
        var buffers = JsonObject.Member(json, "csd", JsonValueKind.Array).EnumerateArray()
            .Select(item => Convert.FromBase64String(item.GetString()!)).ToArray();
        CheckVideoHealth(terminalDisplayFailure: true);
        lock (decoderGate)
        lock (renderGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed || renderCancellation.IsCancellationRequested, this);
            Volatile.Write(ref statisticsConfiguration, null);
            Volatile.Write(ref statisticsVideo, null);
            presenter.ResetStatistics();
            Interlocked.Exchange(ref statisticsPeakSkewUs, 0);
            Volatile.Write(ref rendered, 0);
            var videoAdmissionRevision = presentationAdmission?.FenceVideo();
            mailbox.Reset("configuration_reset");
            heldFrame?.Dispose(); heldFrame = null;
            configuredGeneration = configuration.Generation;
            timingSession = configuration.Session;
            Volatile.Write(ref lastAvTiming, null);
            Volatile.Write(ref decodedCurrentGeneration, 0);
            lastFrame?.Dispose(); lastFrame = null;
#if DEBUG
            diagnosticOutputSuppressed = false;
#endif
            decoder.Configure(CodecConfiguration.VideoData(codecName, buffers),
                JsonObject.Number(json, "width"), JsonObject.Number(json, "height"));
            presenter.Prepare(JsonObject.Number(json, "width"), JsonObject.Number(json, "height"));
            videoAdmissionOwner = new object();
            if (presentationAdmission is not null &&
                !presentationAdmission.BeginVideoOwner(videoAdmissionOwner, videoAdmissionRevision))
                throw new OperationCanceledException("Video configuration was retired.", cancellationToken);
            Volatile.Write(ref statisticsConfiguration, new(configuration.Generation,
                JsonObject.Number(json, "width"), JsonObject.Number(json, "height")));
        }
        await diagnosticStatus($"Hardware {codecName} decoder configured; waiting for a real random-access picture.");
    }

    public async ValueTask PresentAsync(Packet media, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (media.Track == 2)
        {
            if (audio is null) throw new ProtocolException("Audio was not requested.");
            await audio.PresentAsync(media, cancellationToken);
            return;
        }
        if (estimatedAudioLed && videoSuspended) return;
        CheckVideoHealth(terminalDisplayFailure: true);
        IReadOnlyList<HardwareFrame> frames;
        long revision, totalDecoded;
        var waitingAt = Stopwatch.GetTimestamp();
        trace.Stage("decode_wait", media.Session, media.Generation, media.PtsUs);
        lock (decoderGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed || renderCancellation.IsCancellationRequested, this);
            if (estimatedAudioLed && videoSuspended) return;
#if DEBUG
            if (diagnosticOutputSuppressed &&
                videoCut?.Snapshot is not { Requested: DebugVideoCutMode.DecodeDrop, LeaseRemainingMs: > 0 }) return;
#endif
            revision = mailbox.Revision;
            trace.Stage("decode_enter", media.Session, media.Generation, media.PtsUs);
            Interlocked.Exchange(ref maximumGateWaitUs, Math.Max(Interlocked.Read(ref maximumGateWaitUs), (long)Stopwatch.GetElapsedTime(waitingAt).TotalMicroseconds));
            var begin = Stopwatch.GetTimestamp();
            // Recovery trimming needs a source position even before audio starts.
            if (videoTimeline.Anchor(media.PtsUs)) clock.AnchorVideo(media.PtsUs);
            frames = decoder.Decode(media);
            var elapsed = (long)Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
            Interlocked.Exchange(ref maximumDecodeUs, Math.Max(Interlocked.Read(ref maximumDecodeUs), elapsed));
            Interlocked.Add(ref totalDecodeUs, elapsed);
            trace.Stage("decode_end", media.Session, media.Generation, media.PtsUs);
            Interlocked.Increment(ref decodedVideoPackets);
            totalDecoded = Interlocked.Add(ref decodedFrames, frames.Count);
            if (frames.Count > 0)
            {
                Volatile.Write(ref decodedCurrentGeneration, 1);
            }
            var expectedKey = Interlocked.Read(ref recoveryKey);
            if (expectedKey >= 0 && frames.Any(frame => frame.PtsUs >= expectedKey))
                Interlocked.CompareExchange(ref decodedRecoveryKey, expectedKey, -1);
        }
        foreach (var frame in frames)
            trace.Record("decode", media.Session, media.Generation, frame.PtsUs);
#if DEBUG
        long[] releasedDiagnosticPts = [];
#endif
        try
        {
#if DEBUG
            if (diagnosticOutputSuppressed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (frames.Any(frame => frame.PtsUs < 0))
                    throw new ProtocolException("Hardware decoder lost the source timestamp.");
                releasedDiagnosticPts = frames.Select(frame => frame.PtsUs).ToArray();
                return;
            }
#endif
            if (frames.Count > 0 && totalDecoded == frames.Count)
                await diagnosticStatus("Video ready: first hardware-decoded surface available for presentation.");
            foreach (var frame in frames)
            {
                if (frame.PtsUs < 0) throw new ProtocolException("Hardware decoder lost the source timestamp.");
                cancellationToken.ThrowIfCancellationRequested();
                trace.Stage("pending_wait", media.Session, media.Generation, frame.PtsUs);
                VideoFrame picture;
                lock (decoderGate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(disposed || renderCancellation.IsCancellationRequested, this);
                    CheckVideoHealth(terminalDisplayFailure: true);
                    if (revision != mailbox.Revision || estimatedAudioLed && videoSuspended) continue;
#if DEBUG
                    if (diagnosticOutputSuppressed) continue;
#endif
                    Volatile.Write(ref statisticsVideo, frame.Statistics);
                    var key = Interlocked.Read(ref recoveryKey);
                    var protectedPicture = (key >= 0 && frame.PtsUs >= key || estimatedAudioLed && !HasEverPresentedVideo) &&
                        Interlocked.CompareExchange(ref protectedRecoveryPicturePts, frame.PtsUs, -1) == -1;
                    picture = new(frame.Clone(), media.Session, media.Generation, protectedPicture, videoAdmissionOwner);
                }
                await mailbox.PublishAsync(picture, revision, cancellationToken);
            }
        }
        finally
        {
            foreach (var frame in frames) frame.Dispose();
#if DEBUG
            if (releasedDiagnosticPts.Length > 0) videoCut?.DecodedAndReleased(media, releasedDiagnosticPts);
#endif
        }
    }

    private void RenderLoop()
    {
        VideoRenderWorker.Run(RenderFrames, () => awake.SetPlaying(false), renderCancellation.Token,
            error => Interlocked.CompareExchange(ref renderFailure, error, null),
            ThreadDiagnostic, infrastructureFailed: error =>
                Interlocked.CompareExchange(ref renderInfrastructureFailure, error, null));
    }

    private void RenderFrames()
    {
        var token = renderCancellation.Token;
        while (true)
        {
            var hasWork = mailbox.HasPending ||
                Volatile.Read(ref heldFrame) is not null ||
                Volatile.Read(ref lastFrame) is not null && presenter.HasPendingRedraw;
            var occluded = presenter.IsOccluded;
            var delay = occluded ? 100 : hasWork ? 5 : 250;
            if (!estimatedAudioLed && !occluded && Volatile.Read(ref heldFrame) is { } waiting)
            {
                var observedAt = videoTimeline.Now;
                delay = Math.Max(1, Math.Min(250, VideoPresentationTimeline.WaitMilliseconds(
                    videoTimeline.PresentationDeadline(waiting.PtsUs), observedAt)));
            }
            var wake = WaitForRender(token, delay, hasWork && !occluded && !videoSuspended && !sessionStopped &&
                (!estimatedAudioLed || Volatile.Read(ref heldFrame) is not { } held ||
                    AudioLedVideoClock.Due(held.PtsUs, held.Protected, audio?.PlayedSourceVideoClock, videoTimeline.Now)));
            if (wake == 1) token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            trace.Stage("render_wake", Interlocked.Read(ref timingSession), Volatile.Read(ref configuredGeneration),
                -1, wake == 0 ? "signaled" : wake == 2 ? "readiness" : "timeout");
            if (videoSuspended || sessionStopped) continue;
#if DEBUG
            if (diagnosticOutputSuppressed) continue;
#endif
            var first = false;
            (long Session, uint Generation, long PtsUs, long Revision)? presentedFrame = null;
            trace.ReadinessStage("render_gate_wait", Interlocked.Read(ref timingSession),
                Volatile.Read(ref configuredGeneration), -1);
            lock (renderGate)
            {
                trace.ReadinessStage("render_gate_enter", timingSession, configuredGeneration, -1);
                token.ThrowIfCancellationRequested();
                if (videoSuspended || sessionStopped) continue;
#if DEBUG
                if (diagnosticOutputSuppressed) continue;
#endif
                if (heldFrame is null) heldFrame = mailbox.Take(out heldRevision);
                var observedAt = videoTimeline.Now;
                for (var replacements = 0; replacements < 8 &&
                    heldFrame is { Protected: false } obsolete && mailbox.HasPending; replacements++)
                {
                    if (!estimatedAudioLed && !videoTimeline.IsPast(obsolete.PtsUs, observedAt)) break;
                    var next = estimatedAudioLed
                        ? TakeAudioLedSuccessor(obsolete, out var nextRevision)
                        : mailbox.TakeIf(candidate => videoTimeline.IsPast(candidate.PtsUs, observedAt), out nextRevision);
                    if (next is null) break;
                    heldFrame = next;
                    heldRevision = nextRevision;
                    ReleasePending(obsolete, "decoded_catchup");
                    observedAt = videoTimeline.Now;
                }
                var frame = heldFrame;
                var revision = heldRevision;
                if (frame is not null)
                {
                    var deadline = videoTimeline.PresentationDeadline(frame.PtsUs);
                    if (estimatedAudioLed)
                    {
                        if (!IsAudioLedFrameDue(frame))
                        {
                            ServicePendingRedraw();
                            continue;
                        }
                    }
                    else if (deadline > observedAt)
                    {
                        ServicePendingRedraw();
                        continue;
                    }
                    trace.ReadinessStage("mailbox_take", frame.Session, frame.Generation, frame.PtsUs);
                    bool presented;
                    AudioLedVideoClock? admittedClock = null;
                    try
                    {
                        trace.Stage("render_begin", frame.Session, frame.Generation, frame.PtsUs);
                        Action<string, string?>? diagnostic = trace.ReadinessActive
                            ? (stage, reason) => trace.ReadinessStage(stage, frame.Session, frame.Generation, frame.PtsUs, reason)
                            : null;
                        if (estimatedAudioLed)
                            presented = presenter.PresentAdmitted(frame.Surface,
                                () => TryAdmitAudioLedFrame(frame, out admittedClock), diagnostic);
                        else
                            presented = diagnostic is not null ? presenter.Present(frame.Surface, diagnostic) :
                                presenter.Present(frame.Surface);
                        trace.Stage("render_end", frame.Session, frame.Generation, frame.PtsUs, presenter.LastRenderOutcome);
                    }
                    catch (Exception renderError)
                    {
                        try { DisposeRenderFrame(frame); }
                        catch (Exception cleanupError) { throw new AggregateException(renderError, cleanupError); }
                        heldFrame = null;
                        throw;
                    }
                    mailbox.SetCoalescing(presenter.IsOccluded && (!estimatedAudioLed || frame.Protected),
                        estimatedAudioLed ? CanCoalesceAudioLed : null);
                    if (!presented)
                    {
                        continue;
                    }
                    if (!estimatedAudioLed) videoTimeline.Submitted(deadline);
                    RecordAudioLedPresentation(frame.AdmissionOwner, admittedClock, frame.Protected);
                    if (lastFrame is not null) DisposeRenderFrame(lastFrame);
                    heldFrame = null;
                    lastFrame = frame;
                    trace.Record("present", frame.Session, frame.Generation, frame.PtsUs);
                    awake.SetPlaying(true);
                    Interlocked.Exchange(ref lastVideoPts, frame.PtsUs);
                    if (frame.Protected) Interlocked.Exchange(ref presentedRecoveryKey, frame.PtsUs);
                    presentedFrame = (frame.Session, frame.Generation, frame.PtsUs, revision);
                    first = Interlocked.Exchange(ref rendered, 1) == 0;
                }
                else ServicePendingRedraw();
            }
            // Diagnostics sample cached audio progress; scheduling never waits on native audio.
            if (presentedFrame is { } sample &&
                audio?.CachedPosition is { ContentFrames: > 0, PtsUs: { } audioPts } position)
            {
                lock (renderGate)
                {
                    if (sample.Revision == mailbox.Revision && !token.IsCancellationRequested)
                        RecordAvTiming(sample.Session, sample.Generation, sample.PtsUs, audioPts, position.ContentFrames);
                }
            }
            if (first) diagnosticStatus("Playing: first hardware-decoded D3D11 surface presented" +
                (audio is null ? " (video only)." : " with low-latency audio recovery.")).AsTask().GetAwaiter().GetResult();
        }
    }

    private bool IsAudioLedFrameDue(VideoFrame frame)
    {
        var audioClock = audio?.PlayedSourceVideoClock;
        var decisionAt = videoTimeline.Now;
        var position = audioClock?.Position(decisionAt);
        var due = frame.Protected || position is { } pts && frame.PtsUs <= pts;
        clockTestDiagnostics?.ObserveVideo(frame.PtsUs, frame.Protected, audioClock?.Raw, decisionAt, due, position);
        if (!due)
            RetainFollowingOnFrameAhead(frame.AdmissionOwner, position is not null ? audioClock : null);
        return due;
    }

    private bool TryAdmitAudioLedFrame(VideoFrame frame, out AudioLedVideoClock? admittedClock)
    {
        admittedClock = null;
        AudioLedVideoClock? frameAhead = null;
        var admitted = frame.AdmissionOwner is { } owner &&
            presentationAdmission!.TryAdmitPicture(owner, frame.PtsUs, frame.Protected,
                () => videoTimeline.Now, out admittedClock, out frameAhead);
        if (!admitted) RetainFollowingOnFrameAhead(frame.AdmissionOwner, frameAhead);
        return admitted;
    }

    private void RetainFollowingOnFrameAhead(object? owner, AudioLedVideoClock? frameAhead)
    {
        if (frameAhead is not null && Volatile.Read(ref followingAudio) is { } followed &&
            ReferenceEquals(followed.VideoOwner, owner) && ReferenceEquals(followed.AudioEpoch, frameAhead.Raw.Epoch) &&
            ReferenceEquals(followed.Continuity, frameAhead.Continuity) &&
            VideoClock == VideoClockStatus.FollowingAudio) return;
        Volatile.Write(ref followingAudio, null);
    }

    private void RecordAudioLedPresentation(object? owner, AudioLedVideoClock? admittedClock, bool protectedPicture)
    {
        AudioLedPresentation? presentation = estimatedAudioLed && !protectedPicture && owner is not null && admittedClock is not null
            ? new(owner, admittedClock.Raw.Epoch, admittedClock.Continuity) : null;
        Volatile.Write(ref followingAudio, presentation);
        if (presentation is not null && presentationAdmission is { } admission)
            clockTestDiagnostics?.ObserveAudioLedPresentation(admission, presentation.VideoOwner, presentation.AudioEpoch,
                presentation.Continuity);
    }

    private void ServicePendingRedraw()
    {
        if (!presenter.HasPendingRedraw || lastFrame is null) return;
        trace.Stage("render_begin", timingSession, configuredGeneration, lastFrame.PtsUs, "redraw");
        if (trace.ReadinessActive)
            presenter.Redraw(lastFrame.Surface, (stage, reason) =>
                trace.ReadinessStage(stage, timingSession, configuredGeneration, lastFrame.PtsUs, reason));
        else
            presenter.Redraw(lastFrame.Surface);
        trace.Stage("render_end", timingSession, configuredGeneration, lastFrame.PtsUs, presenter.LastRenderOutcome);
    }

    private VideoFrame? TakeAudioLedSuccessor(VideoFrame held, out long revision) =>
        mailbox.TakeIf(candidate => CanReplaceAudioLed(held, candidate), out revision);

    private bool CanCoalesceAudioLed(VideoFrame pending, VideoFrame candidate) =>
        !pending.Protected && !candidate.Protected && CanReplaceAudioLed(pending, candidate);

    private bool CanReplaceAudioLed(VideoFrame held, VideoFrame candidate) =>
        held.AdmissionOwner is { } owner && ReferenceEquals(owner, candidate.AdmissionOwner) &&
        presentationAdmission!.TryAuthorizeCatchup(owner, held.PtsUs, candidate.Protected ? null : candidate.PtsUs,
            () => videoTimeline.Now);

    private int WaitForRender(CancellationToken token, int delay, bool readinessEligible)
    {
        if (trace.ReadinessActive)
            trace.ReadinessStage("render_wait", Interlocked.Read(ref timingSession),
                Volatile.Read(ref configuredGeneration), -1, $"timeoutMs={delay};pending={mailbox.HasPending}");
        return presenter.WaitForRender(renderWake, token.WaitHandle, delay, readinessEligible,
            trace.ReadinessActive ? () =>
                trace.ReadinessStage("readiness_signal", Interlocked.Read(ref timingSession),
                    Volatile.Read(ref configuredGeneration), -1, mailbox.HasPending ? "pending" : "idle")
                : null);
    }

    private void RecordAvTiming(long session, uint generation, long videoPts, long audioPts, long contentFrames)
    {
        var signedSkew = videoPts - audioPts;
        MediaTiming.Record(MediaStage.VideoPresent, session, 1, generation,
            videoPts, audioPts, contentFrames, signedSkew);
        var skew = Math.Abs(signedSkew);
        Interlocked.Exchange(ref statisticsPeakSkewUs, Math.Max(Interlocked.Read(ref statisticsPeakSkewUs), skew));
        var timing = new AvTimingSample(generation, videoPts, audioPts,
            contentFrames, signedSkew, Environment.TickCount64);
        Volatile.Write(ref lastAvTiming, timing);
        if (skew > maximumAvSkewUs) Volatile.Write(ref maximumAvTiming, timing);
        maximumAvSkewUs = Math.Max(maximumAvSkewUs, skew);
        firstVideoPresentationPts ??= videoPts;
        if (videoPts - firstVideoPresentationPts.Value >= 1_000_000)
            maximumSteadySkewUs = Math.Max(maximumSteadySkewUs, skew);
        Interlocked.Increment(ref avMeasurements);
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref statisticsConfiguration, null);
        var failures = new List<(Exception Error, uint Track, uint Generation, ReceiverTelemetryRetirementResource Resource, long AtNs)>();
        FreezeCausal(configuredGeneration, 1, TelemetryNow());
        void Failed(Exception error, uint track, ReceiverTelemetryRetirementResource resource) =>
            failures.Add((error, track, track == 2 ? audio?.TelemetryGeneration ?? 0 : configuredGeneration, resource, TelemetryNow()));
        void Retire(Action retire, ReceiverTelemetryRetirementResource resource)
        {
            try { retire(); }
            catch (Exception error) { Failed(error, 1, resource); }
        }
        BeginSessionStop();
        lock (renderLifecycleGate)
            Retire(() => renderCancellation.Cancel(), ReceiverTelemetryRetirementResource.Player);
        var audioRetirement = audio is null ? Task.CompletedTask : Task.Run(async () => await audio.DisposeAsync());
        try { await ObserveRenderTaskAsync(renderTask, requireReported: true); }
        catch (Exception error) { Failed(error, 1, ReceiverTelemetryRetirementResource.Player); }
        try { await audioRetirement; }
        catch (Exception error) { Failed(error, 2, ReceiverTelemetryRetirementResource.Player); }
        try { await trace.DisposeAsync(); }
        catch (Exception error) { Failed(error, 1, ReceiverTelemetryRetirementResource.Player); }
        try { await detach(); }
        catch (Exception error) { Failed(error, 1, ReceiverTelemetryRetirementResource.Player); }
        lock (decoderGate)
        lock (renderGate)
        {
            disposed = true;
            presentationAdmission?.Stop();
            Retire(() => mailbox.Reset("disposed", close: true), ReceiverTelemetryRetirementResource.Player);
            Retire(() => heldFrame?.Dispose(), ReceiverTelemetryRetirementResource.Output);
            heldFrame = null;
            Retire(() => lastFrame?.Dispose(), ReceiverTelemetryRetirementResource.Output);
            lastFrame = null;
            Retire(() =>
            {
                if (!decoderRetired) decoder.Dispose();
                decoderRetired = true;
            }, ReceiverTelemetryRetirementResource.Decoder);
            Retire(() => presenter.Dispose(), ReceiverTelemetryRetirementResource.Output);
            Retire(() => awake.Dispose(), ReceiverTelemetryRetirementResource.Player);
            Retire(() => renderWake.Dispose(), ReceiverTelemetryRetirementResource.Player);
            Retire(() => renderCancellation.Dispose(), ReceiverTelemetryRetirementResource.Player);
        }
        foreach (var failure in failures)
            telemetry?.ResourceRetirementFailed(failure.Track, failure.Generation, failure.AtNs, failure.Resource);
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0].Error).Throw();
        if (failures.Count > 1) throw new AggregateException("Installed video/audio retirement failed.", failures.Select(failure => failure.Error));
    }
}
