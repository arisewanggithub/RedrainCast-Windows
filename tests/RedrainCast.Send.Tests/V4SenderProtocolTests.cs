using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class V4SenderProtocolTests
{
    [Fact]
    public async Task ArchivalV3FrameLayoutUsesV4HeaderAndRejectsV3()
    {
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "v3.json")));
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var bytes = Convert.FromHexString(item.GetProperty("hex").GetString()!);
            if (item.GetProperty("valid").GetBoolean())
            {
                using var historical = new MemoryStream(bytes);
                await Assert.ThrowsAsync<ProtocolException>(async () => await Wire.ReadAsync(historical, default));
            }
            if (bytes.Length >= 6 && bytes[4] == 0 && bytes[5] == 3) bytes[5] = 4;
            using var input = new MemoryStream(bytes);
            if (!item.GetProperty("valid").GetBoolean())
            {
                await Assert.ThrowsAnyAsync<IOException>(async () => await Wire.ReadAsync(input, default));
                continue;
            }
            var packet = await Wire.ReadAsync(input, default);
            using var output = new MemoryStream();
            await Wire.WriteAsync(output, packet, default);
            Assert.Equal(bytes, output.ToArray());
            bytes[5] = 3;
            using var mismatch = new MemoryStream(bytes);
            await Assert.ThrowsAsync<ProtocolException>(async () => await Wire.ReadAsync(mismatch, default));
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(5u)]
    [InlineData(6u)]
    [InlineData(7u)]
    public async Task V4VideoFlagsRoundTripStructurally(uint flags)
    {
        var original = new Message(MessageType.VideoFrame, 73, 1, 1, 1_000_000, flags, [1, 2, 3]);
        using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, original, default);
        stream.Position = 0;
        var decoded = await Wire.ReadAsync(stream, default);
        Assert.Equal(original.Flags, decoded.Flags);
        Assert.Equal(original.PtsUs, decoded.PtsUs);
        Assert.Equal(original.Payload, decoded.Payload);
    }

    [Theory]
    [InlineData(MessageType.VideoFrame, 8u)]
    [InlineData(MessageType.VideoFrame, 15u)]
    [InlineData(MessageType.VideoFrame, 0x80000000u)]
    [InlineData(MessageType.AudioPacket, 1u)]
    [InlineData(MessageType.AudioPacket, 7u)]
    [InlineData(MessageType.AudioPacket, 8u)]
    [InlineData(MessageType.Ping, 1u)]
    [InlineData(MessageType.Ping, 7u)]
    [InlineData(MessageType.Ping, 8u)]
    public async Task V4RejectsReservedOrNonVideoFlagsOnReadAndWrite(MessageType type, uint flags)
    {
        var valid = type switch
        {
            MessageType.VideoFrame => new Message(type, 73, 1, 1, 1_000_000, 0, [1]),
            MessageType.AudioPacket => new Message(type, 73, 2, 1, 1_000_000, 0, [1]),
            _ => new Message(type, 73, 0, 0, -1, 0, "{}"u8.ToArray())
        };
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<ProtocolException>(() => Wire.WriteAsync(output, valid with { Flags = flags }, default).AsTask());
        Assert.Equal(0, output.Length);
        await Wire.WriteAsync(output, valid, default);
        var bytes = output.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12), flags);
        using var input = new MemoryStream(bytes);
        await Assert.ThrowsAsync<ProtocolException>(() => Wire.ReadAsync(input, default).AsTask());
        Assert.Equal(Wire.HeaderSize, input.Position);
    }

    [Fact]
    public void DiscoveryAcceptsOnlyV4()
    {
        var table = new DiscoveryTable();
        var now = DateTimeOffset.UtcNow;
        static byte[] Announcement(int version, int port) => Encoding.UTF8.GetBytes(
            $$"""{"protocol":"screencopy","version":{{version}},"name":"TV","port":{{port}},"state":"available","instanceId":"0123456789abcdef0123456789abcdef","addresses":["127.0.0.1"]}""");
        Assert.True(table.Observe(Announcement(4, 27184), IPAddress.Loopback, now));
        Assert.False(table.Observe(Announcement(3, 27185), IPAddress.Loopback, now));
        Assert.False(table.Observe(Announcement(2, 27186), IPAddress.Loopback, now));
        Assert.Single(table.Snapshot(now));
    }

    [Fact]
    public void V4AttachmentAcknowledgementCannotOmitIncarnation()
    {
        var type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        var validate = type.GetMethod("RequireLaneAcknowledgement", BindingFlags.Static | BindingFlags.NonPublic)!;
        var error = Assert.Throws<TargetInvocationException>(() => validate.Invoke(null,
            [Message.Control(MessageType.Hello, 19, new { channel = "audio" }), 19L, "audio", 1]));
        Assert.IsType<ProtocolException>(error.InnerException);
    }

    [Fact]
    public void ExpiredV4VideoRecoveryDoesNotBlockAudioDeadlineChecks()
    {
        var type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        var sender = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "raw"),
                new WaitingVideoSource(), new AudioSource(),
                (Action<string>)(_ => { }), 19L, null, null, null]);
        var track = type.GetField("videoRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        var deadline = (RecoveryDeadline)track.GetType().GetField("Deadline")!.GetValue(track)!;
        deadline.Begin(Environment.TickCount64 - 10_000);
        var check = type.GetMethod("CheckDeadline", BindingFlags.Instance | BindingFlags.NonPublic)!;
        check.Invoke(sender, [2u]);
        var failure = Assert.Throws<TargetInvocationException>(() => check.Invoke(sender, [1u]));
        Assert.IsType<TimeoutException>(failure.InnerException);
    }

    [Fact]
    public void V4AudioCompletionStillRequiresSuccessfullyWrittenSourceInterval()
    {
        var type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        var sender = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: "raw"),
                new WaitingVideoSource(), new AudioSource(),
                (Action<string>)(_ => { }), 19L, null, null, null]);
        var track = type.GetField("audioRecovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        var trackType = track.GetType();
        trackType.GetField("Incarnation")!.SetValue(track, 1);
        trackType.GetField("Generation")!.SetValue(track, 2u);
        trackType.GetField("Cutoff")!.SetValue(track, 1_000_000L);
        var phase = trackType.GetField("Phase")!;
        phase.SetValue(track, Enum.Parse(phase.FieldType, "WaitProof"));
        ((RecoveryDeadline)trackType.GetField("Deadline")!.GetValue(track)!).Begin(Environment.TickCount64);
        var proof = type.GetMethod("HandleProof", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Complete(long pts) => proof.Invoke(sender, [StreamRecovery.Complete, StrictJson.Parse(JsonData.Bytes(
            JsonData.Object(("state", StreamRecovery.Complete), ("message", "proof"), ("track", 2),
                ("generation", 2), ("incarnation", 1), ("audioPtsUs", StreamRecovery.Timestamp(pts)))))]);
        void Reject(long pts)
        {
            var error = Assert.Throws<TargetInvocationException>(() => Complete(pts));
            Assert.IsType<ProtocolException>(error.InnerException);
        }

        Reject(1_000_000);
        var packet = new Message(MessageType.AudioPacket, 19, 2, 2, 1_000_000, 0, new byte[960 * 4]);
        type.GetMethod("Written", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, [packet]);
        Reject(999_999);
        Reject(1_020_000);
        Complete(1_019_999);
        Complete(1_019_999);
        Reject(1_019_998);
    }

    [Fact]
    public async Task V4AudioTransportRecoveryUsesNewIncarnationAndSameGeneration()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new AudioSource();
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = Endpoint(listener);
        var cast = new SenderSession().RunAsync(endpoint,
            new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw", AudioQueueLimitMs: 2000),
            null, state =>
            {
                if (state.StartsWith("Recovery COMPLETE: track=2, generation=1, ", StringComparison.Ordinal))
                    completed.TrySetResult(state);
            }, limit.Token, source);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        var offer = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(4, Assert.Single(offer.Json().GetProperty("versions").EnumerateArray()).GetInt32());
        Assert.Equal(1, StrictJson.Integer(offer.Json(), "videoClockVersion"));
        Assert.Equal(1, StrictJson.Integer(offer.Json(), "audioOnlyVersion"));
        Assert.True(StrictJson.Boolean(offer.Json(), "streamRecovery"));
        var hello = JsonData.Object(("role", "receiver"), ("name", "Android fixture"),
            ("versions", JsonData.Value(new[] { 4 })), ("streamRecovery", true),
            ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1), ("audioOnlyVersion", 1),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.False(request.Json().TryGetProperty("videoClock", out _));
        Assert.Equal(2000, request.Json().GetProperty("receiverOptions").GetProperty("audioQueueLimitMs").GetInt32());
        var mediaToken = new string('A', 64);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            JsonData.Object(("tracks", JsonData.Value(new[] { 2 })), ("mediaToken", mediaToken),
                ("receiverOptions", ReceiverOptionProtocol.WireValue(new(false, null, 2000))))), limit.Token);
        using var audioLane = await listener.AcceptTcpClientAsync(limit.Token);
        var lane = audioLane.GetStream();
        var attach = await Wire.ReadAsync(lane, limit.Token);
        Assert.Equal(request.Session, attach.Session);
        Assert.Equal("audio", StrictJson.String(attach.Json(), "channel", 16));
        Assert.Equal(mediaToken, StrictJson.String(attach.Json(), "token", 64));
        Assert.Equal(1, StrictJson.Integer(attach.Json(), "incarnation"));
        Assert.False(listener.Pending());
        await Wire.WriteAsync(lane, Message.Control(MessageType.Hello, request.Session,
            JsonData.Object(("channel", "audio"), ("incarnation", 1))), limit.Token);
        var config = await Wire.ReadAsync(lane, limit.Token);
        Assert.Equal(MessageType.StreamConfig, config.Type);
        Assert.Equal(1u, config.Generation);
        Assert.Equal(1, StrictJson.Integer(config.Json(), "incarnation"));
        await Ready(stream, request.Session, 1, limit.Token);
        await source.Started.Task.WaitAsync(limit.Token);
        source.Send(new AudioPacket(new byte[5760 * 4], QpcUs()));
        var first = await Wire.ReadAsync(lane, limit.Token);
        Assert.Equal(MessageType.AudioPacket, first.Type);

        await Wire.WriteAsync(stream, Message.Control(MessageType.Status, request.Session,
            JsonData.Object(("state", StreamRecovery.Request), ("message", "Recover audio"),
                ("track", 2), ("generation", 1), ("incarnation", 1))), limit.Token);
        using var audioReplacement = await listener.AcceptTcpClientAsync(limit.Token);
        var replacementLane = audioReplacement.GetStream();
        var replacementHello = await Wire.ReadAsync(replacementLane, limit.Token);
        Assert.Equal("audio", StrictJson.String(replacementHello.Json(), "channel", 16));
        Assert.Equal(2, StrictJson.Integer(replacementHello.Json(), "incarnation"));
        await Wire.WriteAsync(replacementLane, Message.Control(MessageType.Hello, request.Session,
            JsonData.Object(("channel", "audio"), ("incarnation", 2))), limit.Token);
        var replacement = await Wire.ReadAsync(replacementLane, limit.Token);
        Assert.Equal(MessageType.StreamConfig, replacement.Type);
        Assert.Equal(1u, replacement.Generation);
        Assert.Equal(2, StrictJson.Integer(replacement.Json(), "incarnation"));
        Assert.True(replacement.Json().TryGetProperty("recoveryPtsUs", out _));
        await Ready(stream, request.Session, 1, limit.Token, incarnation: 2);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, request.Session, JsonData.Object(("nonce", 41))),
            limit.Token);
        Message response;
        do { response = await Wire.ReadAsync(stream, limit.Token); }
        while (response.Type == MessageType.Ping);
        Assert.Equal(MessageType.Pong, response.Type);
        var sourcePts = QpcUs() + 20_000;
        var original = new AudioPacket(Enumerable.Range(0, 5760 * 4).Select(index => (byte)(index % 251 + 1)).ToArray(), sourcePts);
        source.Send(original);
        var recovered = await Wire.ReadAsync(replacementLane, limit.Token);
        Assert.Equal(1u, recovered.Generation);
        Assert.Equal(sourcePts, recovered.PtsUs);
        Assert.Equal(original.Data, recovered.Payload);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Status, request.Session,
            JsonData.Object(("state", StreamRecovery.Complete), ("message", "Recovered audio"),
                ("track", 2), ("generation", 1), ("incarnation", 2), ("audioPtsUs", StreamRecovery.Timestamp(sourcePts)))),
            limit.Token);
        Assert.EndsWith($"ptsUs={sourcePts}", await completed.Task.WaitAsync(limit.Token));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, request.Session, JsonData.Object(("nonce", 42))),
            limit.Token);
        do { response = await Wire.ReadAsync(stream, limit.Token); }
        while (response.Type == MessageType.Ping);
        Assert.Equal(MessageType.Pong, response.Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, JsonData.Object(("reason", "done"))),
            limit.Token);
        do { response = await Wire.ReadAsync(stream, limit.Token); }
        while (response.Type is MessageType.Ping or MessageType.Pong);
        Assert.Equal(MessageType.SessionEnd, response.Type);
        await cast.WaitAsync(limit.Token);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task V4DualTrackStartsAudioBeforeVideoReady()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var audio = new AudioSource();
        var video = new WaitingVideoSource();
        var cast = new SenderSession().RunAsync(Endpoint(listener),
            new(MaxSize: 640, MaxFps: 60, EnableAudio: true, AudioCodec: "raw"),
            video, _ => { }, limit.Token, audio);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        var offer = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(1, StrictJson.Integer(offer.Json(), "videoClockVersion"));
        var hello = JsonData.Object(("role", "receiver"), ("name", "Android fixture"),
            ("versions", JsonData.Value(new[] { 4 })), ("streamRecovery", true),
            ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1), ("uncappedFps", true),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal("independent", StrictJson.String(request.Json().GetProperty("videoClock"), "mode", 32));
        Assert.Equal(640, StrictJson.Integer(request.Json().GetProperty("video"), "maxSize"));
        Assert.Equal(60, StrictJson.Integer(request.Json().GetProperty("video"), "maxFps"));
        Assert.Equal("output", StrictJson.String(request.Json().GetProperty("audio"), "source", 16));
        var options = request.Json().GetProperty("receiverOptions");
        Assert.Equal(250, StrictJson.Integer(options, "videoQueueLimitMs"));
        Assert.Equal(250, StrictJson.Integer(options, "audioQueueLimitMs"));
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            JsonData.Object(("tracks", JsonData.Value(new[] { 1, 2 })), ("mediaToken", new string('A', 64)),
                ("receiverOptions", ReceiverOptionProtocol.WireValue(new(false, 250, 250))))), limit.Token);
        using var first = await listener.AcceptTcpClientAsync(limit.Token);
        using var second = await listener.AcceptTcpClientAsync(limit.Token);
        NetworkStream? audioLane = null;
        foreach (var client in new[] { first, second })
        {
            var lane = client.GetStream();
            var attach = await Wire.ReadAsync(lane, limit.Token);
            var channel = StrictJson.String(attach.Json(), "channel", 16);
            Assert.Equal(1, StrictJson.Integer(attach.Json(), "incarnation"));
            await Wire.WriteAsync(lane, Message.Control(MessageType.Hello, request.Session,
                JsonData.Object(("channel", channel), ("incarnation", 1))), limit.Token);
            if (channel == "audio") audioLane = lane;
        }
        Assert.NotNull(audioLane);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(audioLane, limit.Token)).Type);
        await Ready(stream, request.Session, 1, limit.Token);
        await audio.Started.Task.WaitAsync(limit.Token);
        audio.Send();
        Assert.Equal(MessageType.AudioPacket, (await Wire.ReadAsync(audioLane, limit.Token)).Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, JsonData.Object(("reason", "done"))),
            limit.Token);
        Message response;
        do { response = await Wire.ReadAsync(stream, limit.Token); }
        while (response.Type is MessageType.Ping or MessageType.Pong);
        Assert.Equal(MessageType.SessionEnd, response.Type);
        await cast.WaitAsync(limit.Token);
        Assert.True(video.Disposed);
        Assert.True(audio.Disposed);
    }

    [Fact]
    public async Task VersionMismatchDoesNotRetryWithAnotherHeader()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new AudioSource();
        var cast = new SenderSession().RunAsync(Endpoint(listener),
            new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, limit.Token, source);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        await Wire.ReadAsync(stream, limit.Token);
        using var encoded = new MemoryStream();
        await Wire.WriteAsync(encoded, Message.Control(MessageType.Hello, 0,
            JsonData.Object(("role", "receiver"), ("name", "wrong version"), ("versions", JsonData.Value(new[] { 4 })),
                ("streamRecovery", true), ("streamRecoveryVersion", 2),
                ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision), ("videoClockVersion", 1))),
            limit.Token);
        var wrongVersion = encoded.ToArray();
        wrongVersion[5] = 3;
        await stream.WriteAsync(wrongVersion, limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.IsType<ProtocolException>(error.InnerException);
        Assert.False(listener.Pending());
        Assert.True(source.Disposed);
    }

    private static ReceiverEndpoint Endpoint(TcpListener listener) => new(IPAddress.Loopback,
        ((IPEndPoint)listener.LocalEndpoint).Port, "Android fixture", false);

    private static long QpcUs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    private static ValueTask Ready(NetworkStream stream, long session, uint generation, CancellationToken token, int incarnation = 1) =>
        Wire.WriteAsync(stream, new(MessageType.StreamReady, session, 2, generation, -1, 0,
            JsonData.Bytes(JsonData.Object(("ok", true), ("incarnation", incarnation)))), token);

    private sealed class AudioSource : IAudioSource
    {
        private readonly Channel<AudioPacket> packets = Channel.CreateUnbounded<AudioPacket>();
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("sampleFormat", "s16le"), ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() => Started.TrySetResult();
        public void Send()
        {
            Send(new AudioPacket(new byte[1920], QpcUs() + 20_000));
        }
        public void Send(AudioPacket packet) => Assert.True(packets.Writer.TryWrite(packet));
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var packet in packets.Reader.ReadAllAsync(token)) yield return packet;
        }
        public ValueTask DisposeAsync() { Disposed = true; packets.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class WaitingVideoSource : IRecoverableVideoSource
    {
        public string EncoderName => "fixture";
        public int Width => 640;
        public int Height => 360;
        public bool SupportsStreamRecovery => true;
        public bool Disposed { get; private set; }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            yield break;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
