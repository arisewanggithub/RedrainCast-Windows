using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class RecoverySenderV4LaneTests
{
    private static readonly Type Sender = typeof(SenderSession).Assembly.GetType(
        "RedrainCast.Send.Core.RecoverySender", throwOnError: true)!;

    [Theory]
    [InlineData("video", 1)]
    [InlineData("audio", int.MaxValue)]
    public void MediaHelloCarriesPositiveIncarnation(string channel, int incarnation)
    {
        var method = Sender.GetMethod("BuildMediaHello", BindingFlags.NonPublic | BindingFlags.Static)!;
        var hello = (JsonObject)method.Invoke(null, [channel, new string('A', 64), incarnation])!;

        Assert.Equal(4, hello.Count);
        Assert.Equal("media", hello["role"]!.GetValue<string>());
        Assert.Equal(channel, hello["channel"]!.GetValue<string>());
        Assert.Equal(new string('A', 64), hello["token"]!.GetValue<string>());
        Assert.Equal(incarnation, hello["incarnation"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("video", 3)]
    [InlineData("audio", int.MaxValue)]
    public void AttachmentAcknowledgementMustMatchChannelAndIncarnation(string channel, int incarnation)
    {
        var validate = Sender.GetMethod("RequireLaneAcknowledgement", BindingFlags.NonPublic | BindingFlags.Static)!;
        var ack = Message.Control(MessageType.Hello, 19,
            JsonData.Object(("channel", channel), ("incarnation", incarnation)));

        validate.Invoke(null, [ack, 19L, channel, incarnation]);
    }

    [Fact]
    public void AttachmentAcknowledgementRejectsStaleIncarnationAndUnexpectedFields()
    {
        var validate = Sender.GetMethod("RequireLaneAcknowledgement", BindingFlags.NonPublic | BindingFlags.Static)!;
        var stale = Message.Control(MessageType.Hello, 19,
            JsonData.Object(("channel", "video"), ("incarnation", 2)));
        var extra = Message.Control(MessageType.Hello, 19,
            JsonData.Object(("channel", "video"), ("incarnation", 3), ("generation", 1)));

        Assert.Throws<TargetInvocationException>(() => validate.Invoke(null, [stale, 19L, "video", 3]));
        Assert.Throws<TargetInvocationException>(() => validate.Invoke(null, [extra, 19L, "video", 3]));
    }

    [Fact]
    public void StreamConfigurationCarriesIncarnationWithoutReplacingSourceGeneration()
    {
        var constructor = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var sender = constructor.Invoke([new CaptureSettings(), null, null, (Action<string>)(_ => { }),
            19L, null, null, null]);
        Sender.GetField("audioConfiguration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sender,
            """{"codec":"raw","sampleRate":48000,"channels":2,"sampleFormat":"s16le"}"""u8.ToArray());
        var recovery = Sender.GetField("audioRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        recovery.GetType().GetField("Generation")!.SetValue(recovery, 2u);
        recovery.GetType().GetField("Incarnation")!.SetValue(recovery, 17);

        var configuration = (Message)Sender.GetMethod("Configuration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, [2u])!;

        Assert.Equal(2u, configuration.Generation);
        Assert.Equal(17, StrictJson.Integer(configuration.Json(), "incarnation"));
    }

    [Fact]
    public void VideoConfigurationCarriesIncarnationInItsPayload()
    {
        var constructor = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var sender = constructor.Invoke([new CaptureSettings(), new Source(), null, (Action<string>)(_ => { }),
            19L, null, null, null]);
        Sender.GetField("configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sender, new byte[] { 1, 2, 3 });
        var recovery = Sender.GetField("videoRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        recovery.GetType().GetField("Generation")!.SetValue(recovery, 3u);
        recovery.GetType().GetField("Incarnation")!.SetValue(recovery, 9);

        var configuration = (Message)Sender.GetMethod("Configuration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, [1u])!;

        Assert.Equal(3u, configuration.Generation);
        Assert.Equal(9, StrictJson.Integer(configuration.Json(), "incarnation"));
    }

    [Fact]
    public async Task AcknowledgedLaneWithoutReadyTimesOutAndBurnsNextIncarnation()
    {
        var sender = CreateSender(new Source(), null);
        var prepare = Sender.GetMethod("PrepareLaneAttempt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var firstIncarnation = (int)prepare.Invoke(sender, [1u])!;
        var recovery = Sender.GetField("videoRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        var ready = (TaskCompletionSource)recovery.GetType().GetField("Ready")!.GetValue(recovery)!;
        var ack = Message.Control(MessageType.Hello, 19,
            JsonData.Object(("channel", "video"), ("incarnation", firstIncarnation)));
        Sender.GetMethod("RequireLaneAcknowledgement", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [ack, 19L, "video", firstIncarnation]);

        using var deadline = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromMilliseconds(25));
        Assert.False(ready.Task.IsCompleted);
        var waiting = (Task)Sender.GetMethod("WaitForLaneReadyAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [ready.Task, deadline.Token])!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        Assert.Equal(firstIncarnation + 1, (int)prepare.Invoke(sender, [1u])!);
    }

    [Fact]
    public void OneFailedLaneLeavesSiblingRunningButAllFailuresFinishUnavailable()
    {
        var statuses = new List<string>();
        var sender = CreateSender(new Source(), new AudioSource(), statuses.Add);
        var fail = Sender.GetMethod("FailLane", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var finished = (TaskCompletionSource)Sender.GetField("finished", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(sender)!;

        fail.Invoke(sender, [1u, new IOException("video failed"), null]);

        Assert.False(finished.Task.IsCompleted);
        Assert.Contains("Recovery lanes unavailable", statuses[^1]);
        var audioRecovery = Sender.GetField("audioRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(sender)!;
        var phase = audioRecovery.GetType().GetField("Phase")!;
        phase.SetValue(audioRecovery, Enum.Parse(phase.FieldType, "Active"));
        Sender.GetMethod("StreamingIfActive", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);
        Assert.Equal("Streaming; a track is unavailable", statuses[^1]);
        fail.Invoke(sender, [2u, new IOException("audio failed"), null]);

        Assert.True(finished.Task.IsCompleted);
        Assert.Equal("audio failed", Get<object>(sender, "terminal").GetType().GetProperty("Error")!
            .GetValue(Get<object>(sender, "terminal")) is Exception failure ? failure.Message : null);
        Assert.Contains("Recovery unavailable: all enabled tracks failed", statuses[^1]);
        Assert.DoesNotContain(statuses, status => status == "Streaming");
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task ConcurrentLaneFailuresRecordAnErrorAndFinish(uint firstTrack)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var sender = CreateSender(new Source(), new AudioSource());
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Fail(uint track)
            {
                await start.Task;
                Invoke(sender, "FailLane", track, new IOException($"track {track} failed"), null);
            }
            var first = Task.Run(() => Fail(firstTrack));
            var second = Task.Run(() => Fail(3u - firstTrack));
            start.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            var terminal = Get<object>(sender, "terminal");
            Assert.IsType<IOException>(terminal.GetType().GetProperty("Error")!.GetValue(terminal));
            await Get<Task>(sender, "videoCleanup").WaitAsync(TimeSpan.FromSeconds(5));
            await Get<Task>(sender, "audioCleanup").WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false, "timestamp")]
    [InlineData(true, "timestamp")]
    [InlineData(false, "native-hdr")]
    [InlineData(true, "tone-map-transition")]
    public async Task SelectedVideoEncoderFailureStopsHealthyAudioBeforeAndAfterVideoReadiness(bool videoReady, string failureKind)
    {
        var statuses = new List<string>();
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)statuses.Add, 19L, null, null, null]);
        var video = ConfigureVideoRecovery(sender, videoReady ? "Active" : "WaitReady", 1);
        Set(video, "InitialReady", videoReady);
        var audio = Recovery(sender, 2);
        Set(audio, "InitialReady", true);
        Set(audio, "Phase", Enum.Parse(Get<Enum>(audio, "Phase").GetType(), "Active"));
        var cause = failureKind switch
        {
            "native-hdr" => Assert.IsType<VideoSyncEncoderException>(VideoSyncEncoderException.ColorConversionFailure(
                new NotSupportedException("Initial Main10/P010 render target rejected."), selected: true)),
            "tone-map-transition" => Assert.IsType<VideoSyncEncoderException>(VideoSyncEncoderException.ColorConversionFailure(
                new ArgumentException("HDR-to-SDR transition source format rejected."), selected: true)),
            _ => new VideoSyncEncoderException("Unmatched native output timestamp.")
        };
        var failure = new IOException("Worker wrapper.", new AggregateException(cause));

        await InvokeTask(sender, "MonitorTrack", Task.FromException(failure), 1u, "CAPTURE_FAILED");

        Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompletedSuccessfully);
        Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
        Assert.True(Get<bool>(sender, "stopping"));
        Assert.False(Get<bool>(audio, "Failed"));
        Assert.DoesNotContain(statuses, status => status.Contains("track is unavailable", StringComparison.Ordinal));
        await Task.WhenAll(Get<Task>(sender, "videoCleanup"), Get<Task>(sender, "audioCleanup"))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Get<CancellationTokenSource>(sender, "videoLifetime").IsCancellationRequested);
        Assert.True(Get<CancellationTokenSource>(sender, "audioLifetime").IsCancellationRequested);
        await InvokeTask(sender, "Monitor", Task.FromException(new IOException("Retirement race.")), "PROTOCOL");
        var terminal = Get<object>(sender, "terminal");
        Assert.Same(failure, terminal.GetType().GetProperty("Error")!.GetValue(terminal));
        Assert.Equal("CAPTURE_FAILED", terminal.GetType().GetProperty("Code")!.GetValue(terminal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OrdinaryVideoLaneFailuresAndIndependentTypedFailuresKeepHealthyAudio(bool selected, bool typed)
    {
        var statuses = new List<string>();
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, SyncVideoToAudio: selected),
                new Source(), new AudioSource(), (Action<string>)statuses.Add, 19L, null, null, null]);
        var audio = Recovery(sender, 2);
        Set(audio, "Phase", Enum.Parse(Get<Enum>(audio, "Phase").GetType(), "Active"));
        Exception failure = typed ? new VideoSyncEncoderException("Typed failure outside selected sync.") :
            new IOException("Ordinary video capture failure.");
        try
        {
            await InvokeTask(sender, "MonitorTrack", Task.FromException(failure), 1u, "CAPTURE_FAILED");

            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.True(Get<bool>(Recovery(sender, 1), "Failed"));
            Assert.False(Get<bool>(audio, "Failed"));
            Assert.Equal("Streaming; a track is unavailable", statuses[^1]);
        }
        finally
        {
            Invoke(sender, "StopMedia");
            await Task.WhenAll(Get<Task>(sender, "videoCleanup"), Get<Task>(sender, "audioCleanup"))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("stream-recovery-request")]
    [InlineData("stream-recovery-key")]
    [InlineData("stream-recovery-complete")]
    public void StaleIncarnationProofCannotChangeCurrentRecovery(string state)
    {
        var sender = CreateSender(new Source(), null);
        var recovery = ConfigureVideoRecovery(sender, "WaitProof", 2);
        Set(recovery, "SentKey", 123L);
        if (state == "stream-recovery-complete") Set(recovery, "KeyProven", true);
        InvokeProof(sender, state, 1);

        Assert.Equal(1u, Get<uint>(recovery, "Generation"));
        Assert.Equal("WaitProof", Get<Enum>(recovery, "Phase").ToString());
        Assert.Equal(state == "stream-recovery-complete", Get<bool>(recovery, "KeyProven"));
        Assert.Equal(-1L, Get<long>(recovery, "Completed"));
    }

    [Theory]
    [InlineData("stream-recovery-request")]
    [InlineData("stream-recovery-key")]
    [InlineData("stream-recovery-complete")]
    public void ExactIncarnationProofStillAdvancesCurrentRecovery(string state)
    {
        var sender = CreateSender(new Source(), null);
        var recovery = ConfigureVideoRecovery(sender,
            state == "stream-recovery-request" ? "Active" : "WaitProof", 2);
        Set(sender, "configuration", new byte[] { 1, 2, 3 });
        Set(recovery, "SentKey", 123L);
        if (state == "stream-recovery-complete") Set(recovery, "KeyProven", true);
        InvokeProof(sender, state, 2);

        if (state == "stream-recovery-request")
            Assert.Equal(2u, Get<uint>(recovery, "Generation"));
        else if (state == "stream-recovery-key")
            Assert.True(Get<bool>(recovery, "KeyProven"));
        else
        {
            Assert.Equal("Active", Get<Enum>(recovery, "Phase").ToString());
            Assert.Equal(123L, Get<long>(recovery, "Completed"));
        }
    }

    [Fact]
    public void SameGenerationLaneReplacementRequiresFreshDecodedKeyBeforeComplete()
    {
        var statuses = new List<string>();
        var sender = CreateSender(new Source(), null, statuses.Add);
        Set(sender, "configuration", new byte[] { 1, 2, 3 });
        var firstIncarnation = (int)Invoke(sender, "PrepareLaneAttempt", 1u)!;
        var recovery = Recovery(sender, 1);
        void AdmitSourceKey(long pts)
        {
            Set(recovery, "SentKey", pts);
            Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitProof"));
        }
        void ProofFor(string state, int incarnation, long pts)
        {
            var proof = JsonData.Object(("track", 1), ("generation", 1), ("incarnation", incarnation),
                ("keyPtsUs", StreamRecovery.Timestamp(pts)));
            Invoke(sender, "HandleProof", state, StrictJson.Parse(JsonData.Bytes(proof)));
        }
        AdmitSourceKey(123);
        ProofFor(StreamRecovery.Key, firstIncarnation, 123);
        ProofFor(StreamRecovery.Complete, firstIncarnation, 123);
        Assert.Equal("Active", Get<Enum>(recovery, "Phase").ToString());

        var nextIncarnation = (int)Invoke(sender, "PrepareLaneAttempt", 1u)!;
        Assert.True(nextIncarnation > firstIncarnation);
        Assert.Equal(1u, Get<uint>(recovery, "Generation"));
        AdmitSourceKey(456);
        var missingKey = Assert.Throws<TargetInvocationException>(() =>
            ProofFor(StreamRecovery.Complete, nextIncarnation, 456));
        Assert.IsType<ProtocolException>(missingKey.InnerException);
        Assert.Equal("WaitProof", Get<Enum>(recovery, "Phase").ToString());
        ProofFor(StreamRecovery.Key, nextIncarnation, 456);
        ProofFor(StreamRecovery.Complete, nextIncarnation, 456);
        Assert.Equal("Active", Get<Enum>(recovery, "Phase").ToString());
        Assert.Equal(456, Get<long>(recovery, "Completed"));
        Assert.Equal(2, statuses.Count(text => text.StartsWith("Recovery decoded KEY:", StringComparison.Ordinal)));
    }

    [Fact]
    public void FutureIncarnationProofIsRejected()
    {
        var sender = CreateSender(new Source(), null);
        ConfigureVideoRecovery(sender, "Active", 2);
        var handle = Sender.GetMethod("HandleProof", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var error = Assert.Throws<TargetInvocationException>(() =>
            handle.Invoke(sender, ["stream-recovery-request", Proof("stream-recovery-request", 3)]));
        Assert.IsType<ProtocolException>(error.InnerException);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData(StreamRecovery.Request)]
    [InlineData(StreamRecovery.Key)]
    [InlineData(StreamRecovery.Complete)]
    [InlineData("heartbeat")]
    [InlineData("exhausted")]
    public async Task ExpiredOrExhaustedVideoLanePreservesAudioAndControl(string trigger)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var media = await SocketPair.CreateAsync(limit.Token);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "raw"),
                new Source(), new PacketAudioSource(),
                (Action<string>)(text =>
                {
                    if (text.StartsWith("Recovery track 1 permanently failed:", StringComparison.Ordinal))
                        failed.TrySetResult();
                }), 19L, controls.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "WaitProof", 1);
        Set(video, "AnnouncedIncarnation", 1);
        Set(video, "Announced", 1u);
        Set(video, "SentKey", 123L);
        Set(video, "KeyProven", true);
        Set(sender, "configuration", new byte[] { 1, 2, 3 });
        var audio = Recovery(sender, 2);
        Set(audio, "Incarnation", 1);
        Set(audio, "ReadyIncarnation", 1);
        Set(audio, "ReadyGeneration", 1u);
        Set(audio, "Phase", Enum.Parse(Get<Enum>(audio, "Phase").GetType(), "Active"));
        var reader = InvokeTask(sender, "ReadControlsOwnedAsync");
        Task? heartbeat = null, writer = null;
        using var attempt = new CancellationTokenSource();
        try
        {
            if (trigger == "exhausted")
            {
                var incarnations = Get<TrackLaneIncarnations>(sender, "incarnations");
                Assert.True(incarnations.TryAccept(MediaLaneTrack.Video, int.MaxValue));
                await InvokeTask(sender, "RunLaneAsync",
                    new ReceiverEndpoint(IPAddress.Loopback, 0, "Synthetic", false), new string('A', 64), 1u);
                Assert.Equal(int.MaxValue, incarnations.Current(MediaLaneTrack.Video));
                Assert.Equal(0, incarnations.Current(MediaLaneTrack.Audio));
            }
            else
            {
                Get<RecoveryDeadline>(video, "Deadline").Begin(Environment.TickCount64 - 10_000);
                if (trigger == "heartbeat") heartbeat = InvokeTask(sender, "HeartbeatAsync");
                else
                {
                    var message = trigger == "ready"
                        ? new Message(MessageType.StreamReady, 19, 1, 1, -1, 0,
                            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))))
                        : Message.Control(MessageType.Status, 19, JsonData.Object(
                            ("state", trigger), ("message", "proof"), ("track", 1),
                            ("incarnation", 1), ("generation", 1)));
                    if (trigger is StreamRecovery.Key or StreamRecovery.Complete)
                        message = Message.Control(MessageType.Status, 19, JsonData.Object(
                            ("state", trigger), ("message", "proof"), ("track", 1),
                            ("incarnation", 1), ("generation", 1), ("keyPtsUs", "123")));
                    await Wire.WriteAsync(controls.Remote, message, limit.Token);
                }
            }
            await failed.Task.WaitAsync(limit.Token);
            Assert.True(Get<bool>(video, "Failed"));
            Assert.False(Get<bool>(audio, "Failed"));
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, 1_000_000, 0, new byte[1920]));
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 2u, 1, media.Local, attempt.Token);
            Assert.Equal(MessageType.AudioPacket,
                (await Wire.ReadAsync(media.Remote, limit.Token)).Type);
            await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }),
                limit.Token);
            Assert.Equal(MessageType.Pong,
                (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
        }
        finally
        {
            attempt.Cancel();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { reader, heartbeat, writer }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public async Task ExpiredAudioWriteFailsOnlyAudio()
    {
        var sender = CreateSender(new Source(), new PacketAudioSource());
        var audio = Recovery(sender, 2);
        Set(audio, "Phase", Enum.Parse(Get<Enum>(audio, "Phase").GetType(), "WaitProof"));
        Get<RecoveryDeadline>(audio, "Deadline").Begin(Environment.TickCount64 - 10_000);
        Invoke(sender, "Written", new Message(MessageType.AudioPacket, 19, 2, 1, 1_000_000, 0, new byte[1920]));
        Assert.True(Get<bool>(audio, "Failed"));
        Assert.False(Get<bool>(Recovery(sender, 1), "Failed"));
        Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        Invoke(sender, "StopMedia");
        await Get<Task>(sender, "videoCleanup");
        await Get<Task>(sender, "audioCleanup");
    }

    [Fact]
    public async Task TransportRetryBurnsIncarnationWithoutCarryingPriorAttemptDeadline()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sender = CreateSender(new Source(), new PacketAudioSource());
        var endpoint = new ReceiverEndpoint(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic", false);
        var lane = InvokeTask(sender, "RunLaneAsync", endpoint, new string('A', 64), 1u);
        try
        {
            using (var first = await listener.AcceptTcpClientAsync(limit.Token))
            {
                var hello = await Wire.ReadAsync(first.GetStream(), limit.Token);
                Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
                await Wire.WriteAsync(first.GetStream(), Message.Control(MessageType.Hello, 19,
                    new { channel = "video", incarnation = 1 }), limit.Token);
                Get<RecoveryDeadline>(Recovery(sender, 1), "Deadline").Begin(Environment.TickCount64 - 10_000);
            }
            using var second = await listener.AcceptTcpClientAsync(limit.Token);
            var replacement = await Wire.ReadAsync(second.GetStream(), limit.Token);
            Assert.Equal(2, StrictJson.Integer(replacement.Json(), "incarnation"));
            Assert.Equal(1u, Get<uint>(Recovery(sender, 1), "Generation"));
            Assert.False(Get<RecoveryDeadline>(Recovery(sender, 1), "Deadline").Pending);
            Assert.False(Get<bool>(Recovery(sender, 2), "Failed"));
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        }
        finally
        {
            Invoke(sender, "StopMedia");
            await lane.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task InitialLaneRetryStopsAtOriginalNearbyDeadline(uint track)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        object? sender = null;
        var failures = 0;
        sender = CreateSender(new Source(), new PacketAudioSource(), text =>
        {
            if (!text.Contains("attachment failed; retrying:", StringComparison.Ordinal)) return;
            if (Interlocked.Increment(ref failures) == 1)
            {
                Set(sender!, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
                retrying.TrySetResult();
            }
        });
        Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        var endpoint = new ReceiverEndpoint(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic", false);
        var lane = InvokeTask(sender, "RunLaneAsync", endpoint, new string('A', 64), track);
        try
        {
            using (var peer = await listener.AcceptTcpClientAsync(limit.Token))
            {
                var hello = await Wire.ReadAsync(peer.GetStream(), limit.Token);
                Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
            }
            await retrying.Task.WaitAsync(limit.Token);
            var error = await Assert.ThrowsAsync<TimeoutException>(() => lane.WaitAsync(limit.Token));
            Assert.Contains("Nearby connection setup exceeded 10 seconds", error.Message);
            Assert.Equal(1, failures);
            Assert.Equal(1, Get<TrackLaneIncarnations>(sender, "incarnations")
                .Current(track == 1 ? MediaLaneTrack.Video : MediaLaneTrack.Audio));
        }
        finally
        {
            Invoke(sender, "StopMedia");
            try { await lane.WaitAsync(limit.Token); }
            catch (TimeoutException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public async Task InitialRetryUsesRemainingBudgetRatherThanRefreshingIt()
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5;
        await RecoverySender.WaitForLaneRetryAsync(50, false, deadline, CancellationToken.None);
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            RecoverySender.WaitForLaneRetryAsync(2000, false, deadline, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Contains("Nearby connection setup exceeded 10 seconds", error.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RetryCancellationAndPostReadyRecoveryRemainIndependentOfInitialDeadline(
        bool initiallyAttached, bool noNearbyDeadline)
    {
        using var stop = new CancellationTokenSource();
        var deadline = noNearbyDeadline ? 0 : Stopwatch.GetTimestamp() +
            (initiallyAttached ? -Stopwatch.Frequency : 30 * Stopwatch.Frequency);
        var retry = RecoverySender.WaitForLaneRetryAsync(2000, initiallyAttached, deadline, stop.Token);
        Assert.False(retry.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task InitialReadyPublishedAfterNearbyDeadlineDoesNotActivateLane(uint track)
    {
        var sender = CreateSender(new Source(), new PacketAudioSource());
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        var ready = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));

        Invoke(sender, "HandleReady", ready, ready.Json());

        var error = await Assert.ThrowsAsync<TimeoutException>(() => Get<TaskCompletionSource>(recovery, "Ready").Task);
        Assert.Contains("Nearby connection setup exceeded 10 seconds", error.Message);
        Assert.False(Get<bool>(recovery, "InitialReady"));
        Assert.Equal(0, Get<int>(recovery, "ReadyIncarnation"));
        Assert.Equal("WaitReady", Get<object>(recovery, "Phase").ToString());
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task LateInitialReadyTerminatesLaneWithoutWaitingForTimer(uint track)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sender = CreateSender(new Source(), new PacketAudioSource());
        Set(sender, track == 1 ? "configuration" : "audioConfiguration",
            track == 1 ? new byte[] { 1, 2, 3 } : JsonData.Bytes(new PacketAudioSource().Configuration));
        Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        var endpoint = new ReceiverEndpoint(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic", false);
        var lane = InvokeTask(sender, "RunLaneAsync", endpoint, new string('A', 64), track);
        try
        {
            using var peer = await listener.AcceptTcpClientAsync(limit.Token);
            await Wire.ReadAsync(peer.GetStream(), limit.Token);
            await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, 19,
                new { channel = track == 1 ? "video" : "audio", incarnation = 1 }), limit.Token);
            var config = await Wire.ReadAsync(peer.GetStream(), limit.Token);
            Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
            var ready = new Message(MessageType.StreamReady, 19, track, config.Generation, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            Invoke(sender, "HandleReady", ready, ready.Json());

            var error = await Assert.ThrowsAsync<TimeoutException>(() => lane.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("Nearby connection setup exceeded 10 seconds", error.Message);
            Assert.False(Get<bool>(Recovery(sender, track), "InitialReady"));
        }
        finally
        {
            Get<TaskCompletionSource>(sender, "laneRetirementAllowed").TrySetResult();
            Invoke(sender, "StopMedia");
            try { await lane.WaitAsync(limit.Token); }
            catch (TimeoutException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task TimelyReadySurvivesDelayedConsumptionAndLaterLaneRecovery(uint track)
    {
        var sender = CreateSender(new Source(), new PacketAudioSource());
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        var ready = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));

        try
        {
            Invoke(sender, "HandleReady", ready, ready.Json());
            Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
            await Get<TaskCompletionSource>(recovery, "Ready").Task;
            Assert.True(Get<bool>(recovery, "InitialReady"));

            Assert.Equal(2, (int)Invoke(sender, "PrepareLaneAttempt", track)!);
            Set(recovery, "Announced", 1u);
            Set(recovery, "AnnouncedIncarnation", 2);
            var replacement = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 2))));
            Invoke(sender, "HandleReady", replacement, replacement.Json());
            await Get<TaskCompletionSource>(recovery, "Ready").Task;
            Assert.Equal(2, Get<int>(recovery, "ReadyIncarnation"));
        }
        finally
        {
            Invoke(sender, "StopMedia");
            await Get<Task>(sender, "videoCleanup").WaitAsync(TimeSpan.FromSeconds(5));
            await Get<Task>(sender, "audioCleanup").WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void CancelledAttemptCannotPublishInitialReady(uint track)
    {
        var sender = CreateSender(new Source(), new PacketAudioSource());
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        using var attempt = new CancellationTokenSource();
        Set(recovery, "AttemptCancellation", attempt.Token);
        attempt.Cancel();
        var ready = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));

        Invoke(sender, "HandleReady", ready, ready.Json());

        Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
        Assert.False(Get<bool>(recovery, "InitialReady"));
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    [InlineData(2u, true)]
    public void TimeoutAndReadyAreArbitratedAtPublication(uint track, bool readyFirst)
    {
        var sender = CreateSender(new Source(), new AudioSource());
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        using var attempt = new CancellationTokenSource();
        Set(recovery, "AttemptCancellation", attempt.Token);
        var ready = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));

        if (readyFirst) Invoke(sender, "HandleReady", ready, ready.Json());
        Invoke(sender, "CancelLaneAttemptOnTimeout", track, 1, attempt);
        if (!readyFirst) Invoke(sender, "HandleReady", ready, ready.Json());

        Assert.Equal(!readyFirst, attempt.IsCancellationRequested);
        Assert.Equal(!readyFirst, Get<bool>(recovery, "AttemptRetired"));
        Assert.Equal(readyFirst, Get<bool>(recovery, "InitialReady"));
        Assert.Equal(readyFirst, Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompletedSuccessfully);
        if (readyFirst)
        {
            attempt.Cancel();
            Set(recovery, "Generation", 2u);
            Set(recovery, "Announced", 2u);
            Set(recovery, "ReadyIncarnation", 0);
            var replacement = new Message(MessageType.StreamReady, 19, track, 2, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            Invoke(sender, "HandleReady", replacement, replacement.Json());
            Assert.Equal(1u, Get<uint>(recovery, "ReadyGeneration"));
        }
        else
        {
            Assert.Equal(2, (int)Invoke(sender, "PrepareLaneAttempt", track)!);
            using var replacement = new CancellationTokenSource();
            Invoke(sender, "CancelLaneAttemptOnTimeout", track, 1, replacement);
            Assert.False(replacement.IsCancellationRequested);
            Assert.False(Get<bool>(recovery, "AttemptRetired"));
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task TimeoutFencesReadyWithoutHoldingLaneGateDuringCancellation(uint track)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sender = CreateSender(new Source(), new AudioSource());
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        using var attempt = new CancellationTokenSource();
        Set(recovery, "AttemptCancellation", attempt.Token);
        var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = attempt.Token.Register(() =>
        {
            cancellationEntered.TrySetResult();
            releaseCancellation.Task.GetAwaiter().GetResult();
        });
        var timeout = Task.Run(() => Invoke(sender, "CancelLaneAttemptOnTimeout", track, 1, attempt));
        try
        {
            await cancellationEntered.Task.WaitAsync(limit.Token);
            var ready = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            await Task.Run(() => Invoke(sender, "HandleReady", ready, ready.Json())).WaitAsync(limit.Token);
            Assert.False(Get<bool>(recovery, "InitialReady"));
            Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
        }
        finally
        {
            releaseCancellation.TrySetResult();
            await timeout.WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    [InlineData(2u, true)]
    public async Task ReadyCannotOutrunExpiredAttemptWhileTimeoutWaitsForLaneGate(uint track, bool initiallyReady)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sender = CreateSender(new Source(), new AudioSource());
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        Set(recovery, "InitialReady", initiallyReady);
        Set(recovery, "AttemptDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        if (initiallyReady)
            Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        using var attempt = new CancellationTokenSource();
        Set(recovery, "AttemptCancellation", attempt.Token);
        var ready = new Message(MessageType.StreamReady, 19, track, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Task.Run(() =>
        {
            lock (Get<object>(recovery, "Gate"))
            {
                gateHeld.TrySetResult();
                timeoutStarted.Task.GetAwaiter().GetResult();
                Set(recovery, "AttemptDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
                Invoke(sender, "HandleReady", ready, ready.Json());
            }
        });
        Task? timeout = null;
        try
        {
            await gateHeld.Task.WaitAsync(limit.Token);
            timeout = Task.Run(() =>
            {
                timeoutStarted.TrySetResult();
                Invoke(sender, "CancelLaneAttemptOnTimeout", track, 1, attempt);
            });
            await handler.WaitAsync(limit.Token);
            await timeout.WaitAsync(limit.Token);
            var error = await Assert.ThrowsAsync<TimeoutException>(() => Get<TaskCompletionSource>(recovery, "Ready").Task);
            Assert.Contains("attachment attempt timed out", error.Message);
            Assert.Equal(initiallyReady, Get<bool>(recovery, "InitialReady"));
            Assert.Equal(0, Get<int>(recovery, "ReadyIncarnation"));
        }
        finally
        {
            timeoutStarted.TrySetResult();
            await handler.WaitAsync(limit.Token);
            if (timeout is not null) await timeout.WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task ReadyDuringConfigWriteMustBePublishedBeforeNearbyDeadline(uint track)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        using var delayed = new DelayedPayloadStream(sockets.LocalSocket, false);
        using var attempt = new CancellationTokenSource();
        var sender = CreateSender(new Source(), new PacketAudioSource());
        Set(sender, track == 1 ? "configuration" : "audioConfiguration",
            track == 1 ? new byte[] { 1, 2, 3 } : JsonData.Bytes(new PacketAudioSource().Configuration));
        Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        Invoke(sender, "PrepareLaneAttempt", track);
        var recovery = Recovery(sender, track);
        var writer = InvokeTask(sender, "WriteLaneAttemptAsync", track, 1, delayed, attempt.Token);
        try
        {
            var config = await Wire.ReadAsync(sockets.Remote, limit.Token);
            await delayed.PayloadWritten.Task.WaitAsync(limit.Token);
            var ready = new Message(MessageType.StreamReady, 19, track, config.Generation, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            Invoke(sender, "HandleReady", ready, ready.Json());
            Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
            Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);
            delayed.Release.TrySetResult();

            var error = await Assert.ThrowsAsync<TimeoutException>(() =>
                Get<TaskCompletionSource>(recovery, "Ready").Task.WaitAsync(limit.Token));
            Assert.Contains("Nearby connection setup exceeded 10 seconds", error.Message);
            Assert.False(Get<bool>(recovery, "InitialReady"));
        }
        finally
        {
            delayed.Release.TrySetResult();
            attempt.Cancel();
            await writer.WaitAsync(limit.Token);
            Invoke(sender, "StopMedia");
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public void PublishedReadyStillWinsTimeoutAfterSameLaneGenerationReplacement()
    {
        var sender = CreateSender(new Source(), null);
        Set(sender, "configuration", new byte[] { 1, 2, 3 });
        Invoke(sender, "PrepareLaneAttempt", 1u);
        var recovery = Recovery(sender, 1);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        Set(recovery, "AttemptDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        using var attempt = new CancellationTokenSource();
        Set(recovery, "AttemptCancellation", attempt.Token);
        var ready = new Message(MessageType.StreamReady, 19, 1, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
        Invoke(sender, "HandleReady", ready, ready.Json());
        Invoke(sender, "BeginAttempt", 1u, "test replacement", null, -1L, -1L);
        Set(recovery, "AttemptDeadlineTimestamp", Stopwatch.GetTimestamp() - Stopwatch.Frequency);

        Invoke(sender, "CancelLaneAttemptOnTimeout", 1u, 1, attempt);

        Assert.False(attempt.IsCancellationRequested);
        Assert.False(Get<bool>(recovery, "AttemptRetired"));
        Set(recovery, "Announced", 2u);
        Set(recovery, "AnnouncedIncarnation", 1);
        var replacement = new Message(MessageType.StreamReady, 19, 1, 2, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
        Invoke(sender, "HandleReady", replacement, replacement.Json());
        Assert.Equal(2u, Get<uint>(recovery, "ReadyGeneration"));
    }

    [Fact]
    public void ReadyCannotActivateAudioLaneAfterRestartWasRequested()
    {
        var sender = CreateSender(new Source(), new AudioSource());
        Invoke(sender, "PrepareLaneAttempt", 2u);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Announced", 1u);
        Set(recovery, "AnnouncedIncarnation", 1);
        var restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(recovery, "RestartLane", restart);
        restart.SetResult();
        var ready = new Message(MessageType.StreamReady, 19, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));

        Invoke(sender, "HandleReady", ready, ready.Json());

        Assert.False(Get<bool>(recovery, "InitialReady"));
        Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
    }

    [Theory]
    [InlineData(1u, false, false)]
    [InlineData(2u, false, false)]
    [InlineData(2u, true, false)]
    [InlineData(1u, false, true)]
    [InlineData(2u, false, true)]
    public async Task ReadyDuringConfigWriteIsAppliedOnlyAfterSuccessfulWrite(uint track, bool failWrite, bool retire)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        using var delayed = new DelayedPayloadStream(sockets.LocalSocket, failWrite);
        using var attempt = new CancellationTokenSource();
        var sender = CreateSender(new Source(), new PacketAudioSource());
        Set(sender, track == 1 ? "configuration" : "audioConfiguration",
            track == 1 ? new byte[] { 1, 2, 3 } : JsonData.Bytes(new PacketAudioSource().Configuration));
        Assert.Equal(1, (int)Invoke(sender, "PrepareLaneAttempt", track)!);
        var recovery = Recovery(sender, track);
        var writer = InvokeTask(sender, "WriteLaneAttemptAsync", track, 1, delayed, attempt.Token);
        try
        {
            var config = await Wire.ReadAsync(sockets.Remote, limit.Token);
            await delayed.PayloadWritten.Task.WaitAsync(limit.Token);
            var ready = new Message(MessageType.StreamReady, 19, track, config.Generation, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            Invoke(sender, "HandleReady", ready, ready.Json());
            Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
            if (retire) attempt.Cancel();
            delayed.Release.TrySetResult();
            if (failWrite)
            {
                await Assert.ThrowsAsync<IOException>(() => writer.WaitAsync(limit.Token));
                Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
                Assert.Equal(2, (int)Invoke(sender, "PrepareLaneAttempt", track)!);
                Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
            }
            else if (retire)
            {
                await writer.WaitAsync(limit.Token);
                Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
                Assert.Equal(0u, Get<uint>(recovery, "Announced"));
                Invoke(sender, "HandleReady", ready, ready.Json());
                Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
            }
            else
            {
                await Get<TaskCompletionSource>(recovery, "Ready").Task.WaitAsync(limit.Token);
                Assert.Equal(1u, Get<uint>(recovery, "ReadyGeneration"));
            }
        }
        finally
        {
            delayed.Release.TrySetResult();
            attempt.Cancel();
            if (!failWrite) await writer.WaitAsync(limit.Token);
            Invoke(sender, "StopMedia");
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public async Task PendingReadyForSupersededGenerationCannotActivateReplacement()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        using var delayed = new DelayedPayloadStream(sockets.LocalSocket, false);
        using var attempt = new CancellationTokenSource();
        var sender = CreateSender(new Source(), null);
        Set(sender, "configuration", new byte[] { 1, 2, 3 });
        Invoke(sender, "PrepareLaneAttempt", 1u);
        var recovery = Recovery(sender, 1);
        var writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, delayed, attempt.Token);
        try
        {
            var config = await Wire.ReadAsync(sockets.Remote, limit.Token);
            await delayed.PayloadWritten.Task.WaitAsync(limit.Token);
            var ready = new Message(MessageType.StreamReady, 19, 1, config.Generation, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            Invoke(sender, "HandleReady", ready, ready.Json());
            Invoke(sender, "BeginAttempt", 1u, "test replacement", null, -1L, -1L);
            delayed.Release.TrySetResult();
            var replacement = await Wire.ReadAsync(sockets.Remote, limit.Token);
            Assert.Equal(2u, replacement.Generation);
            Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
            var current = new Message(MessageType.StreamReady, 19, 1, 2, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1))));
            Invoke(sender, "HandleReady", current, current.Json());
            await Get<TaskCompletionSource>(recovery, "Ready").Task.WaitAsync(limit.Token);
            Assert.Equal(2u, Get<uint>(recovery, "ReadyGeneration"));
        }
        finally
        {
            delayed.Release.TrySetResult();
            attempt.Cancel();
            await writer.WaitAsync(limit.Token);
            Invoke(sender, "StopMedia");
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public void RawQueuePressureFencesLateCompletionBeforeReplacementIncarnationAttaches()
    {
        var sender = CreateSender(new Source(), new PacketAudioSource());
        var recovery = Recovery(sender, 2);
        Set(recovery, "Incarnation", 1);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitProof"));
        Set(recovery, "Cutoff", 1_000_000L);
        Set(sender, "audioConfiguration", new byte[] { 1 });
        var restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(recovery, "RestartLane", restart);
        Invoke(sender, "BeginAttempt", 2u, "unsent source audio queue pressure", null, -1L, -1L);
        Assert.True(restart.Task.IsCompleted);
        Assert.Equal(1, Get<int>(recovery, "Incarnation"));
        Assert.True(Get<long>(recovery, "Cutoff") > 1_000_000);
        var proof = StrictJson.Parse(JsonData.Bytes(JsonData.Object(
            ("state", StreamRecovery.Complete), ("message", "Independent track recovery"),
            ("track", 2), ("generation", 1), ("incarnation", 1), ("audioPtsUs", "1000000"))));
        Invoke(sender, "HandleProof", StreamRecovery.Complete, proof);
        Assert.Equal(-1L, Get<long>(recovery, "Completed"));
        Assert.True(Get<RecoveryDeadline>(recovery, "Deadline").Pending);
        Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
        Assert.False(Get<bool>(Recovery(sender, 1), "Failed"));

        var currentProof = StrictJson.Parse(JsonData.Bytes(JsonData.Object(
            ("state", StreamRecovery.Complete), ("message", "Independent track recovery"),
            ("track", 2), ("generation", 1), ("incarnation", 2), ("audioPtsUs", "1000000"))));
        var future = Assert.Throws<TargetInvocationException>(() =>
            Invoke(sender, "HandleProof", StreamRecovery.Complete, currentProof));
        Assert.Equal("Future recovery proof incarnation.", Assert.IsType<ProtocolException>(future.InnerException).Message);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "RestartLane", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitProof"));
        Invoke(sender, "HandleProof", StreamRecovery.Complete, proof);
        var rejected = Assert.Throws<TargetInvocationException>(() =>
            Invoke(sender, "HandleProof", StreamRecovery.Complete, currentProof));
        Assert.Equal("Recovery proof does not match the track source window.",
            Assert.IsType<ProtocolException>(rejected.InnerException).Message);
        Assert.Equal(-1L, Get<long>(recovery, "Completed"));
    }

    [Fact]
    public async Task MalformedProofIsSessionFatalEvenWhenTrackDeadlineExpired()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "raw"),
                new Source(), new PacketAudioSource(),
                (Action<string>)(_ => { }), 19L, sockets.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "WaitProof", 1);
        Set(video, "SentKey", 123L);
        Get<RecoveryDeadline>(video, "Deadline").Begin(Environment.TickCount64 - 10_000);
        var reader = InvokeTask(sender, "Monitor",
            InvokeTask(sender, "ReadControlsOwnedAsync"), "PROTOCOL");
        await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Status, 19,
            new { state = StreamRecovery.Key, message = "bad proof", track = 1,
                incarnation = 1, generation = 1, keyPtsUs = "124" }), limit.Token);
        await reader.WaitAsync(limit.Token);
        Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
        Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        var terminal = Get<object>(sender, "terminal");
        Assert.IsType<ProtocolException>(terminal.GetType().GetProperty("Error")!.GetValue(terminal));
        await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
    }

    [Theory]
    [InlineData("state")]
    [InlineData("message")]
    [InlineData("track")]
    [InlineData("generation")]
    [InlineData("incarnation")]
    [InlineData("keyPtsUs")]
    [InlineData("audioPtsUs")]
    public async Task RecoveryStatusDispatchRejectsEachMissingProofField(string field)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(AudioCodec: "raw"), new Source(), new PacketAudioSource(),
                (Action<string>)(_ => { }), 19L, sockets.Local, null, null]);
        var track = field == "audioPtsUs" ? 2u : 1u;
        var recovery = Recovery(sender, track);
        Set(recovery, "Incarnation", 1);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitProof"));
        Set(recovery, "SentKey", 123L);
        var proof = JsonNode.Parse(track == 1 ? AndroidFixedKeyStatus : AndroidFixedAudioCompleteStatus)!.AsObject();
        Assert.True(proof.Remove(field));
        var reader = InvokeTask(sender, "Monitor",
            InvokeTask(sender, "ReadControlsOwnedAsync"), "PROTOCOL");
        try
        {
            await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Status, 19, proof), limit.Token);
            await reader.WaitAsync(limit.Token);
            var terminal = Get<object>(sender, "terminal");
            var error = Assert.IsType<ProtocolException>(terminal.GetType().GetProperty("Error")!.GetValue(terminal));
            Assert.Contains(field, error.Message);
            Assert.False(Get<bool>(recovery, "KeyProven"));
            Assert.Equal(-1L, Get<long>(recovery, "Completed"));
            Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        }
        finally
        {
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            await reader.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(2048, true)]
    [InlineData(2049, false)]
    public async Task RecoveryStatusDispatchEnforcesMessageLength(int length, bool accepted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: false), new Source(), null,
                (Action<string>)(_ => { }), 19L, sockets.Local, null, null]);
        var recovery = ConfigureVideoRecovery(sender, "WaitProof", 1);
        Set(recovery, "SentKey", 123L);
        var proof = JsonNode.Parse(AndroidFixedKeyStatus)!.AsObject();
        proof["message"] = new string('x', length);
        var reader = InvokeTask(sender, "Monitor",
            InvokeTask(sender, "ReadControlsOwnedAsync"), "PROTOCOL");
        try
        {
            await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Status, 19, proof), limit.Token);
            if (accepted)
            {
                await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }),
                    limit.Token);
                Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
                Assert.True(Get<bool>(recovery, "KeyProven"));
                Assert.False(reader.IsCompleted);
                Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            }
            else
            {
                await reader.WaitAsync(limit.Token);
                var terminal = Get<object>(sender, "terminal");
                var error = Assert.IsType<ProtocolException>(terminal.GetType().GetProperty("Error")!.GetValue(terminal));
                Assert.Equal("message is too long.", error.Message);
                Assert.False(Get<bool>(recovery, "KeyProven"));
                Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            }
        }
        finally
        {
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            await reader.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        }
    }

    // Actual Android ProofReceipt.message/WireV4 exports; synthetic inputs, not captured device packets.
    // Baseline serializer SHA256: CAE3CC9A9B6AD45C5E1AABDB5D1C79CAA306BA0AD71DD2FDB3541DE9EFD0B48C
    // Fixed serializer SHA256: 1F542CBF1CA06BC56FC244B94B074DFE6AC20FD7FCBE7ED8876779B76B0E5B91
    private const string AndroidFixedKeyStatus =
        """{"generation":1,"keyPtsUs":"123","state":"stream-recovery-key","incarnation":1,"message":"Independent track recovery","track":1}""";
    private const string AndroidFixedVideoCompleteStatus =
        """{"generation":1,"keyPtsUs":"123","state":"stream-recovery-complete","incarnation":1,"message":"Independent track recovery","track":1}""";
    private const string AndroidFixedAudioCompleteStatus =
        """{"generation":1,"audioPtsUs":"1000000","state":"stream-recovery-complete","incarnation":1,"message":"Independent track recovery","track":2}""";

    [Theory]
    [InlineData("""{"generation":1,"keyPtsUs":"123","state":"stream-recovery-key","incarnation":1,"track":1}""", false)]
    [InlineData("""{"generation":1,"keyPtsUs":"123","state":"stream-recovery-complete","incarnation":1,"track":1}""", false)]
    [InlineData("""{"generation":1,"audioPtsUs":"1000000","state":"stream-recovery-complete","incarnation":1,"track":2}""", false)]
    [InlineData(AndroidFixedKeyStatus, true)]
    [InlineData(AndroidFixedVideoCompleteStatus, true)]
    [InlineData(AndroidFixedAudioCompleteStatus, true)]
    public async Task AndroidSerializedRecoveryStatusUsesStrictDispatch(string payload, bool accepted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(AudioCodec: "raw"), new Source(), new PacketAudioSource(),
                (Action<string>)(_ => { }), 19L, sockets.Local, null, null]);
        var json = StrictJson.Parse(System.Text.Encoding.UTF8.GetBytes(payload));
        var track = (uint)StrictJson.Integer(json, "track");
        var state = StrictJson.String(json, "state", 80);
        var pts = StreamRecovery.Timestamp(json, track == 1 ? "keyPtsUs" : "audioPtsUs");
        var recovery = Recovery(sender, track);
        Set(recovery, "Incarnation", 1);
        Set(recovery, "ReadyIncarnation", 1);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitProof"));
        if (track == 1)
        {
            Set(recovery, "SentKey", pts);
        }
        using var audioMedia = track == 2 ? await SocketPair.CreateAsync(limit.Token) : null;
        using var audioAttempt = new CancellationTokenSource();
        Task? audioWriter = null;
        var reader = InvokeTask(sender, "Monitor",
            InvokeTask(sender, "ReadControlsOwnedAsync"), "PROTOCOL");
        try
        {
            if (track == 1 && state == StreamRecovery.Complete)
            {
                await Wire.WriteAsync(sockets.Remote,
                    new Message(MessageType.Status, 19, 0, 0, -1, 0,
                        System.Text.Encoding.UTF8.GetBytes(AndroidFixedKeyStatus)), limit.Token);
                await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 41 }),
                    limit.Token);
                Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
                Assert.True(Get<bool>(recovery, "KeyProven"));
                Assert.Equal(-1L, Get<long>(recovery, "Completed"));
            }
            if (track == 2)
            {
                EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, pts, 0, new byte[1920]));
                EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, pts + 20_000, 0, new byte[1920]));
                audioWriter = InvokeTask(sender, "WriteLaneAttemptAsync", 2u, 1, audioMedia!.Local, audioAttempt.Token);
                Assert.Equal(pts, (await Wire.ReadAsync(audioMedia.Remote, limit.Token)).PtsUs);
                Assert.Equal(pts + 20_000, (await Wire.ReadAsync(audioMedia.Remote, limit.Token)).PtsUs);
                Assert.Contains(Get<List<(long Start, long End)>>(sender, "writtenAudio"),
                    interval => pts >= interval.Start && pts < interval.End);
            }
            await Wire.WriteAsync(sockets.Remote,
                new Message(MessageType.Status, 19, 0, 0, -1, 0, System.Text.Encoding.UTF8.GetBytes(payload)),
                limit.Token);
            if (accepted)
            {
                await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }),
                    limit.Token);
                Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
                Assert.False(reader.IsCompleted);
                Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
                Assert.False(Get<bool>(recovery, "Failed"));
                if (state == StreamRecovery.Key)
                {
                    Assert.True(Get<bool>(recovery, "KeyProven"));
                    Assert.Equal("WaitProof", Get<Enum>(recovery, "Phase").ToString());
                    Assert.Equal(-1L, Get<long>(recovery, "Completed"));
                }
                else
                {
                    Assert.Equal("Active", Get<Enum>(recovery, "Phase").ToString());
                    Assert.Equal(pts, Get<long>(recovery, "Completed"));
                }
                var sibling = Recovery(sender, 3u - track);
                Assert.Equal(1u, Get<uint>(sibling, "Generation"));
                Assert.Equal(-1L, Get<long>(sibling, "Completed"));
            }
            else
            {
                await reader.WaitAsync(limit.Token);
                var terminal = Get<object>(sender, "terminal");
                var error = Assert.IsType<ProtocolException>(terminal.GetType().GetProperty("Error")!.GetValue(terminal));
                Assert.Equal("Missing or invalid message.", error.Message);
                Assert.Equal(-1L, Get<long>(recovery, "Completed"));
                Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            }
        }
        finally
        {
            audioAttempt.Cancel();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            if (audioWriter is not null)
            {
                try { await audioWriter.WaitAsync(limit.Token); }
                catch (OperationCanceledException) when (audioAttempt.IsCancellationRequested && !limit.IsCancellationRequested) { }
            }
            await reader.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task DiagnosticAccountingSurvivesConfigDequeueRecoveryReplacementAndFailure(uint track)
    {
        var sender = CreateSender(new Source(), new AudioSource());
        Set(sender, "configuration", new byte[] { 1, 2, 3 });
        Set(sender, "audioConfiguration", JsonData.Bytes(new PacketAudioSource().Configuration));
        Invoke(sender, "PrepareLaneAttempt", track);
        AssertQueueAccounting(sender);
        var type = track == 1 ? MessageType.VideoFrame : MessageType.AudioPacket;
        EnqueueTracked(sender, new(type, 19, track, 1, 100, 0, new byte[4]));
        EnqueueTracked(sender, new(MessageType.StreamConfig, 19, track, 1, -1, 0, new byte[13]));
        EnqueueTracked(sender, new(type, 19, track, 1, 200, 0, new byte[8]));
        var queue = Get<Queue<Message>>(sender, track == 1 ? "video" : "audio");
        var timing = (Func<string>)Invoke(sender, "TransportTiming", track)!;
        var originalBytes = queue.Sum(packet => packet.Payload.Length);
        Invoke(sender, "Dequeue", queue);
        AssertQueueAccounting(sender);
        Invoke(sender, "Dequeue", queue);
        AssertQueueAccounting(sender);
        Assert.Equal(200, Get<Queue<Message>>(Recovery(sender, track), "QueuedMedia").Peek().PtsUs);
        if (track == 2) Set(Recovery(sender, 2), "RestartLane",
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Invoke(sender, "BeginAttempt", track, "accounting regression", null, -1L, -1L);
        AssertQueueAccounting(sender);
        Assert.All(queue, packet => Assert.Equal(MessageType.StreamConfig, packet.Type));
        Assert.Equal(track == 1 ? 2 : 0, queue.Count);
        EnqueueTracked(sender, new(type, 19, track, 2, 300, 0, new byte[12]));
        Invoke(sender, "PrepareLaneAttempt", track);
        AssertQueueAccounting(sender);
        Assert.Single(queue);
        var sibling = track == 1 ? 2u : 1u;
        EnqueueTracked(sender, new(sibling == 1 ? MessageType.VideoFrame : MessageType.AudioPacket,
            19, sibling, 1, 400, 0, new byte[16]));
        Invoke(sender, "FailLane", track, new IOException("permanent failure"), null);
        Assert.Empty(queue);
        AssertQueueAccounting(sender);
        Assert.Single(Get<Queue<Message>>(Recovery(sender, sibling), "QueuedMedia"));
        Assert.Contains($"queued=4, bytes={originalBytes}", timing());
        Assert.Contains("tailPtsUs=200", timing());
        if (track == 2) await Get<Task>(sender, "audioCleanup");
    }

    [Fact]
    public async Task DiagnosticAccountingTracksInitialAudioPressureLatestRecoveryAndCutoffDrops()
    {
        var audio = new PacketAudioSource(new(new byte[1920], 1), new(new byte[1920], 700_000));
        var sender = CreateSender(new Source(), audio);
        var capture = InvokeTask(sender, "CaptureAudioAsync");
        try
        {
            await audio.Admitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AssertQueueAccounting(sender);
            var recovery = Recovery(sender, 2);
            Assert.Equal(700_000, Assert.Single(Get<Queue<Message>>(recovery, "QueuedMedia")).PtsUs);
            Set(recovery, "RestartLane", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Invoke(sender, "BeginAttempt", 2u, "recover audio", null, -1L, -1L);
            Set(recovery, "Incarnation", 2);
            var queue = Get<Queue<Message>>(sender, "audio");
            while (queue.TryPeek(out var packet) && packet.Type == MessageType.StreamConfig)
                Invoke(sender, "Dequeue", queue);
            Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
            Set(recovery, "Cutoff", 1_000_000L);
            foreach (var pts in new[] { 1_000_000L, 1_020_000L, 1_040_000L })
                EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 2, pts, 0, new byte[1920]));
            Invoke(sender, "ReleaseAudio");
            Assert.Equal(1_040_000, Assert.Single(queue).PtsUs);
            AssertQueueAccounting(sender);
            Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
            Set(recovery, "Cutoff", 2_000_000L);
            Invoke(sender, "ReleaseAudio");
            Assert.Empty(queue);
            AssertQueueAccounting(sender);
        }
        finally
        {
            Get<CancellationTokenSource>(sender, "media").Cancel();
            try { await capture; } catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task SettledProofStatusCanCancelReentrantlyWithoutHoldingEitherLaneGate(uint track)
    {
        object? sender = null;
        var statuses = new List<string>();
        sender = CreateSender(new Source(), new AudioSource(), text =>
        {
            Assert.False(Monitor.IsEntered(Get<object>(Recovery(sender!, 1), "Gate")));
            Assert.False(Monitor.IsEntered(Get<object>(Recovery(sender!, 2), "Gate")));
            Assert.Equal("Active", Get<Enum>(Recovery(sender!, track), "Phase").ToString());
            statuses.Add(text);
            Invoke(sender!, "StopMedia");
        });
        foreach (var lane in new[] { 1u, 2u })
        {
            var state = Recovery(sender, lane);
            Set(state, "Incarnation", 1);
            Set(state, "Phase", Enum.Parse(Get<Enum>(state, "Phase").GetType(), lane == track ? "WaitProof" : "Active"));
        }
        var recovery = Recovery(sender, track);
        Set(recovery, "SentKey", 123L);
        Set(recovery, "KeyProven", true);
        Set(recovery, "Cutoff", 100L);
        Get<List<(long Start, long End)>>(sender, "writtenAudio").Add((100, 200));
        var proof = JsonData.Object(("track", track), ("generation", 1), ("incarnation", 1),
            (track == 1 ? "keyPtsUs" : "audioPtsUs", StreamRecovery.Timestamp(123)));
        Invoke(sender, "HandleProof", StreamRecovery.Complete, StrictJson.Parse(JsonData.Bytes(proof)));
        Assert.StartsWith("Recovery COMPLETE:", Assert.Single(statuses));
        Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
        Assert.Equal(123, Get<long>(recovery, "Completed"));
        proof["generation"] = 2;
        Invoke(sender, "HandleProof", StreamRecovery.Complete, StrictJson.Parse(JsonData.Bytes(proof)));
        Assert.Equal(1u, Get<uint>(recovery, "Generation"));
        Assert.Single(statuses);
        await Get<Task>(sender, "audioCleanup");
    }

    private static object Recovery(object sender, uint track) =>
        Get<object>(sender, track == 1 ? "videoRecovery" : "audioRecovery");

    private static void EnqueueTracked(object sender, Message packet) =>
        Invoke(sender, "Enqueue", Get<Queue<Message>>(sender, packet.Track == 1 ? "video" : "audio"),
            Get<SemaphoreSlim>(sender, packet.Track == 1 ? "videoWake" : "audioWake"), packet);

    private static void AssertQueueAccounting(object sender)
    {
        var configurations = 0;
        long configurationBytes = 0;
        foreach (var track in new[] { 1u, 2u })
        {
            var queue = Get<Queue<Message>>(sender, track == 1 ? "video" : "audio");
            var recovery = Recovery(sender, track);
            var media = queue.Where(packet => packet.Type is MessageType.VideoFrame or MessageType.AudioPacket).ToArray();
            var configs = queue.Where(packet => packet.Type == MessageType.StreamConfig).ToArray();
            Assert.Equal(queue.Sum(packet => (long)packet.Payload.Length), Get<long>(recovery, "QueuedPayloadBytes"));
            Assert.Equal(media.Sum(packet => (long)packet.Payload.Length), Get<long>(recovery, "QueuedMediaBytes"));
            Assert.Equal(media, Get<Queue<Message>>(recovery, "QueuedMedia"));
            Assert.Same(queue.LastOrDefault(), Get<Message?>(recovery, "QueuedTail"));
            Assert.Same(media.LastOrDefault(), Get<Message?>(recovery, "QueuedMediaTail"));
            Assert.Equal(configs.Length, Get<int>(recovery, "QueuedConfigurations"));
            Assert.Equal(configs.Sum(packet => (long)packet.Payload.Length), Get<long>(recovery, "QueuedConfigurationBytes"));
            configurations += configs.Length;
            configurationBytes += configs.Sum(packet => (long)packet.Payload.Length);
        }
        Assert.Equal(configurations, Get<int>(sender, "configurationCount"));
        Assert.Equal(configurationBytes, Get<long>(sender, "configurationBytes"));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task BlockedSiblingLaneDoesNotBlockCaptureAdmissionOrWriteCompletion(uint blockedTrack)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new PacketVideoSource();
        var audio = new PacketAudioSource();
        var sender = CreateSender(source, audio);
        var track = blockedTrack == 1 ? 2u : 1u;
        var blockedRecovery = Get<object>(sender, blockedTrack == 1 ? "videoRecovery" : "audioRecovery");
        var blockedGate = blockedRecovery.GetType().GetField("Gate")?.GetValue(blockedRecovery) ??
            Get<object>(sender, "gate");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = Task.Run(() =>
        {
            lock (blockedGate)
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        });
        await entered.Task.WaitAsync(limit.Token);
        Task? capture = null, writer = null;
        using var attempt = new CancellationTokenSource();
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        try
        {
            var recovery = Get<object>(sender, track == 1 ? "videoRecovery" : "audioRecovery");
            Set(recovery, "Incarnation", 1);
            Set(recovery, "ReadyIncarnation", 1);
            Set(recovery, "ReadyGeneration", 1u);
            Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "Active"));
            capture = Task.Run(() => InvokeTask(sender, track == 1 ? "CaptureVideoAsync" : "CaptureAudioAsync"));
            await (track == 1 ? source.Admitted.Task : audio.Admitted.Task).WaitAsync(limit.Token);
            writer = Task.Run(() => InvokeTask(sender, "WriteLaneAttemptAsync", track, 1, sockets.Local, attempt.Token));
            Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
            var packet = await Wire.ReadAsync(sockets.Remote, limit.Token);
            Assert.Equal(track, packet.Track);
            Assert.Equal(track == 1 ? MessageType.VideoFrame : MessageType.AudioPacket, packet.Type);
            attempt.Cancel();
            await writer.WaitAsync(limit.Token);
            Assert.Equal(2, Get<long>(Get<object>(sender, track == 1 ? "videoTiming" : "audioTiming"), "Written"));
        }
        finally
        {
            release.TrySetResult();
            await blocker;
            Get<CancellationTokenSource>(sender, "media").Cancel();
            attempt.Cancel();
            foreach (var task in new[] { capture, writer }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData("current")]
    [InlineData("stale-incarnation")]
    [InlineData("stale-generation")]
    [InlineData("future")]
    public async Task SelectedDirectReadyExpiryBelongsOnlyToCurrentIssuedConfiguration(string outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, controls.Local, null, null]);
        ConfigureVideoRecovery(sender, "Active", 1);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Generation", 2u);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "Announced", 2u);
        Set(recovery, "AnnouncedIncarnation", 2);
        Set(recovery, "Ready", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Get<RecoveryDeadline>(recovery, "Deadline").Begin(0);
        Set(sender, "recoveryNow", (Func<long>)(() => 10_000));
        var ready = new Message(MessageType.StreamReady, 19, 2, outcome == "stale-generation" ? 1u : 2u, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true),
                ("incarnation", outcome == "future" ? 3 : outcome == "stale-incarnation" ? 1 : 2),
                ("readyNonce", new string('a', 32)))));
        try
        {
            if (outcome == "future")
                Assert.IsType<ProtocolException>(Assert.Throws<TargetInvocationException>(
                    () => Invoke(sender, "HandleReady", ready, ready.Json())).InnerException);
            else Invoke(sender, "HandleReady", ready, ready.Json());
            Assert.Equal(outcome == "current", Get<bool>(recovery, "Failed"));
            Assert.Equal(0, Get<int>(recovery, "ReadyIncarnation"));
            Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            if (outcome == "current")
            {
                await Get<Task>(sender, "audioFailureNotification").WaitAsync(limit.Token);
                var error = await Wire.ReadAsync(controls.Remote, limit.Token);
                Assert.Equal(MessageType.Error, error.Type);
                Assert.Equal("TIMEOUT", StrictJson.String(error.Json(), "code", 80));
                Assert.Equal(2, StrictJson.Integer(error.Json(), "incarnation"));
                Assert.Equal(2, StrictJson.Integer(error.Json(), "generation"));
                Assert.False(StrictJson.Boolean(error.Json(), "fatal"));
            }
        }
        finally
        {
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("failure")]
    [InlineData("setup-failure")]
    public async Task BlockedAudioSetupKeepsReaderAndVideoLiveAndRestoresAfterFailureOrStop(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var audio = new BlockingAudioSource { FailSetup = scenario == "setup-failure" };
        var source = new PacketVideoSource();
        var constructor = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var sender = constructor.Invoke([new CaptureSettings(), source, audio, (Action<string>)(_ => { }),
            19L, sockets.Local, null, null]);
        var recovery = Get<object>(sender, "audioRecovery");
        Set(recovery, "Incarnation", 1);
        Set(recovery, "AnnouncedIncarnation", 1);
        Set(recovery, "Announced", 1u);
        var reader = InvokeTask(sender, "ReadControlsOwnedAsync");
        Task? capture = null;
        try
        {
            await Wire.WriteAsync(sockets.Remote, new Message(MessageType.StreamReady, 19, 2, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", 1)))), limit.Token);
            await audio.Entered.Task.WaitAsync(limit.Token);
            var videoRecovery = Get<object>(sender, "videoRecovery");
            Set(videoRecovery, "Incarnation", 1);
            Set(videoRecovery, "ReadyIncarnation", 1);
            Set(videoRecovery, "ReadyGeneration", 1u);
            Set(videoRecovery, "Phase", Enum.Parse(Get<Enum>(videoRecovery, "Phase").GetType(), "Active"));
            capture = Task.Run(() => InvokeTask(sender, "CaptureVideoAsync"));
            await source.Admitted.Task.WaitAsync(limit.Token);
            Assert.Contains(Get<Queue<Message>>(sender, "video"), message => message.Type == MessageType.VideoFrame);
            using (var videoSockets = await SocketPair.CreateAsync(limit.Token))
            using (var attempt = new CancellationTokenSource())
            {
                var writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, attempt.Token);
                try
                {
                    Assert.Equal(MessageType.StreamConfig,
                        (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
                    Assert.Equal(MessageType.VideoFrame,
                        (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
                }
                finally
                {
                    attempt.Cancel();
                    await writer.WaitAsync(limit.Token);
                }
            }
            await Wire.WriteAsync(sockets.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }),
                limit.Token);
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
            if (scenario == "stop") Invoke(sender, "StopMedia");
            else if (scenario == "failure") Invoke(sender, "FailLane", 2u, new IOException("audio failed"), null);
            Assert.False(audio.Restored.Task.IsCompleted);
            audio.Release.TrySetResult();
            await audio.Restored.Task.WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
            Assert.False(audio.Muted);
            Assert.Equal(1, audio.Disposals);
            if (scenario != "stop")
            {
                Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                Assert.False(Get<bool>(videoRecovery, "Failed"));
                Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            }
            Invoke(sender, "StartAudioTransmission");
            Invoke(sender, "FailLane", 2u, new IOException("duplicate failure"), null);
            Invoke(sender, "StopMedia");
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
            Assert.Equal(1, audio.Begins);
            Assert.Equal(1, audio.Disposals);
            Assert.False(audio.Muted);
        }
        finally
        {
            audio.Release.TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            try { await reader.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            if (capture is not null)
                try { await capture.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task RetiredSelectedOpusWarmupPreservesVideoThroughRetryBackoffAndAudioTimeout(
        int stagedPackets, bool expireAudio)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var audioSockets = await SocketPair.CreateAsync(limit.Token);
        using var videoSockets = await SocketPair.CreateAsync(limit.Token);
        using var audioAttempt = new CancellationTokenSource();
        using var videoAttempt = new CancellationTokenSource();
        var source = new Source();
        var audioFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                source, new AudioSource(), (Action<string>)(text =>
                {
                    if (text.StartsWith("Recovery track 2 permanently failed:", StringComparison.Ordinal))
                        audioFailed.TrySetResult();
                }), 19L, controls.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "WaitSource", 1);
        Set(video, "ReadyIncarnation", 1);
        Set(video, "ReadyGeneration", 1u);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "InitialReady", true);
        Set(recovery, "AnnouncedIncarnation", 2);
        Set(recovery, "Announced", 1u);
        Set(recovery, "ReadyIncarnation", 2);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
        Set(recovery, "Cutoff", 7_015_000L);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ready.SetResult();
        Set(recovery, "Ready", ready);
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat("opus"));
        Set(sender, "audioConfiguration", JsonData.Bytes(JsonData.Object(
            ("codec", "opus"), ("sampleRate", 48000), ("channels", 2),
            ("csd", JsonData.Value(new[] { "T3B1c0hlYWQBAjgBgLsAAAAAAA==" })),
            ("codecDelayNs", 6_500_000), ("seekPrerollNs", 80_000_000),
            ("estimatedSourcePcmOriginUs", "5000007"))));
        for (var index = 0; index < stagedPackets; index++)
        {
            var timing = new CodedAudioTiming(5_000_007, 312, 96_000 + index * 960, 960);
            EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, timing.WirePtsUs, 0,
                [0xf8, 0xff, 0xfe]) { EncoderEpochFirstAccessUnit = false, CodedTiming = timing });
        }
        Task? heartbeat = null, monitored = null, writer = null;
        try
        {
            var attached = InvokeTask(sender, "RunAttachedLaneAsync", 2u, 2,
                audioSockets.LocalClient, audioSockets.Local, audioAttempt);
            audioSockets.Remote.Close();
            await Assert.ThrowsAnyAsync<IOException>(() => attached.WaitAsync(limit.Token));
            Assert.True(Get<bool>(recovery, "AttemptRetired"));
            Assert.True(audioAttempt.IsCancellationRequested);
            Assert.Equal("WaitSource", Get<Enum>(recovery, "Phase").ToString());
            Assert.Equal(stagedPackets, Get<Queue<Message>>(sender, "audio").Count);
            if (expireAudio)
                Get<RecoveryDeadline>(recovery, "Deadline").Begin(Environment.TickCount64 - 10_000);
            heartbeat = InvokeTask(sender, "HeartbeatAsync");
            monitored = InvokeTask(sender, "Monitor", heartbeat, "TIMEOUT");
            var first = await Task.WhenAny(source.KeyRequested.Task, monitored).WaitAsync(limit.Token);
            Assert.Same(source.KeyRequested.Task, first);
            if (expireAudio) await audioFailed.Task.WaitAsync(limit.Token);
            Assert.False(monitored.IsCompleted);
            Assert.False(heartbeat.IsCompleted);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<CancellationTokenSource>(sender, "videoLifetime").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            Assert.False(Get<bool>(video, "Failed"));
            Assert.Equal(expireAudio, Get<bool>(recovery, "Failed"));
            var audioQueue = Get<Queue<Message>>(sender, "audio");
            lock (Get<object>(recovery, "Gate"))
            {
                Assert.DoesNotContain(audioQueue, packet => packet.Type == MessageType.AudioRecoveryCommit);
                Assert.Equal(expireAudio ? 0 : stagedPackets, audioQueue.Count);
            }
            lock (Get<object>(video, "Gate"))
            {
                Set(video, "Phase", Enum.Parse(Get<Enum>(video, "Phase").GetType(), "Active"));
                EnqueueTracked(sender, new(MessageType.VideoFrame, 19, 1, 1, 8_000_000, 1, [1, 2, 3]));
            }
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, videoAttempt.Token);
            var frame = await Wire.ReadAsync(videoSockets.Remote, limit.Token);
            Assert.Equal(MessageType.VideoFrame, frame.Type);
            Assert.Equal(8_000_000, frame.PtsUs);
        }
        finally
        {
            videoAttempt.Cancel();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { writer, monitored ?? heartbeat }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public async Task SelectedWarmupExpiryBetweenHeartbeatCheckAndAdmissionFailsOnlyAudio()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var videoSockets = await SocketPair.CreateAsync(limit.Token);
        using var videoAttempt = new CancellationTokenSource();
        var source = new Source();
        var audioFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                source, new AudioSource(), (Action<string>)(text =>
                {
                    if (text.StartsWith("Recovery track 2 permanently failed:", StringComparison.Ordinal))
                        audioFailed.TrySetResult();
                }), 19L, controls.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "WaitSource", 1);
        Set(video, "ReadyIncarnation", 1);
        Set(video, "ReadyGeneration", 1u);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "ReadyIncarnation", 2);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
        Set(recovery, "Cutoff", 7_015_000L);
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat("opus"));
        for (var index = 0; index < 4; index++)
        {
            var timing = new CodedAudioTiming(5_000_007, 312, 96_000 + index * 960, 960);
            EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, timing.WirePtsUs, 0,
                [0xf8, 0xff, 0xfe]) { EncoderEpochFirstAccessUnit = false, CodedTiming = timing });
        }
        Get<RecoveryDeadline>(recovery, "Deadline").Begin(0);
        var clockReads = 0;
        Set(sender, "recoveryNow", (Func<long>)(() => Interlocked.Increment(ref clockReads) <= 3 ? 9_999 : 10_000));
        var heartbeat = InvokeTask(sender, "HeartbeatAsync");
        var monitored = InvokeTask(sender, "Monitor", heartbeat, "TIMEOUT");
        Task? writer = null;
        try
        {
            var first = await Task.WhenAny(audioFailed.Task, monitored).WaitAsync(limit.Token);
            Assert.Same(audioFailed.Task, first);
            await source.KeyRequested.Task.WaitAsync(limit.Token);
            Assert.True(Volatile.Read(ref clockReads) >= 4);
            Assert.True(Get<bool>(recovery, "Failed"));
            Assert.False(Get<bool>(video, "Failed"));
            Assert.False(heartbeat.IsCompleted);
            Assert.False(monitored.IsCompleted);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<CancellationTokenSource>(sender, "videoLifetime").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            lock (Get<object>(recovery, "Gate"))
                Assert.Empty(Get<Queue<Message>>(sender, "audio"));
            var error = await Wire.ReadAsync(controls.Remote, limit.Token);
            Assert.Equal(MessageType.Error, error.Type);
            Assert.Equal("TIMEOUT", StrictJson.String(error.Json(), "code", 80));
            Assert.Equal(2, StrictJson.Integer(error.Json(), "track"));
            Assert.False(StrictJson.Boolean(error.Json(), "fatal"));
            lock (Get<object>(video, "Gate"))
            {
                Set(video, "Phase", Enum.Parse(Get<Enum>(video, "Phase").GetType(), "Active"));
                EnqueueTracked(sender, new(MessageType.VideoFrame, 19, 1, 1, 8_000_000, 1, [1, 2, 3]));
            }
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, videoAttempt.Token);
            Assert.Equal(MessageType.VideoFrame, (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
        }
        finally
        {
            videoAttempt.Cancel();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { writer, monitored }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("opus", "ready-wait")]
    [InlineData("opus", "attachment-io")]
    [InlineData("opus", "retry")]
    public async Task SelectedCodedBootstrapNearbyExpiryPreservesReadyVideo(string codec, string path)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var videoSockets = await SocketPair.CreateAsync(limit.Token);
        using var videoAttempt = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var expiredDeadline = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        object? sender = null;
        var retries = 0;
        sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: codec, SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(text =>
                {
                    if (!text.Contains("attachment failed; retrying:", StringComparison.Ordinal)) return;
                    Interlocked.Increment(ref retries);
                    if (path == "retry") Set(sender!, "setupDeadlineTimestamp", expiredDeadline);
                }), 19L, controls.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "Active", 1);
        Set(video, "InitialReady", true);
        Set(video, "ReadyIncarnation", 1);
        Set(video, "ReadyGeneration", 1u);
        Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        var endpoint = new ReceiverEndpoint(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic bootstrap fixture", false);
        var lane = InvokeTask(sender, "RunLaneAsync", endpoint, new string('A', 64), 2u);
        var monitored = InvokeTask(sender, "Monitor", lane, "PROTOCOL");
        Task? writer = null, reader = null;
        try
        {
            using (var peer = await listener.AcceptTcpClientAsync(limit.Token))
            {
                var hello = await Wire.ReadAsync(peer.GetStream(), limit.Token);
                Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
                Assert.Null(Get<byte[]?>(sender, "audioConfiguration"));
                if (path == "ready-wait")
                {
                    Set(sender, "setupDeadlineTimestamp", expiredDeadline);
                    Get<TaskCompletionSource>(Recovery(sender, 2), "Ready").TrySetCanceled();
                    await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, 19,
                        new { channel = "audio", incarnation = 1 }), limit.Token);
                    await monitored.WaitAsync(limit.Token);
                    Assert.True(Get<CancellationToken>(Recovery(sender, 2), "AttemptCancellation").IsCancellationRequested);
                }
                else if (path == "attachment-io")
                    Set(sender, "setupDeadlineTimestamp", expiredDeadline);
            }
            await monitored.WaitAsync(limit.Token);
            var recovery = Recovery(sender, 2);
            Assert.True(Get<bool>(recovery, "Failed"));
            Assert.False(Get<bool>(recovery, "InitialReady"));
            Assert.Equal(1, Get<int>(recovery, "Incarnation"));
            Assert.Equal(path == "retry" ? 1 : 0, Volatile.Read(ref retries));
            Assert.Equal(expiredDeadline, Get<long>(sender, "setupDeadlineTimestamp"));
            Assert.Null(Get<byte[]?>(sender, "audioConfiguration"));
            Assert.Empty(Get<Queue<Message>>(sender, "audio"));
            Assert.False(Get<bool>(video, "Failed"));
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<CancellationTokenSource>(sender, "videoLifetime").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            Assert.False(listener.Pending());
            reader = InvokeTask(sender, "ReadControlsOwnedAsync");
            await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }), limit.Token);
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
            EnqueueTracked(sender, new(MessageType.VideoFrame, 19, 1, 1, 8_000_000, 1, [1, 2, 3]));
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, videoAttempt.Token);
            Assert.Equal(MessageType.VideoFrame, (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
        }
        finally
        {
            videoAttempt.Cancel();
            Get<TaskCompletionSource>(sender, "laneRetirementAllowed").TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { monitored, reader, writer }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public async Task SelectedAudioSetupExpiryCannotRetireNewerIncarnation()
    {
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, null, null, null]);
        Set(ConfigureVideoRecovery(sender, "Active", 1), "InitialReady", true);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "Active"));
        try
        {
            Assert.True((bool)Invoke(sender, "FailSelectedAudioSetup", 2u, 1,
                new TimeoutException("Retired attempt expired."))!);
            Assert.False(Get<bool>(recovery, "Failed"));
            Assert.Equal("Active", Get<Enum>(recovery, "Phase").ToString());
            Assert.False(Get<CancellationTokenSource>(sender, "audioLifetime").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        }
        finally
        {
            Invoke(sender, "StopMedia");
            await Get<Task>(sender, "videoCleanup").WaitAsync(TimeSpan.FromSeconds(5));
            await Get<Task>(sender, "audioCleanup").WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("protocol")]
    [InlineData("write-timeout")]
    public async Task SelectedCommitAdmissionExpiryWithAudioEofPreservesOnlyExpectedTrackFailure(string failure)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var videoSockets = await SocketPair.CreateAsync(limit.Token);
        using var videoAttempt = new CancellationTokenSource();
        using var badControl = new FailingControlStream(controls.LocalSocket);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }),
                19L, failure == "write-timeout" ? badControl : controls.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "Active", 1);
        Set(video, "InitialReady", true);
        Set(video, "ReadyIncarnation", 1);
        Set(video, "ReadyGeneration", 1u);
        var controlGate = Get<SemaphoreSlim>(sender, "controlGate");
        await controlGate.WaitAsync(limit.Token);
        var held = true;
        var endpoint = new ReceiverEndpoint(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic COMMIT fixture", false);
        var lane = InvokeTask(sender, "RunLaneAsync", endpoint, new string('A', 64), 2u);
        var monitored = InvokeTask(sender, "Monitor", lane, "PROTOCOL");
        Task? writer = null, reader = null;
        try
        {
            using var peer = await listener.AcceptTcpClientAsync(limit.Token);
            await Wire.ReadAsync(peer.GetStream(), limit.Token);
            var recovery = Recovery(sender, 2);
            Set(recovery, "InitialReady", true);
            Set(recovery, "ReadyIncarnation", 1);
            Set(recovery, "ReadyGeneration", 1u);
            Set(recovery, "Cutoff", 7_015_000L);
            Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
            Get<TaskCompletionSource>(recovery, "Ready").TrySetResult();
            Set(sender, "audioReadyNonce", new string('a', 32));
            Set(sender, "audioFormat", new AudioPacketFormat("opus"));
            Set(sender, "initialAudioCutoffPending", false);
            for (var index = 0; index < 4; index++)
            {
                var timing = new CodedAudioTiming(5_000_007, 312, 96_000 + index * 960, 960);
                EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, timing.WirePtsUs, 0,
                    [0xf8, 0xff, 0xfe]) { EncoderEpochFirstAccessUnit = false, CodedTiming = timing });
            }
            Invoke(sender, "ReleaseAudio");
            Assert.Single(Get<Queue<Message>>(sender, "audio"),
                packet => packet.Type == MessageType.AudioRecoveryCommit);
            Get<RecoveryDeadline>(recovery, "Deadline").Begin(0);
            var admissionChecks = 0;
            Set(sender, "recoveryNow", (Func<long>)(() =>
            {
                if (Interlocked.Increment(ref admissionChecks) == 1)
                {
                    if (failure == "protocol") peer.Client.Send(new byte[] { 1 });
                    peer.Client.Shutdown(SocketShutdown.Send);
                }
                return failure == "write-timeout" ? 9_999 : 10_000;
            }));
            await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, 19,
                new { channel = "audio", incarnation = 1 }), limit.Token);
            controlGate.Release();
            held = false;
            await monitored.WaitAsync(limit.Token);
            Assert.Equal(1, Volatile.Read(ref admissionChecks));
            if (failure != "eof")
            {
                Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
                var terminal = Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                    .GetValue(Get<object>(sender, "terminal"));
                var aggregate = Assert.IsType<AggregateException>(terminal);
                if (failure == "protocol")
                    Assert.Contains(aggregate.Flatten().InnerExceptions, error => error is ProtocolException);
                else
                {
                    Assert.Contains(aggregate.Flatten().InnerExceptions,
                        error => error is TimeoutException && error.Message == "Injected control writer timeout.");
                    Assert.True(Get<bool>(sender, "controlBroken"));
                }
                return;
            }
            Assert.True(Get<bool>(recovery, "Failed"));
            Assert.Empty(Get<Queue<Message>>(sender, "audio"));
            Assert.False(Get<bool>(sender, "controlBroken"));
            Assert.False(Get<bool>(video, "Failed"));
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<CancellationTokenSource>(sender, "videoLifetime").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            await Get<Task>(sender, "audioFailureNotification").WaitAsync(limit.Token);
            var failureMessage = await Wire.ReadAsync(controls.Remote, limit.Token);
            Assert.Equal(MessageType.Error, failureMessage.Type);
            Assert.Equal("TIMEOUT", StrictJson.String(failureMessage.Json(), "code", 80));
            Assert.Equal(2, StrictJson.Integer(failureMessage.Json(), "track"));
            Assert.False(StrictJson.Boolean(failureMessage.Json(), "fatal"));
            reader = InvokeTask(sender, "ReadControlsOwnedAsync");
            await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }), limit.Token);
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
            EnqueueTracked(sender, new(MessageType.VideoFrame, 19, 1, 1, 8_000_000, 1, [1, 2, 3]));
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, videoAttempt.Token);
            Assert.Equal(MessageType.VideoFrame, (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
        }
        finally
        {
            if (held) controlGate.Release();
            videoAttempt.Cancel();
            Get<TaskCompletionSource>(sender, "laneRetirementAllowed").TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { monitored, reader, writer }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("opus", "deadline")]
    [InlineData("opus", "protocol")]
    [InlineData("opus", "write-timeout")]
    [InlineData("opus", "write-io")]
    public async Task SelectedFirstAudioAdmissionExpiryAfterTimelyCommitPreservesVideo(string codec, string failure)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var audioSockets = await SocketPair.CreateAsync(limit.Token);
        using var videoSockets = await SocketPair.CreateAsync(limit.Token);
        using var audioAttempt = new CancellationTokenSource();
        using var videoAttempt = new CancellationTokenSource();
        using var heldCommit = new DelayedPayloadStream(controls.LocalSocket, failWrite: false);
        using var badAudio = new FailingAudioStream(audioSockets.LocalSocket, failure == "write-timeout");
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: codec, SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, heldCommit, null, null]);
        var video = ConfigureVideoRecovery(sender, "Active", 1);
        Set(video, "InitialReady", true);
        Set(video, "ReadyIncarnation", 1);
        Set(video, "ReadyGeneration", 1u);
        var incarnation = (int)Invoke(sender, "PrepareLaneAttempt", 2u)!;
        var recovery = Recovery(sender, 2);
        Set(recovery, "InitialReady", true);
        Set(recovery, "ReadyIncarnation", incarnation);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Cutoff", 7_015_000L);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
        Get<TaskCompletionSource>(recovery, "Ready").TrySetResult();
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat(codec));
        Set(sender, "initialAudioCutoffPending", false);
        for (var index = 0; index < 4; index++)
        {
            var timing = new CodedAudioTiming(5_000_007, 312, 96_000 + index * 960, 960);
            EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, 1, timing.WirePtsUs, 0,
                [0xf8, 0xff, 0xfe])
                { EncoderEpochFirstAccessUnit = false, CodedTiming = timing });
        }
        Invoke(sender, "ReleaseAudio");
        Get<RecoveryDeadline>(recovery, "Deadline").Begin(0);
        long now = 9_999;
        var admissionChecks = 0;
        Set(sender, "recoveryNow", (Func<long>)(() =>
        {
            Interlocked.Increment(ref admissionChecks);
            return Volatile.Read(ref now);
        }));
        var attached = InvokeTask(sender, "RunAttachedLaneAsync", 2u, incarnation,
            audioSockets.LocalClient, failure.StartsWith("write-", StringComparison.Ordinal) ? badAudio : audioSockets.Local,
            audioAttempt);
        Task? monitored = failure == "write-io" ? null : InvokeTask(sender, "Monitor", attached, "PROTOCOL");
        Task? writer = null, reader = null;
        try
        {
            var commit = await Wire.ReadAsync(controls.Remote, limit.Token);
            Assert.Equal(MessageType.AudioRecoveryCommit, commit.Type);
            Assert.Equal(incarnation, StrictJson.Integer(commit.Json(), "incarnation"));
            await heldCommit.PayloadWritten.Task.WaitAsync(limit.Token);
            Assert.Equal(9_999L, Volatile.Read(ref now));
            Assert.False(Get<bool>(sender, "audioMediaWritten"));
            if (!failure.StartsWith("write-", StringComparison.Ordinal)) Volatile.Write(ref now, 10_000);
            if (failure == "protocol")
            {
                var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var observed = audioAttempt.Token.Register(() => retired.TrySetResult());
                await audioSockets.Remote.WriteAsync(new byte[] { 1 }, limit.Token);
                await retired.Task.WaitAsync(limit.Token);
            }
            heldCommit.Release.TrySetResult();
            if (failure == "write-io")
            {
                var io = await Assert.ThrowsAsync<IOException>(() => attached.WaitAsync(limit.Token));
                Assert.Equal("Injected audio writer failure.", io.Message);
                Assert.False(Get<bool>(recovery, "Failed"));
                Assert.True(Get<bool>(sender, "audioWriteFailed"));
                Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                return;
            }
            await monitored!.WaitAsync(limit.Token);
            Assert.Equal(failure == "protocol" ? 1 : 2, Volatile.Read(ref admissionChecks));
            if (failure != "deadline")
            {
                Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
                var terminal = Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                    .GetValue(Get<object>(sender, "terminal"));
                var aggregate = Assert.IsType<AggregateException>(terminal);
                if (failure == "protocol")
                    Assert.Contains(aggregate.Flatten().InnerExceptions, error => error is ProtocolException);
                else
                {
                    Assert.Contains(aggregate.Flatten().InnerExceptions,
                        error => error is TimeoutException && error.Message == "Injected audio writer timeout.");
                    Assert.False(Get<bool>(recovery, "Failed"));
                    Assert.True(Get<bool>(sender, "audioWriteFailed"));
                }
                return;
            }
            Assert.True(Get<bool>(recovery, "Failed"));
            Assert.Empty(Get<Queue<Message>>(sender, "audio"));
            Assert.False(Get<bool>(sender, "audioMediaWritten"));
            Assert.False(Get<bool>(sender, "audioWriteFailed"));
            Assert.Equal(1L, Get<long>(Get<object>(sender, "audioTiming"), "Written"));
            Assert.False(Get<bool>(sender, "controlBroken"));
            Assert.False(Get<bool>(video, "Failed"));
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<CancellationTokenSource>(sender, "videoLifetime").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(audioSockets.Remote, limit.Token).AsTask());
            await Get<Task>(sender, "audioFailureNotification").WaitAsync(limit.Token);
            var notification = await Wire.ReadAsync(controls.Remote, limit.Token);
            Assert.Equal(MessageType.Error, notification.Type);
            Assert.Equal("TIMEOUT", StrictJson.String(notification.Json(), "code", 80));
            Assert.Equal(2, StrictJson.Integer(notification.Json(), "track"));
            Assert.False(StrictJson.Boolean(notification.Json(), "fatal"));
            reader = InvokeTask(sender, "ReadControlsOwnedAsync");
            await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }), limit.Token);
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
            EnqueueTracked(sender, new(MessageType.VideoFrame, 19, 1, 1, 8_000_000, 1, [1, 2, 3]));
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, videoAttempt.Token);
            Assert.Equal(MessageType.VideoFrame, (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
        }
        finally
        {
            heldCommit.Release.TrySetResult();
            videoAttempt.Cancel();
            Get<TaskCompletionSource>(sender, "laneRetirementAllowed").TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { monitored, reader, writer }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            if (monitored is null)
                try { await attached.WaitAsync(limit.Token); }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("opus", "expired")]
    [InlineData("opus", "timely")]
    [InlineData("opus", "stale-incarnation")]
    [InlineData("opus", "stale-generation")]
    [InlineData("opus", "write-failure")]
    [InlineData("opus", "protocol")]
    public async Task SelectedDeferredReadyAfterHeldConfigurationUsesCurrentAudioDeadline(string codec, string outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        using var videoSockets = await SocketPair.CreateAsync(limit.Token);
        using var attempt = new CancellationTokenSource();
        using var videoAttempt = new CancellationTokenSource();
        using var delayed = new DelayedPayloadStream(sockets.LocalSocket, outcome == "write-failure");
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: codec, SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, controls.Local, null, null]);
        var video = ConfigureVideoRecovery(sender, "Active", 1);
        Set(video, "InitialReady", true);
        Set(video, "ReadyIncarnation", 1);
        Set(video, "ReadyGeneration", 1u);
        Set(sender, "audioConfiguration", JsonData.Bytes(SelectedCodedConfiguration(codec)));
        Set(sender, "audioFormat", new AudioPacketFormat(codec));
        var recovery = Recovery(sender, 2);
        Set(recovery, "InitialReady", true);
        if (outcome == "stale-generation") Set(recovery, "Generation", 2u);
        Assert.True(Get<TrackLaneIncarnations>(sender, "incarnations").TryAccept(MediaLaneTrack.Audio, 1));
        Assert.Equal(2, (int)Invoke(sender, "PrepareLaneAttempt", 2u)!);
        Set(recovery, "Cutoff", 7_015_000L);
        StageSelectedBootstrap(sender);
        Get<RecoveryDeadline>(recovery, "Deadline").Begin(0);
        long now = 9_999;
        Set(sender, "recoveryNow", (Func<long>)(() => Volatile.Read(ref now)));
        var attached = InvokeTask(sender, "RunAttachedLaneAsync", 2u, 2, sockets.LocalClient, delayed, attempt);
        Task? monitored = outcome == "write-failure" ? null : InvokeTask(sender, "Monitor", attached, "PROTOCOL");
        var reader = InvokeTask(sender, "ReadControlsOwnedAsync");
        Task? writer = null;
        try
        {
            var configuration = await Wire.ReadAsync(sockets.Remote, limit.Token);
            Assert.Equal(MessageType.StreamConfig, configuration.Type);
            Assert.Equal(2, StrictJson.Integer(configuration.Json(), "incarnation"));
            await delayed.PayloadWritten.Task.WaitAsync(limit.Token);
            var stale = outcome.StartsWith("stale-", StringComparison.Ordinal);
            if (stale) Volatile.Write(ref now, 10_000);
            var ready = new Message(MessageType.StreamReady, 19, 2,
                outcome == "stale-generation" ? 1u : configuration.Generation, -1, 0,
                JsonData.Bytes(JsonData.Object(("ok", true),
                    ("incarnation", outcome == "stale-incarnation" ? 1 : 2), ("readyNonce", new string('a', 32)))));
            await Wire.WriteAsync(controls.Remote, ready, limit.Token);
            await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 41 }), limit.Token);
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
            Assert.Equal(!stale, Get<Message?>(recovery, "PendingReady") is not null);
            Assert.Equal(0, Get<int>(recovery, "ReadyIncarnation"));
            if (outcome is "expired" or "protocol") Volatile.Write(ref now, 10_000);
            if (outcome == "protocol")
            {
                var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var observed = attempt.Token.Register(() => retired.TrySetResult());
                await sockets.Remote.WriteAsync(new byte[] { 1 }, limit.Token);
                await retired.Task.WaitAsync(limit.Token);
            }
            delayed.Release.TrySetResult();
            if (outcome == "write-failure")
            {
                var error = await Assert.ThrowsAsync<IOException>(() => attached.WaitAsync(limit.Token));
                Assert.Equal("injected config write failure", error.Message);
                Assert.False(Get<bool>(recovery, "Failed"));
                Assert.Equal(0, Get<int>(recovery, "AnnouncedIncarnation"));
            }
            else if (outcome == "protocol")
            {
                await monitored!.WaitAsync(limit.Token);
                var terminal = Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                    .GetValue(Get<object>(sender, "terminal"));
                Assert.Contains(Assert.IsType<AggregateException>(terminal).Flatten().InnerExceptions,
                    error => error is ProtocolException);
                Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                return;
            }
            else if (outcome == "expired")
            {
                await monitored!.WaitAsync(limit.Token);
                Assert.True(Get<bool>(recovery, "Failed"));
                Assert.Equal(0, Get<int>(recovery, "ReadyIncarnation"));
                Assert.Equal(2, Get<int>(recovery, "AnnouncedIncarnation"));
                Assert.Empty(Get<Queue<Message>>(sender, "audio"));
                await Get<Task>(sender, "audioFailureNotification").WaitAsync(limit.Token);
                var failure = await Wire.ReadAsync(controls.Remote, limit.Token);
                Assert.Equal(MessageType.Error, failure.Type);
                Assert.Equal("TIMEOUT", StrictJson.String(failure.Json(), "code", 80));
                Assert.Equal(2, StrictJson.Integer(failure.Json(), "track"));
                Assert.Equal(2, StrictJson.Integer(failure.Json(), "incarnation"));
                Assert.False(StrictJson.Boolean(failure.Json(), "fatal"));
                await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(sockets.Remote, limit.Token).AsTask());
            }
            else if (outcome == "timely")
            {
                var commit = await Wire.ReadAsync(controls.Remote, limit.Token);
                Assert.Equal(MessageType.AudioRecoveryCommit, commit.Type);
                Assert.Equal(2, StrictJson.Integer(commit.Json(), "incarnation"));
                Assert.Equal(MessageType.AudioPacket, (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
                Assert.Equal(2, Get<int>(recovery, "ReadyIncarnation"));
                Assert.False(Get<bool>(recovery, "Failed"));
            }
            else
            {
                Assert.False(Get<bool>(recovery, "Failed"));
                Assert.False(Get<TaskCompletionSource>(recovery, "Ready").Task.IsCompleted);
                Assert.DoesNotContain(Get<Queue<Message>>(sender, "audio"),
                    packet => packet.Type == MessageType.AudioRecoveryCommit);
            }
            Assert.False(Get<bool>(video, "Failed"));
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 42 }), limit.Token);
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
            EnqueueTracked(sender, new(MessageType.VideoFrame, 19, 1, 1, 8_000_000, 1, [1, 2, 3]));
            writer = InvokeTask(sender, "WriteLaneAttemptAsync", 1u, 1, videoSockets.Local, videoAttempt.Token);
            Assert.Equal(MessageType.VideoFrame, (await Wire.ReadAsync(videoSockets.Remote, limit.Token)).Type);
        }
        finally
        {
            delayed.Release.TrySetResult();
            videoAttempt.Cancel();
            Get<TaskCompletionSource>(sender, "laneRetirementAllowed").TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { monitored, reader, writer }.OfType<Task>())
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            if (monitored is null)
                try { await attached.WaitAsync(limit.Token); }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("unowned-cancel")]
    [InlineData("unowned-cancel-after-stop")]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("protocol")]
    public async Task SelectedHeartbeatAdmissionRecognizesOnlyTheNormalStopWinner(string outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, controls.Local, null, null]);
        ConfigureVideoRecovery(sender, "Active", 1);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "ReadyIncarnation", 2);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Cutoff", 7_015_000L);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat("opus"));
        StageSelectedBootstrap(sender);
        Get<RecoveryDeadline>(recovery, "Deadline").Begin(0);
        var reads = 0;
        Set(sender, "recoveryNow", (Func<long>)(() =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                if (outcome != "unowned-cancel") Set(sender, "stopping", true);
                if (outcome.StartsWith("unowned-cancel", StringComparison.Ordinal))
                    throw new OperationCanceledException("Unowned cancellation.");
                if (outcome == "timeout") throw new TimeoutException("Real admission timeout.");
                if (outcome == "io") throw new IOException("Real source failure.");
                if (outcome == "protocol") throw new ProtocolException("Real protocol failure.");
            }
            return 9_999;
        }));
        var heartbeat = InvokeTask(sender, "HeartbeatAsync");
        var monitored = InvokeTask(sender, "Monitor", heartbeat, "TIMEOUT");
        try
        {
            await monitored.WaitAsync(limit.Token);
            Assert.DoesNotContain(Get<Queue<Message>>(sender, "audio"), packet => packet.Type == MessageType.AudioRecoveryCommit);
            var terminal = Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                .GetValue(Get<object>(sender, "terminal"));
            if (outcome is "stop" or "timeout")
            {
                Assert.Null(terminal);
                Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                Assert.False(Get<CancellationTokenSource>(sender, "transport").IsCancellationRequested);
                Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
                Assert.Equal(outcome == "timeout", Get<bool>(recovery, "Failed"));
                if (outcome == "stop") Assert.True(heartbeat.IsCanceled);
                else
                {
                    await Get<Task>(sender, "audioFailureNotification").WaitAsync(limit.Token);
                    var error = await Wire.ReadAsync(controls.Remote, limit.Token);
                    Assert.Equal(MessageType.Error, error.Type);
                    Assert.Equal("TIMEOUT", StrictJson.String(error.Json(), "code", 80));
                }
            }
            else
            {
                Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
                if (outcome.StartsWith("unowned-cancel", StringComparison.Ordinal))
                    Assert.IsAssignableFrom<OperationCanceledException>(terminal);
                else if (outcome == "protocol") Assert.IsType<ProtocolException>(terminal);
                else Assert.IsType<IOException>(terminal);
            }
        }
        finally
        {
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            await monitored.WaitAsync(limit.Token);
            if (Get<Task?>(sender, "audioFailureNotification") is { } notification)
                await notification.WaitAsync(limit.Token);
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("audio")]
    [InlineData("commit")]
    [InlineData("prepare")]
    public async Task SelectedPrewriteAdmissionGuardsHonorOnlyTheirNormalStopCancellation(string guard)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, controls.Local, null, null]);
        var recovery = Recovery(sender, 2);
        Set(recovery, "Incarnation", 2);
        Set(recovery, "ReadyIncarnation", 2);
        Set(recovery, "ReadyGeneration", 1u);
        Set(sender, "stopping", true);
        Task work;
        if (guard == "prepare")
        {
            var failure = Assert.Throws<TargetInvocationException>(() => Invoke(sender, "PrepareLaneAttempt", 2u));
            work = Task.FromException(Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException));
        }
        else if (guard == "commit")
        {
            var commit = new Message(MessageType.AudioRecoveryCommit, 19, 2, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("incarnation", 2), ("readyNonce", new string('a', 32)),
                    ("recoveryPtsUs", "7000000"), ("bootstrap", "midstream"))));
            work = InvokeTask(sender, "WriteAudioCommitAsync", commit, 2, CancellationToken.None);
        }
        else
        {
            var packet = guard == "configuration"
                ? new Message(MessageType.StreamConfig, 19, 2, 1, -1, 0, JsonData.Bytes(SelectedCodedConfiguration("opus")))
                : new Message(MessageType.AudioPacket, 19, 2, 1, 7_000_000, 0, [0xf8, 0xff, 0xfe]);
            Assert.Null(Invoke(sender, "StartAudioLaneWrite", sockets.Local, packet, 2, CancellationToken.None));
            work = Task.CompletedTask;
        }
        try
        {
            await InvokeTask(sender, "Monitor", work, "AUDIO_FAILED").WaitAsync(limit.Token);
            Assert.Null(Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                .GetValue(Get<object>(sender, "terminal")));
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<CancellationTokenSource>(sender, "transport").IsCancellationRequested);
            Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            Assert.False(Get<bool>(recovery, "Failed"));
            Assert.False(Get<bool>(sender, "controlBroken"));
            Assert.False(Get<bool>(recovery, "WritingStarted"));
            Assert.Equal(2, Get<int>(recovery, "Incarnation"));
            Assert.False(controls.Remote.DataAvailable);
            Assert.False(sockets.Remote.DataAvailable);
        }
        finally
        {
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("peer-eof")]
    [InlineData("protocol")]
    [InlineData("io")]
    [InlineData("timeout")]
    [InlineData("unowned-cancel")]
    public async Task SelectedQueuedCommitStopKeepsAudioOpenUntilRetirementWithoutMaskingSiblingFailure(string outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        using var attempt = new CancellationTokenSource();
        using var faultable = new FaultableReverseStream(sockets.LocalSocket);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, controls.Local, null, null]);
        Set(ConfigureVideoRecovery(sender, "Active", 1), "InitialReady", true);
        var incarnation = (int)Invoke(sender, "PrepareLaneAttempt", 2u)!;
        var recovery = Recovery(sender, 2);
        Set(recovery, "InitialReady", true);
        Set(recovery, "ReadyIncarnation", incarnation);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Cutoff", 7_015_000L);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
        Get<TaskCompletionSource>(recovery, "Ready").TrySetResult();
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat("opus"));
        Set(sender, "initialAudioCutoffPending", false);
        StageSelectedBootstrap(sender);
        Invoke(sender, "ReleaseAudio");
        Assert.Single(Get<Queue<Message>>(sender, "audio"),
            packet => packet.Type == MessageType.AudioRecoveryCommit);
        var controlGate = Get<SemaphoreSlim>(sender, "controlGate");
        await controlGate.WaitAsync(limit.Token);
        var held = true;
        var retirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observed = attempt.Token.Register(() => retirement.TrySetResult());
        var injected = outcome is "io" or "timeout" or "unowned-cancel";
        var attached = InvokeTask(sender, "RunAttachedLaneAsync", 2u, incarnation,
            sockets.LocalClient, injected ? faultable : sockets.Local, attempt);
        var monitored = InvokeTask(sender, "Monitor", attached, "PROTOCOL");
        var reader = InvokeTask(sender, "ReadControlsOwnedAsync");
        var audioRead = sockets.Remote.ReadAsync(new byte[1], limit.Token).AsTask();
        var permission = Get<TaskCompletionSource>(sender, "laneRetirementAllowed");
        try
        {
            Assert.False(attached.IsCompleted);
            Set(sender, "stopping", true);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            controlGate.Release();
            held = false;
            await retirement.Task.WaitAsync(limit.Token);
            Assert.False(permission.Task.IsCompleted);
            if (outcome == "protocol")
                await sockets.Remote.WriteAsync(new byte[] { 1 }, limit.Token);
            else if (injected)
                faultable.Input.TrySetException(outcome switch
                {
                    "io" => new IOException("Independent watcher I/O failure."),
                    "timeout" => new TimeoutException("Independent watcher timeout."),
                    _ => new OperationCanceledException("Unowned watcher cancellation.")
                });
            else
            {
                if (outcome == "peer-eof") sockets.RemoteClient.Client.Shutdown(SocketShutdown.Send);
                await Wire.WriteAsync(controls.Remote, Message.Control(MessageType.Ping, 19, new { nonce = 41 }), limit.Token);
                Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
                Assert.False(audioRead.IsCompleted);
                Assert.False(monitored.IsCompleted);
                Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
                Invoke(sender, "StopMedia");
                await InvokeTask(sender, "SendControlAsync",
                    Message.Control(MessageType.Stop, 19, new { reason = "user" }), limit.Token);
                Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
                await Wire.WriteAsync(controls.Remote,
                    Message.Control(MessageType.SessionEnd, 19, new { reason = "user" }), limit.Token);
                await reader.WaitAsync(limit.Token);
                Assert.True(Get<TaskCompletionSource>(sender, "ended").Task.IsCompletedSuccessfully);
                Assert.False(audioRead.IsCompleted);
                Assert.False(monitored.IsCompleted);
                permission.TrySetResult();
                await monitored.WaitAsync(limit.Token);
                Assert.Equal(0, await audioRead.WaitAsync(limit.Token));
                Assert.Null(Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                    .GetValue(Get<object>(sender, "terminal")));
                Assert.False(Get<bool>(sender, "controlBroken"));
                return;
            }
            await monitored.WaitAsync(limit.Token);
            Assert.False(permission.Task.IsCompleted);
            Assert.Equal(0, await audioRead.WaitAsync(limit.Token));
            Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            var terminal = Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                .GetValue(Get<object>(sender, "terminal"));
            var failures = Assert.IsType<AggregateException>(terminal).Flatten().InnerExceptions;
            Assert.Contains(failures, error => outcome switch
            {
                "protocol" => error is ProtocolException,
                "io" => error is IOException && error.Message == "Independent watcher I/O failure.",
                "timeout" => error is TimeoutException && error.Message == "Independent watcher timeout.",
                _ => error is OperationCanceledException && error.Message == "Unowned watcher cancellation."
            });
            Assert.False(Get<bool>(sender, "controlBroken"));
        }
        finally
        {
            if (held) controlGate.Release();
            permission.TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            foreach (var task in new[] { monitored, reader })
                try { await task.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            try { await audioRead.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    [Fact]
    public async Task SelectedRealCommitWriteFailureDuringStopDoesNotWaitForRetirementPermission()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var controls = await SocketPair.CreateAsync(limit.Token);
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        using var attempt = new CancellationTokenSource();
        using var delayed = new DelayedPayloadStream(controls.LocalSocket, failWrite: true);
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "opus", SyncVideoToAudio: true),
                new Source(), new AudioSource(), (Action<string>)(_ => { }), 19L, delayed, null, null]);
        Set(ConfigureVideoRecovery(sender, "Active", 1), "InitialReady", true);
        var incarnation = (int)Invoke(sender, "PrepareLaneAttempt", 2u)!;
        var recovery = Recovery(sender, 2);
        Set(recovery, "InitialReady", true);
        Set(recovery, "ReadyIncarnation", incarnation);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Cutoff", 7_015_000L);
        Set(recovery, "Phase", Enum.Parse(Get<Enum>(recovery, "Phase").GetType(), "WaitSource"));
        Get<TaskCompletionSource>(recovery, "Ready").TrySetResult();
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat("opus"));
        Set(sender, "initialAudioCutoffPending", false);
        StageSelectedBootstrap(sender);
        Invoke(sender, "ReleaseAudio");
        var attached = InvokeTask(sender, "RunAttachedLaneAsync", 2u, incarnation,
            sockets.LocalClient, sockets.Local, attempt);
        var monitored = InvokeTask(sender, "Monitor", attached, "PROTOCOL");
        var audioRead = sockets.Remote.ReadAsync(new byte[1], limit.Token).AsTask();
        var permission = Get<TaskCompletionSource>(sender, "laneRetirementAllowed");
        try
        {
            Assert.Equal(MessageType.AudioRecoveryCommit, (await Wire.ReadAsync(controls.Remote, limit.Token)).Type);
            await delayed.PayloadWritten.Task.WaitAsync(limit.Token);
            Set(sender, "stopping", true);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(permission.Task.IsCompleted);
            delayed.Release.TrySetResult();
            await monitored.WaitAsync(limit.Token);
            Assert.False(permission.Task.IsCompleted);
            Assert.Equal(0, await audioRead.WaitAsync(limit.Token));
            Assert.True(Get<bool>(sender, "controlBroken"));
            Assert.True(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
            var terminal = Get<object>(sender, "terminal").GetType().GetProperty("Error")!
                .GetValue(Get<object>(sender, "terminal"));
            Assert.Equal("injected config write failure", Assert.IsType<IOException>(terminal).Message);
        }
        finally
        {
            delayed.Release.TrySetResult();
            permission.TrySetResult();
            Invoke(sender, "StopMedia");
            Get<CancellationTokenSource>(sender, "transport").Cancel();
            await monitored.WaitAsync(limit.Token);
            try { await audioRead.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
    }

    private sealed class FaultableReverseStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public readonly TaskCompletionSource<int> Input = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            new(Input.Task.WaitAsync(token));
    }

    private static void StageSelectedBootstrap(object sender)
    {
        for (var index = 0; index < 4; index++)
        {
            var timing = new CodedAudioTiming(5_000_007, 312, 96_000 + index * 960, 960);
            EnqueueTracked(sender, new(MessageType.AudioPacket, 19, 2, Get<uint>(Recovery(sender, 2), "Generation"),
                timing.WirePtsUs, 0, [0xf8, 0xff, 0xfe])
                { EncoderEpochFirstAccessUnit = false, CodedTiming = timing });
        }
    }

    private static JsonObject SelectedCodedConfiguration(string codec)
    {
        var configuration = JsonData.Object(("codec", codec), ("sampleRate", 48000), ("channels", 2),
            ("estimatedSourcePcmOriginUs", "5000007"));
        configuration["codecDelayNs"] = 6_500_000;
        configuration["seekPrerollNs"] = 80_000_000;
        configuration["csd"] = JsonData.Value(new[] { "T3B1c0hlYWQBAjgBgLsAAAAAAA==" });
        return configuration;
    }

    private sealed class FailingAudioStream(Socket socket, bool timeout) : NetworkStream(socket, ownsSocket: false)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            ValueTask.FromException(timeout ? new TimeoutException("Injected audio writer timeout.") :
                new IOException("Injected audio writer failure."));
    }

    private sealed class FailingControlStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            ValueTask.FromException(new TimeoutException("Injected control writer timeout."));
    }

    private static object? Invoke(object sender, string method, params object?[] arguments) =>
        Sender.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, arguments);

    private static Task InvokeTask(object sender, string method, params object?[] arguments) =>
        (Task)Invoke(sender, method, arguments)!;

    private sealed class SocketPair(TcpClient local, TcpClient remote) : IDisposable
    {
        public TcpClient LocalClient => local;
        public TcpClient RemoteClient => remote;
        public NetworkStream Local => local.GetStream();
        public Socket LocalSocket => local.Client;
        public NetworkStream Remote => remote.GetStream();
        public static async Task<SocketPair> CreateAsync(CancellationToken token)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var local = new TcpClient();
            await local.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
            return new(local, await listener.AcceptTcpClientAsync(token));
        }
        public void Dispose() { local.Dispose(); remote.Dispose(); }
    }

    private sealed class DelayedPayloadStream(Socket socket, bool failWrite) : NetworkStream(socket, ownsSocket: false)
    {
        public readonly TaskCompletionSource PayloadWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await base.WriteAsync(buffer, token);
            if (Interlocked.Increment(ref writes) != 2) return;
            PayloadWritten.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (failWrite) throw new IOException("injected config write failure");
        }
    }

    private sealed class PacketVideoSource : IRecoverableVideoSource
    {
        public readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string EncoderName => "Test";
        public int Width => 320;
        public int Height => 192;
        public bool SupportsStreamRecovery => true;
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
            var frame = fixture.RootElement.GetProperty("generations")[0].GetProperty("frames")[0];
            yield return new(Convert.FromBase64String(frame.GetProperty("data").GetString()!), 1,
                Convert.FromBase64String(frame.GetProperty("configuration").GetString()!));
            Admitted.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(token);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PacketAudioSource(params AudioPacket[] packets) : IAudioSource
    {
        public readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("sampleFormat", "s16le"), ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            foreach (var packet in packets.Length == 0 ? [new AudioPacket(new byte[1920], 1)] : packets)
                yield return packet;
            Admitted.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(token);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingAudioSource : IAudioSource
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Restored = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Begins, Disposals;
        public bool Muted;
        public bool FailSetup;
        public JsonNode Configuration => JsonData.Object(("codec", "raw"));
        public void BeginTransmission()
        {
            Begins++;
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            Muted = true;
            if (FailSetup) throw new IOException("native setup failed after acquiring mute");
        }
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync()
        {
            Disposals++;
            Muted = false;
            Restored.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static object CreateSender(IRecoverableVideoSource? source, IAudioSource? audio,
        Action<string>? status = null)
    {
        var constructor = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        return constructor.Invoke([new CaptureSettings(AudioCodec: "raw"), source, audio, status ?? (_ => { }),
            19L, null, null, null]);
    }

    private static object ConfigureVideoRecovery(object sender, string phase, int incarnation)
    {
        var recovery = Sender.GetField("videoRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        Set(recovery, "Generation", 1u);
        Set(recovery, "Incarnation", incarnation);
        Set(recovery, "Phase", Enum.Parse(recovery.GetType().GetField("Phase")!.FieldType, phase));
        return recovery;
    }

    private static void InvokeProof(object sender, string state, int incarnation) =>
        Sender.GetMethod("HandleProof", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, [state, Proof(state, incarnation)]);

    private static System.Text.Json.JsonElement Proof(string state, int incarnation)
    {
        var payload = JsonData.Object(("track", 1), ("generation", 1), ("incarnation", incarnation));
        if (state != "stream-recovery-request") payload["keyPtsUs"] = StreamRecovery.Timestamp(123);
        return StrictJson.Parse(JsonData.Bytes(payload));
    }

    private static void Set(object target, string field, object value) =>
        target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);

    private static T Get<T>(object target, string field) =>
        (T)target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target)!;

    private sealed class Source : IRecoverableVideoSource
    {
        public readonly TaskCompletionSource KeyRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string EncoderName => "Test";
        public int Width => 640;
        public int Height => 360;
        public bool SupportsStreamRecovery => true;
        public ValueTask RequestKeyFrameAsync(CancellationToken token)
        {
            KeyRequested.TrySetResult();
            return ValueTask.CompletedTask;
        }
        public IAsyncEnumerable<EncodedVideo> ReadFramesAsync(CancellationToken token) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AudioSource : IAudioSource
    {
        public JsonNode Configuration => JsonData.Object(("codec", "raw"));
        public void BeginTransmission() { }
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
