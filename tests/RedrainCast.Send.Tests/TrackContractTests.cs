using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class TrackContractTests
{
    private sealed class Audio : IAudioSource
    {
        private readonly Channel<AudioPacket> packets = Channel.CreateUnbounded<AudioPacket>();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("sampleFormat", "s16le"), ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() => Started.TrySetResult();
        public void Offer()
        {
            var pts = (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
            Assert.True(packets.Writer.TryWrite(new(new byte[3840], pts)));
        }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var packet in packets.Reader.ReadAllAsync(token)) yield return packet;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private static System.Text.Json.Nodes.JsonObject Hello(bool recovery, bool acknowledgeAudio = true, bool clock = true)
    {
        var hello = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Synthetic"), ("uncappedFps", true), ("audioRecoveryCommitRevision", 2));
        if (clock) hello["videoClockVersion"] = 1;
        hello["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
        if (acknowledgeAudio) hello["audioOnlyVersion"] = 1;
        if (recovery) { hello["streamRecovery"] = true; hello["streamRecoveryVersion"] = 2; }
        return hello;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AudioOnlyUsesOnlyAudioSocketAndItsOwnReadyWithoutVideoSource(bool clock, bool ipv6)
    {
        if (ipv6 && !Socket.OSSupportsIPv6) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var address = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        using var listener = new TcpListener(address, 0);
        listener.Start();
        var audio = new Audio();
        var cast = new SenderSession().RunAsync(new(address, ((IPEndPoint)listener.LocalEndpoint).Port,
            "Synthetic", false), new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, stop.Token, audio);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        var offer = await Wire.ReadAsync(stream, limit.Token);
        Assert.True(TrackNegotiation.Capability(offer.Json(), "audioOnlyVersion"));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, Hello(true, clock: clock)), limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.False(request.Json().GetProperty("video").GetProperty("enabled").GetBoolean());
        Assert.False(request.Json().TryGetProperty("videoClock", out _));
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { 2 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), limit.Token);
        using var sound = await listener.AcceptTcpClientAsync(limit.Token);
        var audioHello = await Wire.ReadAsync(sound.GetStream(), limit.Token);
        Assert.Equal("audio", StrictJson.String(audioHello.Json(), "channel", 16));
        Assert.Equal(1, StrictJson.Integer(audioHello.Json(), "incarnation"));
        await Wire.WriteAsync(sound.GetStream(), Message.Control(MessageType.Hello, request.Session,
            new { channel = "audio", incarnation = 1 }), limit.Token);
        var config = await Wire.ReadAsync(sound.GetStream(), limit.Token);
        Assert.Equal(MessageType.StreamConfig, config.Type);
        Assert.Equal(2u, config.Track);
        Assert.False(audio.Started.Task.IsCompleted);
        await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 2, 1, -1, 0,
            """{"ok":true,"incarnation":1}"""u8.ToArray()), limit.Token);
        await audio.Started.Task.WaitAsync(limit.Token);
        audio.Offer();
        var packet = await Wire.ReadAsync(sound.GetStream(), limit.Token);
        Assert.Equal(MessageType.AudioPacket, packet.Type);
        Assert.Equal(2u, packet.Track);
        Assert.Equal(1u, packet.Generation);
        Assert.False(listener.Pending());
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, new { reason = "test complete" }), limit.Token);
        Message ended;
        do { ended = await Wire.ReadAsync(stream, limit.Token); } while (ended.Type is MessageType.Ping or MessageType.Pong);
        Assert.Equal(MessageType.SessionEnd, ended.Type);
        await cast.WaitAsync(limit.Token);
        Assert.True(audio.Disposed);
    }

    [Theory]
    [InlineData(false, true, null, "audioOnlyVersion")]
    [InlineData(true, false, null, "queue-limit")]
    [InlineData(true, true, null, "echo")]
    [InlineData(true, true, 250, "echo")]
    public async Task AudioOnlyFailsBeforeAttachmentForMissingCapabilityOrInvalidQueueEcho(
        bool audioAck, bool queueAck, int? echoedMs, string expectedError)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var audio = new Audio();
        var cast = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port,
            "Synthetic", false), new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, default, audio);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        await Wire.ReadAsync(stream, limit.Token);
        var hello = Hello(true, audioAck);
        if (!queueAck)
            hello["receiverOptions"] = new ReceiverOptionCapabilities(VideoQueueLimitMs: true).WireValue;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        if (audioAck && queueAck)
        {
            var request = await Wire.ReadAsync(stream, limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            var accept = JsonData.Object(("tracks", JsonData.Value(new[] { 2 })), ("mediaToken", new string('A', 64)));
            if (echoedMs is int milliseconds)
                accept["receiverOptions"] = ReceiverOptionProtocol.WireValue(new(AudioQueueLimitMs: milliseconds));
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session, accept), limit.Token);
        }
        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.Contains(expectedError, error.Message);
        Assert.False(listener.Pending());
        Assert.False(audio.Started.Task.IsCompleted);
        Assert.True(audio.Disposed);
    }
}
