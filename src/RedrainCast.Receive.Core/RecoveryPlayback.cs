using RedrainCast.Protocol;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace RedrainCast.Receive.Core;

internal sealed partial class RecoveryPlayback : IPlayback, IVideoPlaybackProgress, IReceiverTelemetryPlayback
{
    private const string VideoRecoveryTimeoutMessage = "Video recovery exceeded its original ten-second deadline";

    internal static bool IsCanonicalVideoRecoveryTimeout(ProtocolException error) =>
        error.Code == "TIMEOUT" && error.Message == VideoRecoveryTimeoutMessage;

    public OptionalFeatureCapabilities OptionalFeatures => playback.OptionalFeatures;
    internal sealed class NativeFailure(Exception cause) : Exception(cause.Message, cause);
    private sealed class AttemptExpired(TimeoutException cause) : TimeoutException(cause.Message, cause);
    private sealed record ProofWriteResult(long At, bool Expired = false);
    private sealed class VideoProofWrite(Admission admission, uint generation)
    {
        public readonly Admission Admission = admission;
        public readonly uint Generation = generation;
        public ProofWriteResult? Result;
    }
    private sealed class Track
    {
        public readonly object Gate = new();
        public int Incarnation, ConfigurationIncarnation;
        public uint Generation, Active;
        public bool Ready, ReadyWritten, Discard, Complete, KeySent, Restart, AwaitingLane, NativeOwned;
        public bool Quarantined;
        public bool Established;
        public VideoProofWrite? VideoCompletion;
        public string? TerminalAudioCode;
        public bool DeferredAudio, AudioCommitted;
        public string? AudioReadyNonce;
        public AudioRecoveryCommit? AudioCommit;
        public bool AudioBootstrapApplied, FirstCommittedAudioPending;
        public Task? Proof;
        public long Key = -1, Cutoff = -1, LastPts = -1, LastReset = long.MinValue;
        public long ReadyAt;
        public Packet? Configuration;
        public RecoveryDeadline Deadline = new();
        public RecoveryDeadline Startup = new();
        public RecoveryDeadline Setup = new();
        public CancellationTokenSource Epoch = new();
        public TaskCompletionSource ReadyPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AudioCommitPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly HashSet<Task> Jobs = [];
        public readonly HashSet<Task> HealthJobs = [];
        public readonly SemaphoreSlim Lane = new(1);
        public Task Retirement = Task.CompletedTask;
        public long OperationId;
    }

    private sealed record Admission(int Incarnation, object Epoch, CancellationToken Token);
    private readonly ConditionalWeakTable<Packet, Admission> admissions = new();
    private readonly ConditionalWeakTable<ProtocolException, Packet> audioWaitAdmissionFailures = new();
    private readonly ConditionalWeakTable<Packet, VideoProofWrite> videoProofWrites = new();
    private readonly object disposalGate = new();
    private Task? disposal;
    private readonly object videoAdmission = new();
    private readonly Track[] tracks = [new(), new()];
    private readonly IStreamRecoveryPlayback playback;
    private readonly CastRequest request;
    private readonly ReceiveQueue queue;
    private readonly Func<Packet, CancellationToken, Task> send;
    private readonly Action<string> diagnostic;
    private readonly ReceiverClockTestDiagnostics? clockTestDiagnostics;
    private readonly long session;
    private readonly Func<long> now;
    private readonly Action<string, byte[], int, int, HdrVideoFormat?> validateVideo;
    private readonly Func<string, byte[], byte[], bool> validateVideoFrame;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationTokenRegistration stopping;
    private AudioFormat? audioFormat;
    private bool audioStarted;
    private volatile bool disposed;
    private Exception? failure;
    private IReceiverMediaTelemetrySink? telemetry;
    public void AttachTelemetry(IReceiverMediaTelemetrySink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        telemetry = sink;
        queue.AttachTelemetry(sink);
        (playback as IReceiverTelemetryPlayback)?.AttachTelemetry(sink);
    }
    private void FreezeCausal(uint generation, uint track, long atNs)
    {
        if (playback is IReceiverTelemetryCausalPlayback causal)
            causal.FreezeCausal(generation, track, atNs);
        else
            telemetry?.FreezeCausal(generation, track, atNs);
    }
    private static long TelemetryNow() => (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000_000 /
        System.Diagnostics.Stopwatch.Frequency);

    public ReceiverRecoveryState State
    {
        get
        {
            uint videoGeneration = 0, activeVideo = 0, audioGeneration = 0, activeAudio = 0;
            bool videoPending = false, audioPending = false, pending = false;
            foreach (var id in request.Tracks)
            {
                var track = tracks[id - 1];
                lock (track.Gate)
                {
                    pending |= track.Setup.Pending || track.Deadline.Pending || track.Startup.Pending || track.AwaitingLane;
                    if (id == 1) { videoGeneration = track.Generation; activeVideo = track.Active; videoPending = track.Deadline.Pending || track.Startup.Pending || track.AwaitingLane; }
                    else { audioGeneration = track.Generation; activeAudio = track.Active; audioPending = track.Deadline.Pending || track.Startup.Pending || track.AwaitingLane; }
                }
            }
            return new(session, videoGeneration, activeVideo, !disposed && !lifetime.IsCancellationRequested && pending)
            {
                AudioGeneration = audioGeneration, ActiveAudioGeneration = activeAudio,
                VideoRecovering = videoPending, AudioRecovering = audioPending
            };
        }
    }

    public bool HasPresentedVideo => (playback as IVideoPlaybackProgress)?.HasPresentedVideo ?? false;
    public bool HasDecodedVideo => (playback as IVideoPlaybackProgress)?.HasDecodedVideo ?? false;
    public bool HasEverPresentedVideo => (playback as IVideoPlaybackProgress)?.HasEverPresentedVideo ?? false;
    public bool IsPresentationSuspended => (playback as IVideoPlaybackProgress)?.IsPresentationSuspended ?? false;
    public long VideoReadyAtMilliseconds { get { lock (tracks[0].Gate) return tracks[0].ReadyAt; } }
    internal bool VideoRecovering { get { lock (tracks[0].Gate) return tracks[0].Deadline.Pending || tracks[0].AwaitingLane; } }
    public string Diagnostics
    {
        get
        {
            var rows = tracks.Select((track, index) =>
            {
                lock (track.Gate)
                {
                    var audioCompletion = index == 1
                        ? $" audioCompletion={(track.DeferredAudio ? "decoded-output-lifecycle" : track.Complete ? "legacy-lifecycle" : "pending")} audioTerminalFailure={track.TerminalAudioCode ?? "none"}"
                        : "";
                    return $"recovery track={index + 1} incarnation={track.Incarnation} generation={track.Generation} active={track.Active} ready={track.Ready} discard={track.Discard} complete={track.Complete}{audioCompletion}";
                }
            });
            var state = string.Join("; ", rows) + "; ";
#if DEBUG
            state += $"localVideoCut={VideoCutSnapshot}; ";
#endif
            return state + playback.Diagnostics;
        }
    }

    public RecoveryPlayback(IPlaybackFactory factory, CastRequest request, IPlayback initial, ReceiveQueue queue,
        long session, Func<Packet, CancellationToken, Task> send, Action<string> diagnostic, CancellationToken token,
        Func<long>? milliseconds = null,
        Action<string, byte[], int, int, HdrVideoFormat?>? validateVideo = null,
        Func<string, byte[], byte[], bool>? validateVideoFrame = null,
        ReceiverClockTestDiagnostics? clockTestDiagnostics = null)
    {
        this.request = request; this.queue = queue; this.session = session; this.send = send;
        this.diagnostic = diagnostic;
        this.clockTestDiagnostics = clockTestDiagnostics;
        now = milliseconds ?? (() => Environment.TickCount64);
        this.validateVideo = validateVideo ?? CodecConfiguration.ValidateVideo;
        this.validateVideoFrame = validateVideoFrame ?? CodecConfiguration.ValidateVideoFrame;
        playback = initial as IStreamRecoveryPlayback ??
            throw new ProtocolException("Playback advertised recovery without track-local native/proof support.", "UNSUPPORTED_CONFIG");
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        stopping = lifetime.Token.Register(playback.BeginSessionStop);
#if DEBUG
        InitializeVideoCut();
#endif
    }

    public void BeginSetup()
    {
        foreach (var id in request.Tracks)
        {
            var track = tracks[id - 1];
            lock (track.Gate)
            {
                if (disposed || lifetime.IsCancellationRequested) return;
                track.Setup.Begin(now());
            }
        }
    }

    public bool BeginLane(uint id, int incarnation)
    {
        JsonObject.Require(request.Tracks.Contains(id), "Recovery track was not enabled.");
        JsonObject.Require(incarnation > 0, "Lane incarnation requires a positive signed-int32 integer.");
        using var observations = queue.DeferTelemetry();
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || incarnation <= track.Incarnation) return false;
            if (track.TerminalAudioCode is { } terminalCode)
                throw new ProtocolException("Audio recovery is unavailable for this session.", terminalCode);
            if (id == 1) CheckVideoRecoveryDeadlineLocked(track);
            if (id == 2)
            {
                try { track.Deadline.Check(now()); }
                catch (TimeoutException)
                {
                    CheckRecoveryHealth(id);
                    throw new ProtocolException("Audio recovery exceeded its original deadline.", "TIMEOUT");
                }
            }
            if (track.Quarantined || track.Retirement.IsFaulted)
                throw new ProtocolException("Native track retirement is unavailable for this session.",
                    id == 2 ? "AUDIO_FAILED" : "DECODER_FAILED");
            if (track.NativeOwned && !track.Retirement.IsCompleted)
                throw new ProtocolException("Native track retirement has not completed.", "BUSY");
            RetireEpoch(track, track.Generation > 0 ? id : null);
            track.Incarnation = incarnation;
            track.AwaitingLane = false;
            track.Setup = new();
            track.Setup.Begin(now());
            track.Startup = new();
            if (id == 1 && !track.Established) track.Deadline = new();
            track.Ready = track.ReadyWritten = track.Complete = track.KeySent = false;
            track.Discard = false;
            track.Key = -1;
            if (track.Generation > 0) track.Deadline.Begin(now());
            queue.DiscardQueuedMedia(id);
            if (id == 2) audioStarted = false;
            clockTestDiagnostics?.LaneAdmitted(id, incarnation);
            return true;
        }
    }

    public bool Admit(Packet packet, int incarnation)
    {
        using var observations = queue.DeferTelemetry();
        JsonObject.Require(request.Tracks.Contains(packet.Track), "Recovery track was not enabled.");
        if (packet.Track != 1) return AdmitCore(packet, incarnation);
        lock (videoAdmission)
        {
            Packet? configuration = null;
            CancellationTokenSource? epoch = null;
            lock (tracks[0].Gate)
            {
                if (disposed || lifetime.IsCancellationRequested) return false;
                var track = tracks[0];
                if (!CurrentLane(track, incarnation) || track.AwaitingLane || track.Quarantined ||
                    track.TerminalAudioCode is not null) return false;
                if (packet.Type == PacketType.StreamConfig)
                {
                    JsonObject.Require(request.Tracks.Contains(packet.Track), "Recovery track was not enabled.");
                    track.Setup.Check(now());
                    CheckTrackProgressDeadlinesLocked(track);
                    ValidateSourceConfiguration(packet, track);
                }
                else if (packet.Generation == track.Generation && packet.Generation > 0 &&
                    packet.PtsUs >= 0 && packet.PtsUs >= track.LastPts && !track.Discard &&
                    track.Ready && track.ReadyWritten && track.Key < 0 && (packet.Flags & 1) != 0)
                {
                    configuration = track.Configuration!;
                    epoch = track.Epoch;
                }
                else return AdmitCore(packet, incarnation);
            }

            if (packet.Type == PacketType.StreamConfig)
            {
                var json = packet.Object();
                JsonObject.Require(JsonObject.Text(json, "codec") == request.VideoCodec, "Video codec substitution is forbidden.");
                try { HdrVideoProtocol.RequireAcknowledgement(json, request.ColorFormat); }
                catch (FormatException error) { throw new ProtocolException(error.Message, "UNSUPPORTED_CONFIG"); }
                var buffers = CodecConfiguration.Buffers(json);
                validateVideo(request.VideoCodec, CodecConfiguration.VideoData(request.VideoCodec, buffers),
                    JsonObject.Number(json, "width"), JsonObject.Number(json, "height"), request.ColorFormat);
            }
            else
            {
                bool key;
                try
                {
                    var data = CodecConfiguration.VideoData(request.VideoCodec, CodecConfiguration.Buffers(configuration!.Object()));
                    key = validateVideoFrame(request.VideoCodec, packet.Payload, data);
                }
                catch (ProtocolException) when (VideoEpochRetired(epoch!)) { return false; }
                if (!key && VideoEpochRetired(epoch!)) return false;
                JsonObject.Require(key, "Recovery key is not a real random-access picture.");
            }
            return AdmitCore(packet, incarnation);
        }
    }

    public bool AdmitAudioControlCommit(Packet packet, int incarnation)
    {
        using var observations = queue.DeferTelemetry();
        JsonObject.Require(packet.Type == PacketType.AudioRecoveryCommit && packet.Track == 2,
            "Invalid audio recovery control packet.");
        var track = tracks[1];
        lock (track.Gate)
        {
            JsonObject.Require(incarnation <= track.Incarnation && packet.Generation <= track.Generation,
                "Audio recovery commit is ahead of the current lane.");
            if (!IsCurrentAudioControlCommit(track, packet, incarnation)) return false;
            try { return Admit(packet, incarnation); }
            catch (TimeoutException)
            {
                CheckRecoveryHealth(2);
                return false;
            }
        }
    }

    internal async ValueTask<bool> AdmitAudioControlCommitAsync(Packet packet, int incarnation, CancellationToken token)
    {
        JsonObject.Require(packet.Type == PacketType.AudioRecoveryCommit && packet.Track == 2,
            "Invalid audio recovery control packet.");
        var track = tracks[1];
        CancellationTokenSource epoch;
        lock (track.Gate)
        {
            JsonObject.Require(incarnation <= track.Incarnation && packet.Generation <= track.Generation,
                "Audio recovery commit is ahead of the current lane.");
            if (!IsCurrentAudioControlCommit(track, packet, incarnation)) return false;
            epoch = track.Epoch;
        }
        try { await WaitForReadyPublicationCoreAsync(packet, incarnation, token, epoch); }
        catch (TimeoutException)
        {
            using var observations = queue.DeferTelemetry();
            lock (track.Gate)
            {
                if (!ReferenceEquals(track.Epoch, epoch) || !IsCurrentAudioControlCommit(track, packet, incarnation))
                    return false;
                CheckRecoveryHealth(2);
                return false;
            }
        }
        using (queue.DeferTelemetry())
        lock (track.Gate)
            return ReferenceEquals(track.Epoch, epoch) && IsCurrentAudioControlCommit(track, packet, incarnation) &&
                AdmitAudioControlCommit(packet, incarnation);
    }

    private bool IsCurrentAudioControlCommit(Track track, Packet packet, int incarnation) =>
        !disposed && !lifetime.IsCancellationRequested && CurrentLane(track, incarnation) &&
        packet.Generation == track.Generation && !track.Discard && !track.AwaitingLane &&
        !track.Quarantined && track.TerminalAudioCode is null;

    private bool VideoEpochRetired(CancellationTokenSource epoch)
    {
        lock (tracks[0].Gate) return disposed || lifetime.IsCancellationRequested || tracks[0].Discard ||
            !ReferenceEquals(tracks[0].Epoch, epoch);
    }

    private static bool CurrentLane(Track track, int incarnation) =>
        incarnation > 0 && incarnation == track.Incarnation;

    private void ValidateSourceConfiguration(Packet packet, Track track)
    {
        var json = packet.Object();
        var incarnation = JsonObject.Number(json, "incarnation");
        JsonObject.Require(incarnation > 0 && incarnation == track.Incarnation &&
            json.GetProperty("incarnation").GetRawText().IndexOfAny(['.', 'e', 'E']) < 0,
            "Configuration incarnation does not match its media lane.");
        JsonObject.Require(packet.Generation > 0 && packet.Generation <= int.MaxValue &&
            packet.Generation >= track.Generation, "Source generation moved backwards, wrapped or is invalid.");
        JsonObject.Require(!request.WindowsEstimatedAudioLed || packet.Track != 2 || track.Generation == 0 ||
            packet.Generation == track.Generation, "Windows audio source restarts require a new cast.", "UNSUPPORTED_CONFIG");
        if (packet.Track == 2)
            JsonObject.Require(track.ConfigurationIncarnation != track.Incarnation,
                "Only one audio configuration is permitted per media lane.");
        if (packet.Generation == track.Generation)
        {
            JsonObject.Require(track.Configuration is not null &&
                SameSourceConfiguration(track.Configuration, packet), "Source generation replay changed its configuration.");
            JsonObject.Require(track.ConfigurationIncarnation != track.Incarnation,
                "Duplicate configuration on an active lane.");
        }
    }

    private static bool SameSourceConfiguration(Packet before, Packet after)
    {
        var first = before.Object().EnumerateObject().Where(member => member.Name is not ("recoveryPtsUs" or "incarnation" or "audioRecovery"))
            .OrderBy(member => member.Name, StringComparer.Ordinal).ToArray();
        var second = after.Object().EnumerateObject().Where(member => member.Name is not ("recoveryPtsUs" or "incarnation" or "audioRecovery"))
            .OrderBy(member => member.Name, StringComparer.Ordinal).ToArray();
        return first.Length == second.Length && first.Zip(second).All(pair =>
            pair.First.Name == pair.Second.Name &&
            System.Text.Json.JsonElement.DeepEquals(pair.First.Value, pair.Second.Value));
    }

    private void Bind(Packet packet, Track track) =>
        admissions.Add(packet, new(track.Incarnation, track.Epoch, track.Epoch.Token));

    private bool IsCurrentPacket(Packet packet, Track track) =>
        admissions.TryGetValue(packet, out var admitted) && admitted.Incarnation == track.Incarnation &&
        ReferenceEquals(admitted.Epoch, track.Epoch) && !admitted.Token.IsCancellationRequested;

    private bool AdmitCore(Packet packet, int incarnation)
    {
        using var observations = queue.DeferTelemetry();
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested) return false;
            JsonObject.Require(request.Tracks.Contains(packet.Track), "Recovery track was not enabled.");
            if (!CurrentLane(track, incarnation) || track.AwaitingLane || track.Quarantined ||
                track.TerminalAudioCode is not null) return false;
            track.Setup.Check(now());
            CheckTrackProgressDeadlinesLocked(track);
            if (packet.Type == PacketType.StreamConfig)
            {
                ValidateSourceConfiguration(packet, track);
                if (packet.Track == 1)
                    JsonObject.Require(!packet.Object().TryGetProperty("audioRecovery", out _),
                        "Video configuration cannot declare audio recovery.");
                if (packet.Track == 2)
                {
                    var json = packet.Object();
                    var format = AudioFormat.Parse(json, request.AudioCodec!, request.EstimatedAudioLed,
                        request.WindowsEstimatedAudioLed);
                    var compressed = format.Codec != "raw";
                    if (track.Generation > 0 || incarnation > 1) track.Deadline.Begin(now());
                    var deferred = json.TryGetProperty("audioRecovery", out var mode);
                    JsonObject.Require(deferred == compressed && (!deferred ||
                        mode.ValueKind == System.Text.Json.JsonValueKind.String &&
                        mode.GetString() == "deferred-v1" && !json.TryGetProperty("recoveryPtsUs", out _)),
                        "Invalid compressed audio recovery mode.");
                    track.DeferredAudio = deferred;
                    track.AudioCommitted = false;
                    track.AudioReadyNonce = null;
                    track.AudioCommit = null;
                    track.AudioBootstrapApplied = false;
                    track.FirstCommittedAudioPending = false;
                    if (audioFormat is { } before)
                        JsonObject.Require(format with { Configuration = before.Configuration,
                            EstimatedSourcePcmOriginUs = before.EstimatedSourcePcmOriginUs,
                            SourcePrimingFrames = before.SourcePrimingFrames } == before &&
                            format.Configuration.AsSpan().SequenceEqual(before.Configuration),
                            "Audio format changes require a new session.", "UNSUPPORTED_CONFIG");
                    audioFormat = format;
                    try
                    {
                        track.Cutoff = json.TryGetProperty("recoveryPtsUs", out _)
                            ? StreamRecovery.Timestamp(json, "recoveryPtsUs") : -1;
                    }
                    catch (FormatException error) { throw new ProtocolException(error.Message); }
                    audioStarted = false;
                }
                RetireEpoch(track, track.Generation > 0 ? packet.Track : null);
                track.Generation = packet.Generation; track.Ready = false; track.ReadyWritten = false; track.Discard = false;
                track.Complete = false; track.KeySent = false; track.Key = -1; track.LastPts = -1;
                track.Configuration = packet;
                track.ConfigurationIncarnation = incarnation;
                if (track.Active > 0) track.Deadline.Begin(now());
                queue.DiscardQueuedMedia(packet.Track);
                Bind(packet, track);
                return true;
            }
            JsonObject.Require(packet.Generation > 0 && packet.Generation <= track.Generation, "Future/unknown recovery media generation.");
            if (packet.Type == PacketType.AudioRecoveryCommit)
            {
                if (packet.Generation < track.Generation) return false;
                var json = packet.Object();
                AudioRecoveryCommit commit;
                try { commit = StreamRecovery.ParseAudioRecoveryCommit(json); }
                catch (FormatException error) { throw new ProtocolException(error.Message); }
                JsonObject.Require(packet.Track == 2 && track.DeferredAudio && !track.AudioCommitted &&
                    track.Ready && track.ReadyWritten && !track.Discard &&
                    commit.Incarnation == incarnation && commit.ReadyNonce == track.AudioReadyNonce,
                    "Invalid or duplicate audio recovery commit.");
                track.AudioCommit = commit;
                track.AudioCommitted = true;
                track.FirstCommittedAudioPending = true;
                track.AudioCommitPublished.TrySetResult();
                return true;
            }
            JsonObject.Require(packet.PtsUs >= 0, "Invalid recovery media PTS.");
            if (packet.Generation < track.Generation)
            {
                return false;
            }
            JsonObject.Require(packet.Track == 2 && request.AudioCodec == "opus" || packet.PtsUs >= track.LastPts,
                "Recovery media timestamps moved backwards.");
            track.LastPts = packet.PtsUs;
            if (packet.Track == 2) _ = Frames(packet);
            if (track.Discard) return false;
            JsonObject.Require(track.Ready && track.ReadyWritten, "Media arrived before its receiver readiness.");
            JsonObject.Require(packet.Track != 2 || !track.DeferredAudio || track.AudioCommitted,
                "Compressed recovery audio arrived before its commit.");
            if (packet.Track == 2 && track.FirstCommittedAudioPending)
            {
                JsonObject.Require(packet.PtsUs == track.AudioCommit!.RecoveryPtsUs,
                    "First compressed audio packet does not match the recovery commit.");
                track.FirstCommittedAudioPending = false;
            }
            if (packet.Track == 1 && track.Key < 0)
            {
                if ((packet.Flags & 1) == 0) return false;
                track.Key = packet.PtsUs;
            }
            Bind(packet, track);
            return true;
        }
    }

    public bool Enqueue(Packet packet) => TryEnqueue(packet, false, out _);

    public ValueTask<bool> EnqueueAsync(Packet packet, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!TryEnqueue(packet, true, out var waiting)) return ValueTask.FromResult(false);
        return waiting is { } pending
            ? new(WaitForAdmissionAsync(packet, pending, token)) : ValueTask.FromResult(true);
    }

    private bool TryEnqueue(Packet packet, bool waitForCapacity, out ReceiveQueue.AdmissionWait? waiting)
    {
        waiting = null;
        using var observations = queue.DeferTelemetry();
        JsonObject.Require(request.Tracks.Contains(packet.Track), "Recovery track was not enabled.");
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || track.Discard || !IsCurrentPacket(packet, track)) return false;
#if DEBUG
            if (packet.Track == 1 && Wire.IsMedia(packet.Type))
            {
                if (videoCut?.Expired == true) { RestoreVideoCut("Diagnostic lease expired at receive boundary."); return false; }
                if (videoCut?.Receive(packet) == true) return false;
            }
#endif
            if (waitForCapacity) waiting = queue.AddOrWait(packet);
            else queue.Add(packet);
            return true;
        }
    }

    private async Task<bool> WaitForAdmissionAsync(Packet packet, ReceiveQueue.AdmissionWait waiting,
        CancellationToken token)
    {
        var admission = admissions.GetValue(packet,
            _ => throw new InvalidOperationException("Waiting media lacks its admission."));
        var track = tracks[packet.Track - 1];
        var until = Environment.TickCount64 + 500;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token, admission.Token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            while (true)
            {
                try { await waiting.SpaceChanged.WaitAsync(deadline.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                    !lifetime.IsCancellationRequested && !admission.Token.IsCancellationRequested)
                {
                    using var observations = queue.DeferTelemetry();
                    lock (track.Gate)
                    {
                        if (disposed || track.Discard || !IsCurrentPacket(packet, track)) return false;
                        queue.Reject(packet, waiting);
                    }
                    throw AdmissionError(packet, waiting.Error);
                }
                token.ThrowIfCancellationRequested();
                using (queue.DeferTelemetry())
                lock (track.Gate)
                {
                    if (disposed || lifetime.IsCancellationRequested || track.Discard ||
                        !IsCurrentPacket(packet, track)) return false;
                    if (deadline.IsCancellationRequested || Environment.TickCount64 >= until)
                    {
                        queue.Reject(packet, waiting);
                        throw AdmissionError(packet, waiting.Error);
                    }
                    track.Setup.Check(now());
                    CheckTrackProgressDeadlinesLocked(track);
                    if (queue.AddOrWait(packet) is not { } next) return true;
                    waiting = next;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested &&
            (lifetime.IsCancellationRequested || admission.Token.IsCancellationRequested))
        {
            return false;
        }
    }

    private ProtocolException AdmissionError(Packet packet, ProtocolException error)
    {
        if (packet.Track != 1 || !request.EstimatedAudioLed || !playback.IsVideoWaitingForAudio) return error;
        var failure = new ProtocolException("Video queue admission expired while waiting for played audio. Cast stopped.", "INTERNAL");
        audioWaitAdmissionFailures.Add(failure, packet);
        return failure;
    }

    internal bool IsAudioWaitAdmissionFailure(ProtocolException error) =>
        audioWaitAdmissionFailures.TryGetValue(error, out _);

    internal bool TryClaimAudioWaitAdmissionFailure(ProtocolException error, int incarnation, Func<bool> claim,
        out ProtocolException selectedFailure)
    {
        selectedFailure = error;
        if (!audioWaitAdmissionFailures.TryGetValue(error, out var packet)) return false;
        var track = tracks[0];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || !CurrentLane(track, incarnation) ||
                track.Discard || !IsCurrentPacket(packet, track)) return false;
            try { CheckVideoRecoveryDeadlineLocked(track); }
            catch (ProtocolException expired) when (IsCanonicalVideoRecoveryTimeout(expired))
            {
                selectedFailure = expired;
            }
            // Only claim the session's one-time failure latch here; delivery/native work follows outside the gate.
            return claim();
        }
    }

    public ValueTask WaitForReadyPublicationAsync(Packet packet, int incarnation, CancellationToken token) =>
        WaitForReadyPublicationCoreAsync(packet, incarnation, token, null);

    private async ValueTask WaitForReadyPublicationCoreAsync(Packet packet, int incarnation, CancellationToken token,
        CancellationTokenSource? expectedEpoch)
    {
        Task? pending = null;
        CancellationTokenSource? epoch = null;
        long remaining = 0;
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (expectedEpoch is not null && (!ReferenceEquals(track.Epoch, expectedEpoch) ||
                !IsCurrentAudioControlCommit(track, packet, incarnation))) return;
            if (CurrentLane(track, incarnation) && track.Ready && !track.ReadyWritten &&
                packet.Type != PacketType.StreamConfig)
            {
                var at = now();
                track.Setup.Check(at);
                CheckTrackProgressDeadlinesLocked(track, at);
                remaining = Math.Min(track.Setup.RemainingMilliseconds(at),
                    Math.Min(track.Startup.RemainingMilliseconds(at), track.Deadline.RemainingMilliseconds(at)));
                pending = track.ReadyPublished.Task;
                epoch = track.Epoch;
            }
        }
        if (pending is null) return;
        try { await pending.WaitAsync(TimeSpan.FromMilliseconds(remaining), token); }
        catch (TimeoutException)
        {
            using var observations = queue.DeferTelemetry();
            lock (track.Gate)
            {
                if (disposed || lifetime.IsCancellationRequested || !CurrentLane(track, incarnation) ||
                    !ReferenceEquals(track.Epoch, epoch) || track.Discard) return;
                CheckRecoveryHealth(packet.Track);
            }
            throw;
        }
        lock (track.Gate)
        {
            if (!CurrentLane(track, incarnation) || !ReferenceEquals(track.Epoch, epoch) || track.Discard) return;
            var at = now();
            track.Setup.Check(at);
            CheckTrackProgressDeadlinesLocked(track, at);
        }
    }

    public async ValueTask<bool> WaitForAudioCommitAsync(Packet packet, int incarnation, CancellationToken token)
    {
        Task pending;
        CancellationTokenSource epoch;
        long remaining;
        var track = tracks[1];
        lock (track.Gate)
        {
            if (!CurrentLane(track, incarnation) || track.Discard ||
                packet.Generation != track.Generation) return false;
            if (!track.DeferredAudio || track.AudioCommitted) return true;
            var at = now();
            track.Setup.Check(at);
            CheckTrackProgressDeadlinesLocked(track, at);
            remaining = Math.Min(track.Setup.RemainingMilliseconds(at),
                Math.Min(track.Startup.RemainingMilliseconds(at), track.Deadline.RemainingMilliseconds(at)));
            pending = track.AudioCommitPublished.Task;
            epoch = track.Epoch;
        }
        try { await pending.WaitAsync(TimeSpan.FromMilliseconds(remaining), token); }
        catch (TimeoutException)
        {
            CheckRecoveryHealth(2);
            throw;
        }
        lock (track.Gate)
            return CurrentLane(track, incarnation) && ReferenceEquals(track.Epoch, epoch) &&
                !track.Discard && track.AudioCommitted && packet.Generation == track.Generation;
    }

    public bool RetireLane(uint id, int incarnation)
    {
        JsonObject.Require(request.Tracks.Contains(id), "Recovery track was not enabled.");
        using var observations = queue.DeferTelemetry();
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || !CurrentLane(track, incarnation) || track.Discard) return false;
            if (id == 1) CheckVideoRecoveryDeadlineLocked(track);
            track.Discard = true;
            track.AwaitingLane = true;
            track.Ready = track.ReadyWritten = false;
            RetireEpoch(track, track.Generation > 0 ? id : null);
            track.Deadline.Begin(now());
            queue.DiscardQueuedMedia(id);
            if (id == 2) audioStarted = false;
            return true;
        }
    }

    internal int RetiredLaneIncarnation(uint id)
    {
        var track = tracks[id - 1];
        lock (track.Gate) return track.Discard || track.Quarantined
            ? track.Incarnation : 0;
    }

    internal bool AcceptAudioTrackFailure(AudioTrackFailure failure)
    {
        using var observations = queue.DeferTelemetry();
        var track = tracks[1];
        lock (track.Gate)
        {
            if (failure.Incarnation < track.Incarnation ||
                failure.Incarnation == track.Incarnation && failure.Generation < track.Generation)
                return false;
            if (failure.Incarnation != track.Incarnation || failure.Generation != track.Generation ||
                track.ConfigurationIncarnation != track.Incarnation || track.Configuration is null)
                throw new ProtocolException("Audio track failure identifies an unaccepted configuration.");
            if (track.TerminalAudioCode is not null) return false;
            TerminalAudioFailureLocked(track, failure.Code, failure.Message, false);
            return true;
        }
    }

    private void TerminalAudioFailureLocked(Track track, string code, string message, bool notifyPeer)
    {
        if (track.TerminalAudioCode is not null) return;
        track.TerminalAudioCode = code;
        track.Discard = track.AwaitingLane = true;
        track.Ready = track.ReadyWritten = false;
        var incarnation = track.Incarnation;
        var generation = track.Generation;
        var accepted = track.ConfigurationIncarnation == incarnation && track.Configuration is not null && generation > 0;
        RetireEpoch(track, generation > 0 ? 2u : null);
        playback.MarkAudioLost();
        queue.DiscardQueuedMedia(2);
        audioStarted = false;
        queue.AfterMediaLocks(() => diagnostic($"Audio track permanently failed: {code}: {message}"));
        if (notifyPeer && accepted)
        {
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.AfterMediaLocks(() => admitted.TrySetResult());
            track.Jobs.Add(Task.Run(async () =>
            {
                await admitted.Task;
                try
                {
                    await send(Packet.Control(PacketType.Error, session,
                        JsonData.Object(("code", code), ("message", "Audio track recovery failed."), ("fatal", false),
                            ("track", 2), ("generation", checked((int)generation)), ("incarnation", incarnation))),
                        lifetime.Token);
                }
                catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException)
                {
                    diagnostic($"Audio track failure notification could not be delivered: {error.Message}");
                }
            }));
        }
    }

    internal Task TrackRetirementCompletion(uint id)
    {
        var track = tracks[id - 1];
        lock (track.Gate) return track.Retirement;
    }

    private static bool IsNativeFailure(Exception error) => error is not ProtocolException protocol ||
        protocol.Code is "DECODER_FAILED" or "AUDIO_FAILED" or "TIMEOUT";

    internal bool RetireNativeFailure(Packet packet, NativeFailure error)
    {
        using var observations = queue.DeferTelemetry();
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (!IsCurrentConfiguration(packet)) return false;
            var retired = RetireLane(packet.Track, track.Incarnation);
            if (retired) queue.AfterMediaLocks(() =>
                diagnostic($"Native track attempt failed: track={packet.Track}; {error.Message}"));
            return retired;
        }
    }

    internal bool RetireHealthFailure(uint id, CancellationToken epoch, Exception error)
    {
        using var observations = queue.DeferTelemetry();
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (!IsNativeFailure(error) || !IsCurrentPlaybackHealth(id, epoch)) return false;
            var retired = RetireLane(id, track.Incarnation);
            if (retired) queue.AfterMediaLocks(() =>
                diagnostic($"Native health attempt failed: track={id}; {error.GetType().Name}: {error.Message}"));
            return retired;
        }
    }

    public void Pressure(uint affectedTrack, int incarnation, string reason = "bounded receiver track queue pressure")
    {
        JsonObject.Require(request.Tracks.Contains(affectedTrack), "Recovery track was not enabled.");
        var track = tracks[affectedTrack - 1];
        using var observations = queue.DeferTelemetry();
        lock (track.Gate)
        {
            if (CurrentLane(track, incarnation)) Pressure(affectedTrack, reason);
        }
    }

    public bool Pressure(Packet packet, int incarnation, string reason)
    {
        JsonObject.Require(request.Tracks.Contains(packet.Track), "Recovery track was not enabled.");
        var track = tracks[packet.Track - 1];
        using var observations = queue.DeferTelemetry();
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || !CurrentLane(track, incarnation) ||
                track.Discard || !track.ReadyWritten || !IsCurrentPacket(packet, track)) return false;
            var observedAt = TelemetryNow();
            queue.AfterMediaLocks(() => FreezeCausal(packet.Generation, packet.Track, observedAt));
            Pressure(packet.Track, reason);
            return true;
        }
    }

    public void Pressure(uint affectedTrack, string reason = "bounded receiver track queue pressure")
    {
        using var observations = queue.DeferTelemetry();
        JsonObject.Require(request.Tracks.Contains(affectedTrack), "Recovery track was not enabled.");
        var track = tracks[affectedTrack - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || !track.ReadyWritten || track.Discard || track.Generation == 0) return;
            if (affectedTrack == 1) CheckVideoRecoveryDeadlineLocked(track);
            track.Discard = true; track.Ready = false;
            track.AwaitingLane = true;
            RetireEpoch(track, affectedTrack);
            track.Deadline.Begin(now());
            queue.DiscardQueuedMedia(affectedTrack);
            if (affectedTrack == 2) audioStarted = false;
            var message = $"Recovery requested: track={affectedTrack}, generation={track.Generation}, reason={reason}";
            queue.AfterMediaLocks(() => diagnostic(message));
            ScheduleRequest(track, affectedTrack);
        }
    }

    private void ScheduleRequest(Track track, uint id)
    {
        if (track.Generation == 0 || track.Incarnation == 0) return;
        var generation = track.Generation;
        var admission = new Admission(track.Incarnation, track.Epoch, track.Epoch.Token);
        track.Jobs.RemoveWhere(job => job.IsCompleted);
        track.Jobs.Add(Task.Run(() => SendRequestAsync(id, generation, admission)));
    }

    private void RetireEpoch(Track track, uint? affectedTrack)
    {
        if (request.EstimatedAudioLed && ReferenceEquals(track, tracks[0])) playback.FenceVideoAdmission();
        if (affectedTrack == 2 && request.EstimatedAudioLed) playback.FenceAudioPresentation();
#if DEBUG
        if (ReferenceEquals(track, tracks[0]))
            videoCut?.Restoring("Video lane/generation retired; coverage invalidated.");
#endif
        var epoch = track.Epoch;
        var previous = track.Retirement;
        var health = track.HealthJobs.ToArray();
        track.ReadyPublished.TrySetResult();
        track.ReadyPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        track.AudioCommitPublished.TrySetResult();
        track.AudioCommitPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        track.Epoch = new();
        track.Proof = null;
        track.VideoCompletion = null;
        var id = affectedTrack ?? (ReferenceEquals(track, tracks[0]) ? 1u : 2u);
        var generation = track.Generation;
        var operation = Interlocked.Increment(ref track.OperationId);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedAt = TelemetryNow();
        queue.AfterMediaLocks(() =>
        {
            if (generation > 0) FreezeCausal(generation, id, observedAt);
            admitted.TrySetResult();
        });
        track.Retirement = Task.Run(async () =>
        {
            await admitted.Task;
            telemetry?.RecoveryOperation(id, generation, operation, ReceiverTelemetryRecoveryPoint.Retire,
                ReceiverTelemetryOperationOutcome.Begin, TelemetryNow());
            var outcome = ReceiverTelemetryOperationOutcome.Complete;
            try
            {
                var cancellation = epoch.CancelAsync();
                Exception? retirementFailure = null;
                try { if (affectedTrack is { } affected) playback.BeginTrackRecovery(affected); }
                catch (Exception error) { retirementFailure = error; }
                var retirement = Task.WhenAll(previous, cancellation);
                try { await retirement; }
                catch (Exception error)
                {
                    var failure = retirement.Exception is { InnerExceptions.Count: > 1 } aggregate ? aggregate : error;
                    if (retirementFailure is not null)
                        throw new AggregateException("Track retirement and epoch cancellation failed.", retirementFailure, failure);
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }
                if (retirementFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retirementFailure).Throw();
                try { await Task.WhenAll(health); }
                catch (Exception error)
                {
                    diagnostic($"Retired native health observation failed: track={id}; {error.Message}");
                }
                if (affectedTrack is { } nativeTrack)
                {
                    await track.Lane.WaitAsync();
                    try
                    {
                        bool owned;
                        lock (track.Gate) owned = track.NativeOwned;
                        if (owned)
                        {
                            await playback.RetireRecoveryTrackAsync(nativeTrack);
                            lock (track.Gate) track.NativeOwned = false;
                        }
                    }
                    finally { track.Lane.Release(); }
                }
            }
            catch (Exception error)
            {
                outcome = ReceiverTelemetryOperationOutcome.Failed;
                telemetry?.ResourceRetirementFailed(id, generation, TelemetryNow());
                if (error is OperationCanceledException)
                    throw new IOException("Track retirement was canceled before completion.", error);
                throw;
            }
            finally
            {
                epoch.Dispose();
                telemetry?.RecoveryOperation(id, generation, operation, ReceiverTelemetryRecoveryPoint.Retire,
                    outcome, TelemetryNow());
            }
        });
    }

    private async Task SendRequestAsync(uint track, uint generation, Admission admission)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, admission.Token);
        try { await SendProofAsync(StreamRecovery.Request, track, generation, null, admission, linked.Token); }
        catch (ReceiverServer.ControlWriteRetiredException) { }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) when (!IsCurrent(track, admission, allowDiscard: true))
        {
            diagnostic($"Retired recovery request: track={track}, generation={generation}");
        }
        catch (Exception error) when (!lifetime.IsCancellationRequested)
        {
            Interlocked.CompareExchange(ref failure, error, null);
        }
    }

    public bool IsCurrentConfiguration(Packet packet)
    {
        if (!request.Tracks.Contains(packet.Track)) return false;
        var track = tracks[packet.Track - 1];
        lock (track.Gate) return !disposed && !lifetime.IsCancellationRequested && !track.Quarantined && !track.Discard &&
            packet.Generation == track.Generation && IsCurrentPacket(packet, track);
    }

    private bool IsCurrent(uint id, Admission admission, bool allowDiscard = false)
    {
        var track = tracks[id - 1];
        lock (track.Gate) return !disposed && !lifetime.IsCancellationRequested &&
            !track.Quarantined && track.Incarnation == admission.Incarnation && ReferenceEquals(track.Epoch, admission.Epoch) &&
            !admission.Token.IsCancellationRequested && (allowDiscard || !track.Discard);
    }

    public Packet CreateReady(Packet configuration)
    {
        JsonObject.Require(request.Tracks.Contains(configuration.Track), "Recovery track was not enabled.");
        var track = tracks[configuration.Track - 1];
        lock (track.Gate)
        {
            if (!IsCurrentConfiguration(configuration))
                throw new OperationCanceledException("READY belongs to a retired lane.", new CancellationToken(true));
            var body = JsonData.Object(("ok", true));
            body["incarnation"] = track.Incarnation;
            if (track.DeferredAudio)
            {
                track.AudioReadyNonce ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                body["readyNonce"] = track.AudioReadyNonce;
            }
            var ready = new Packet(PacketType.StreamReady, session, configuration.Track, configuration.Generation, -1, 0,
                JsonData.Bytes(body));
            Bind(ready, track);
            return ready;
        }
    }

    internal bool TryExpireQueuedControlWrite(Packet packet)
    {
        if (packet.Type is not (PacketType.StreamReady or PacketType.Status)) return false;
        using var observations = queue.DeferTelemetry();
        var id = packet.Track;
        var generation = packet.Generation;
        var requested = false;
        if (packet.Type == PacketType.Status)
        {
            var json = packet.Object();
            id = checked((uint)JsonObject.Number(json, "track"));
            generation = checked((uint)JsonObject.Number(json, "generation"));
            requested = JsonObject.Text(json, "state") == StreamRecovery.Request;
        }
        if (!request.Tracks.Contains(id)) return false;
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested || track.Quarantined || generation != track.Generation ||
                !IsCurrentPacket(packet, track) ||
                (requested ? !track.Discard : track.Discard || !track.Ready)) return false;
            var epoch = track.Epoch;
            try
            {
                var at = now();
                track.Setup.Check(at);
                CheckTrackProgressDeadlinesLocked(track, at);
                return false;
            }
            catch (TimeoutException)
            {
                CheckRecoveryHealth(id);
                return !ReferenceEquals(epoch, track.Epoch) || track.Quarantined;
            }
        }
    }

    public Task StartControlWrite(Packet packet, Func<Task> start, CancellationToken token)
    {
        using var observations = queue.DeferTelemetry();
        var id = packet.Track;
        var generation = packet.Generation;
        var requested = false;
        if (packet.Type == PacketType.Status)
        {
            var json = packet.Object();
            id = checked((uint)JsonObject.Number(json, "track"));
            generation = checked((uint)JsonObject.Number(json, "generation"));
            requested = JsonObject.Text(json, "state") == StreamRecovery.Request;
        }
        JsonObject.Require(request.Tracks.Contains(id), "Recovery control track was not enabled.");
        var track = tracks[id - 1];
        // Hold only this track's metadata gate through frame start, never through TCP completion.
        lock (track.Gate)
        {
            token.ThrowIfCancellationRequested();
            if (disposed || lifetime.IsCancellationRequested || generation != track.Generation ||
                !IsCurrentPacket(packet, track) ||
                (requested ? !track.Discard : track.Discard || !track.Ready))
                throw new OperationCanceledException("Control frame belongs to a retired recovery epoch.", new CancellationToken(true));
            try
            {
                track.Setup.Check(now());
                CheckTrackProgressDeadlinesLocked(track);
            }
            catch (TimeoutException error)
            {
#if DEBUG
                if (id == 1) videoCut?.Incomplete($"Video recovery timeout: {error.Message}");
#endif
                CheckRecoveryHealth(id);
                throw new OperationCanceledException("Recovery control admission expired before frame start.",
                    error, new CancellationToken(canceled: true));
            }
            return ObserveControlWriteAsync(packet, start());
        }
    }

    private async Task ObserveControlWriteAsync(Packet packet, Task writing)
    {
        await writing.ConfigureAwait(false);
        if (videoProofWrites.TryGetValue(packet, out var proof))
            Interlocked.CompareExchange(ref proof.Result, new ProofWriteResult(now()), null);
    }

    public CancellationToken ReadinessToken(Packet packet)
    {
        JsonObject.Require(request.Tracks.Contains(packet.Track), "Recovery track was not enabled.");
        lock (tracks[packet.Track - 1].Gate) return IsCurrentConfiguration(packet) ? admissions.GetValue(packet,
            _ => throw new InvalidOperationException("Current configuration lacks its admission.")).Token :
            new CancellationToken(canceled: true);
    }

    public void MarkReady(Packet packet)
    {
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (!IsCurrentConfiguration(packet)) return;
            track.Setup.Check(now());
            CheckTrackRecoveryDeadlineLocked(track, now());
            track.Ready = true;
            track.ReadyAt = now();
        }
    }

    internal bool TryMarkReady(Packet packet) => TrySettleReadiness(packet, MarkReady);
    internal bool TryReadyWritten(Packet packet) => TrySettleReadiness(packet, ReadyWritten);

    private bool TrySettleReadiness(Packet packet, Action<Packet> settle)
    {
        using var observations = queue.DeferTelemetry();
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (!IsCurrentConfiguration(packet)) return false;
            try { settle(packet); return true; }
            catch (TimeoutException)
            {
                CheckRecoveryHealth(packet.Track);
                return false;
            }
        }
    }

    public void ReadyWritten(Packet packet)
    {
        var track = tracks[packet.Track - 1];
        lock (track.Gate)
        {
            if (!IsCurrentConfiguration(packet)) return;
            var at = now();
            track.Setup.Check(at);
            CheckTrackProgressDeadlinesLocked(track, at);
            track.ReadyWritten = true;
            track.ReadyPublished.TrySetResult();
            track.AwaitingLane = false;
            track.ReadyAt = at;
            track.Startup.Begin(at);
            if (packet.Track == 1) track.Deadline.Begin(at);
            track.Setup.Complete(at);
        }
    }

    public void CheckHealth()
    {
        foreach (var id in request.Tracks) CheckRecoveryHealth(id);
        foreach (var id in request.Tracks) CheckPlaybackHealth(id);
    }

    internal void CheckRecoveryHealth(uint id)
    {
        using var observations = queue.DeferTelemetry();
        if (disposed || lifetime.IsCancellationRequested) return;
        if (Volatile.Read(ref failure) is { } failed)
        {
            if (failed is TimeoutException)
                throw new ProtocolException(VideoRecoveryTimeoutMessage, "TIMEOUT");
            throw new ProtocolException($"Track recovery failed: {failed.Message}",
                failed is ProtocolException protocol ? protocol.Code : "PROTOCOL");
        }
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (id == 1) CheckVideoRecoveryDeadlineLocked(track);
            if (track.Quarantined) return;
            if (track.TerminalAudioCode is not null) return;
            if (track.Retirement.IsFaulted)
            {
                Quarantine(track, id, track.Retirement.Exception!.GetBaseException().Message);
                return;
            }
            try
            {
                track.Setup.Check(now());
                CheckTrackProgressDeadlinesLocked(track);
            }
            catch (TimeoutException error)
            {
                if (id == 1)
                {
                    CheckVideoRecoveryDeadlineLocked(track);
                    if (track.Complete) return;
                }
                var aggregateExpired = false;
                if (id == 2)
                {
                    try { track.Deadline.Check(now()); }
                    catch (TimeoutException) { aggregateExpired = true; }
                }
                if (aggregateExpired)
                {
                    TerminalAudioFailureLocked(track, "TIMEOUT", error.Message, true);
                    return;
                }
                track.Discard = track.AwaitingLane = true;
#if DEBUG
                if (id == 1) videoCut?.Incomplete($"Video recovery timeout: {error.Message}");
#endif
                track.Ready = track.ReadyWritten = false;
                RetireEpoch(track, track.Active > 0 || track.Generation > 0 ? id : null);
                track.Setup = new();
                track.Startup = new();
                if (id == 1 && !track.Established) track.Deadline = new();
                queue.DiscardQueuedMedia(id);
                if (id == 2) audioStarted = false;
                var message = $"Receiver track {(aggregateExpired ? "recovery TIMEOUT" : "attempt expired")}: track={id}, incarnation={track.Incarnation}, generation={track.Generation}: {error.Message}";
                queue.AfterMediaLocks(() => diagnostic(message));
            }
            if (track.Retirement.IsFaulted)
                Quarantine(track, id, track.Retirement.Exception!.GetBaseException().Message);
        }
    }

    private void CheckVideoRecoveryDeadlineLocked(Track track)
    {
        var at = now();
        if (track.Established) CheckTrackRecoveryDeadlineLocked(track, at);
        else TryCompleteVideoProofLocked(track, at);
    }

    private void CheckTrackProgressDeadlinesLocked(Track track, long? observedAt = null)
    {
        var at = observedAt ?? now();
        if (ReferenceEquals(track, tracks[0])) CheckTrackRecoveryDeadlineLocked(track, at);
        track.Startup.Check(at);
        if (!ReferenceEquals(track, tracks[0])) track.Deadline.Check(at);
    }

    private void CheckTrackRecoveryDeadlineLocked(Track track, long at)
    {
        var video = ReferenceEquals(track, tracks[0]);
        if (video && TryCompleteVideoProofLocked(track, at)) return;
        try { track.Deadline.Check(at); }
        catch (TimeoutException error) when (video && track.Established)
        {
            Interlocked.CompareExchange(ref failure, error, null);
#if DEBUG
            videoCut?.Incomplete($"Video recovery timeout: {error.Message}");
#endif
            throw new ProtocolException(VideoRecoveryTimeoutMessage, "TIMEOUT");
        }
    }

    private bool TryCompleteVideoProofLocked(Track track, long at)
    {
        if (track.VideoCompletion is not { } proof || proof.Generation != track.Generation ||
            !IsCurrent(1, proof.Admission)) return false;
        var result = Volatile.Read(ref proof.Result);
        if (result is null)
        {
            if (track.Deadline.RemainingMilliseconds(at) > 0 && track.Startup.RemainingMilliseconds(at) > 0)
                return false;
            result = Interlocked.CompareExchange(ref proof.Result, new ProofWriteResult(at, Expired: true), null);
        }
        if (result is null || result.Expired ||
            track.Deadline.RemainingMilliseconds(result.At) == 0 || track.Startup.RemainingMilliseconds(result.At) == 0)
            return false;
        if (track.Complete) return true;
        CompleteProofDeadlines(track, result.At);
        track.Complete = track.Established = true;
        clockTestDiagnostics?.PublishedVideoComplete(track.Generation, proof.Admission.Incarnation);
#if DEBUG
        videoCut?.Confirm(track.Generation);
#endif
        return true;
    }

    private void Quarantine(Track track, uint id, string reason)
    {
        if (track.Quarantined) return;
        track.Quarantined = track.Discard = track.AwaitingLane = true;
        track.Ready = track.ReadyWritten = false;
        queue.DiscardQueuedMedia(id);
        queue.AfterMediaLocks(() => diagnostic($"Track native slot quarantined: track={id}; {reason}"));
    }

    internal CancellationToken? CapturePlaybackHealthEpoch(uint id)
    {
        var track = tracks[id - 1];
        lock (track.Gate) return !disposed && !lifetime.IsCancellationRequested && track.Ready && !track.Discard
            ? track.Epoch.Token : null;
    }

    internal Task StartPlaybackHealth(uint id, CancellationToken epoch)
    {
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (!IsCurrentPlaybackHealth(id, epoch)) return Task.CompletedTask;
            track.HealthJobs.RemoveWhere(job => job.IsCompleted);
            var job = Task.Run(() => CheckPlaybackHealth(id, epoch));
            track.HealthJobs.Add(job);
            return job;
        }
    }

    internal bool IsCurrentPlaybackHealth(uint id, CancellationToken epoch)
    {
        var track = tracks[id - 1];
        lock (track.Gate) return !disposed && !lifetime.IsCancellationRequested && track.Ready && !track.Discard &&
            track.Epoch.Token == epoch;
    }

    internal void CheckPlaybackHealth(uint id, CancellationToken? epoch = null)
    {
        if ((epoch ?? CapturePlaybackHealthEpoch(id)) is not { } observed || !IsCurrentPlaybackHealth(id, observed)) return;
        try { playback.CheckTrackHealth(id); }
        catch (Exception error) when (!IsCurrentPlaybackHealth(id, observed))
        {
            diagnostic($"Retired playback health failed: track={id}, {error.GetType().Name}: {error.Message}");
        }
    }

    public IDisposable? EnterTrack(uint track) => playback.EnterTrack(track);
    public bool AffineMediaReaders => playback.AffineMediaReaders;
    public IDisposable? EnterMediaReader(uint track) => playback.EnterMediaReader(track);
    public void ObserveReceived(Packet packet) => playback.ObserveReceived(packet);
    public Action<VideoReadObservation>? VideoReadDiagnostics => playback.VideoReadDiagnostics;
    public void ObserveDequeued(Packet packet) => playback.ObserveDequeued(packet);
    public void Observe(Packet packet) => playback.Observe(packet);

    public async ValueTask ConfigureAsync(Packet packet, CancellationToken token)
    {
        var track = tracks[packet.Track - 1];
        Task retirement;
        CancellationToken epoch;
        lock (track.Gate)
        {
            if (!IsCurrentConfiguration(packet)) return;
            retirement = track.Retirement;
            epoch = track.Epoch.Token;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token, epoch);
        try
        {
            await retirement.WaitAsync(linked.Token);
            await track.Lane.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested &&
            !IsCurrentConfiguration(packet)) { return; }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            using var observations = queue.DeferTelemetry();
            lock (track.Gate)
                if (IsCurrentConfiguration(packet))
                {
                    RetireLane(packet.Track, track.Incarnation);
                    queue.AfterMediaLocks(() => diagnostic(
                        $"Configuration expired while waiting for the native slot: track={packet.Track}."));
                }
            return;
        }
        catch (Exception error) when (retirement.IsFaulted && !lifetime.IsCancellationRequested)
        {
            using var observations = queue.DeferTelemetry();
            lock (track.Gate)
                if (IsCurrentConfiguration(packet))
                    Quarantine(track, packet.Track, $"Native retirement did not complete: {error.Message}");
            return;
        }
        try { await ConfigureOwnedAsync(packet, token); }
        finally { track.Lane.Release(); }
    }

    private async ValueTask ConfigureOwnedAsync(Packet packet, CancellationToken token)
    {
        Track track;
        CancellationToken epoch;
        bool midstream;
        lock (tracks[packet.Track - 1].Gate)
        {
            track = tracks[packet.Track - 1];
            if (!IsCurrentConfiguration(packet)) return;
            midstream = track.Active != 0 || packet.Track == 2 && track.Cutoff >= 0;
            track.Restart = midstream;
            epoch = track.Epoch.Token;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token, epoch);
        var operation = Interlocked.Increment(ref track.OperationId);
        var outcome = ReceiverTelemetryOperationOutcome.Complete;
        var constructionStarted = false;
        try
        {
            if (midstream && track.LastReset != long.MinValue)
                await Task.Delay((int)Math.Max(0, 1000 - (now() - track.LastReset)), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            track.LastReset = now();
            telemetry?.RecoveryOperation(packet.Track, packet.Generation, operation, ReceiverTelemetryRecoveryPoint.Construct,
                ReceiverTelemetryOperationOutcome.Begin, TelemetryNow());
            constructionStarted = true;
            lock (track.Gate)
            {
                if (!IsCurrentConfiguration(packet)) return;
                track.NativeOwned = true;
            }
            try { await playback.ConfigureRecoveryTrackAsync(packet, midstream, linked.Token); }
            catch (Exception error) when (!lifetime.IsCancellationRequested && IsNativeFailure(error))
            {
                throw new NativeFailure(error);
            }
            lock (track.Gate)
            {
                if (!IsCurrentConfiguration(packet)) return;
                CheckTrackRecoveryDeadlineLocked(track, now());
                track.Active = packet.Generation;
                if (packet.Track == 2 && midstream && track.Cutoff >= 0)
                    playback.SetAudioRecoveryCutoff(track.Cutoff);
            }
        }
        catch (OperationCanceledException) when ((epoch.IsCancellationRequested || !IsCurrentConfiguration(packet)) &&
            !token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            outcome = ReceiverTelemetryOperationOutcome.Cancelled;
            diagnostic($"Retired native configuration: track={packet.Track}, generation={packet.Generation}");
        }
        catch (Exception error) when ((epoch.IsCancellationRequested || !IsCurrentConfiguration(packet)) &&
            !token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            outcome = ReceiverTelemetryOperationOutcome.Failed;
            diagnostic($"Retired native configuration failed: track={packet.Track}, generation={packet.Generation}, {error.GetType().Name}: {error.Message}");
        }
        catch (OperationCanceledException)
        {
            outcome = ReceiverTelemetryOperationOutcome.Cancelled;
            throw;
        }
        catch (Exception)
        {
            outcome = ReceiverTelemetryOperationOutcome.Failed;
            throw;
        }
        finally
        {
            if (constructionStarted)
                telemetry?.RecoveryOperation(packet.Track, packet.Generation, operation, ReceiverTelemetryRecoveryPoint.Construct,
                    outcome, TelemetryNow());
        }
    }

    public async ValueTask PresentAsync(Packet packet, CancellationToken token)
    {
        var lane = tracks[packet.Track - 1].Lane;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        await lane.WaitAsync(linked.Token);
        try { await PresentOwnedAsync(packet, token); }
        finally { lane.Release(); }
    }

    private async ValueTask PresentOwnedAsync(Packet packet, CancellationToken token)
    {
        Track track;
        CancellationToken epoch;
        List<Packet> release;
        using (queue.DeferTelemetry())
        lock (tracks[packet.Track - 1].Gate)
        {
            track = tracks[packet.Track - 1];
            if (disposed || track.Discard || !track.Ready || packet.Generation != track.Active ||
                packet.Generation != track.Generation || !IsCurrentPacket(packet, track)) return;
#if DEBUG
            if (packet.Track == 1)
            {
                if (videoCut?.Expired == true) { RestoreVideoCut("Diagnostic lease expired at dequeue boundary."); return; }
                if (videoCut?.Dequeue(packet) == true) return;
            }
#endif
            epoch = track.Epoch.Token;
            if (packet.Track == 1)
            {
                playback.SetRecoveryKey(track.Key);
                release = [packet];
            }
            else if (track.DeferredAudio)
            {
                if (!track.AudioBootstrapApplied)
                {
                    playback.SetAudioRecoveryBootstrap(track.AudioCommit!.Bootstrap == "initial");
                    track.AudioBootstrapApplied = true;
                }
                queue.HoldMedia(packet);
                release = [packet];
            }
            else release = AudioRelease(packet, track);
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token, epoch);
        try
        {
            for (var index = 0; index < release.Count; index++)
            {
                playback.UpdateEncodedQueueDepth(packet.Track,
                    queue.WaitingSnapshot(packet.Track).Entries + release.Count - index - 1);
                try { await playback.PresentAsync(release[index], linked.Token); }
                catch (Exception error) when (!lifetime.IsCancellationRequested && IsNativeFailure(error))
                {
                    throw new NativeFailure(error);
                }
            }
            await PollProofAsync(packet.Track, packet.Generation, admissions.GetValue(packet,
                _ => throw new InvalidOperationException("Current media lacks its admission.")), linked.Token);
        }
        catch (OperationCanceledException) when ((epoch.IsCancellationRequested || !IsCurrentConfiguration(packet)) &&
            !token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            diagnostic($"Retired source submission: track={packet.Track}, generation={packet.Generation}");
        }
        catch (Exception error) when ((epoch.IsCancellationRequested || !IsCurrentConfiguration(packet)) &&
            !token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            diagnostic($"Retired source submission failed: track={packet.Track}, generation={packet.Generation}, {error.GetType().Name}: {error.Message}");
        }
        catch (ProtocolException error) when (error.Code == "CONGESTION")
        {
            Pressure(packet.Track, error.Message);
        }
        finally
        {
            if (packet.Track == 2 && request.AudioCodec != "raw")
                foreach (var retained in release) queue.ReleaseHeld(retained);
            playback.UpdateEncodedQueueDepth(packet.Track, queue.WaitingSnapshot(packet.Track).Entries);
        }
    }

    private int Frames(Packet packet)
    {
        try { return RecoveryAudio.Frames(request.AudioCodec!, packet.Payload, audioFormat!.SamplesPerFrame); }
        catch (FormatException error) { throw new ProtocolException(error.Message); }
    }

    private List<Packet> AudioRelease(Packet packet, Track track)
    {
        if (audioStarted || !track.Restart)
        {
            audioStarted = true;
            return [packet];
        }
        track.Cutoff = Math.Max(Math.Max(0, track.Cutoff), playback.AudioRecoveryPositionUs ?? 0);
        playback.SetAudioRecoveryCutoff(track.Cutoff);
        if (RecoveryAudio.End(packet.PtsUs, Frames(packet)) <= track.Cutoff) return [];
        audioStarted = true;
        return [packet];
    }

    public async Task PollProofAsync(CancellationToken token)
    {
        foreach (var id in request.Tracks)
        {
            uint generation;
            Admission admission;
            var track = tracks[id - 1];
            lock (track.Gate)
            {
                if (disposed || lifetime.IsCancellationRequested) return;
                generation = track.Generation;
                admission = new(track.Incarnation, track.Epoch, track.Epoch.Token);
            }
            await PollProofAsync(id, generation, admission, token);
        }
    }

    public void ScheduleProofPolling(CancellationToken token)
    {
        foreach (var id in request.Tracks) _ = ScheduleProofPolling(id, token);
    }

    internal Task ScheduleProofPolling(uint id, CancellationToken token)
    {
        uint generation;
        Admission admission;
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (disposed || lifetime.IsCancellationRequested) return Task.CompletedTask;
            generation = track.Generation;
            admission = new(track.Incarnation, track.Epoch, track.Epoch.Token);
        }
        return ObserveProofAsync(id, generation, admission, token);
    }

    private async Task ObserveProofAsync(uint id, uint generation, Admission admission, CancellationToken token)
    {
        try { await PollProofAsync(id, generation, admission, token).ConfigureAwait(false); }
        catch (ReceiverServer.ControlWriteRetiredException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested || lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, error, null);
            diagnostic($"Recovery proof failed: track={id}, generation={generation}, {error.GetType().Name}: {error.Message}");
        }
    }

    private async Task PollProofAsync(uint id, uint generation, Admission admission, CancellationToken token)
    {
        Task proof;
        CancellationToken epoch;
        CancellationTokenSource linked;
        var track = tracks[id - 1];
        lock (track.Gate)
        {
            if (track.Proof is not null || disposed || track.Discard || !track.Ready || track.Complete ||
                generation != track.Generation || !IsCurrent(id, admission)) return;
            epoch = admission.Token;
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token, epoch);
            proof = Task.Run(() => ProveAsync(id, generation, admission, linked.Token));
            track.Proof = proof;
            track.Jobs.Add(proof);
        }
        try { await proof.ConfigureAwait(false); }
        catch (AttemptExpired error) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            using var observations = queue.DeferTelemetry();
            lock (track.Gate)
                if (IsCurrent(id, admission))
                {
                    if (id == 1) CheckRecoveryHealth(id);
                    RetireLane(id, admission.Incarnation);
                    queue.AfterMediaLocks(() => diagnostic($"Track proof attempt expired: track={id}; {error.Message}"));
                }
        }
        catch (OperationCanceledException) when (epoch.IsCancellationRequested && !token.IsCancellationRequested && !lifetime.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested &&
            !IsCurrent(id, admission))
        {
            diagnostic($"Retired recovery proof failed: track={id}, generation={generation}, {error.GetType().Name}: {error.Message}");
        }
        finally
        {
            linked.Dispose();
            lock (track.Gate)
            {
                if (ReferenceEquals(tracks[id - 1].Proof, proof)) tracks[id - 1].Proof = null;
                tracks[id - 1].Jobs.Remove(proof);
            }
        }
    }

    private async Task ProveAsync(uint id, uint generation, Admission admission, CancellationToken token)
    {
        var track = tracks[id - 1];
        long pts;
        lock (track.Gate)
        {
            if (!IsCurrent(id, admission) || generation != track.Generation || track.Complete) return;
            token.ThrowIfCancellationRequested();
            CheckProofDeadline(track);
            if (id == 1)
            {
                if (track.Key < 0 || playback.DecodedRecoveryKeyPtsUs is not { } decoded || decoded < track.Key ||
                    playback.PresentedRecoveryKeyPtsUs is not { } presented || presented < track.Key) return;
                pts = track.Key;
            }
            else
            {
                if (track.DeferredAudio)
                {
                    if (!track.AudioCommitted || playback.FirstRecoverySourceAudioPtsUs is null) return;
                    pts = track.AudioCommit!.RecoveryPtsUs;
                }
                else
                {
                    if (playback.LegacyAudioLifecyclePositionPtsUs is not { } first) return;
                    JsonObject.Require(first >= track.Cutoff, "Audio lifecycle progress preceded its source cutoff.");
                    pts = first;
                }
            }
        }
        if (id == 1 && !track.KeySent)
        {
            await SendProofAsync(StreamRecovery.Key, id, generation, pts, admission, token);
            lock (track.Gate)
            {
                if (!IsCurrent(id, admission) || generation != track.Generation) return;
                CheckProofDeadline(track);
                track.KeySent = true;
            }
        }
        await SendProofAsync(StreamRecovery.Complete, id, generation, pts, admission, token);
        lock (track.Gate)
        {
            if (!IsCurrent(id, admission) || generation != track.Generation) return;
            if (id == 1)
            {
                if (!TryCompleteVideoProofLocked(track, now()))
                {
                    CheckProofDeadline(track);
                    throw new InvalidOperationException("Video COMPLETE lacks a current successful control write publication.");
                }
                return;
            }
            CompleteProofDeadlines(track);
            track.Complete = true;
        }
    }

    private void CheckProofDeadline(Track track)
    {
        try
        {
            CheckTrackProgressDeadlinesLocked(track);
        }
        catch (TimeoutException error) { throw new AttemptExpired(error); }
    }

    private void CompleteProofDeadlines(Track track, long? completedAt = null)
    {
        try
        {
            var at = completedAt ?? now();
            track.Deadline.Check(at);
            track.Startup.Check(at);
            track.Deadline.Complete(at);
            track.Startup.Complete(at);
        }
        catch (TimeoutException error) { throw new AttemptExpired(error); }
    }

    private Task SendProofAsync(string state, uint id, uint generation, long? pts, Admission admission, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var track = tracks[id - 1];
        Packet proof;
        lock (track.Gate)
        {
            if (!IsCurrent(id, admission, allowDiscard: state == StreamRecovery.Request))
                throw new OperationCanceledException("Proof belongs to a retired lane.", new CancellationToken(true));
            var body = JsonData.Object(("state", state), ("message", "Independent track recovery"),
                ("track", id), ("generation", generation));
            body["incarnation"] = admission.Incarnation;
            if (pts is { } timestamp) body[id == 1 ? "keyPtsUs" : "audioPtsUs"] = StreamRecovery.Timestamp(timestamp);
            if (id == 2 && state == StreamRecovery.Complete && track.DeferredAudio)
                body["readyNonce"] = track.AudioReadyNonce;
            proof = Packet.Control(PacketType.Status, session, body);
            admissions.Add(proof, admission);
            if (id == 1 && state == StreamRecovery.Complete)
            {
                var completion = new VideoProofWrite(admission, generation);
                track.VideoCompletion = completion;
                videoProofWrites.Add(proof, completion);
            }
        }
        return ObserveControlWriteAsync(proof, send(proof, token));
    }

    public ValueTask DisposeAsync()
    {
        lock (disposalGate) return new(disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Task[] pending;
        var failures = new List<Exception>();
        if (disposed) return;
        disposed = true;
#if DEBUG
        videoCutLease?.Dispose();
        videoCut?.Incomplete("Session stopped; coverage invalidated.", stopped: true);
#endif
        var jobs = new List<Task>();
        using (queue.DeferTelemetry())
        {
            foreach (var track in tracks)
            {
                lock (track.Gate)
                {
                    RetireEpoch(track, null);
                    jobs.AddRange(track.Jobs.Append(track.Retirement));
                }
            }
            pending = jobs.ToArray();
        }
        var cancellation = lifetime.CancelAsync();
        var retirement = Task.WhenAll(pending.Append(cancellation));
        try
        {
            try { await retirement; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                failures.Add(retirement.Exception is { InnerExceptions.Count: > 1 } aggregate ? aggregate : error);
            }
        }
        finally
        {
            await tracks[0].Lane.WaitAsync();
            await tracks[1].Lane.WaitAsync();
            try
            {
                stopping.Dispose();
                try { await playback.DisposeAsync(); }
                catch (Exception error)
                {
                    failures.Add(error);
                    foreach (var id in request.Tracks)
                        telemetry?.ResourceRetirementFailed(id, tracks[id - 1].Generation, TelemetryNow());
                }
            }
            finally
            {
                foreach (var track in tracks)
                {
                    track.Epoch.Dispose();
                    track.Lane.Release();
                }
                lifetime.Dispose();
            }
        }
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException("Recovery and installed playback retirement failed.", failures);
    }
}
