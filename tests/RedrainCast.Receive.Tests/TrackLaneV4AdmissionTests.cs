using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class TrackLaneV4AdmissionTests
{
    private sealed class Factory : IPlaybackFactory
    {
        public Playback Playback { get; } = new();
        public string Description => "Lane admission test";
        public bool SupportsStreamRecovery => true;
        public bool SupportsIndependentVideoClock => true;
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IPlayback>(Playback);
    }

    private sealed class Playback : IStreamRecoveryPlayback
    {
        public Func<Packet, ValueTask>? OnConfigure { get; set; }
        public Action<uint>? OnHealth { get; set; }
        public long? DecodedRecoveryKeyPtsUs => null;
        public long? FirstRecoverySourceAudioPtsUs => null;
        public long? PresentedRecoveryKeyPtsUs => null;
        public long? PresentedRecoverySourceAudioPtsUs => null;
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public void SetAudioRecoveryCutoff(long cutoffPtsUs) { }
        public void SetRecoveryKey(long keyPtsUs) { }
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) =>
            OnConfigure?.Invoke(configuration) ?? ValueTask.CompletedTask;
        public void CheckTrackHealth(uint track) => OnHealth?.Invoke(track);
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) =>
            ValueTask.CompletedTask;
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet media, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<TcpClient> Connect(ReceiverServer server, CancellationToken token)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, server.Port, token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<string> AdmitCast(TcpClient control, CancellationToken token)
    {
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Hello, 0,
            JsonData.Object(("role", "sender"), ("name", "Lane test"),
                ("streamRecovery", true), ("streamRecoveryVersion", StreamRecovery.Version), ("audioRecoveryCommitRevision", 1),
                ("videoClockVersion", TrackNegotiation.Version),
                ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue),
                ("versions", JsonData.Value(new[] { 4 })))), token);
        var hello = await Wire.ReadAsync(control.GetStream(), token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.Equal(4, Assert.Single(hello.Object().GetProperty("versions").EnumerateArray()).GetInt32());
        await Wire.WriteAsync(control.GetStream(),
            Packet.Control(PacketType.SessionRequest, 9, RequestTests.Settings(true)), token);
        var accepted = await Wire.ReadAsync(control.GetStream(), token);
        Assert.Equal(PacketType.SessionAccept, accepted.Type);
        return JsonObject.Text(accepted.Object(), "mediaToken", 64);
    }

    private static Packet MediaHello(string channel, string ownerToken, int incarnation) =>
        Packet.Control(PacketType.Hello, 9,
            JsonData.Object(("role", "media"), ("channel", channel), ("token", ownerToken),
                ("incarnation", incarnation)));

    private static Packet Configuration(uint track, int incarnation)
    {
        var packet = QueueAndTrackTests.Configuration(track) with { Session = 9 };
        var body = System.Text.Json.Nodes.JsonNode.Parse(packet.Payload)!.AsObject();
        if (track == 1)
        {
            using var fixture = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
            var video = fixture.RootElement.GetProperty("generations")[0];
            body["width"] = video.GetProperty("width").GetInt32();
            body["height"] = video.GetProperty("height").GetInt32();
            body["csd"] = JsonData.Value(new[]
                { video.GetProperty("frames")[0].GetProperty("configuration").GetString()! });
        }
        body["incarnation"] = incarnation;
        return packet with { Payload = JsonData.Bytes(body) };
    }

    private static async Task AssertAck(TcpClient lane, string channel, int incarnation, CancellationToken token)
    {
        var ack = await Wire.ReadAsync(lane.GetStream(), token);
        Assert.Equal(PacketType.Hello, ack.Type);
        Assert.Equal(channel, JsonObject.Text(ack.Object(), "channel"));
        Assert.Equal(incarnation, JsonObject.Number(ack.Object(), "incarnation"));
        Assert.Collection(ack.Object().EnumerateObject(),
            property => Assert.Equal("channel", property.Name),
            property => Assert.Equal("incarnation", property.Name));
    }

    [Theory]
    [InlineData("video", 1u)]
    [InlineData("audio", 2u)]
    public async Task EitherEnabledTrackConfiguresWithoutTheOtherSocket(string channel, uint track)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var lane = await Connect(server, timeout.Token);
        await Wire.WriteAsync(lane.GetStream(), MediaHello(channel, ownerToken, 7), timeout.Token);
        await AssertAck(lane, channel, 7, timeout.Token);
        await Wire.WriteAsync(lane.GetStream(),
            Configuration(track, 7), timeout.Token);
        var ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(track, ready.Track);
        Assert.Equal(1u, ready.Generation);
        Assert.Equal(7, JsonObject.Number(ready.Object(), "incarnation"));
        await Wire.WriteAsync(control.GetStream(),
            Packet.Control(PacketType.Stop, 9, JsonData.Object(("reason", "test"))), timeout.Token);
        Assert.Equal(PacketType.SessionEnd, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public async Task StaleOrEqualLaneCannotDisplaceTheAdmittedSocket(int contenderIncarnation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var original = await Connect(server, timeout.Token);
        await Wire.WriteAsync(original.GetStream(), MediaHello("video", ownerToken, 7), timeout.Token);
        await AssertAck(original, "video", 7, timeout.Token);
        using var contender = await Connect(server, timeout.Token);
        await Wire.WriteAsync(contender.GetStream(), MediaHello("video", ownerToken, contenderIncarnation), timeout.Token);
        var rejected = await Wire.ReadAsync(contender.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejected.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(rejected.Object(), "code"));
        await Wire.WriteAsync(original.GetStream(),
            Configuration(1, 7), timeout.Token);
        var ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(7, JsonObject.Number(ready.Object(), "incarnation"));
    }

    [Fact]
    public async Task NewerVideoReplacesOnlyVideoAndKeepsAudioIncarnationIndependent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var original = await Connect(server, timeout.Token);
        await Wire.WriteAsync(original.GetStream(), MediaHello("video", ownerToken, 7), timeout.Token);
        await AssertAck(original, "video", 7, timeout.Token);
        using var replacement = await Connect(server, timeout.Token);
        await Wire.WriteAsync(replacement.GetStream(), MediaHello("video", ownerToken, 8), timeout.Token);
        await AssertAck(replacement, "video", 8, timeout.Token);
        Assert.Equal(0, await original.GetStream().ReadAsync(new byte[1], timeout.Token));
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello("audio", ownerToken, 1), timeout.Token);
        await AssertAck(audio, "audio", 1, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(),
            Configuration(2, 1), timeout.Token);
        var ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(2u, ready.Track);
        Assert.Equal(1, JsonObject.Number(ready.Object(), "incarnation"));
    }

    [Fact]
    public async Task RetiredLaneIsUnpublishedBeforeAbortAndReplacementKeepsAudioAlive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello("video", ownerToken, 1), timeout.Token);
        await AssertAck(video, "video", 1, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), Configuration(1, 1), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var type = connection.GetType();
        var gate = typeof(ReceiverServer).GetField("gate", flags)!.GetValue(server)!;
        var channels = (Array)type.GetField("mediaChannels", flags)!.GetValue(connection)!;
        var recovery = (RecoveryPlayback)type.GetField("playbackForMedia", flags)!.GetValue(connection)!;
        var abortRetired = type.GetMethod("AbortRetiredLane", flags)!;
        lock (gate)
        {
            Assert.NotNull(channels.GetValue(0));
            Assert.True(recovery.RetireLane(1, 1));
            abortRetired.Invoke(connection, [1u, 1]);
            Assert.Null(channels.GetValue(0));
        }

        using var replacement = await Connect(server, timeout.Token);
        await Wire.WriteAsync(replacement.GetStream(), MediaHello("video", ownerToken, 2), timeout.Token);
        await AssertAck(replacement, "video", 2, timeout.Token);
        lock (gate)
        {
            var current = channels.GetValue(0);
            Assert.NotNull(current);
            abortRetired.Invoke(connection, [1u, 1]);
            Assert.Same(current, channels.GetValue(0));
        }
        await Wire.WriteAsync(replacement.GetStream(), Configuration(1, 2), timeout.Token);
        var ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(1u, ready.Track);
        Assert.Equal(2, JsonObject.Number(ready.Object(), "incarnation"));

        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello("audio", ownerToken, 1), timeout.Token);
        await AssertAck(audio, "audio", 1, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), Configuration(2, 1), timeout.Token);
        ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(2u, ready.Track);
    }

    [Fact]
    public async Task UnexpectedCurrentLaneDisposalRemainsSessionFatal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello("video", ownerToken, 1), timeout.Token);
        await AssertAck(video, "video", 1, timeout.Token);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var channels = (Array)connection.GetType().GetField("mediaChannels", flags)!.GetValue(connection)!;
        var lane = channels.GetValue(0)!;
        var disposed = new MemoryStream();
        disposed.Dispose();
        lane.GetType().GetField("input", flags)!.SetValue(lane, new BoundaryReadStream(disposed));
        await Wire.WriteAsync(video.GetStream(), Configuration(1, 1), timeout.Token);
        Packet response;
        do { response = await Wire.ReadAsync(control.GetStream(), timeout.Token); }
        while (response.Type == PacketType.StreamReady);
        Assert.Equal(PacketType.Error, response.Type);
        Assert.Equal("INTERNAL", JsonObject.Text(response.Object(), "code"));
        Assert.True(JsonObject.Boolean(response.Object(), "fatal"));
        Assert.StartsWith("Video connection failed: Cannot access a", response.Object().GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("video", 1u)]
    [InlineData("audio", 2u)]
    public async Task MediaIdentityFailureIsSessionFatalRatherThanRetried(string channel, uint track)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var lane = await Connect(server, timeout.Token);
        await Wire.WriteAsync(lane.GetStream(), MediaHello(channel, ownerToken, 1), timeout.Token);
        await AssertAck(lane, channel, 1, timeout.Token);
        await Wire.WriteAsync(lane.GetStream(), Configuration(track, 1) with { Session = 10 }, timeout.Token);
        var failure = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Error, failure.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(failure.Object(), "code"));
        Assert.True(JsonObject.Boolean(failure.Object(), "fatal"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonpositiveIncarnationIsRejectedWithoutClaimingTheTrack(int incarnation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer(Wire.Version, "Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var invalid = await Connect(server, timeout.Token);
        await Wire.WriteAsync(invalid.GetStream(), MediaHello("video", ownerToken, incarnation), timeout.Token);
        var rejected = await Wire.ReadAsync(invalid.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejected.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(rejected.Object(), "code"));
        using var valid = await Connect(server, timeout.Token);
        await Wire.WriteAsync(valid.GetStream(), MediaHello("video", ownerToken, 1), timeout.Token);
        await AssertAck(valid, "video", 1, timeout.Token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ConfigurationMustIdentifyItsAuthenticatedMediaLane(int? incarnation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var lane = await Connect(server, timeout.Token);
        await Wire.WriteAsync(lane.GetStream(), MediaHello("audio", ownerToken, 1), timeout.Token);
        await AssertAck(lane, "audio", 1, timeout.Token);
        var config = Configuration(2, 1);
        var body = System.Text.Json.Nodes.JsonNode.Parse(config.Payload)!.AsObject();
        if (incarnation is null) body.Remove("incarnation");
        else body["incarnation"] = incarnation.Value;
        await Wire.WriteAsync(lane.GetStream(), config with { Payload = JsonData.Bytes(body) }, timeout.Token);
        var error = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Error, error.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(error.Object(), "code"));
        Assert.True(JsonObject.Boolean(error.Object(), "fatal"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeFailureRetiresOnlyItsLaneAndKeepsControlAndSiblingAlive(bool healthFailure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new Factory();
        if (healthFailure)
            factory.Playback.OnHealth = track =>
            {
                if (track == 2) throw new IOException("audio health failed");
            };
        else
            factory.Playback.OnConfigure = packet => packet.Track == 2
                ? ValueTask.FromException(new IOException("audio configure failed")) : ValueTask.CompletedTask;
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello("video", ownerToken, 1), timeout.Token);
        await AssertAck(video, "video", 1, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello("audio", ownerToken, 1), timeout.Token);
        await AssertAck(audio, "audio", 1, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), Configuration(1, 1), timeout.Token);
        Assert.Equal(1u, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Track);
        await Wire.WriteAsync(audio.GetStream(), Configuration(2, 1), timeout.Token);
        if (healthFailure)
            Assert.Equal(2u, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Track);
        Assert.Equal(0, await audio.GetStream().ReadAsync(new byte[1], timeout.Token));
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
            JsonData.Object(("nonce", 123))), timeout.Token);
        var pong = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Pong, pong.Type);
        Assert.Equal(123, JsonObject.Number(pong.Object(), "nonce"));
        Assert.True(server.IsBusy);
        using var replacement = await Connect(server, timeout.Token);
        factory.Playback.OnHealth = null;
        factory.Playback.OnConfigure = null;
        await Wire.WriteAsync(replacement.GetStream(), MediaHello("audio", ownerToken, 2), timeout.Token);
        await AssertAck(replacement, "audio", 2, timeout.Token);
        var replacementConfig = Configuration(2, 2) with { Generation = 2 };
        if (healthFailure)
        {
            var body = System.Text.Json.Nodes.JsonNode.Parse(replacementConfig.Payload)!.AsObject();
            body["recoveryPtsUs"] = "0";
            replacementConfig = replacementConfig with { Payload = JsonData.Bytes(body) };
        }
        await Wire.WriteAsync(replacement.GetStream(), replacementConfig, timeout.Token);
        var ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        Assert.Equal(2, JsonObject.Number(ready.Object(), "incarnation"));
    }

    [Fact]
    public async Task RetiredHealthJobIsJoinedBeforeReplacementAndItsFailureCannotCloseReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        factory.Playback.OnHealth = track =>
        {
            if (track != 2 || Interlocked.Increment(ref checks) != 1) return;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            throw new IOException("stale health failure");
        };
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await AdmitCast(control, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        using var replacement = await Connect(server, timeout.Token);
        try
        {
            await Wire.WriteAsync(audio.GetStream(), MediaHello("audio", ownerToken, 1), timeout.Token);
            await AssertAck(audio, "audio", 1, timeout.Token);
            await Wire.WriteAsync(audio.GetStream(), Configuration(2, 1), timeout.Token);
            Assert.Equal(1, JsonObject.Number((await Wire.ReadAsync(control.GetStream(), timeout.Token)).Object(), "incarnation"));
            await entered.Task.WaitAsync(timeout.Token);
            await Wire.WriteAsync(replacement.GetStream(), MediaHello("audio", ownerToken, 2), timeout.Token);
            await AssertAck(replacement, "audio", 2, timeout.Token);
            var config = Configuration(2, 2) with { Generation = 2 };
            var body = System.Text.Json.Nodes.JsonNode.Parse(config.Payload)!.AsObject();
            body["recoveryPtsUs"] = "0";
            await Wire.WriteAsync(replacement.GetStream(), config with { Payload = JsonData.Bytes(body) }, timeout.Token);
            Assert.Equal(1, Volatile.Read(ref checks));
            release.TrySetResult();
            var ready = await Wire.ReadAsync(control.GetStream(), timeout.Token);
            Assert.Equal(PacketType.StreamReady, ready.Type);
            Assert.Equal(2, JsonObject.Number(ready.Object(), "incarnation"));
            await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
                JsonData.Object(("nonce", 456))), timeout.Token);
            Assert.Equal(PacketType.Pong, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
            Assert.True(server.IsBusy);
        }
        finally { release.TrySetResult(); }
    }
}
