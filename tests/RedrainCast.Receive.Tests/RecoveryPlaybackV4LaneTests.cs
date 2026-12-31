using System.Collections.Concurrent;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class RecoveryPlaybackV4LaneTests
{
    private sealed class RetiredContext : SynchronizationContext
    {
        public bool Retired;
        public int LatePosts;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (Retired) Interlocked.Increment(ref LatePosts);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }
    }

    private sealed class NativePlayback : IStreamRecoveryPlayback
    {
        public ConcurrentQueue<Packet> Presented { get; } = new();
        public ConcurrentQueue<(uint Track, uint Generation, bool Restart)> Configured { get; } = new();
        public Func<Packet, CancellationToken, Task>? OnConfigure { get; set; }
        public Func<uint, Task>? OnRetire { get; set; }
        public Action<uint>? OnHealth { get; set; }
        public ConcurrentQueue<uint> Retired { get; } = new();
        public long? SourcePositionUs { get; set; }
        public long? AudioRecoveryPositionUs { get; set; }
        public long? DecodedRecoveryKeyPtsUs { get; private set; }
        public long? FirstRecoverySourceAudioPtsUs { get; private set; }
        public long? PresentedRecoveryKeyPtsUs { get; private set; }
        public long? PresentedRecoverySourceAudioPtsUs { get; private set; }
        public long Cutoff { get; private set; } = -1;
        public bool EmitVideoProof { get; set; } = true;
        public bool EmitAudioProof { get; set; } = true;
        public bool IsVideoWaitingForAudio { get; set; }
        public bool VideoAdmissionFenced { get; private set; }
        public Action? OnFenceVideoAdmission { get; set; }
        public void FenceVideoAdmission()
        {
            VideoAdmissionFenced = true;
            OnFenceVideoAdmission?.Invoke();
        }
        public bool AudioPresentationFenced { get; private set; }
        public Action? OnFenceAudioPresentation { get; set; }
        public void FenceAudioPresentation()
        {
            AudioPresentationFenced = true;
            OnFenceAudioPresentation?.Invoke();
        }
        public int AudioLossNotifications;
        public Action? OnMarkAudioLost { get; set; }
        public void MarkAudioLost()
        {
            Interlocked.Increment(ref AudioLossNotifications);
            OnMarkAudioLost?.Invoke();
        }
        public bool? BootstrapInitial { get; private set; }
        private long key = -1;
        public void CompleteVideoDecode(long pts) => DecodedRecoveryKeyPtsUs = pts;
        public void CompleteAudioSubmission(long pts) => FirstRecoverySourceAudioPtsUs = pts;
        public void CompleteVideoPresentation(long pts) => PresentedRecoveryKeyPtsUs = pts;
        public void CompleteAudioPresentation(long pts) => PresentedRecoverySourceAudioPtsUs = pts;
        public void CheckTrackHealth(uint track) => OnHealth?.Invoke(track);
        public async ValueTask RetireRecoveryTrackAsync(uint track)
        {
            if (OnRetire is { } retire) await retire(track);
            Retired.Enqueue(track);
            if (track == 1) DecodedRecoveryKeyPtsUs = PresentedRecoveryKeyPtsUs = null;
            else FirstRecoverySourceAudioPtsUs = PresentedRecoverySourceAudioPtsUs = null;
        }

        public async ValueTask ConfigureRecoveryTrackAsync(Packet packet, bool midstream, CancellationToken token)
        {
            if (OnConfigure is { } configure) await configure(packet, token);
            token.ThrowIfCancellationRequested();
            Configured.Enqueue((packet.Track, packet.Generation, midstream));
            if (packet.Track == 1) DecodedRecoveryKeyPtsUs = PresentedRecoveryKeyPtsUs = null;
            else { FirstRecoverySourceAudioPtsUs = PresentedRecoverySourceAudioPtsUs = null; Cutoff = -1; }
        }

        public ValueTask PresentAsync(Packet packet, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Presented.Enqueue(packet);
            if (packet.Track == 1 && EmitVideoProof) DecodedRecoveryKeyPtsUs = PresentedRecoveryKeyPtsUs = key;
            else if (packet.Track == 2 && EmitAudioProof)
                PresentedRecoverySourceAudioPtsUs = FirstRecoverySourceAudioPtsUs ??= Math.Max(packet.PtsUs, Cutoff);
            return ValueTask.CompletedTask;
        }

        public void SetRecoveryKey(long pts) => key = pts;
        public void SetAudioRecoveryCutoff(long pts) => Cutoff = pts;
        public void SetAudioRecoveryBootstrap(bool initial) => BootstrapInitial = initial;
        public ValueTask ConfigureAsync(Packet packet, CancellationToken token) =>
            throw new InvalidOperationException("Configuration must be per track.");
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) =>
            throw new InvalidOperationException("Configuration must not wait for both tracks.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Factory : IPlaybackFactory
    {
        public string Description => "Synthetic v4 native lanes";
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Lane replacement must not reopen the session.");
    }

    private sealed class Harness : IAsyncDisposable
    {
        public NativePlayback Native { get; } = new();
        public ReceiveQueue Queue { get; }
        public ConcurrentQueue<Packet> Proofs { get; } = new();
        public Func<Packet, CancellationToken, Task>? OnSend;
        public Action<Packet>? OnWritten;
        public Func<Packet, Task>? OnWrite;
        public Func<Packet, Task>? OnCompleted;
        public Func<long>? ReadTime;
        public RecoveryPlayback Playback { get; }
        public long Time;
        private readonly string? audioCodec;

        public Harness(string? audio = "raw", bool video = true, int queueLimitMs = 500, bool estimated = false,
            ReceiverClockTestDiagnostics? clockDiagnostics = null, bool windows = false)
        {
            audioCodec = audio;
            Queue = new(videoQueueLimitMs: queueLimitMs, audioQueueLimitMs: queueLimitMs);
            Playback = new(new Factory(), new("h264", audio, 60, "auto", HasVideo: video,
                EstimatedAudioLed: estimated || windows, WindowsEstimatedAudioLed: windows),
                Native, Queue, 1, async (packet, token) =>
                {
                    if (OnSend is { } send) await send(packet, token);
                    token.ThrowIfCancellationRequested();
                    if (packet.Type == PacketType.Error)
                    {
                        Proofs.Enqueue(packet);
                        OnWritten?.Invoke(packet);
                        return;
                    }
                    await Playback!.StartControlWrite(packet, () =>
                    {
                        Proofs.Enqueue(packet);
                        OnWritten?.Invoke(packet);
                        return OnWrite?.Invoke(packet) ?? Task.CompletedTask;
                    }, token);
                    if (OnCompleted is { } completed) await completed(packet);
                }, _ => { }, default, () => ReadTime?.Invoke() ?? Time, validateVideo: (_, _, _, _, _) => { },
                validateVideoFrame: (_, _, _) => true, clockTestDiagnostics: clockDiagnostics);
            Playback.BeginSetup();
        }

        public async Task<Packet> Configure(uint track, int incarnation, uint generation = 1, long? cutoff = null,
            bool commit = true, long marker = 0, bool publishReady = true)
        {
            var packet = Configuration(track, generation, cutoff, audioCodec ?? "raw", incarnation);
            Assert.True(Playback.Admit(packet, incarnation));
            Assert.True(Playback.Enqueue(packet));
            Assert.Same(packet, await Queue.TakeAsync(track, default));
            try
            {
                await Playback.ConfigureAsync(packet, default);
                if (!publishReady) return packet;
                Playback.MarkReady(packet);
                var ready = Playback.CreateReady(packet);
                await Playback.StartControlWrite(ready, () => Task.CompletedTask, Playback.ReadinessToken(packet));
                Playback.ReadyWritten(packet);
                if (track == 2 && audioCodec != "raw" && commit)
                    Commit(ready, incarnation, generation, marker);
            }
            finally { Queue.Complete(packet); }
            return packet;
        }

        public Packet Commit(Packet ready, int incarnation, uint generation, long marker, string bootstrap = "initial")
        {
            var nonce = JsonObject.Text(ready.Object(), "readyNonce");
            var packet = new Packet(PacketType.AudioRecoveryCommit, 1, 2, generation, -1, 0,
                JsonData.Bytes(JsonData.Object(("incarnation", incarnation), ("readyNonce", nonce),
                    ("recoveryPtsUs", StreamRecovery.Timestamp(marker)), ("bootstrap", bootstrap))));
            Assert.True(Playback.AdmitAudioControlCommit(packet, incarnation));
            return packet;
        }

        public async Task Present(Packet packet, int incarnation)
        {
            Assert.True(Playback.Admit(packet, incarnation));
            Assert.True(Playback.Enqueue(packet));
            Assert.Same(packet, await Queue.TakeAsync(packet.Track, default));
            try { await Playback.PresentAsync(packet, default); }
            finally { Queue.Complete(packet); }
        }

        public async ValueTask DisposeAsync()
        {
            await Playback.DisposeAsync();
            Queue.Dispose();
        }
    }

    private static Packet Configuration(uint track, uint generation = 1, long? cutoff = null, string codec = "raw",
        int? incarnation = 1)
    {
        var packet = QueueAndTrackTests.Configuration(track, generation, codec);
        var json = JsonSerializer.SerializeToNode(packet.Object())!;
        if (incarnation is not null) json["incarnation"] = incarnation.Value;
        else json.AsObject().Remove("incarnation");
        if (cutoff is not null) json["recoveryPtsUs"] = RedrainCast.Protocol.StreamRecovery.Timestamp(cutoff.Value);
        if (track == 2 && codec != "raw") json["audioRecovery"] = "deferred-v1";
        return packet with { Payload = JsonSerializer.SerializeToUtf8Bytes(json) };
    }

    private static Packet Video(long pts = 0, uint generation = 1, bool key = true) =>
        QueueAndTrackTests.Media(pts, generation: generation) with { Flags = key ? 1u : 0u };

    private static Packet CompressedAudio(long pts, string codec = "opus") =>
        QueueAndTrackTests.Media(pts, 2) with { Payload = codec == "opus" ? [0xf8, 0xff, 0xfe] : [1, 2, 3] };

    [Fact]
    public async Task WindowsMissingOriginIsRejectedAtAdmissionBeforeNativeConfigureOrReady()
    {
        await using var h = new Harness(audio: "aac", windows: true);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = Configuration(2, codec: "aac");
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(config, 1));
        Assert.Empty(h.Native.Configured);
        Assert.DoesNotContain(h.Proofs, item => item.Type == PacketType.StreamReady);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task WindowsCanonicalSmallOriginWithNegativeAuZeroFailsBeforeNativeConfigureOrReady(string codec)
    {
        await using var h = new Harness(audio: codec, windows: true);
        Assert.True(h.Playback.BeginLane(2, 1));
        var body = WindowsVideoClockProfileTests.Configuration(codec);
        body["incarnation"] = 1;
        body["estimatedSourcePcmOriginUs"] = "1";
        var config = Configuration(2, codec: codec) with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) };
        var error = Assert.Throws<ProtocolException>(() => h.Playback.Admit(config, 1));
        Assert.Equal("UNSUPPORTED_CONFIG", error.Code);
        Assert.Empty(h.Native.Configured);
        Assert.DoesNotContain(h.Proofs, item => item.Type == PacketType.StreamReady);
    }

    [Fact]
    public async Task WindowsSourceGenerationRestartCannotReuseSelectedCast()
    {
        await using var h = new Harness(windows: true);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.True(h.Playback.BeginLane(2, 2));
        var restarted = Configuration(2, generation: 2, incarnation: 2);
        var error = Assert.Throws<ProtocolException>(() => h.Playback.Admit(restarted, 2));
        Assert.Equal("UNSUPPORTED_CONFIG", error.Code);
        Assert.Contains("new cast", error.Message);
        Assert.Single(h.Native.Configured);
    }

    [Fact]
    public async Task WindowsVideoRecoveryAdvancesGenerationOnSameLaneAndPreservesReplayRules()
    {
        await using var h = new Harness(windows: true);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.True(h.Playback.BeginLane(1, 1));
        var first = await h.Configure(1, 1);
        await h.Present(Video(), 1);

        var recovered = await h.Configure(1, 1, generation: 2);

        Assert.False(h.Playback.IsCurrentConfiguration(first));
        Assert.Equal(2u, h.Playback.CreateReady(recovered).Generation);
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, generation: 2), 1));
        Assert.False(h.Playback.Admit(Video(generation: 1), 1));
        await h.Present(Video(1000, generation: 2), 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        var replay = await h.Configure(1, 2, generation: 2);
        Assert.True(h.Playback.IsCurrentConfiguration(replay));
        Assert.Throws<ProtocolException>(() =>
            h.Playback.Admit(Configuration(1, generation: 2, incarnation: 2), 2));
        Assert.True(h.Playback.BeginLane(1, 3));
        var changed = JsonSerializer.SerializeToNode(replay.Object())!;
        changed["incarnation"] = 3;
        changed["width"] = JsonObject.Number(replay.Object(), "width") + 16;
        Assert.Throws<ProtocolException>(() =>
            h.Playback.Admit(replay with { Payload = JsonSerializer.SerializeToUtf8Bytes(changed) }, 3));
        Assert.Equal(new[] { (1u, 1u, false), (1u, 2u, true), (1u, 2u, true) },
            h.Native.Configured.Where(item => item.Track == 1).ToArray());
        Assert.Single(h.Native.Configured, item => item.Track == 2);

        Assert.True(h.Playback.BeginLane(2, 2));
        var restartedAudio = Configuration(2, generation: 2, incarnation: 2);
        Assert.Equal("UNSUPPORTED_CONFIG",
            Assert.Throws<ProtocolException>(() => h.Playback.Admit(restartedAudio, 2)).Code);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task WindowsReplacementReplaysValidatedMappingButCannotChangeSameGenerationOrigin(string codec)
    {
        await using var h = new Harness(audio: codec, windows: true);
        var body = WindowsVideoClockProfileTests.Configuration(codec);
        body["incarnation"] = 1;
        var first = Configuration(2, codec: codec) with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) };
        Assert.True(h.Playback.BeginLane(2, 1));
        Assert.True(h.Playback.Admit(first, 1));
        Assert.True(h.Playback.BeginLane(2, 2));
        body["incarnation"] = 2;
        Assert.True(h.Playback.Admit(first with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) }, 2));
        Assert.True(h.Playback.BeginLane(2, 3));
        body["incarnation"] = 3;
        body["estimatedSourcePcmOriginUs"] = "5000008";
        Assert.Throws<ProtocolException>(() =>
            h.Playback.Admit(first with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) }, 3));
        Assert.Empty(h.Native.Configured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClockTestVideoProofRequiresSuccessfulAuthoritativeCompleteNotPresentation(bool estimated)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var h = new Harness(audio: estimated ? "raw" : null, estimated: estimated, clockDiagnostics: diagnostics);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWrite = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return Task.CompletedTask;
            started.TrySetResult();
            return writer.Task;
        };
        var present = h.Present(Video(), 1);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(h.Native.PresentedRecoveryKeyPtsUs);
            Assert.DoesNotContain(DrainClockEvents(diagnostics),
                item => item.Kind == ReceiverClockTestEventKind.PublishedVideoComplete);
        }
        finally { writer.TrySetResult(); }
        await present.WaitAsync(TimeSpan.FromSeconds(5));
        var proof = Assert.Single(DrainClockEvents(diagnostics),
            item => item.Kind == ReceiverClockTestEventKind.PublishedVideoComplete);
        Assert.Equal(1u, proof.Track);
        Assert.Equal(1u, proof.Generation);
        Assert.Equal(1, proof.Incarnation);
        h.Playback.CheckHealth();
        Assert.Empty(DrainClockEvents(diagnostics));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClockTestFailedOrRetiredWriterCannotClaimVideoProof(bool failed)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var h = new Harness(audio: null, clockDiagnostics: diagnostics);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWrite = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return Task.CompletedTask;
            started.TrySetResult();
            return writer.Task;
        };
        var present = h.Present(Video(), 1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (failed)
        {
            writer.TrySetException(new IOException("Injected application writer failure."));
            await Assert.ThrowsAsync<IOException>(() => present.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            Assert.True(h.Playback.BeginLane(1, 2));
            writer.TrySetResult();
            await present.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.DoesNotContain(DrainClockEvents(diagnostics),
            item => item.Kind == ReceiverClockTestEventKind.PublishedVideoComplete);
    }

    [Fact]
    public async Task ClockTestAudioTransportReplacementKeepsVideoLaneAndDoesNotInventClockTransitions()
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var h = new Harness(clockDiagnostics: diagnostics);
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        await h.Present(Video(), 1);
        DrainClockEvents(diagnostics);
        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, cutoff: 100_000);
        await h.Present(Video(100_000), 1);
        var lane = Assert.Single(DrainClockEvents(diagnostics));
        Assert.Equal(ReceiverClockTestEventKind.LaneAdmitted, lane.Kind);
        Assert.Equal(2u, lane.Track);
        Assert.Equal(2, lane.Incarnation);
        Assert.Contains(h.Native.Presented, packet => packet.Track == 1 && packet.PtsUs == 100_000);
    }

    private static List<ReceiverClockTestEvent> DrainClockEvents(ReceiverClockTestDiagnostics diagnostics)
    {
        var result = new List<ReceiverClockTestEvent>();
        while (diagnostics.TryRead(out var item)) result.Add(Assert.IsType<ReceiverClockTestEvent>(item));
        return result;
    }

    [Fact]
    public async Task InitialRawAudioLegacyProgressCompletesTheExistingLifecycle()
    {
        await using var h = new Harness(audio: "raw", video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        await h.Playback.PollProofAsync(default);
        Assert.Empty(h.Proofs);
        Assert.True(h.Playback.State.AudioRecovering);
        h.Native.CompleteAudioPresentation(123_456);
        await h.Playback.PollProofAsync(default);
        var complete = Assert.Single(h.Proofs);
        Assert.Equal(StreamRecovery.Complete, JsonObject.Text(complete.Object(), "state"));
        Assert.Equal("123456", JsonObject.Text(complete.Object(), "audioPtsUs"));
        Assert.False(h.Playback.State.AudioRecovering);
        Assert.Contains("audioCompletion=legacy-lifecycle", h.Playback.Diagnostics);
        h.Time = 10_000;
        h.Playback.CheckHealth();
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task CompressedCommitWaitsForReadyAndCompletesAfterDecodedOutput(string codec)
    {
        await using var h = new Harness(audio: codec);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = Configuration(2, codec: codec);
        Assert.True(h.Playback.Admit(config, 1));
        Assert.True(h.Playback.Enqueue(config));
        Assert.Same(config, await h.Queue.TakeAsync(2, default));
        await h.Playback.ConfigureAsync(config, default);
        h.Playback.MarkReady(config);
        var ready = h.Playback.CreateReady(config);
        var nonce = JsonObject.Text(ready.Object(), "readyNonce");
        Assert.True(StreamRecovery.IsAudioReadyNonce(nonce));
        const long marker = 2_000_000;
        var commit = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1), ("readyNonce", nonce),
                ("recoveryPtsUs", StreamRecovery.Timestamp(marker)), ("bootstrap", "midstream"))));
        var publication = h.Playback.WaitForReadyPublicationAsync(commit, 1, default).AsTask();
        Assert.False(publication.IsCompleted);
        Assert.Throws<ProtocolException>(() => h.Playback.AdmitAudioControlCommit(commit, 1));
        await h.Playback.StartControlWrite(ready, () => Task.CompletedTask, h.Playback.ReadinessToken(config));
        h.Playback.ReadyWritten(config);
        await publication;
        h.Queue.Complete(config);
        var first = CompressedAudio(marker, codec);
        var early = h.Playback.WaitForAudioCommitAsync(first, 1, default).AsTask();
        Assert.False(early.IsCompleted);
        var wrongNonce = commit with { Payload = JsonData.Bytes(JsonData.Object(("incarnation", 1),
            ("readyNonce", "ffffffffffffffffffffffffffffffff"), ("recoveryPtsUs", StreamRecovery.Timestamp(marker)),
            ("bootstrap", "midstream"))) };
        Assert.Throws<ProtocolException>(() => h.Playback.AdmitAudioControlCommit(wrongNonce, 1));
        Assert.True(await h.Playback.AdmitAudioControlCommitAsync(commit, 1, default));
        Assert.True(await early);
        Assert.Throws<ProtocolException>(() => h.Playback.AdmitAudioControlCommit(commit, 1));
        await h.Playback.PollProofAsync(default);
        Assert.Empty(h.Proofs);
        h.Native.EmitAudioProof = false;
        await h.Present(first, 1);
        Assert.False(h.Native.BootstrapInitial);
        Assert.True(h.Playback.State.AudioRecovering);
        h.Native.CompleteAudioSubmission(marker + 123);
        await h.Playback.PollProofAsync(default);
        var proof = Assert.Single(h.Proofs);
        Assert.Equal(StreamRecovery.Complete, JsonObject.Text(proof.Object(), "state"));
        Assert.Equal(StreamRecovery.Timestamp(marker), JsonObject.Text(proof.Object(), "audioPtsUs"));
        Assert.Equal(nonce, JsonObject.Text(proof.Object(), "readyNonce"));
        await h.Present(Video(), 1);
        Assert.Contains(h.Native.Presented, packet => packet.Track == 1);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task CompressedCommitRejectsWrongFirstAccessUnit(string codec)
    {
        await using var h = new Harness(audio: codec, video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1, marker: 100_000);
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(CompressedAudio(100_001, codec), 1));
        Assert.Empty(h.Native.Presented);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task AudioGenerationRequiresNewLane(string codec)
    {
        await using var h = new Harness(audio: codec, video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(2, 2, codec: codec), 1));
        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, generation: 2);
        Assert.Equal(2u, h.Playback.State.ActiveAudioGeneration);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("opus")]
    public async Task SecondAudioConfigOnLaneIsRejectedBeforeReady(string codec)
    {
        await using var h = new Harness(audio: codec, video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        Assert.True(h.Playback.Admit(Configuration(2, codec: codec), 1));
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(2, 2, codec: codec), 1));
    }

    [Fact]
    public async Task NewAudioGenerationCannotChangeCodecConfiguration()
    {
        await using var h = new Harness(audio: "aac", video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        var config = Configuration(2, 2, codec: "aac", incarnation: 2);
        var json = JsonSerializer.SerializeToNode(config.Object())!;
        json["csd"] = JsonData.Value(new[] { "EZQ=" });
        var changed = config with { Payload = JsonSerializer.SerializeToUtf8Bytes(json) };
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(changed, 2));
    }

    [Fact]
    public async Task RetiringAudioLaneReleasesEarlyPacketWithoutAdmittingOldCommit()
    {
        await using var h = new Harness(audio: "opus", video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = await h.Configure(2, 1, commit: false);
        var ready = h.Playback.CreateReady(config);
        var packet = CompressedAudio(100_000);
        var waiting = h.Playback.WaitForAudioCommitAsync(packet, 1, default).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.True(h.Playback.RetireLane(2, 1));
        Assert.False(await waiting);
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2);
        var stale = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1),
                ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                ("recoveryPtsUs", "100000"), ("bootstrap", "initial"))));
        Assert.False(h.Playback.AdmitAudioControlCommit(stale, 1));
        Assert.Empty(h.Native.Presented);
    }

    [Theory]
    [InlineData(true, false, 10_000)]
    [InlineData(true, true, 10_000)]
    [InlineData(false, true, 10_000)]
    [InlineData(true, true, 10_001)]
    [InlineData(false, true, 10_001)]
    public async Task MatchingAudioControlCommitAtRecoveryExpiryFailsOnlyItsCurrentAudioOwner(
        bool readyWritten, bool asyncEntry, long at)
    {
        await using var h = new Harness(audio: "opus");
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.True(h.Playback.BeginLane(2, 2));
        var config = Configuration(2, codec: "opus", incarnation: 2);
        Assert.True(h.Playback.Admit(config, 2));
        Assert.True(h.Playback.Enqueue(config));
        Assert.Same(config, await h.Queue.TakeAsync(2, default));
        await h.Playback.ConfigureAsync(config, default);
        h.Playback.MarkReady(config);
        var ready = h.Playback.CreateReady(config);
        if (readyWritten)
        {
            await h.Playback.StartControlWrite(ready, () => Task.CompletedTask, h.Playback.ReadinessToken(config));
            h.Playback.ReadyWritten(config);
        }
        var commit = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 2),
                ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                ("recoveryPtsUs", "100000"), ("bootstrap", "midstream"))));
        var notified = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWritten = packet => { if (packet.Type == PacketType.Error) notified.TrySetResult(packet); };
        h.Time = at;
        try
        {
            Assert.False(asyncEntry
                ? await h.Playback.AdmitAudioControlCommitAsync(commit, 2, default)
                : h.Playback.AdmitAudioControlCommit(commit, 2));
        }
        finally { h.Queue.Complete(config); }
        var error = await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("TIMEOUT", JsonObject.Text(error.Object(), "code"));
        Assert.False(JsonObject.Boolean(error.Object(), "fatal"));
        Assert.Equal(2, JsonObject.Number(error.Object(), "track"));
        Assert.Equal(2, JsonObject.Number(error.Object(), "incarnation"));
        Assert.False(await h.Playback.WaitForAudioCommitAsync(CompressedAudio(100_000), 2, default));
        Assert.False(h.Playback.AdmitAudioControlCommit(commit, 2));
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(2, 3)).Code);
        await h.Present(Video(100_000, key: false), 1);
        Assert.Equal(2, h.Native.Presented.Count(packet => packet.Track == 1));
        Assert.DoesNotContain(h.Native.Presented, packet => packet.Track == 2);
    }

    [Fact]
    public async Task AudioControlReadyWaitRetirementCannotAdmitOrFailTheReplacementOwner()
    {
        await using var h = new Harness(audio: "opus", video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = Configuration(2, codec: "opus");
        Assert.True(h.Playback.Admit(config, 1));
        Assert.True(h.Playback.Enqueue(config));
        Assert.Same(config, await h.Queue.TakeAsync(2, default));
        await h.Playback.ConfigureAsync(config, default);
        h.Playback.MarkReady(config);
        var ready = h.Playback.CreateReady(config);
        var commit = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1),
                ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                ("recoveryPtsUs", "100000"), ("bootstrap", "initial"))));
        var pending = h.Playback.AdmitAudioControlCommitAsync(commit, 1, default).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.True(h.Playback.RetireLane(2, 1));
        h.Queue.Complete(config);
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2);
        Assert.False(await h.Playback.AdmitAudioControlCommitAsync(commit, 1, default));
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData("mark")]
    [InlineData("start")]
    [InlineData("settle")]
    public async Task CurrentAudioReadinessExpiryStaysLocalAndRejectsWaitingCommit(string phase)
    {
        await using var h = new Harness(audio: "opus");
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.True(h.Playback.BeginLane(2, 2));
        var config = await h.Configure(2, 2, publishReady: false);
        var notified = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWritten = packet => { if (packet.Type == PacketType.Error) notified.TrySetResult(packet); };
        Task<bool>? pending = null;
        Packet? ready = null;
        var writerStarted = false;
        Task Write()
        {
            writerStarted = true;
            return Task.CompletedTask;
        }
        if (phase != "mark")
        {
            Assert.True(h.Playback.TryMarkReady(config));
            ready = h.Playback.CreateReady(config);
            var commit = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("incarnation", 2),
                    ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                    ("recoveryPtsUs", "100000"), ("bootstrap", "initial"))));
            pending = h.Playback.AdmitAudioControlCommitAsync(commit, 2, default).AsTask();
            Assert.False(pending.IsCompleted);
            if (phase == "settle")
                await h.Playback.StartControlWrite(ready, Write, h.Playback.ReadinessToken(config));
        }
        h.Time = 10_000;
        if (phase == "mark") Assert.False(h.Playback.TryMarkReady(config));
        else if (phase == "start")
            Assert.Throws<OperationCanceledException>(() =>
            {
                _ = h.Playback.StartControlWrite(ready!, Write, h.Playback.ReadinessToken(config));
            });
        else Assert.False(h.Playback.TryReadyWritten(config));
        Assert.Equal(phase == "settle", writerStarted);
        if (pending is not null) Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var error = await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("TIMEOUT", JsonObject.Text(error.Object(), "code"));
        Assert.False(JsonObject.Boolean(error.Object(), "fatal"));
        Assert.Equal(2, JsonObject.Number(error.Object(), "track"));
        Assert.False(h.Playback.IsCurrentConfiguration(config));
        await h.Present(Video(100_000, key: false), 1);
        Assert.Equal(2, h.Native.Presented.Count(packet => packet.Track == 1));
        Assert.DoesNotContain(h.Native.Presented, packet => packet.Track == 2);
    }

    [Fact]
    public async Task TimelyAudioReadyPublicationReleasesOnlyItsMatchingCommit()
    {
        await using var h = new Harness(audio: "opus", video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = await h.Configure(2, 1, publishReady: false);
        Assert.True(h.Playback.TryMarkReady(config));
        var ready = h.Playback.CreateReady(config);
        var commit = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1),
                ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                ("recoveryPtsUs", "100000"), ("bootstrap", "initial"))));
        var pending = h.Playback.AdmitAudioControlCommitAsync(commit, 1, default).AsTask();
        await h.Playback.StartControlWrite(ready, () => Task.CompletedTask, h.Playback.ReadinessToken(config));
        Assert.False(pending.IsCompleted);
        h.Time = 9_999;
        Assert.True(h.Playback.TryReadyWritten(config));
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await h.Present(CompressedAudio(100_000), 1);
        Assert.Single(h.Native.Presented);
        Assert.False(h.Playback.State.AudioRecovering);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Fact]
    public async Task StaleAudioReadySettlementCannotExpireOrAdmitTheReplacementOwner()
    {
        await using var h = new Harness(audio: "opus");
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = await h.Configure(2, 1, publishReady: false);
        Assert.True(h.Playback.TryMarkReady(config));
        var ready = h.Playback.CreateReady(config);
        var commit = new Packet(PacketType.AudioRecoveryCommit, 1, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1),
                ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                ("recoveryPtsUs", "100000"), ("bootstrap", "initial"))));
        var pending = h.Playback.AdmitAudioControlCommitAsync(commit, 1, default).AsTask();
        await h.Playback.StartControlWrite(ready, () => Task.CompletedTask, h.Playback.ReadinessToken(config));
        h.Time = 5_000;
        Assert.True(h.Playback.RetireLane(2, 1));
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, marker: 100_000);
        h.Time = 10_000;
        Assert.False(h.Playback.TryMarkReady(config));
        Assert.False(h.Playback.TryReadyWritten(config));
        Assert.False(await h.Playback.AdmitAudioControlCommitAsync(commit, 1, default));
        await h.Present(CompressedAudio(100_000), 2);
        await h.Present(Video(100_000, key: false), 1);
        Assert.Single(h.Native.Presented, packet => packet.Track == 2);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualAudioReadyWriterFailureIsNotLocalReadinessExpiry(bool timeout)
    {
        await using var h = new Harness(audio: "opus", video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = await h.Configure(2, 1, publishReady: false);
        Assert.True(h.Playback.TryMarkReady(config));
        var ready = h.Playback.CreateReady(config);
        Exception failure = timeout ? new TimeoutException("Actual READY writer timeout") :
            new IOException("Actual READY writer failure");
        var observed = await Record.ExceptionAsync(() => h.Playback.StartControlWrite(ready, () =>
        {
            h.Time = 10_000;
            return Task.FromException(failure);
        }, h.Playback.ReadinessToken(config)));
        Assert.Same(failure, observed);
        Assert.True(h.Playback.IsCurrentConfiguration(config));
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData("independent", false, "mark")]
    [InlineData("independent", false, "start")]
    [InlineData("independent", false, "settle")]
    [InlineData("independent", true, "mark")]
    [InlineData("independent", true, "start")]
    [InlineData("independent", true, "settle")]
    [InlineData("android-v2", false, "mark")]
    [InlineData("android-v2", false, "start")]
    [InlineData("android-v2", false, "settle")]
    [InlineData("android-v2", true, "mark")]
    [InlineData("android-v2", true, "start")]
    [InlineData("android-v2", true, "settle")]
    [InlineData("windows-v1", false, "mark")]
    [InlineData("windows-v1", false, "start")]
    [InlineData("windows-v1", false, "settle")]
    [InlineData("windows-v1", true, "mark")]
    [InlineData("windows-v1", true, "start")]
    [InlineData("windows-v1", true, "settle")]
    public async Task CurrentVideoReadyExpiryUsesInitialRetryOrCanonicalOriginalBudget(
        string profile, bool established, string phase)
    {
        await using var h = new Harness(estimated: profile == "android-v2", windows: profile == "windows-v1");
        Assert.True(h.Playback.BeginLane(1, 1));
        var incarnation = 1;
        if (established)
        {
            await h.Configure(1, 1);
            await h.Present(Video(), 1);
            incarnation = 2;
            Assert.True(h.Playback.BeginLane(1, incarnation));
        }
        var config = await h.Configure(1, incarnation, publishReady: false);
        Packet? ready = null;
        var writerStarted = false;
        Task Write()
        {
            writerStarted = true;
            return Task.CompletedTask;
        }
        if (phase != "mark")
        {
            Assert.True(h.Playback.TryMarkReady(config));
            ready = h.Playback.CreateReady(config);
            if (phase == "settle")
                await h.Playback.StartControlWrite(ready, Write, h.Playback.ReadinessToken(config));
        }
        bool Settle()
        {
            if (phase == "mark") return h.Playback.TryMarkReady(config);
            if (phase == "settle") return h.Playback.TryReadyWritten(config);
            _ = h.Playback.StartControlWrite(ready!, Write, h.Playback.ReadinessToken(config));
            return true;
        }
        h.Time = 10_000;
        if (established)
        {
            var error = Assert.Throws<ProtocolException>(() => { _ = Settle(); });
            Assert.True(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(error));
            var siblingError = Assert.Throws<ProtocolException>(() => h.Playback.CheckRecoveryHealth(2));
            Assert.Equal(error.Code, siblingError.Code);
            Assert.Equal(error.Message, siblingError.Message);
        }
        else
        {
            if (phase == "start") Assert.Throws<OperationCanceledException>(() => { _ = Settle(); });
            else Assert.False(Settle());
            Assert.False(h.Playback.IsCurrentConfiguration(config));
            Assert.Equal(incarnation, h.Playback.RetiredLaneIncarnation(1));
            await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(h.Playback.BeginLane(1, incarnation + 1));
            await h.Configure(1, incarnation + 1);
            await h.Present(Video(100_000), incarnation + 1);
            h.Playback.CheckRecoveryHealth(1);
            Assert.False(h.Playback.State.VideoRecovering);
        }
        Assert.Equal(phase == "settle", writerStarted);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData("independent", false)]
    [InlineData("independent", true)]
    [InlineData("android-v2", false)]
    [InlineData("android-v2", true)]
    [InlineData("windows-v1", false)]
    [InlineData("windows-v1", true)]
    public async Task TimelyVideoReadySettlementPreservesCurrentCompleteAuthority(string profile, bool established)
    {
        await using var h = new Harness(estimated: profile == "android-v2", windows: profile == "windows-v1");
        Assert.True(h.Playback.BeginLane(1, 1));
        var incarnation = 1;
        if (established)
        {
            await h.Configure(1, 1);
            await h.Present(Video(), 1);
            incarnation = 2;
            Assert.True(h.Playback.BeginLane(1, incarnation));
        }
        var config = await h.Configure(1, incarnation, publishReady: false);
        Assert.True(h.Playback.TryMarkReady(config));
        var ready = h.Playback.CreateReady(config);
        var waiting = h.Playback.WaitForReadyPublicationAsync(Video(), incarnation, default).AsTask();
        await h.Playback.StartControlWrite(ready, () => Task.CompletedTask, h.Playback.ReadinessToken(config));
        Assert.False(waiting.IsCompleted);
        h.Time = 9_999;
        Assert.True(h.Playback.TryReadyWritten(config));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        await h.Present(Video(), incarnation);
        h.Time = 10_000;
        h.Playback.CheckRecoveryHealth(1);
        Assert.False(h.Playback.State.VideoRecovering);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData("independent", false)]
    [InlineData("independent", true)]
    [InlineData("android-v2", false)]
    [InlineData("android-v2", true)]
    [InlineData("windows-v1", false)]
    [InlineData("windows-v1", true)]
    public async Task StaleVideoReadySettlementCannotExpireOrAdmitTheReplacementOwner(string profile, bool established)
    {
        await using var h = new Harness(estimated: profile == "android-v2", windows: profile == "windows-v1");
        Assert.True(h.Playback.BeginLane(1, 1));
        var config = await h.Configure(1, 1, publishReady: false);
        Assert.True(h.Playback.TryMarkReady(config));
        var ready = h.Playback.CreateReady(config);
        await h.Playback.StartControlWrite(ready, () => Task.CompletedTask, h.Playback.ReadinessToken(config));
        if (established)
        {
            Assert.True(h.Playback.TryReadyWritten(config));
            await h.Present(Video(), 1);
        }
        var waiting = h.Playback.WaitForReadyPublicationAsync(Video(), 1, default).AsTask();
        Assert.Equal(established, waiting.IsCompleted);
        h.Time = 5_000;
        Assert.True(h.Playback.BeginLane(1, 2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var replacement = await h.Configure(1, 2);
        h.Time = 10_000;
        Assert.False(h.Playback.TryMarkReady(config));
        Assert.False(h.Playback.TryReadyWritten(config));
        Assert.False(h.Playback.Admit(Video(100_000), 1));
        Assert.True(h.Playback.IsCurrentConfiguration(replacement));
        await h.Present(Video(100_000), 2);
        h.Playback.CheckRecoveryHealth(1);
        Assert.False(h.Playback.State.VideoRecovering);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData("independent", false, false)]
    [InlineData("independent", false, true)]
    [InlineData("independent", true, false)]
    [InlineData("independent", true, true)]
    [InlineData("android-v2", false, false)]
    [InlineData("android-v2", false, true)]
    [InlineData("android-v2", true, false)]
    [InlineData("android-v2", true, true)]
    [InlineData("windows-v1", false, false)]
    [InlineData("windows-v1", false, true)]
    [InlineData("windows-v1", true, false)]
    [InlineData("windows-v1", true, true)]
    public async Task ActualVideoReadyWriterFailureIsNotLocalReadinessExpiry(string profile, bool established, bool timeout)
    {
        await using var h = new Harness(estimated: profile == "android-v2", windows: profile == "windows-v1");
        Assert.True(h.Playback.BeginLane(1, 1));
        var incarnation = 1;
        if (established)
        {
            await h.Configure(1, 1);
            await h.Present(Video(), 1);
            incarnation = 2;
            Assert.True(h.Playback.BeginLane(1, incarnation));
        }
        var config = await h.Configure(1, incarnation, publishReady: false);
        Assert.True(h.Playback.TryMarkReady(config));
        var ready = h.Playback.CreateReady(config);
        Exception failure = timeout ? new TimeoutException("Actual READY writer timeout") :
            new IOException("Actual READY writer failure");
        var observed = await Record.ExceptionAsync(() => h.Playback.StartControlWrite(ready, () =>
        {
            h.Time = 10_000;
            return Task.FromException(failure);
        }, h.Playback.ReadinessToken(config)));
        Assert.Same(failure, observed);
        Assert.True(h.Playback.IsCurrentConfiguration(config));
        Assert.Equal(0, h.Playback.RetiredLaneIncarnation(1));
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
    }

    [Theory]
    [InlineData(false, "key")]
    [InlineData(false, "complete")]
    [InlineData(false, "request")]
    [InlineData(true, "key")]
    [InlineData(true, "complete")]
    [InlineData(true, "request")]
    public async Task QueuedRecoveryProofExpiryUsesTheSameCurrentOwnerLifecycleClassifier(bool established, string kind)
    {
        await using var h = new Harness(windows: true);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        var incarnation = 1;
        if (established)
        {
            await h.Present(Video(), 1);
            incarnation = 2;
            Assert.True(h.Playback.BeginLane(1, incarnation));
            await h.Configure(1, incarnation);
        }
        var expectedState = kind switch
        {
            "key" => StreamRecovery.Key,
            "complete" => StreamRecovery.Complete,
            _ => StreamRecovery.Request
        };
        var queued = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnSend = async (packet, _) =>
        {
            if (JsonObject.Text(packet.Object(), "state") != expectedState) return;
            queued.TrySetResult(packet);
            await release.Task;
        };
        Task processing;
        if (kind == "request")
        {
            h.Playback.Pressure(1, "Queued request expiry");
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(h.Playback)!;
            var track = tracks.GetValue(0)!;
            lock (track.GetType().GetField("Gate")!.GetValue(track)!)
                processing = Task.WhenAll((HashSet<Task>)track.GetType().GetField("Jobs")!.GetValue(track)!);
        }
        else processing = h.Present(Video(), incarnation);
        try
        {
            var packet = await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
            h.Time = 10_000;
            if (established)
            {
                var error = Assert.Throws<ProtocolException>(() => { _ = h.Playback.TryExpireQueuedControlWrite(packet); });
                Assert.True(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(error));
            }
            else Assert.True(h.Playback.TryExpireQueuedControlWrite(packet));
        }
        finally { release.TrySetResult(); }
        var result = await Record.ExceptionAsync(() => processing.WaitAsync(TimeSpan.FromSeconds(5)));
        if (established)
        {
            if (kind != "request")
                Assert.True(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(Assert.IsType<ProtocolException>(result)));
            Assert.True(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(
                Assert.Throws<ProtocolException>(() => h.Playback.CheckRecoveryHealth(1))));
        }
        else
        {
            Assert.Null(result);
            await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(h.Playback.BeginLane(1, incarnation + 1));
        }
    }

    [Theory]
    [InlineData("independent")]
    [InlineData("android-v2")]
    [InlineData("windows-v1")]
    public async Task CurrentPeerAudioTerminalLossNotifiesAfterFencingExactlyOnce(string profile)
    {
        await using var h = new Harness(estimated: profile == "android-v2", windows: profile == "windows-v1");
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        var audioConfig = await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        await h.Present(Video(), 1);
        var fenced = false;
        h.Native.OnFenceAudioPresentation = () => fenced = true;
        h.Native.OnMarkAudioLost = () =>
        {
            Assert.False(h.Playback.IsCurrentConfiguration(audioConfig));
            if (profile != "independent") Assert.True(fenced);
        };
        Assert.True(h.Playback.AcceptAudioTrackFailure(new("AUDIO_FAILED", "peer", 1, 1)));
        Assert.Equal(1, h.Native.AudioLossNotifications);
        Assert.Contains("audioTerminalFailure=AUDIO_FAILED", h.Playback.Diagnostics);
        Assert.False(h.Playback.AcceptAudioTrackFailure(new("AUDIO_FAILED", "duplicate", 1, 1)));
        Assert.Equal(1, h.Native.AudioLossNotifications);
        Assert.Equal("AUDIO_FAILED", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(2, 2)).Code);
        Assert.False(h.Playback.Admit(QueueAndTrackTests.Media(100_000, 2), 1));
        await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, h.Native.AudioLossNotifications);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
        await h.Present(Video(100_000, key: false), 1);
    }

    [Theory]
    [InlineData("independent")]
    [InlineData("android-v2")]
    [InlineData("windows-v1")]
    public async Task RecoverableAudioRetirementAndStaleFailureNeverPublishTerminalLoss(string profile)
    {
        await using var h = new Harness(estimated: profile == "android-v2", windows: profile == "windows-v1");
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        Assert.True(h.Playback.RetireLane(2, 1));
        Assert.Equal(0, h.Native.AudioLossNotifications);
        await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(2, 2));
        var replacement = await h.Configure(2, 2);
        Assert.False(h.Playback.AcceptAudioTrackFailure(new("AUDIO_FAILED", "retired", 1, 1)));
        Assert.Equal(0, h.Native.AudioLossNotifications);
        Assert.True(h.Playback.IsCurrentConfiguration(replacement));
        Assert.Contains("audioTerminalFailure=none", h.Playback.Diagnostics);
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 2);
        Assert.Equal(0, h.Native.AudioLossNotifications);
    }

    [Fact]
    public async Task PeerAudioFailureIgnoresRetiredLaneAndCannotReviveOrEcho()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2);
        Assert.False(h.Playback.AcceptAudioTrackFailure(new("TIMEOUT", "old", 1, 1)));
        Assert.True(h.Playback.AcceptAudioTrackFailure(new("AUDIO_FAILED", "peer", 1, 2)));
        Assert.False(h.Playback.AcceptAudioTrackFailure(new("AUDIO_FAILED", "peer", 1, 2)));
        Assert.Equal("AUDIO_FAILED", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(2, 3)).Code);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Error);
        await h.Present(Video(), 1);
        Assert.Contains(h.Native.Presented, packet => packet.Track == 1);
    }

    [Fact]
    public async Task ReadyCompletionCannotPublishAfterSetupDeadline()
    {
        await using var h = new Harness(video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = Configuration(2);
        Assert.True(h.Playback.Admit(config, 1));
        Assert.True(h.Playback.Enqueue(config));
        Assert.Same(config, await h.Queue.TakeAsync(2, default));
        await h.Playback.ConfigureAsync(config, default);
        h.Playback.MarkReady(config);
        h.Time = 10_000;
        Assert.Throws<TimeoutException>(() => h.Playback.ReadyWritten(config));
        var audio = QueueAndTrackTests.Media(100_000, 2);
        Assert.Throws<TimeoutException>(() => h.Playback.Admit(audio, 1));
        h.Queue.Complete(config);
    }

    [Fact]
    public async Task ReadyPublicationWaitExpiresAtSetupDeadlineWithoutWatchdog()
    {
        await using var h = new Harness(video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var config = Configuration(2);
        Assert.True(h.Playback.Admit(config, 1));
        Assert.True(h.Playback.Enqueue(config));
        Assert.Same(config, await h.Queue.TakeAsync(2, default));
        await h.Playback.ConfigureAsync(config, default);
        h.Playback.MarkReady(config);
        h.Time = 9_999;
        var wait = h.Playback.WaitForReadyPublicationAsync(QueueAndTrackTests.Media(100_000, 2), 1, default).AsTask();
        h.Time = 10_000;
        await Assert.ThrowsAsync<TimeoutException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotEqual(0, h.Playback.RetiredLaneIncarnation(2));
        h.Queue.Complete(config);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task CompressedArrivalBurstDrainsWithinTheUnchangedQueueBudgetWithoutRecovery(string codec)
    {
        await using var h = new Harness(audio: codec, queueLimitMs: 250);
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        var sink = new MediaTelemetrySink();
        h.Playback.AttachTelemetry(sink);
        Assert.Equal(0, h.Queue.WaitingSnapshot(2).Entries);
        h.Time += 300;
        Assert.Equal(0, h.Queue.WaitingSnapshot(2).Entries);
        var frames = codec == "opus" ? 960 : 1024;
        var queued = codec == "opus" ? 13 : 12;
        long Pts(int index) => index * frames * 1_000_000L / RecoveryAudio.Rate;
        for (var index = 0; index < queued; index++)
        {
            var packet = CompressedAudio(Pts(index), codec);
            Assert.True(h.Playback.Admit(packet, 1));
            Assert.True(await h.Playback.EnqueueAsync(packet, default));
        }
        var next = CompressedAudio(Pts(queued), codec);
        Assert.True(h.Playback.Admit(next, 1));
        var admission = h.Playback.EnqueueAsync(next, default).AsTask();
        Assert.False(admission.IsCompleted);
        Assert.Equal(queued, h.Queue.WaitingSnapshot(2).Entries);
        Assert.DoesNotContain(sink.Mutations, row => row.Change == ReceiverTelemetryQueueChange.Rejected);

        await h.Present(Video(), 1);
        var first = await h.Queue.TakeAsync(2, default);
        await h.Playback.PresentAsync(first, default);
        h.Queue.Complete(first);
        Assert.True(await admission.WaitAsync(TimeSpan.FromSeconds(2)));
        for (var index = 1; index <= queued; index++)
        {
            var packet = await h.Queue.TakeAsync(2, default);
            Assert.Equal(Pts(index), packet.PtsUs);
            await h.Playback.PresentAsync(packet, default);
            h.Queue.Complete(packet);
        }
        Assert.Equal(queued + 1, h.Native.Presented.Count(packet => packet.Track == 2));
        Assert.Equal(0, h.Queue.Snapshot(2).Entries);
        Assert.Equal(1u, h.Playback.State.ActiveAudioGeneration);
        Assert.Equal(1u, h.Playback.State.ActiveGeneration);
        Assert.DoesNotContain(sink.Mutations, row => row.Change == ReceiverTelemetryQueueChange.Rejected);
        Assert.DoesNotContain(h.Proofs, packet => packet.Object().GetProperty("state").GetString() == StreamRecovery.Request);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiringLaneOrGenerationWhileWaitingNeverAdmitsItsOldPacket(bool replaceGeneration)
    {
        await using var h = new Harness(audio: "opus", video: false, queueLimitMs: 250);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        var sink = new MediaTelemetrySink();
        h.Playback.AttachTelemetry(sink);
        var first = CompressedAudio(0);
        Assert.True(h.Playback.Admit(first, 1));
        Assert.True(h.Playback.Enqueue(first));
        var next = CompressedAudio(260_000);
        Assert.True(h.Playback.Admit(next, 1));
        var admission = h.Playback.EnqueueAsync(next, default).AsTask();
        Assert.False(admission.IsCompleted);

        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, generation: replaceGeneration ? 2u : 1u);
        Assert.False(await admission.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, h.Queue.Snapshot(2).Entries);
        Assert.Empty(h.Native.Presented);
        Assert.DoesNotContain(sink.Mutations, row => row.Change == ReceiverTelemetryQueueChange.Rejected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedRecoveryAdmissionHonorsCancellationOrTheOriginalBound(bool cancel)
    {
        await using var h = new Harness(audio: "opus", queueLimitMs: 250);
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        var sink = new MediaTelemetrySink();
        h.Playback.AttachTelemetry(sink);
        var first = CompressedAudio(0);
        Assert.True(h.Playback.Admit(first, 1));
        Assert.True(h.Playback.Enqueue(first));
        var next = CompressedAudio(260_000);
        Assert.True(h.Playback.Admit(next, 1));
        using var cancellation = new CancellationTokenSource();
        var admission = h.Playback.EnqueueAsync(next, cancellation.Token).AsTask();
        Assert.False(admission.IsCompleted);
        await h.Present(Video(), 1);
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admission);
            Assert.DoesNotContain(sink.Mutations, row => row.Change == ReceiverTelemetryQueueChange.Rejected);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => admission.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("CONGESTION", error.Code);
            var rejected = Assert.Single(sink.Mutations, row => row.Change == ReceiverTelemetryQueueChange.Rejected);
            Assert.Equal(ReceiverTelemetryQueueLimit.Span, rejected.Rejection);
            Assert.True(h.Playback.Pressure(next, 1, error.Message));
            Assert.True(h.Playback.State.AudioRecovering);
            Assert.False(h.Playback.State.VideoRecovering);
        }
        Assert.Equal(cancel ? 1 : 0, h.Queue.Snapshot(2).Entries);
        Assert.Equal(1u, h.Playback.State.ActiveGeneration);
    }

    [Fact]
    public async Task AudioLaneRetirementImmediatelyRevokesManualClockBeforeNativeCleanup()
    {
        await using var h = new Harness(estimated: true);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        Assert.False(h.Native.AudioPresentationFenced);
        Assert.True(h.Playback.RetireLane(2, 1));
        Assert.True(h.Native.AudioPresentationFenced);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TransportVideoRetirementFencesFinalAdmissionBeforeNativeCleanup(
        bool protectedPicture, bool presentationFirst)
    {
        await using var h = new Harness(estimated: true);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        var admission = new AudioVideoAdmission();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        Assert.True(admission.Publish(new(1_000_000, 10_000, admission.BeginAudioEpoch())));
        h.Native.OnFenceVideoAdmission = () => { admission.FenceVideo(); };
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnRetire = _ => cleanup.Task;
        try
        {
            var admitted = presentationFirst && admission.TryAdmit(owner, 900_000, protectedPicture, () => 10_000);
            Assert.True(h.Playback.RetireLane(1, 1));
            Assert.Equal(presentationFirst, admitted);
            Assert.True(h.Native.VideoAdmissionFenced);
            Assert.False(admission.TryAdmit(owner, 900_001, protectedPicture, () => 10_000));
            Assert.Empty(h.Native.Retired);
        }
        finally { cleanup.TrySetResult(); }
    }

    [Fact]
    public async Task RejectedManualVideoFencesOldDecoderAdmissionBeforeAsynchronousRetirement()
    {
        await using var h = new Harness(estimated: true);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        h.Playback.Pressure(1);
        Assert.True(h.Native.VideoAdmissionFenced);
        Assert.False(h.Playback.Admit(Video(1, key: false), 1));
        Assert.Empty(h.Native.Presented);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualAudioHoldAdmissionExpiryStopsInsteadOfCyclingProtectedPictures(bool retirementFirst)
    {
        await using var h = new Harness(queueLimitMs: 250, estimated: true);
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        h.Native.IsVideoWaitingForAudio = true;
        var first = Video();
        Assert.True(h.Playback.Admit(first, 1));
        Assert.True(h.Playback.Enqueue(first));
        var next = Video(260_000, key: false);
        Assert.True(h.Playback.Admit(next, 1));
        var admission = h.Playback.EnqueueAsync(next, default).AsTask();
        Assert.False(admission.IsCompleted);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        Assert.Contains(h.Native.Presented, packet => packet.Track == 2);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => admission.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("INTERNAL", error.Code);
        Assert.Contains("waiting for played audio", error.Message);
        Assert.DoesNotContain(h.Proofs, packet => packet.Type == PacketType.Status &&
            JsonObject.Text(packet.Object(), "state") == StreamRecovery.Request);
        Assert.DoesNotContain(h.Native.Presented, packet => packet.Track == 1);
        Assert.True(h.Playback.IsAudioWaitAdmissionFailure(error));
        var failureClaimed = 0;
        bool Claim() => Interlocked.CompareExchange(ref failureClaimed, 1, 0) == 0;
        if (!retirementFirst)
        {
            Assert.True(h.Playback.TryClaimAudioWaitAdmissionFailure(error, 1, Claim, out var selected));
            Assert.Same(error, selected);
        }
        Assert.True(h.Playback.RetireLane(1, 1));
        await h.Playback.TrackRetirementCompletion(1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        Assert.False(h.Playback.TryClaimAudioWaitAdmissionFailure(error, 1, Claim, out _));
        Assert.Equal(retirementFirst ? 0 : 1, failureClaimed);
        if (retirementFirst) await h.Present(Video(), 2);
    }

    [Fact]
    public async Task RetiredTimedOutAdmissionCannotPressureReplacementGenerationOnNewLane()
    {
        await using var h = new Harness(audio: "opus", video: false, queueLimitMs: 250);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        var sink = new MediaTelemetrySink();
        h.Playback.AttachTelemetry(sink);
        var first = CompressedAudio(0);
        Assert.True(h.Playback.Admit(first, 1));
        Assert.True(h.Playback.Enqueue(first));
        var old = CompressedAudio(260_000);
        Assert.True(h.Playback.Admit(old, 1));
        var failure = await Assert.ThrowsAsync<ProtocolException>(
            () => h.Playback.EnqueueAsync(old, default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("CONGESTION", failure.Code);
        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, generation: 2, marker: 300_000);
        var freezes = sink.Events.Count(item => item.Event == "freeze");
        Assert.False(h.Playback.Pressure(old, 1, failure.Message));
        Assert.Equal(freezes, sink.Events.Count(item => item.Event == "freeze"));
        Assert.Equal(2u, h.Playback.State.ActiveAudioGeneration);
        var current = QueueAndTrackTests.Media(300_000, 2, generation: 2) with { Payload = [0xf8, 0xff, 0xfe] };
        Assert.True(h.Playback.Admit(current, 2));
        Assert.True(await h.Playback.EnqueueAsync(current, default));
        Assert.Same(current, await h.Queue.TakeAsync(2, default));
        h.Queue.Complete(current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialLaneAndConstructionLeaveCausalEvidenceLiveUntilPressureOrRetirement(bool pressure)
    {
        await using var h = new Harness(video: false);
        var collector = new ReceiverTelemetryCollector();
        h.Playback.AttachTelemetry(collector);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);

        void Checkpoints(long at, long pts)
        {
            collector.Checkpoint(ReceiverTelemetryCheckpoint.Input(1, at, at, pts, -1, -1, -1, -1, -1,
                -1, -1, 0, 1, -1, -1, -1, -1));
            collector.Checkpoint(ReceiverTelemetryCheckpoint.Trim(1, at, 1, pts, pts, pts, pts, 1, 1));
        }
        TelemetryBatch Publish() => SessionTelemetryV2.Parse(collector.Publish(), TelemetryEndpoint.Receiver, true);

        Checkpoints(10, 123);
        var live = Publish();
        Assert.Equal(-1, Assert.Single(live.Events, row => row.Kind == 11 && row.Stage == 8).Details[4]);
        Assert.Contains(live.Events, row => row.Kind == 11 && row.Stage == 4 && row.Value == 0 &&
            row.Details[1] == 123);

        if (pressure)
        {
            h.Queue.Add(QueueAndTrackTests.Media(0, 2));
            Assert.Throws<ProtocolException>(() => h.Queue.Add(QueueAndTrackTests.Media(500_001, 2)));
        }
        else
        {
            Assert.True(h.Playback.RetireLane(2, 1));
            await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Checkpoints(20, 999);
        var frozen = Publish();
        Assert.Contains(frozen.Events, row => row.Kind == 11 && row.Stage == 8 && row.Generation == 1 &&
            row.Details[4] == 2);
        Assert.Contains(frozen.Events, row => row.Kind == 11 && row.Stage == 4 && row.Value == 1 &&
            row.Details[1] == 123);
        Assert.Contains(frozen.Events, row => row.Kind == 11 && row.Stage == 7 && row.Value == 1 &&
            row.Details[1] == 123);
        Assert.DoesNotContain(frozen.Events, row => row.Kind == 11 && row.AtNs == 20);
        if (pressure) Assert.NotNull(frozen.FirstPressure);
    }

    [Fact]
    public async Task NativeConfigurationFailureRetiresOnlyItsTrack()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        h.Native.OnConfigure = (packet, _) => packet.Track == 1
            ? Task.FromException(new IOException("decoder failed")) : Task.CompletedTask;
        var config = Configuration(1);
        Assert.True(h.Playback.Admit(config, 1));
        var error = await Assert.ThrowsAsync<RecoveryPlayback.NativeFailure>(() =>
            h.Playback.ConfigureAsync(config, default).AsTask());
        Assert.True(h.Playback.RetireNativeFailure(config, error));
        await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        Assert.Contains(1u, h.Native.Retired);
        Assert.DoesNotContain(2u, h.Native.Retired);
        Assert.False(h.Playback.Admit(Video(), 1));
        h.Native.OnConfigure = null;
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        await h.Present(Video(), 2);
        Assert.False(h.Playback.State.Recovering);
    }

    [Fact]
    public async Task BlockedNativeRetirementKeepsItsSlotUntilRealCleanupSucceeds()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnRetire = async track =>
        {
            if (track != 1) return;
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            Assert.True(h.Playback.RetireLane(1, 1));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("BUSY", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 2)).Code);
            Assert.False(h.Playback.TrackRetirementCompletion(1).IsCompleted);
            await h.Present(QueueAndTrackTests.Media(0, 2), 1);
            h.Time = 10_000;
            h.Playback.CheckHealth();
            Assert.Equal("BUSY", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 2)).Code);
            await h.Present(QueueAndTrackTests.Media(100_000, 2), 1);
            Assert.Single(h.Native.Configured, configuration => configuration.Track == 1);
        }
        finally
        {
            release.TrySetResult();
            await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        await h.Present(Video(200_000), 2);
        Assert.Equal(2, h.Native.Configured.Count(configuration => configuration.Track == 1));
    }

    [Fact]
    public async Task NativeHealthObservationIsActuallyJoinedBeforeRetiringResources()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnHealth = track =>
        {
            if (track != 1) return;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var epoch = Assert.IsType<CancellationToken>(h.Playback.CapturePlaybackHealthEpoch(1));
        var health = h.Playback.StartPlaybackHealth(1, epoch);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(h.Playback.RetireLane(1, 1));
            Assert.Equal("BUSY", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 2)).Code);
            Assert.Empty(h.Native.Retired);
            await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        }
        finally
        {
            release.TrySetResult();
            await health.WaitAsync(TimeSpan.FromSeconds(5));
            await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Contains(1u, h.Native.Retired);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedNativeCleanupLeavesSiblingRunningAndFailureSticky(bool canceled)
    {
        var h = new Harness();
        Exception cleanupFailure = canceled
            ? new OperationCanceledException("native cleanup canceled")
            : new IOException("native cleanup failed");
        try
        {
            Assert.True(h.Playback.BeginLane(1, 1));
            Assert.True(h.Playback.BeginLane(2, 1));
            await h.Configure(1, 1);
            await h.Configure(2, 1);
            h.Native.OnRetire = track => track == 1
                ? Task.FromException(cleanupFailure) : Task.CompletedTask;
            Assert.True(h.Playback.RetireLane(1, 1));
            var failure = await Assert.ThrowsAsync<IOException>(() => h.Playback.TrackRetirementCompletion(1));
            Assert.Same(cleanupFailure, canceled ? failure.InnerException : failure);
            h.Playback.CheckHealth();
            Assert.Equal("DECODER_FAILED", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 2)).Code);
            await h.Present(QueueAndTrackTests.Media(0, 2), 1);
            Assert.Single(h.Native.Configured, configuration => configuration.Track == 1);
        }
        finally
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => h.DisposeAsync().AsTask());
            Assert.Same(cleanupFailure, canceled ? failure.InnerException : failure);
        }
    }

    [Fact]
    public async Task FailedAudioCleanupQuarantinesReplacementWhileVideoAndControlContinue()
    {
        var h = new Harness(audio: "opus");
        var cleanupFailure = new IOException("audio native cleanup failed");
        try
        {
            Assert.True(h.Playback.BeginLane(1, 1));
            Assert.True(h.Playback.BeginLane(2, 1));
            await h.Configure(1, 1);
            await h.Configure(2, 1);
            h.Native.OnRetire = track => track == 2
                ? Task.FromException(cleanupFailure) : Task.CompletedTask;
            Assert.True(h.Playback.RetireLane(2, 1));
            Assert.Same(cleanupFailure, await Assert.ThrowsAsync<IOException>(
                () => h.Playback.TrackRetirementCompletion(2)));
            h.Playback.CheckHealth();
            Assert.Equal("AUDIO_FAILED", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(2, 2)).Code);
            Assert.Single(h.Native.Configured, configuration => configuration.Track == 2);
            await h.Present(Video(), 1);
            Assert.Contains(h.Native.Presented, packet => packet.Track == 1);
            Assert.Contains(h.Proofs, packet => JsonObject.Text(packet.Object(), "state") == StreamRecovery.Complete &&
                JsonObject.Number(packet.Object(), "track") == 1);
        }
        finally
        {
            Assert.Same(cleanupFailure, await Assert.ThrowsAsync<IOException>(() => h.DisposeAsync().AsTask()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualControlProofWriteFailureIsNotClassifiedAsNativeFailure(bool timeout)
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        h.OnSend = (_, _) => Task.FromException(timeout
            ? new TimeoutException("control write failed") : new IOException("control write failed"));
        if (timeout) await Assert.ThrowsAsync<TimeoutException>(() => h.Present(Video(), 1));
        else await Assert.ThrowsAsync<IOException>(() => h.Present(Video(), 1));
        Assert.Empty(h.Native.Retired);
    }

    [Fact]
    public async Task ProofPhaseDeadlineAtControlAdmissionRetiresOnlyThatAttempt()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        h.OnSend = (_, _) => { h.Time = 10_000; return Task.CompletedTask; };
        await h.Present(Video(), 1);
        Assert.Equal(2, JsonObject.Number(Assert.Single(h.Proofs).Object(), "track"));
        Assert.True(h.Playback.State.VideoRecovering);
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 1);
        Assert.Equal(2, h.Native.Presented.Count(packet => packet.Track == 2));
    }

    [Fact]
    public async Task ScheduledProofDoesNotCaptureTheRetiredWatchdogContext()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        h.Native.EmitVideoProof = false;
        await h.Present(Video(), 1);
        h.Native.CompleteVideoDecode(0);
        h.Native.CompleteVideoPresentation(0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnSend = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var context = new RetiredContext();
        var previous = SynchronizationContext.Current;
        Task polling;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            polling = h.Playback.ScheduleProofPolling(1, default);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            context.Retired = true;
            release.TrySetResult();
        }
        await polling.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, context.LatePosts);
        Assert.Equal(2, h.Proofs.Count);
    }

    [Fact]
    public async Task HealthyAudioPlaysWhileVideoConfigurationIsBlocked()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnConfigure = async (packet, token) =>
        {
            if (packet.Track != 1) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var video = h.Configure(1, 1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await h.Configure(2, 1).WaitAsync(TimeSpan.FromSeconds(5));
            await h.Present(QueueAndTrackTests.Media(0, 2), 1).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(h.Native.Presented, packet => packet.Track == 2);
            Assert.False(video.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await video;
    }

    [Fact]
    public async Task NewIncarnationReplaysSourceButFencesOldReadyAndMediaAndRequiresNewKey()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 7));
        var old = await h.Configure(1, 7);
        var ready = h.Playback.CreateReady(old);
        using var encoded = new MemoryStream();
        await Wire.WriteAsync(encoded, ready, default);
        encoded.Position = 0;
        var decodedReady = await Wire.ReadAsync(encoded, default);
        Assert.Equal((PacketType.StreamReady, 1L, 1u, 1u, -1L),
            (decodedReady.Type, decodedReady.Session, decodedReady.Track, decodedReady.Generation, decodedReady.PtsUs));
        Assert.Equal(7, JsonObject.Number(decodedReady.Object(), "incarnation"));
        Assert.Equal(7, JsonObject.Number(ready.Object(), "incarnation"));
        var queued = Video();
        Assert.True(h.Playback.Admit(queued, 7));
        Assert.True(h.Playback.BeginLane(1, 8));
        Assert.False(h.Playback.BeginLane(1, 7));
        Assert.False(h.Playback.BeginLane(1, 8));
        Assert.False(h.Playback.IsCurrentConfiguration(old));
        Assert.True(h.Playback.ReadinessToken(old).IsCancellationRequested);
        h.Playback.MarkReady(old);
        h.Playback.ReadyWritten(old);
        Assert.False(h.Playback.Enqueue(queued));
        Assert.False(h.Playback.Admit(Video(), 7));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            h.Playback.StartControlWrite(ready, () => Task.CompletedTask, default));
        await h.Playback.PresentAsync(queued, default);
        Assert.Empty(h.Native.Presented);
        await h.Configure(1, 8);
        Assert.False(h.Playback.Admit(Video(key: false), 8));
        await h.Present(Video(1000), 8);
        Assert.Equal(new[] { (1u, 1u, false), (1u, 1u, true) }, h.Native.Configured.ToArray());
        Assert.Single(h.Native.Presented);
        Assert.All(h.Proofs, packet => Assert.Equal(8, JsonObject.Number(packet.Object(), "incarnation")));
    }

    [Fact]
    public async Task DuplicateConfigurationBeforeReadyIsRejectedButNewLaneMayReplayIt()
    {
        await using var h = new Harness();
        foreach (var track in new uint[] { 1, 2 })
        {
            Assert.True(h.Playback.BeginLane(track, 1));
            Assert.True(h.Playback.Admit(Configuration(track), 1));
            Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(track), 1));
            Assert.True(h.Playback.BeginLane(track, 2));
            Assert.True(h.Playback.Admit(Configuration(track, incarnation: 2), 2));
            Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(track, incarnation: 2), 2));
        }
    }

    [Fact]
    public async Task ReplacementRecoversWithoutInterruptingOtherTrack()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        var video = await h.Configure(1, 1);
        await h.Configure(2, 1);
        Assert.Equal(1, JsonObject.Number(h.Playback.CreateReady(video).Object(), "incarnation"));
        await h.Present(Video(), 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        Assert.Single(h.Proofs, packet => JsonObject.Number(packet.Object(), "track") == 2 &&
            JsonObject.Text(packet.Object(), "state") == RedrainCast.Protocol.StreamRecovery.Complete);
        h.Proofs.Clear();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWritten = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") == RedrainCast.Protocol.StreamRecovery.Request)
                requested.TrySetResult();
        };
        h.Playback.Pressure(1, 1);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await h.Playback.TrackRetirementCompletion(1);
        await h.Present(QueueAndTrackTests.Media(20_000, 2), 1);
        Assert.False(h.Playback.Admit(Video(20_000, key: false), 1));
        h.Time = 1001;
        Assert.True(h.Playback.BeginLane(1, 2));
        var replacement = await h.Configure(1, 2, generation: 2);
        Assert.Equal(2, JsonObject.Number(h.Playback.CreateReady(replacement).Object(), "incarnation"));
        Assert.False(h.Playback.Admit(Video(30_000), 1));
        await h.Present(QueueAndTrackTests.Media(40_000, 2), 1);
        await h.Present(Video(100_000, generation: 2), 2);
        Assert.False(h.Playback.State.VideoRecovering);
        Assert.Equal(3, h.Native.Presented.Count(packet => packet.Track == 2));
        Assert.Single(h.Native.Configured, item => item.Track == 2);
        Assert.Contains(h.Proofs, packet => JsonObject.Text(packet.Object(), "state") ==
            RedrainCast.Protocol.StreamRecovery.Complete && JsonObject.Number(packet.Object(), "generation") == 2);
        Assert.All(h.Proofs, packet => Assert.True(packet.Object().TryGetProperty("incarnation", out _)));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task OldMediaAfterNewConfigurationIsFiltered(uint track)
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(track, 1));
        await h.Configure(track, 1);
        h.Time = 1001;
        var incarnation = 1;
        if (track == 2)
        {
            Assert.True(h.Playback.RetireLane(track, incarnation));
            await h.Playback.TrackRetirementCompletion(track).WaitAsync(TimeSpan.FromSeconds(5));
            incarnation = 2;
            Assert.True(h.Playback.BeginLane(track, incarnation));
        }
        await h.Configure(track, incarnation, generation: 2, cutoff: track == 2 ? 100_000 : null);
        var stale = track == 1 ? Video(1000) : QueueAndTrackTests.Media(1000, 2);
        Assert.False(h.Playback.Admit(stale, incarnation));
        if (track == 2) Assert.False(h.Playback.Admit(stale, 1));
    }

    [Fact]
    public async Task InvalidConfigurationIsRejectedAndActiveVideoRecoveryExpiryIsFatal()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, incarnation: null), 1));
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, generation: 3, incarnation: null), 1));
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, generation: 2, incarnation: 2), 1));
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWritten = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") == RedrainCast.Protocol.StreamRecovery.Request)
                requested.TrySetResult();
        };
        h.Playback.Pressure(1, 1);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Time = 10_000;
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
        Assert.True(h.Playback.State.VideoRecovering);
        Assert.False(h.Playback.Admit(Video(100_000), 1));
    }

    [Fact]
    public async Task AttachingMediaStartsItsOwnAttemptDeadline()
    {
        await using var h = new Harness(audio: null);
        h.Time = 9_000;
        Assert.True(h.Playback.BeginLane(1, 1));
        h.Time = 10_000;
        h.Playback.CheckHealth();
        h.Time = 19_000;
        h.Playback.CheckHealth();
        Assert.True(h.Playback.State.VideoRecovering);
    }

    [Fact]
    public async Task LegacyAudioRecoveryRequiresProgressBeyondSubmission()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        await h.Present(Video(), 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        h.Proofs.Clear();
        h.Native.EmitAudioProof = false;
        h.Time = 1001;
        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, generation: 2, cutoff: 100_000);
        await h.Present(Video(120_000, key: false), 1);
        await h.Present(QueueAndTrackTests.Media(100_000, 2, generation: 2), 2);
        Assert.Empty(h.Proofs);
        h.Native.CompleteAudioSubmission(100_000);
        await h.Playback.PollProofAsync(default);
        Assert.Empty(h.Proofs);
        h.Native.CompleteAudioPresentation(100_000);
        await h.Playback.PollProofAsync(default);
        var proof = Assert.Single(h.Proofs);
        Assert.Equal(RedrainCast.Protocol.StreamRecovery.Complete, JsonObject.Text(proof.Object(), "state"));
        Assert.Equal("100000", JsonObject.Text(proof.Object(), "audioPtsUs"));
        Assert.Equal(2, JsonObject.Number(proof.Object(), "incarnation"));
        Assert.False(h.Playback.State.AudioRecovering);
        Assert.Contains("audioCompletion=legacy-lifecycle", h.Playback.Diagnostics);
        Assert.Equal(1u, h.Playback.State.ActiveGeneration);
        Assert.Single(h.Native.Configured, item => item.Track == 1);
    }

    [Fact]
    public async Task VideoProofWaitsForPresentationWithoutWaitingForAudioReady()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        h.Native.EmitVideoProof = false;
        await h.Configure(1, 1);
        await h.Present(Video(123_456), 1);
        Assert.Empty(h.Proofs);
        h.Native.CompleteVideoDecode(123_456);
        await h.Playback.PollProofAsync(default);
        Assert.Empty(h.Proofs);
        h.Native.CompleteVideoPresentation(123_456);
        await h.Playback.PollProofAsync(default);
        var proofs = h.Proofs.ToArray();
        Assert.Equal(2, proofs.Length);
        Assert.Equal(RedrainCast.Protocol.StreamRecovery.Key, JsonObject.Text(proofs[0].Object(), "state"));
        Assert.Equal(RedrainCast.Protocol.StreamRecovery.Complete, JsonObject.Text(proofs[1].Object(), "state"));
        Assert.All(proofs, proof =>
        {
            Assert.Equal("123456", JsonObject.Text(proof.Object(), "keyPtsUs"));
            Assert.Equal(1, JsonObject.Number(proof.Object(), "incarnation"));
        });
        Assert.DoesNotContain(h.Native.Configured, item => item.Track == 2);
    }

    [Fact]
    public async Task MediaWaitsForStartedReadyPublicationAndRetirementUnblocksWaiter()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        var config = Configuration(1);
        Assert.True(h.Playback.Admit(config, 1));
        await h.Playback.ConfigureAsync(config, default);
        h.Playback.MarkReady(config);
        var waiting = h.Playback.WaitForReadyPublicationAsync(Video(), 1, default).AsTask();
        Assert.False(waiting.IsCompleted);
        h.Playback.ReadyWritten(config);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        h.Time = 1001;
        var next = Configuration(1, generation: 2);
        Assert.True(h.Playback.Admit(next, 1));
        await h.Playback.ConfigureAsync(next, default);
        h.Playback.MarkReady(next);
        waiting = h.Playback.WaitForReadyPublicationAsync(Video(generation: 2), 1, default).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.True(h.Playback.BeginLane(1, 2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(h.Playback.Admit(Video(generation: 2), 1));
    }

    [Fact]
    public async Task NewSourceConfigurationRetiresQueuedV4ReadyWithoutWaitingForItsWrite()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        var old = Configuration(1);
        Assert.True(h.Playback.Admit(old, 1));
        await h.Playback.ConfigureAsync(old, default);
        h.Playback.MarkReady(old);
        var ready = h.Playback.CreateReady(old);
        var next = Configuration(1, generation: 2);
        await h.Playback.WaitForReadyPublicationAsync(next, 1, default).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.Admit(next, 1));
        Assert.True(h.Playback.ReadinessToken(old).IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            h.Playback.StartControlWrite(ready, () => Task.CompletedTask, default));
    }

    [Fact]
    public async Task SameSourceGenerationCannotChangeConfiguration()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        var packet = Configuration(1, incarnation: 2);
        var json = JsonSerializer.SerializeToNode(packet.Object())!;
        json["width"] = 1920;
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(packet with
        {
            Payload = JsonSerializer.SerializeToUtf8Bytes(json)
        }, 2));
        await h.Configure(1, 2);
    }

    [Fact]
    public async Task ConfigurationRequiresExactCanonicalLaneIncarnation()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, incarnation: 2), 1));
        var packet = Configuration(1);
        var json = JsonSerializer.SerializeToNode(packet.Object())!.AsObject();
        json.Remove("incarnation");
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(packet with
        {
            Payload = JsonSerializer.SerializeToUtf8Bytes(json)
        }, 1));
        json["incarnation"] = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonNode>("1.0");
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(packet with
        {
            Payload = JsonSerializer.SerializeToUtf8Bytes(json)
        }, 1));
        await h.Configure(1, 1);
    }

    [Fact]
    public async Task InitialReadyWithoutProofExpiryStillAllowsANewLane()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        h.Time = 11_000;
        h.Playback.CheckHealth();
        await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(1, 2));
        h.Playback.CheckHealth();
        await h.Configure(1, 2);
        await h.Present(Video(), 2);
        h.Playback.CheckHealth();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VideoAggregateExpiryIsFatalWithAttachedOrDetachedLane(bool detached)
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.RetireLane(1, 1));
        await h.Playback.TrackRetirementCompletion(1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        h.Time = 9_000;
        if (detached) Assert.True(h.Playback.RetireLane(1, 2));
        h.Playback.CheckHealth();
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 1);
        Assert.Equal(2, h.Native.Presented.Count(packet => packet.Track == 2));
        h.Time = 10_000;
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 3)).Code);
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckRecoveryHealth(2)).Code);
    }

    [Fact]
    public async Task SiblingTrackWatchdogKeepsTheCanonicalVideoExpiryMessage()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.RetireLane(1, 1));
        await h.Playback.TrackRetirementCompletion(1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        h.Time = 10_000;

        var videoError = Assert.Throws<ProtocolException>(() => h.Playback.CheckRecoveryHealth(1));
        Assert.Equal("TIMEOUT", videoError.Code);
        Assert.Equal("Video recovery exceeded its original ten-second deadline", videoError.Message);
        var siblingError = Assert.Throws<ProtocolException>(() => h.Playback.CheckRecoveryHealth(2));
        Assert.Equal(videoError.Code, siblingError.Code);
        Assert.Equal(videoError.Message, siblingError.Message);
    }

    [Fact]
    public async Task ReplacementVideoLaneCannotExtendOriginalUnresolvedBudget()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.RetireLane(1, 1));
        h.Time = 9_000;
        await h.Playback.TrackRetirementCompletion(1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        h.Time = 10_000;
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
    }

    [Theory]
    [InlineData(9_999, false)]
    [InlineData(10_000, true)]
    public async Task CurrentVideoProofMustCommitBeforeOriginalBudgetExpires(long completionTime, bool expires)
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.RetireLane(1, 1));
        await h.Playback.TrackRetirementCompletion(1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        h.OnWritten = packet =>
        {
            if (packet.Type == PacketType.Status && JsonObject.Text(packet.Object(), "state") == StreamRecovery.Complete)
                h.Time = completionTime;
        };
        if (expires)
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => h.Present(Video(), 2));
            Assert.Equal("TIMEOUT", error.Code);
            Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
            return;
        }
        await h.Present(Video(), 2);
        Assert.False(h.Playback.State.VideoRecovering);
        h.Time = 10_000;
        h.Playback.CheckHealth();
    }

    [Theory]
    [InlineData(false, 9_999)]
    [InlineData(false, 10_000)]
    [InlineData(false, 10_001)]
    [InlineData(true, 10_000)]
    [InlineData(true, 10_001)]
    public async Task AudioWaitFailureClaimSettlesPublishedCompleteBeforeOriginalDeadlineUnderDelayedGate(
        bool completePublished, long claimAt)
    {
        await using var h = new Harness(estimated: true);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnCompleted = async packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return;
            published.TrySetResult();
            await releaseSend.Task;
        };
        h.Time = 9_999;
        var present = completePublished ? h.Present(Video(), 2) : Task.CompletedTask;
        if (completePublished) await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var packet = Video(100_000, key: !completePublished);
        Assert.True(h.Playback.Admit(packet, 2));
        h.Native.IsVideoWaitingForAudio = true;
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var error = (ProtocolException)typeof(RecoveryPlayback).GetMethod("AdmissionError", flags)!
            .Invoke(h.Playback, [packet, new ProtocolException("bounded queue admission", "CONGESTION")])!;
        var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(h.Playback)!;
        var track = tracks.GetValue(0)!;
        var gate = track.GetType().GetField("Gate")!.GetValue(track)!;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                held.TrySetResult();
                releaseGate.Task.GetAwaiter().GetResult();
            }
        });
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var attempting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool Claimed, ProtocolException Failure)> claiming;
        var failureClaimed = 0;
        try
        {
            claiming = Task.Run(() =>
            {
                attempting.TrySetResult();
                var claimed = h.Playback.TryClaimAudioWaitAdmissionFailure(error, 2,
                    () => Interlocked.CompareExchange(ref failureClaimed, 1, 0) == 0, out var selected);
                return (claimed, selected);
            });
            await attempting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(claiming.IsCompleted);
            h.Time = claimAt;
            releaseGate.TrySetResult();
            var result = await claiming.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(result.Claimed);
            Assert.Equal(1, failureClaimed);
            var timeout = !completePublished && claimAt >= 10_000;
            Assert.Equal(timeout ? "TIMEOUT" : "INTERNAL", result.Failure.Code);
            if (timeout) Assert.True(RecoveryPlayback.IsCanonicalVideoRecoveryTimeout(result.Failure));
            else Assert.Same(error, result.Failure);
            if (completePublished)
            {
                Assert.False(h.Playback.State.VideoRecovering);
                h.Playback.CheckRecoveryHealth(1);
            }
            h.Time = Math.Max(claimAt, 10_000);
            Assert.False(h.Playback.TryClaimAudioWaitAdmissionFailure(error, 2,
                () => Interlocked.CompareExchange(ref failureClaimed, 1, 0) == 0, out _));
            Assert.Equal(timeout ? "TIMEOUT" : "INTERNAL", result.Failure.Code);
        }
        finally
        {
            releaseGate.TrySetResult();
            releaseSend.TrySetResult();
        }
        await Task.WhenAll(holder, present).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TimelyVideoWriterPublicationWinsWithTrackGateSettlementBlockedPastExpiry()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnCompleted = async packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return;
            published.TrySetResult();
            await releaseSend.Task;
        };
        h.Time = 9_999;
        var present = h.Present(Video(), 2);
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(h.Playback)!;
        var track = tracks.GetValue(0)!;
        var gate = track.GetType().GetField("Gate")!.GetValue(track)!;
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                gateHeld.TrySetResult();
                releaseGate.Task.GetAwaiter().GetResult();
            }
        });
        await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task health;
        try
        {
            h.Time = 10_001;
            releaseSend.TrySetResult();
            health = Task.Run(() =>
            {
                checking.TrySetResult();
                h.Playback.CheckHealth();
            });
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(health.IsCompleted);
        }
        finally
        {
            releaseSend.TrySetResult();
            releaseGate.TrySetResult();
        }
        await Task.WhenAll(holder, health, present).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(h.Playback.State.VideoRecovering);
        h.Playback.CheckHealth();
    }

    [Fact]
    public async Task ExpiryFirstRejectsWriterPublicationEvenWithEarlierSampledTimestamp()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWrite = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return Task.CompletedTask;
            started.TrySetResult();
            return writer.Task;
        };
        var present = h.Present(Video(), 2);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = 1;
        h.ReadTime = () =>
        {
            if (Interlocked.Exchange(ref capture, 0) != 1) return h.Time;
            sampled.TrySetResult();
            releaseSample.Task.GetAwaiter().GetResult();
            return 9_999;
        };
        writer.TrySetResult();
        try
        {
            await sampled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            h.Time = 10_000;
            Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
        }
        finally { releaseSample.TrySetResult(); }
        Assert.Equal("TIMEOUT", (await Assert.ThrowsAsync<ProtocolException>(() =>
            present.WaitAsync(TimeSpan.FromSeconds(5)))).Code);
        Assert.True(h.Playback.State.VideoRecovering);
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedOrFailedVideoWriterCannotPublishCompletion(bool failed)
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWrite = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return Task.CompletedTask;
            started.TrySetResult();
            return writer.Task;
        };
        var present = h.Present(Video(), 2);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (failed)
        {
            writer.TrySetException(new IOException("Application writer failed"));
            await Assert.ThrowsAsync<IOException>(() => present.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        h.Time = 10_000;
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
        if (!failed)
        {
            writer.TrySetResult();
            await Assert.ThrowsAsync<ProtocolException>(() => present.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.True(h.Playback.State.VideoRecovering);
    }

    [Fact]
    public async Task RetiredVideoWriterPublicationCannotResolveCurrentOriginalBudget()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnWrite = packet =>
        {
            if (JsonObject.Text(packet.Object(), "state") != StreamRecovery.Complete) return Task.CompletedTask;
            started.TrySetResult();
            return writer.Task;
        };
        var present = h.Present(Video(), 2);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(1, 3));
        h.Time = 9_999;
        writer.TrySetResult();
        await present.WaitAsync(TimeSpan.FromSeconds(5));
        h.Time = 10_000;
        Assert.Equal("TIMEOUT", Assert.Throws<ProtocolException>(() => h.Playback.CheckHealth()).Code);
        Assert.True(h.Playback.State.VideoRecovering);
    }

    [Fact]
    public async Task UnattachedAudioExpiryDoesNotStopVideoOrEmitInvalidZeroGenerationProof()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Present(Video(), 1);
        h.Time = 11_000;
        h.Playback.CheckHealth();
        await h.Present(Video(100_000), 1);
        Assert.All(h.Proofs, packet => Assert.Equal(1, JsonObject.Number(packet.Object(), "track")));
        Assert.True(h.Playback.State.AudioRecovering);
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 1);
        Assert.False(h.Playback.State.Recovering);
    }

    [Fact]
    public async Task RetiredConfigurationCompletionCannotMakeReplacementReady()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnConfigure = async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var old = Configuration(1);
        Assert.True(h.Playback.Admit(old, 1));
        var configuring = h.Playback.ConfigureAsync(old, default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(1, 2));
        release.TrySetResult();
        await configuring.WaitAsync(TimeSpan.FromSeconds(5));
        h.Playback.MarkReady(old);
        h.Playback.ReadyWritten(old);
        Assert.Empty(h.Native.Configured);
        Assert.Empty(h.Proofs);
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Video(), 2));
        h.Native.OnConfigure = null;
        await h.Configure(1, 2);
        await h.Present(Video(), 2);
        Assert.Single(h.Native.Configured);
    }

    [Fact]
    public async Task OldSameGenerationProofCannotCompleteReplacementAttempt()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnSend = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
        var submitting = h.Present(Video(), 1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Playback.BeginLane(1, 2));
        release.TrySetResult();
        await submitting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(h.Proofs);
        h.OnSend = null;
        await h.Configure(1, 2);
        Assert.True(h.Playback.State.VideoRecovering);
        await h.Present(Video(1000), 2);
        Assert.False(h.Playback.State.VideoRecovering);
        Assert.All(h.Proofs, packet => Assert.Equal(2, JsonObject.Number(packet.Object(), "incarnation")));
    }

    [Fact]
    public async Task StopCancelsPendingConstructionWithoutPublishingReadyOrProof()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnConfigure = async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var packet = Configuration(1);
        Assert.True(h.Playback.Admit(packet, 1));
        var configuring = h.Playback.ConfigureAsync(packet, default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = h.Playback.DisposeAsync().AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => configuring);
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(h.Native.Configured);
        Assert.Empty(h.Proofs);
        Assert.True(h.Playback.ReadinessToken(packet).IsCancellationRequested);
    }

    [Fact]
    public async Task NewerSourceGenerationMaySkipButCannotWrapOrMoveBackwards()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        await h.Configure(1, 1, int.MaxValue);
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, 0), 1));
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1, 1), 1));
        Assert.False(h.Playback.Admit(Video(generation: 1), 1));
        await h.Present(Video(generation: int.MaxValue), 1);
    }

    [Fact]
    public async Task CancellingConfigurationDoesNotPoisonSuccessfullyRetiredNativeSlot()
    {
        await using var h = new Harness(audio: null);
        Assert.True(h.Playback.BeginLane(1, 1));
        await h.Configure(1, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Native.OnRetire = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        using var cancellation = new CancellationTokenSource();
        var configuration = Configuration(1, generation: 2);
        Assert.True(h.Playback.Admit(configuration, 1));
        var configuring = h.Playback.ConfigureAsync(configuration, cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await configuring.WaitAsync(TimeSpan.FromSeconds(5));
            h.Playback.MarkReady(configuration);
            Assert.False(h.Playback.IsCurrentConfiguration(configuration));
            Assert.Equal("BUSY", Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 2)).Code);
        }
        finally
        {
            release.TrySetResult();
            await h.Playback.TrackRetirementCompletion(1).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(h.Playback.BeginLane(1, 2));
        await h.Configure(1, 2, generation: 2);
        Assert.Equal(2, h.Native.Configured.Count);
        Assert.Single(h.Native.Retired);
    }

    [Theory]
    [InlineData(1u, false, false)]
    [InlineData(1u, false, true)]
    [InlineData(1u, true, false)]
    [InlineData(1u, true, true)]
    [InlineData(2u, false, false)]
    [InlineData(2u, false, true)]
    [InlineData(2u, true, false)]
    [InlineData(2u, true, true)]
    public async Task AudioCutoffIsOptionalAndEveryIncarnationRequiresFreshPresentedSource(
        uint generation, bool replacement, bool cutoff)
    {
        await using var h = new Harness(video: false);
        Assert.True(h.Playback.BeginLane(2, 1));
        var incarnation = 1;
        if (replacement)
        {
            await h.Configure(2, 1);
            await h.Present(QueueAndTrackTests.Media(0, 2), 1);
            Assert.Equal(2, JsonObject.Number(Assert.Single(h.Proofs).Object(), "track"));
            Assert.True(h.Playback.RetireLane(2, 1));
            await h.Playback.TrackRetirementCompletion(2).WaitAsync(TimeSpan.FromSeconds(5));
            incarnation = 2;
            Assert.True(h.Playback.BeginLane(2, incarnation));
            h.Proofs.Clear();
        }
        h.Native.EmitAudioProof = false;
        await h.Configure(2, incarnation, generation, cutoff ? 90_000 : null);
        Assert.Equal(replacement || cutoff, h.Native.Configured.Last().Restart);
        await h.Present(QueueAndTrackTests.Media(100_000, 2, generation: generation), incarnation);
        h.Native.CompleteAudioSubmission(100_000);
        await h.Playback.PollProofAsync(default);
        Assert.Empty(h.Proofs);
        Assert.True(h.Playback.State.AudioRecovering);
        h.Native.CompleteAudioPresentation(100_000);
        await h.Playback.PollProofAsync(default);
        var proof = Assert.Single(h.Proofs);
        Assert.Equal(RedrainCast.Protocol.StreamRecovery.Complete, JsonObject.Text(proof.Object(), "state"));
        Assert.Equal("100000", JsonObject.Text(proof.Object(), "audioPtsUs"));
        Assert.Equal(incarnation, JsonObject.Number(proof.Object(), "incarnation"));
        Assert.Equal(generation, (uint)JsonObject.Number(proof.Object(), "generation"));
        Assert.False(h.Playback.State.AudioRecovering);
    }

    [Fact]
    public async Task AudioReplayCutoffPreservesPlayedAudioFloorAndHealthyVideo()
    {
        await using var h = new Harness();
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 1);
        Assert.True(h.Playback.RetireLane(2, 1));
        await h.Present(Video(200_000), 1);
        await h.Playback.TrackRetirementCompletion(2);
        Assert.True(h.Playback.BeginLane(2, 2));
        Assert.False(h.Playback.RetireLane(2, 1));
        h.Native.SourcePositionUs = 20_000_000;
        h.Native.AudioRecoveryPositionUs = 100_000;
        await h.Configure(2, 2, cutoff: 90_000);
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 2);
        Assert.Equal(100_000, h.Native.Cutoff);
        Assert.Equal(2, h.Native.Presented.Count(packet => packet.Track == 2));
        Assert.Single(h.Native.Presented, packet => packet.Track == 1);
    }

    [Fact]
    public async Task DisabledTrackCannotAcquireLaneOrAdmitConfiguration()
    {
        await using var h = new Harness(video: false);
        Assert.Throws<ProtocolException>(() => h.Playback.BeginLane(1, 1));
        Assert.Throws<ProtocolException>(() => h.Playback.Admit(Configuration(1), 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
    }

    [Fact]
    public async Task SameGenerationAacRestartAcceptsWarmupWithoutBlockingVideo()
    {
        await using var h = new Harness(audio: "aac");
        Assert.True(h.Playback.BeginLane(1, 1));
        Assert.True(h.Playback.BeginLane(2, 1));
        await h.Configure(1, 1);
        await h.Configure(2, 1);
        await h.Present(QueueAndTrackTests.Media(0, 2), 1);
        Assert.True(h.Playback.BeginLane(2, 2));
        await h.Configure(2, 2, marker: 78_666);
        await h.Present(QueueAndTrackTests.Media(78_666, 2), 2);
        Assert.Equal(2, h.Native.Presented.Count(packet => packet.Track == 2));
        await h.Present(Video(100_000), 1);
        Assert.Single(h.Native.Presented, packet => packet.Track == 1);
        await h.Present(QueueAndTrackTests.Media(100_000, 2), 2);
        Assert.Equal(3, h.Native.Presented.Count(packet => packet.Track == 2));
    }
}
