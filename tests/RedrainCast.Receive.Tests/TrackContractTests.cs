using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class TrackContractTests
{
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static JsonElement Request(bool video, bool audio, ReceiverOptions options, bool clock = false)
    {
        var value = JsonData.Object(
            ("video", JsonData.Object(("enabled", video), ("codec", "h264"), ("encoder", ""), ("bitrate", 8_000_000),
                ("maxSize", 1920), ("maxFps", 0), ("displayId", 0), ("orientation", "0"), ("crop", null), ("codecOptions", ""))),
            ("audio", JsonData.Object(("enabled", audio), ("codec", "raw"), ("encoder", ""), ("bitrate", 1_536_000),
                ("source", "output"), ("codecOptions", ""))), ("receiverOrientation", "auto"));
        value["receiverOptions"] = ReceiverOptionProtocol.WireValue(options);
        if (clock) value["videoClock"] = TrackNegotiation.IndependentVideoClock;
        return Json(value.ToJsonString());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RequestRequiresExactEnabledSelectionsAndIndependentDualClock(bool video, bool audio)
    {
        var options = new ReceiverOptions(false, video ? 250 : null, audio ? 1000 : null);
        var root = Request(video, audio, options, video && audio);
        var parsed = CastRequest.Parse(root, ReceiverOptionCapabilities.Implemented, audioOnly: true, independentVideoClock: true);
        Assert.Equal(video, parsed.HasVideo);
        Assert.Equal(audio, parsed.HasAudio);
        Assert.Equal(video && audio, parsed.IndependentVideoClock);
        Assert.Equal(video ? audio ? [1u, 2u] : [1u] : [2u], parsed.Tracks);
        Assert.Equal(options, parsed.EffectiveOptions);
        Assert.Throws<ProtocolException>(() => CastRequest.Parse(root));
        if (!video) Assert.Throws<ProtocolException>(() => CastRequest.Parse(root, ReceiverOptionCapabilities.Implemented));
        if (video && audio)
            Assert.Throws<ProtocolException>(() => CastRequest.Parse(root, ReceiverOptionCapabilities.Implemented, audioOnly: true));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1e0")]
    [InlineData("\"1\"")]
    [InlineData("0")]
    [InlineData("2147483648")]
    public void CapabilityRejectsNonIntegerTokenAndInvalidRevision(string version)
    {
        foreach (var name in new[] { "audioOnlyVersion", "videoClockVersion" })
            Assert.Throws<FormatException>(() => TrackNegotiation.Capability(Json($"{{\"{name}\":{version}}}"), name));
    }

    [Theory]
    [InlineData("250.0")]
    [InlineData("250e0")]
    [InlineData("\"250\"")]
    [InlineData("251")]
    [InlineData("1999")]
    [InlineData("2001")]
    [InlineData("2000.0")]
    [InlineData("null")]
    public void QueueSelectionsRejectMalformedExactIntegers(string value) =>
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Parse(
            Json("{\"receiverOptions\":{\"version\":1,\"videoQueueLimitMs\":" + value + "}}"), ReceiverOptionCapabilities.Implemented));

    [Fact]
    public void AcceptanceMustEchoExactQueueValuesAndOmitDisabledSelections()
    {
        var selected = new ReceiverOptions(false, null, 750);
        ReceiverOptionProtocol.RequireAcknowledgement(Json("""{"receiverOptions":{"version":1,"audioQueueLimitMs":750}}"""), selected);
        foreach (var text in new[] { "{}", """{"receiverOptions":{"version":1,"audioQueueLimitMs":500}}""",
            """{"receiverOptions":{"version":1,"audioQueueLimitMs":750,"videoQueueLimitMs":250}}""" })
            Assert.Throws<FormatException>(() => ReceiverOptionProtocol.RequireAcknowledgement(Json(text), selected));
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.RequireTracks(selected, true, true));
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Parse(
            Json("""{"receiverOptions":{"version":1,"audioQueueLimitMs":250}}"""), ReceiverOptionCapabilities.None));
    }

    [Fact]
    public void TwoSecondQueueValuesRoundTripAndRequireExactAcknowledgement()
    {
        var selected = new ReceiverOptions(false, 2000, 2000);
        var root = Request(true, true, selected, clock: true);
        var parsed = CastRequest.Parse(root, ReceiverOptionCapabilities.Implemented, audioOnly: true, independentVideoClock: true);
        Assert.Equal(selected, parsed.EffectiveOptions);
        ReceiverOptionProtocol.RequireAcknowledgement(
            Json("""{"receiverOptions":{"version":1,"videoQueueLimitMs":2000,"audioQueueLimitMs":2000}}"""), selected);
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.RequireAcknowledgement(
            Json("""{"receiverOptions":{"version":1,"videoQueueLimitMs":1000,"audioQueueLimitMs":2000}}"""), selected));
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Parse(root, ReceiverOptionCapabilities.None));
    }

    [Theory]
    [InlineData("""{"tracks":[2,1]}""")]
    [InlineData("""{"tracks":[1,1]}""")]
    [InlineData("""{"tracks":[1,2.0]}""")]
    [InlineData("""{"tracks":[1,"2"]}""")]
    [InlineData("""{"tracks":[1]}""")]
    [InlineData("""{"tracks":null}""")]
    [InlineData("""{}""")]
    public void AcceptanceRejectsNonExactEnabledTrackArray(string text) =>
        Assert.Throws<FormatException>(() => TrackNegotiation.RequireTracks(Json(text), true, true));

    [Theory]
    [InlineData("""{"version":1,"mode":"audio"}""")]
    [InlineData("""{"version":1.0,"mode":"independent"}""")]
    [InlineData("""{"version":1,"version":1,"mode":"independent"}""")]
    public void ClockCannotBeMalformedUnnegotiatedOrSelectedForSingleTrack(string clock)
    {
        var value = Json($"{{\"videoClock\":{clock}}}");
        Assert.Throws<FormatException>(() => TrackNegotiation.VideoClock(value, true, true, true));
        Assert.Throws<FormatException>(() => TrackNegotiation.VideoClock(value, true, true, false));
        Assert.Throws<FormatException>(() => TrackNegotiation.VideoClock(value, false, true, true));
    }

    private sealed class Playback : IStreamRecoveryPlayback
    {
        public TaskCompletionSource<Packet> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long? DecodedRecoveryKeyPtsUs => null;
        public long? FirstRecoverySourceAudioPtsUs => null;
        public long? PresentedRecoveryKeyPtsUs => null;
        public long? PresentedRecoverySourceAudioPtsUs => null;
        public void SetRecoveryKey(long pts) { }
        public void SetAudioRecoveryCutoff(long pts) { }
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryTrackAsync(Packet packet, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureAsync(Packet packet, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet packet, CancellationToken token)
        { Received.TrySetResult(packet); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Factory : IPlaybackFactory
    {
        public Playback Playback { get; } = new();
        public bool SupportsAudioOnly => true;
        public bool SupportsStreamRecovery => true;
        public string Description => "Synthetic audio output";
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token)
        {
            Assert.False(request.HasVideo);
            return ValueTask.FromResult<IPlayback>(Playback);
        }
    }

    [Fact]
    public async Task ReceiverAudioOnlyRejectsDisabledVideoAndDoesNotWaitForIt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var factory = new Factory();
        await using var server = new ReceiverServer("Audio-only", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        var stream = control.GetStream();
        var hello = JsonData.Object(("role", "sender"), ("versions", JsonData.Value(new[] { 4 })), ("name", "Test"),
            ("audioOnlyVersion", 1), ("streamRecovery", true), ("streamRecoveryVersion", StreamRecovery.Version),
            ("audioRecoveryCommitRevision", 2));
        hello["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, hello), limit.Token);
        var ack = await Wire.ReadAsync(stream, limit.Token);
        Assert.True(TrackNegotiation.Capability(ack.Object(), "audioOnlyVersion"));
        var options = new ReceiverOptions(false, null, 2000);
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, Request(false, true, options)), limit.Token);
        var accepted = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(PacketType.SessionAccept, accepted.Type);
        ReceiverOptionProtocol.RequireAcknowledgement(accepted.Object(), options);
        Assert.Equal(2, Assert.Single(accepted.Object().GetProperty("tracks").EnumerateArray()).GetInt32());
        using var video = new TcpClient();
        using var audio = new TcpClient();
        await video.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        await Wire.WriteAsync(video.GetStream(), Packet.Control(PacketType.Hello, 1,
            new { role = "media", channel = "video", token = accepted.Object().GetProperty("mediaToken").GetString(), incarnation = 1 }), limit.Token);
        Assert.Equal(PacketType.Reject, (await Wire.ReadAsync(video.GetStream(), limit.Token)).Type);
        await audio.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        await Wire.WriteAsync(audio.GetStream(), Packet.Control(PacketType.Hello, 1,
            new { role = "media", channel = "audio", token = accepted.Object().GetProperty("mediaToken").GetString(), incarnation = 1 }), limit.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), limit.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), new(PacketType.StreamConfig, 1, 2, 1, -1, 0,
            """{"incarnation":1,"codec":"raw","sampleRate":48000,"channels":2,"sampleFormat":"s16le","csd":[]}"""u8.ToArray()), limit.Token);
        var ready = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(1, JsonObject.Number(ready.Object(), "incarnation"));
        await Wire.WriteAsync(audio.GetStream(), new(PacketType.AudioPacket, 1, 2, 1, 0, 0, new byte[4]), limit.Token);
        Assert.Equal(2u, (await factory.Playback.Received.Task.WaitAsync(limit.Token)).Track);
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Ping, 1, new { nonce = 7 }), limit.Token);
        Assert.Equal(PacketType.Pong, (await Wire.ReadAsync(stream, limit.Token)).Type);
    }
}
