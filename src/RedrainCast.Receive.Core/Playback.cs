namespace RedrainCast.Receive.Core;

public sealed record ReceiverRecoveryState(long Session, uint Generation, uint ActiveGeneration, bool Recovering)
{
    public uint AudioGeneration { get; init; }
    public uint ActiveAudioGeneration { get; init; }
    public bool VideoRecovering { get; init; }
    public bool AudioRecovering { get; init; }
}

public sealed record AvTimingSample(uint Generation, long VideoPtsUs, long PlayedSourceAudioPtsUs,
    long PlayedSourceFrames, long SignedSkewUs, long ObservedAtMilliseconds);

public interface IPlaybackFactory
{
    string Description { get; }
    bool SupportsVideoRotation => false;
    bool SupportsStreamRecovery => false;
    bool SupportsAudioOnly => false;
    bool SupportsIndependentVideoClock => false;
    bool SupportsEstimatedAudioLed => false;
    bool SupportsWindowsEstimatedAudioLed => false;
    RedrainCast.Protocol.OptionalFeatureCapabilities OptionalFeatures =>
        RedrainCast.Protocol.OptionalFeatureCapabilities.None;
    RedrainCast.Protocol.ReceiverOptionCapabilities ReceiverOptions => RedrainCast.Protocol.ReceiverOptionCapabilities.None;
    RedrainCast.Protocol.HdrReceiverCapabilities HdrCapabilities => RedrainCast.Protocol.HdrReceiverCapabilities.None;
    ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken);
}

public interface IStreamRecoveryPlayback : IPlayback
{
    bool IsVideoWaitingForAudio => false;
    // Nonblocking fences: callers may hold recovery admission ownership.
    void FenceVideoAdmission() { }
    void FenceAudioPresentation() { }
    // Terminal loss is sticky for this playback session; recoverable epoch fences do not imply it.
    void MarkAudioLost() { }
    long? SourcePositionUs => null;
    // Played-audio source floor only; never video timing or detached-clock extrapolation.
    long? AudioRecoveryPositionUs => null;
    long? DecodedRecoveryKeyPtsUs { get; }
    // Decoded content written by this audio epoch; never inserted silence.
    long? FirstRecoverySourceAudioPtsUs { get; }
    long? PresentedRecoveryKeyPtsUs => null;
    // Historical estimated progress, not qualified native-presented source evidence.
    long? PresentedRecoverySourceAudioPtsUs => null;
    long? LegacyAudioLifecyclePositionPtsUs => PresentedRecoverySourceAudioPtsUs;
    ValueTask RetireRecoveryTrackAsync(uint track) =>
        ValueTask.FromException(new NotSupportedException("Playback cannot prove native track retirement."));
    ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token);
    void SetAudioRecoveryBootstrap(bool initial) =>
        throw new NotSupportedException("Playback cannot configure compressed audio bootstrap.");
    void SetAudioRecoveryCutoff(long cutoffPtsUs);
    void UpdateEncodedQueueDepth(uint track, int packets) { }
    void BeginTrackRecovery(uint track) { }
    void BeginSessionStop() { BeginTrackRecovery(1); BeginTrackRecovery(2); }
    void CheckTrackHealth(uint track) => CheckHealth();
    ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token);
    void SetRecoveryKey(long keyPtsUs);
}
public interface IPlayback : IAsyncDisposable
{
    RedrainCast.Protocol.OptionalFeatureCapabilities OptionalFeatures =>
        RedrainCast.Protocol.OptionalFeatureCapabilities.None;
    void CheckHealth() { }
    string Diagnostics => "";
    // The caller owns this worker-thread scope across configuration/native epoch changes.
    IDisposable? EnterTrack(uint track) => null;
    bool AffineMediaReaders => false;
    IDisposable? EnterMediaReader(uint track) => null;
    // Managed full-packet read completion, not kernel arrival or queue admission.
    void ObserveReceived(Packet packet) { }
    Action<VideoReadObservation>? VideoReadDiagnostics => null;
    // Encoded queue removal, before recovery filtering and native decode.
    void ObserveDequeued(Packet packet) { }
    void Observe(Packet packet) { }
    // Completion means the real resources exist, not merely that configuration was queued.
    ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken);
    ValueTask PresentAsync(Packet media, CancellationToken cancellationToken);
}

public interface IVideoPlaybackProgress
{
    bool HasPresentedVideo { get; }
    bool HasDecodedVideo => HasPresentedVideo;
    bool IsPresentationSuspended => false;
    // Override when current-generation presentation resets on reconfiguration.
    bool HasEverPresentedVideo => HasPresentedVideo;
}

public sealed class UnavailablePlaybackFactory : IPlaybackFactory
{
    public string Description => "Playback unavailable in this foundation build. Hardware-only decoding, GPU presentation and audio are not yet connected.";

    public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromException<IPlayback>(new ProtocolException(
            $"Requested {request.VideoCodec}/{request.AudioCodec ?? "audio off"} over TCP. " +
            Description + " No capture was accepted.", "UNSUPPORTED_CONFIG"));
}
