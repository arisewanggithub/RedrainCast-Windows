using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class ModeledV4DualTrackTests
{
    [Fact]
    public async Task NegotiatedReceiverTelemetryReachesSenderReport()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-modeled-telemetry-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var stop = new CancellationTokenSource();
            var playback = new ModeledPlayback();
            await using var receiver = new ReceiverServer("Modeled telemetry", playback, _ => { },
                0, IPAddress.Loopback);
            receiver.Start(false);
            await using var reports = new TelemetryReportWorker(new(directory.FullName));
            var run = new SenderSession(reports).RunAsync(new(IPAddress.Loopback, receiver.Port, "Modeled telemetry", false),
                new(MaxSize: 640, MaxFps: 60, EnableAudio: true,
                    AudioCodec: "raw"),
                new ModeledVideo(), _ => { }, stop.Token, new ModeledAudio());
            try
            {
                await Signal(playback.InitialAudioConfig.Task, run, timeout.Token);
                playback.InitialAudioReleased.TrySetResult();
                await Signal(playback.FirstAudio.Task, run, timeout.Token);
                await Signal(playback.FirstVideo.Task, run, timeout.Token);
                playback.InjectTelemetryPressure();
                stop.Cancel();
                await run.WaitAsync(timeout.Token);
                using var report = System.Text.Json.JsonDocument.Parse(
                    await reports.ReadAsync(Assert.Single(await reports.ListAsync())));
                Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
                Assert.True(report.RootElement.GetProperty("senderComplete").GetBoolean());
                Assert.True(report.RootElement.GetProperty("senderCleanupSucceeded").GetBoolean());
                Assert.NotEqual(System.Text.Json.JsonValueKind.Null,
                    report.RootElement.GetProperty("firstPressure").ValueKind);
            }
            finally
            {
                stop.Cancel();
                playback.InitialAudioReleased.TrySetResult();
                playback.VideoRestartReleased.TrySetResult();
                playback.AudioRestartReleased.TrySetResult();
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SenderAndReceiverKeepSourceEvidenceAndRecoverTracksIndependently()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = new CancellationTokenSource();
        var playback = new ModeledPlayback();
        var notices = new ConcurrentQueue<ReceiverNotice>();
        var disconnected = NewSignal();
        await using var receiver = new ReceiverServer("Modeled V4", playback, notice =>
        {
            notices.Enqueue(notice);
            if (notice.State == "Disconnected") disconnected.TrySetResult();
        }, 0, IPAddress.Loopback);
        receiver.Start(false);
        var video = new ModeledVideo();
        var audio = new ModeledAudio();
        var states = Channel.CreateUnbounded<string>();
        var observedStates = new ConcurrentQueue<string>();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, receiver.Port, "Modeled V4", false),
            new(MaxSize: 640, MaxFps: 60, EnableAudio: true,
                AudioCodec: "raw"),
            video, state => { observedStates.Enqueue(state); states.Writer.TryWrite(state); }, stop.Token, audio);

        try
        {
            await Signal(playback.InitialAudioConfig.Task, run, timeout.Token);
            var firstKey = await Signal(playback.FirstVideo.Task, run, timeout.Token);
            var firstProof = await State(states.Reader, "Recovery decoded KEY: generation=1, ", run, timeout.Token);
            Assert.Contains($"keyPtsUs={firstKey.PtsUs}, ", firstProof);
            var firstComplete = await State(states.Reader, "Recovery COMPLETE: track=1, generation=1, ", run, timeout.Token);
            Assert.EndsWith($"ptsUs={firstKey.PtsUs}", firstComplete);
            Assert.False(playback.InitialAudioReleased.Task.IsCompleted);
            Assert.DoesNotContain(playback.Output, packet => packet.Track == 2);
            playback.InitialAudioReleased.TrySetResult();
            await Signal(playback.FirstAudio.Task, run, timeout.Token);

            playback.FailNextVideo();
            video.EmitDelta();
            await Signal(playback.VideoRestartEntered.Task, run, timeout.Token);
            var continuedAudio = await Signal(playback.AudioWhileVideoRestarting.Task, run, timeout.Token);
            Assert.Equal(1u, continuedAudio.Generation);
            Assert.DoesNotContain(playback.Configurations, packet => packet.Track == 2 && packet.Generation > 1);
            playback.VideoRestartReleased.TrySetResult();
            var secondKey = await Signal(playback.SecondVideoKey.Task, run, timeout.Token);
            var secondProof = await State(states.Reader, $"Recovery decoded KEY: generation={secondKey.Generation}, ", run, timeout.Token);
            Assert.Contains($"keyPtsUs={secondKey.PtsUs}, ", secondProof);
            var secondComplete = await State(states.Reader, $"Recovery COMPLETE: track=1, generation={secondKey.Generation}, ", run, timeout.Token);
            Assert.EndsWith($"ptsUs={secondKey.PtsUs}", secondComplete);

            var videoSyncRequests = video.SyncRequests;
            playback.FailNextAudio();
            await Signal(playback.AudioRestartEntered.Task, run, timeout.Token);
            video.EmitDelta();
            var continuedVideo = await Signal(playback.VideoWhileAudioRestarting.Task, run, timeout.Token);
            Assert.Equal(secondKey.Generation, continuedVideo.Generation);
            playback.AudioRestartReleased.TrySetResult();
            var recoveredAudio = await Signal(playback.SecondAudio.Task, run, timeout.Token);
            var audioComplete = await State(states.Reader, $"Recovery COMPLETE: track=2, generation={recoveredAudio.Generation}, ", run, timeout.Token);
            var submittedPts = playback.RecoveredAudioProofPts;
            Assert.EndsWith($"ptsUs={submittedPts}", audioComplete);
            Assert.InRange(submittedPts, recoveredAudio.PtsUs, recoveredAudio.PtsUs + 19_999);
            Assert.Equal(videoSyncRequests, video.SyncRequests);
            Assert.Contains(observedStates, state => state.StartsWith("Recovery COMPLETE: track=2, generation=1, ", StringComparison.Ordinal));

            var request = Assert.IsType<CastRequest>(playback.Request);
            Assert.Equal("h264", request.VideoCodec);
            Assert.Equal("raw", request.AudioCodec);
            Assert.Equal(60, request.FramesPerSecond);
            Assert.True(request.IndependentVideoClock);
            Assert.Equal(new[] { 1u, 2u }, request.Tracks);
            Assert.Equal(new ReceiverOptions(false, 2000, 2000), request.EffectiveOptions);
            Assert.Equal(1, playback.Opens);
            Assert.Equal(1, playback.VideoWorkerEntries);
            Assert.Equal(1, playback.AudioWorkerEntries);
            Assert.True(firstKey.PtsUs < secondKey.PtsUs);
            Assert.Equal(1u, firstKey.Flags & 1);
            Assert.Equal(1u, secondKey.Flags & 1);
            Assert.Equal(0u, continuedVideo.Flags & 1);
            var session = firstKey.Session;
            Assert.True(session > 0);
            Assert.All(playback.Configurations, packet => Assert.Equal(session, packet.Session));
            Assert.All(playback.Configurations, packet =>
            {
                var json = packet.Object();
                Assert.True(json.GetProperty("incarnation").GetInt32() > 0);
            });
            Assert.All(playback.Output, packet =>
            {
                Assert.Equal(session, packet.Session);
                var originals = packet.Track == 1 ? video.Original : audio.Original;
                Assert.True(originals.TryGetValue(packet.PtsUs, out var original));
                Assert.Equal(original, packet.Payload);
            });
            foreach (var track in new[] { 1u, 2u })
            {
                var configurations = playback.Configurations.Where(packet => packet.Track == track).ToArray();
                Assert.Equal(2, configurations.Length);
                Assert.Equal(1u, configurations[0].Generation);
                Assert.InRange(configurations[1].Generation, 1u, 2u);
                Assert.True(configurations[1].Object().GetProperty("incarnation").GetInt32() >
                    configurations[0].Object().GetProperty("incarnation").GetInt32());
            }
            foreach (var track in new[] { 1u, 2u })
            {
                var generations = playback.Output.Where(packet => packet.Track == track).Select(packet => packet.Generation).ToArray();
                Assert.Equal(generations.Order().ToArray(), generations);
            }
            var audioConfig = playback.Configurations.Last(packet => packet.Track == 2);
            Assert.Equal(audioConfig.Generation == 1, audioConfig.Object().TryGetProperty("recoveryPtsUs", out _));
            if (audioConfig.Object().TryGetProperty("recoveryPtsUs", out _))
                Assert.True(submittedPts >= StreamRecovery.Timestamp(audioConfig.Object(), "recoveryPtsUs"));
            Assert.Equal(640, video.Width);
            Assert.Equal(480, video.Height);

            stop.Cancel();
            await run.WaitAsync(timeout.Token);
            await playback.Disposed.Task.WaitAsync(timeout.Token);
            await disconnected.Task.WaitAsync(timeout.Token);
            Assert.True(video.Disposed);
            Assert.True(audio.Disposed);
            Assert.False(audio.Transmitting);
            Assert.DoesNotContain(notices, notice => notice.State is "PROTOCOL" or "INTERNAL" or "Cleanup failed");
        }
        finally
        {
            stop.Cancel();
            playback.InitialAudioReleased.TrySetResult();
            playback.VideoRestartReleased.TrySetResult();
            playback.AudioRestartReleased.TrySetResult();
        }
    }

    private static async Task<T> Signal<T>(Task<T> signal, Task run, CancellationToken token)
    {
        if (await Task.WhenAny(signal, run).WaitAsync(token) == run)
        {
            await run;
            throw new IOException("Cast ended before the modeled output was observed.");
        }
        return await signal;
    }

    private static async Task Signal(Task signal, Task run, CancellationToken token)
    {
        if (await Task.WhenAny(signal, run).WaitAsync(token) == run)
        {
            await run;
            throw new IOException("Cast ended before the modeled transition was observed.");
        }
        await signal;
    }

    private static async Task<string> State(ChannelReader<string> states, string prefix, Task run, CancellationToken token)
    {
        while (true)
        {
            var state = await Signal(states.ReadAsync(token).AsTask(), run, token);
            if (state.StartsWith(prefix, StringComparison.Ordinal)) return state;
        }
    }

    private sealed class ModeledPlayback : IPlaybackFactory, IStreamRecoveryPlayback, IVideoPlaybackProgress, IReceiverTelemetryPlayback
    {
        private int failVideo, failAudio, videoRestarting, audioRestarting;
        private IReceiverMediaTelemetrySink? telemetry;
        private int videoWorkerEntries, audioWorkerEntries, everVideoOutput;
        private long key = -1, decodedKey = -1, audioCutoff = -1, firstAudio = -1, sourcePosition = -1;
        public string Description => "Synthetic modeled output, not native playback";
        public bool SupportsStreamRecovery => true;
        public bool SupportsIndependentVideoClock => true;
        public ReceiverOptionCapabilities ReceiverOptions => ReceiverOptionCapabilities.Implemented;
        public CastRequest? Request { get; private set; }
        public int Opens { get; private set; }
        public ConcurrentQueue<Packet> Configurations { get; } = new();
        public ConcurrentQueue<Packet> Output { get; } = new();
        public TaskCompletionSource InitialAudioConfig { get; } = NewSignal();
        public TaskCompletionSource InitialAudioReleased { get; } = NewSignal();
        public TaskCompletionSource VideoRestartEntered { get; } = NewSignal();
        public TaskCompletionSource VideoRestartReleased { get; } = NewSignal();
        public TaskCompletionSource AudioRestartEntered { get; } = NewSignal();
        public TaskCompletionSource AudioRestartReleased { get; } = NewSignal();
        public TaskCompletionSource<Packet> AudioWhileVideoRestarting { get; } = NewSignal<Packet>();
        public TaskCompletionSource<Packet> VideoWhileAudioRestarting { get; } = NewSignal<Packet>();
        public TaskCompletionSource<Packet> FirstVideo { get; } = NewSignal<Packet>();
        public TaskCompletionSource<Packet> SecondVideoKey { get; } = NewSignal<Packet>();
        public TaskCompletionSource<Packet> FirstAudio { get; } = NewSignal<Packet>();
        public TaskCompletionSource<Packet> SecondAudio { get; } = NewSignal<Packet>();
        public TaskCompletionSource Disposed { get; } = NewSignal();
        public long RecoveredAudioProofPts => Interlocked.Read(ref firstAudio);
        public int VideoWorkerEntries => Volatile.Read(ref videoWorkerEntries);
        public int AudioWorkerEntries => Volatile.Read(ref audioWorkerEntries);
        public long? DecodedRecoveryKeyPtsUs => Value(Interlocked.Read(ref decodedKey));
        public long? FirstRecoverySourceAudioPtsUs => Value(Interlocked.Read(ref firstAudio));
        public long? PresentedRecoveryKeyPtsUs => DecodedRecoveryKeyPtsUs;
        public long? PresentedRecoverySourceAudioPtsUs => FirstRecoverySourceAudioPtsUs;
        public long? SourcePositionUs => Value(Interlocked.Read(ref sourcePosition));
        public bool HasPresentedVideo => DecodedRecoveryKeyPtsUs is not null;
        public bool HasEverPresentedVideo => Volatile.Read(ref everVideoOutput) != 0;
        public void AttachTelemetry(IReceiverMediaTelemetrySink sink) => telemetry = sink;
        public void InjectTelemetryPressure()
        {
            var sink = telemetry ?? throw new InvalidOperationException("Telemetry was not negotiated.");
            Assert.True(sink.QueueMutation(new(1, ReceiverTelemetryQueueChange.Rejected, 1, 1,
                QpcUs() * 1000, 0, 0, -1, -1, -1, 0, 0, 64, 1024, 250_000,
                IncomingPtsUs: 1, IncomingBytes: 1025, AttemptedBytes: 1025,
                AttemptedSpanUs: 0, Rejection: ReceiverTelemetryQueueLimit.Bytes)));
        }

        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token)
        {
            Opens++;
            Request = request;
            return ValueTask.FromResult<IPlayback>(this);
        }

        public async ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token)
        {
            Configurations.Enqueue(configuration);
            if (configuration.Track == 1)
            {
                Interlocked.Exchange(ref decodedKey, -1);
                if (midstream)
                {
                    Volatile.Write(ref videoRestarting, 1);
                    VideoRestartEntered.TrySetResult();
                    await VideoRestartReleased.Task.WaitAsync(token);
                    Volatile.Write(ref videoRestarting, 0);
                }
            }
            else
            {
                Interlocked.Exchange(ref firstAudio, -1);
                Interlocked.Exchange(ref audioCutoff, -1);
                if (Configurations.Count(packet => packet.Track == 2) == 1)
                {
                    InitialAudioConfig.TrySetResult();
                    await InitialAudioReleased.Task.WaitAsync(token);
                }
                else
                {
                    Volatile.Write(ref audioRestarting, 1);
                    AudioRestartEntered.TrySetResult();
                    await AudioRestartReleased.Task.WaitAsync(token);
                    Volatile.Write(ref audioRestarting, 0);
                }
            }
        }

        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) =>
            ValueTask.CompletedTask;
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken token) => ValueTask.CompletedTask;
        public IDisposable? EnterTrack(uint track)
        {
            if (track == 1) Interlocked.Increment(ref videoWorkerEntries);
            else if (track == 2) Interlocked.Increment(ref audioWorkerEntries);
            return null;
        }
        public void SetRecoveryKey(long pts)
        {
            if (Interlocked.Exchange(ref key, pts) != pts) Interlocked.Exchange(ref decodedKey, -1);
        }
        public void SetAudioRecoveryCutoff(long pts) => Interlocked.Exchange(ref audioCutoff, pts);
        public void FailNextVideo() => Interlocked.Exchange(ref failVideo, 1);
        public void FailNextAudio() => Interlocked.Exchange(ref failAudio, 1);

        public ValueTask PresentAsync(Packet packet, CancellationToken token)
        {
            if (packet.Track == 1 && Interlocked.Exchange(ref failVideo, 0) != 0 ||
                packet.Track == 2 && Interlocked.Exchange(ref failAudio, 0) != 0)
                throw new RedrainCast.Receive.Core.ProtocolException("Injected modeled output pressure", "CONGESTION");

            Output.Enqueue(packet);
            if (packet.Track == 1)
            {
                if ((packet.Flags & 1) != 0)
                {
                    Interlocked.Exchange(ref decodedKey, Interlocked.Read(ref key));
                    Volatile.Write(ref everVideoOutput, 1);
                    if (Configurations.Count(configuration => configuration.Track == 1) == 1)
                        FirstVideo.TrySetResult(packet);
                    else SecondVideoKey.TrySetResult(packet);
                }
                if (Volatile.Read(ref audioRestarting) != 0) VideoWhileAudioRestarting.TrySetResult(packet);
            }
            else
            {
                var cutoff = Interlocked.Read(ref audioCutoff);
                var frames = packet.Payload.Length / 4;
                var skip = cutoff < 0 ? 0 : RecoveryAudio.Skip(packet.PtsUs, cutoff, frames);
                if (skip < frames)
                {
                    var pts = packet.PtsUs + skip * 1_000_000L / 48000;
                    Interlocked.Exchange(ref sourcePosition, pts);
                    Interlocked.CompareExchange(ref firstAudio, pts, -1);
                    if (Configurations.Count(configuration => configuration.Track == 2) == 1)
                        FirstAudio.TrySetResult(packet);
                    else SecondAudio.TrySetResult(packet);
                    if (Volatile.Read(ref videoRestarting) != 0) AudioWhileVideoRestarting.TrySetResult(packet);
                }
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() { Disposed.TrySetResult(); return ValueTask.CompletedTask; }
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        private static long? Value(long value) => value >= 0 ? value : null;
    }

    private sealed class ModeledVideo : IRecoverableVideoSource
    {
        private readonly Channel<bool> frames = Channel.CreateUnbounded<bool>();
        private static readonly byte[] Configuration = Convert.FromHexString("000000016742001EF40501ED000000016880");
        private static readonly byte[] Key = Convert.FromHexString("000000016588");
        private static readonly byte[] Delta = Convert.FromHexString("0000000141C0");
        private int syncRequests;
        public string EncoderName => "Synthetic modeled H.264";
        public int Width => 640;
        public int Height => 480;
        public bool SupportsStreamRecovery => true;
        public int SyncRequests => Volatile.Read(ref syncRequests);
        public bool Disposed { get; private set; }
        public ConcurrentDictionary<long, byte[]> Original { get; } = new();
        public void EmitDelta() => frames.Writer.TryWrite(false);
        public ValueTask RequestKeyFrameAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref syncRequests);
            frames.Writer.TryWrite(true);
            return ValueTask.CompletedTask;
        }
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            frames.Writer.TryWrite(true);
            await foreach (var key in frames.Reader.ReadAllAsync(token))
            {
                var pts = QpcUs();
                var bytes = key ? Key : Delta;
                Original[pts] = bytes;
                yield return new(bytes, pts, Configuration);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class ModeledAudio : IAudioSource
    {
        private readonly TaskCompletionSource started = NewSignal();
        private static readonly byte[] Pcm = Enumerable.Range(0, 960 * 4).Select(i => (byte)(i % 251 + 1)).ToArray();
        public ConcurrentDictionary<long, byte[]> Original { get; } = new();
        public bool Transmitting { get; private set; }
        public bool Disposed { get; private set; }
        public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(
            ("codec", "raw"), ("sampleRate", 48000), ("channels", 2),
            ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { Transmitting = true; started.TrySetResult(); }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await started.Task.WaitAsync(token);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (await timer.WaitForNextTickAsync(token))
            {
                var pts = QpcUs();
                Original[pts] = Pcm;
                yield return new(Pcm, pts);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; Transmitting = false; return ValueTask.CompletedTask; }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static long QpcUs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
}
