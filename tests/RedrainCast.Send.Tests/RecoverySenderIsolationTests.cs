using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class RecoverySenderIsolationTests
{
    private static readonly Type Sender = typeof(SenderSession).Assembly.GetType(
        "RedrainCast.Send.Core.RecoverySender", true)!;

    [Fact]
    public async Task BlockedActualKeyRequestDoesNotBlockPingsOrAudioDeadlineAndIsJoined()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var sockets = await SocketPair.CreateAsync(limit.Token);
        var source = new ControlledVideo { BlockSynchronously = true };
        var audioFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = Create(source, sockets.Local, text =>
        {
            if (text.StartsWith("Recovery track 2 permanently failed:", StringComparison.Ordinal))
                audioFailed.TrySetResult();
        });
        Phase(sender, 1, "WaitSource");
        var heartbeat = CallTask(sender, "HeartbeatAsync");
        try
        {
            await source.KeyEntered.Task.WaitAsync(limit.Token);
            Assert.Equal(MessageType.Ping,
                (await Wire.ReadAsync(sockets.Remote, limit.Token)).Type);
            Assert.Equal(1, source.Requests);
            Assert.False(heartbeat.IsCompleted);
            Get<RecoveryDeadline>(Track(sender, 2), "Deadline").Begin(Environment.TickCount64 - 10_000);
            await audioFailed.Task.WaitAsync(limit.Token);
            Assert.True(Get<bool>(Track(sender, 2), "Failed"));
            Assert.False(heartbeat.IsCompleted);
            Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Call(sender, "StopMedia");
            Assert.True(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
            Assert.False(Get<Task>(sender, "videoCleanup").IsCompleted);
            Assert.Equal(0, source.Disposals);
        }
        finally
        {
            source.KeyRelease.TrySetResult();
            Call(sender, "StopMedia");
            try { await heartbeat.WaitAsync(limit.Token); } catch (OperationCanceledException) { }
            await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
        Assert.Equal(1, source.Disposals);
        Assert.Equal(0, source.ActiveRequests);
    }

    [Fact]
    public async Task KeyCommandFailureFailsOnlyAffectedLane()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new ControlledVideo { FailKey = true };
        var sender = Create(source, null);
        Phase(sender, 1, "WaitSource");
        Call(sender, "RequestVideoKeyFrame");
        await source.KeyEntered.Task.WaitAsync(limit.Token);
        source.KeyRelease.TrySetResult();
        await Get<Task>(sender, "videoKeyRequest").WaitAsync(limit.Token);
        await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        Assert.True(Get<bool>(Track(sender, 1), "Failed"));
        Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
        Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        Assert.False(Get<bool>(Track(sender, 2), "Failed"));
        Call(sender, "StopMedia");
        await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
    }

    [Fact]
    public async Task FailedIdleVideoCancelsAndJoinsIteratorWithoutRetiringHealthyAudio()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new ControlledVideo();
        var sender = Create(source, null);
        var audio = Get<Audio>(sender, "audioSource");
        var capture = (Task)Call(sender, "MonitorTrack", CallTask(sender, "CaptureAudioAsync"), 2u, "AUDIO_FAILED")!;
        Set(sender, "audioCapture", capture);
        await audio.CaptureEntered.Task.WaitAsync(limit.Token);
        Call(sender, "StartVideoCapture");
        await source.CaptureEntered.Task.WaitAsync(limit.Token);
        Call(sender, "FailLane", 1u, new IOException("video permanently failed"), null);
        await source.IteratorRetired.Task.WaitAsync(limit.Token);
        await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        Assert.True(Get<Task>(sender, "videoCapture").IsCompletedSuccessfully);
        Assert.False(Get<CancellationTokenSource>(sender, "media").IsCancellationRequested);
        Assert.False(Get<CancellationTokenSource>(sender, "audioLifetime").IsCancellationRequested);
        Assert.Null(Get<Task?>(sender, "audioCleanup"));
        Assert.False(Get<TaskCompletionSource>(sender, "finished").Task.IsCompleted);
        Assert.Equal(1, source.Disposals);
        await audio.Offer(new(new byte[1920], 1)).WaitAsync(limit.Token);
        Assert.Contains(Get<Queue<Message>>(sender, "audio"), packet => packet.Type == MessageType.AudioPacket);
        Assert.False(capture.IsCompleted);
        Call(sender, "FailLane", 1u, new IOException("duplicate failure"), null);
        Call(sender, "StartVideoCapture");
        Call(sender, "StopMedia");
        await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task CompletedRequestsStillRespectActualRequestCadence()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new ControlledVideo();
        source.KeyRelease.SetResult();
        var sender = Create(source, null);
        Phase(sender, 1, "WaitSource");
        Call(sender, "RequestVideoKeyFrame");
        await Get<Task>(sender, "videoKeyRequest").WaitAsync(limit.Token);
        for (var i = 0; i < 10; i++) Call(sender, "RequestVideoKeyFrame");
        Assert.Equal(1, source.Requests);
        Set(sender, "lastSync", Environment.TickCount64 - 500);
        Call(sender, "RequestVideoKeyFrame");
        await Get<Task>(sender, "videoKeyRequest").WaitAsync(limit.Token);
        Assert.Equal(2, source.Requests);
        Call(sender, "StopMedia");
        await Get<Task>(sender, "videoCleanup").WaitAsync(limit.Token);
        await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void ConstantTimeCapacityPreservesConfigurationHeldMediaInflightAndSpanBoundaries(uint track)
    {
        var sender = Create(new ControlledVideo(), null);
        var state = Track(sender, track);
        var queue = Get<Queue<Message>>(sender, track == 1 ? "video" : "audio");
        var wake = Get<SemaphoreSlim>(sender, track == 1 ? "videoWake" : "audioWake");
        var type = track == 1 ? MessageType.VideoFrame : MessageType.AudioPacket;
        Message Packet(long pts, int size) => new(type, 19, track, 1, pts, 0, new byte[size]);
        void Enqueue(Message packet) => Call(sender, "Enqueue", queue, wake, packet);
        bool Full(Message packet, int bytes) => (bool)Call(sender, "Full", queue, packet, bytes)!;
        Enqueue(new(MessageType.StreamConfig, 19, track, 1, -1, 0, new byte[13]));
        Enqueue(Packet(100, 20));
        Set(state, "Writing", new Message(MessageType.StreamConfig, 19, track, 1, -1, 0, new byte[7]));
        Assert.False(Full(Packet(500_100, 4), 31));
        Assert.True(Full(Packet(500_100, 5), 31));
        Assert.True(Full(Packet(500_101, 4), 31));
        Enqueue(Packet(500_100, 0));
        Assert.True(Full(Packet(99, 0), 31));
        Call(sender, "Dequeue", queue);
        Call(sender, "Dequeue", queue);
        Assert.False(Full(Packet(1_000_100, 24), 31));
        Assert.True(Full(Packet(1_000_101, 24), 31));
        Call(sender, "RebuildQueue", queue, new[] { Packet(1_000_000, 3) });
        Assert.False(Full(Packet(1_500_000, 21), 31));
        Assert.True(Full(Packet(1_500_000, 22), 31));
        Call(sender, "ClearQueue", queue);
        Set(state, "Writing", null);
        Enqueue(new(MessageType.StreamConfig, 19, track, 1, -1, 0, new byte[13]));
        for (var i = 0; i < 1022; i++) Enqueue(Packet(100, 0));
        Assert.False(Full(Packet(100, 0), 31));
        Enqueue(Packet(100, 0));
        Assert.True(Full(Packet(100, 0), 31));
        Call(sender, "ClearQueue", queue);
        Assert.False(Full(Packet(100, 31), 31));
        Assert.True(Full(Packet(100, 32), 31));
    }

    private static object Create(IRecoverableVideoSource? source, NetworkStream? control, Action<string>? status = null)
    {
        var sender = Sender.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "raw"),
                source, new Audio(), status ?? (_ => { }),
                19L, control, null, null]);
        return sender;
    }

    private static object Track(object sender, uint track) => Get<object>(sender, track == 1 ? "videoRecovery" : "audioRecovery");
    private static void Phase(object sender, uint track, string phase)
    {
        var state = Track(sender, track);
        Set(state, "Phase", Enum.Parse(Get<Enum>(state, "Phase").GetType(), phase));
    }
    private static T Get<T>(object target, string field) => (T)target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target, string field, object? value) => target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string method, params object?[] args) =>
        Sender.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static Task CallTask(object target, string method) => (Task)Call(target, method)!;

    private sealed class ControlledVideo : IRecoverableVideoSource
    {
        public readonly TaskCompletionSource KeyEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource KeyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CaptureEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource IteratorRetired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockSynchronously, FailKey;
        public int Requests, ActiveRequests, Disposals;
        public string EncoderName => "Test";
        public int Width => 320;
        public int Height => 192;
        public bool SupportsStreamRecovery => true;
        public async ValueTask RequestKeyFrameAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            Interlocked.Increment(ref ActiveRequests);
            KeyEntered.TrySetResult();
            try
            {
                if (BlockSynchronously) KeyRelease.Task.GetAwaiter().GetResult();
                else await KeyRelease.Task;
                if (FailKey) throw new IOException("key command failed");
            }
            finally { Interlocked.Decrement(ref ActiveRequests); }
        }
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            CaptureEntered.TrySetResult();
            try
            {
                await new TaskCompletionSource().Task.WaitAsync(token);
                yield break;
            }
            finally { IteratorRetired.TrySetResult(); }
        }
        public ValueTask DisposeAsync()
        {
            Assert.Equal(0, ActiveRequests);
            Assert.True(!CaptureEntered.Task.IsCompleted || IteratorRetired.Task.IsCompleted);
            Interlocked.Increment(ref Disposals);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Audio : IAudioSource
    {
        private readonly Channel<(AudioPacket Packet, TaskCompletionSource Admitted)> packets =
            Channel.CreateUnbounded<(AudioPacket, TaskCompletionSource)>();
        public readonly TaskCompletionSource CaptureEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("sampleFormat", "s16le"), ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() { }
        public Task Offer(AudioPacket packet)
        {
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(packets.Writer.TryWrite((packet, admitted)));
            return admitted.Task;
        }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            CaptureEntered.TrySetResult();
            await foreach (var entry in packets.Reader.ReadAllAsync(token))
            {
                yield return entry.Packet;
                entry.Admitted.TrySetResult();
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SocketPair(TcpClient local, TcpClient remote) : IDisposable
    {
        public NetworkStream Local => local.GetStream();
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
}
