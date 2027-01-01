using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;
using JsonNode = System.Text.Json.Nodes.JsonNode;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverSessionV4Tests
{
    private sealed class Playback : IStreamRecoveryPlayback
    {
        public OptionalFeatureCapabilities OptionalFeatures { get; init; } = OptionalFeatureCapabilities.None;
        public ConcurrentQueue<(uint Track, uint Generation, bool Restart)> Configured { get; } = new();
        public ConcurrentQueue<Packet> Presented { get; } = new();
        public TaskCompletionSource PresentedVideo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PresentedAudio { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool EmitVideoProof { get; set; }
        public bool IsVideoWaitingForAudio { get; set; }
        public long? DecodedRecoveryKeyPtsUs { get; private set; }
        public long? FirstRecoverySourceAudioPtsUs => null;
        public long? PresentedRecoveryKeyPtsUs { get; private set; }
        public long? PresentedRecoverySourceAudioPtsUs => null;
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public Action<uint>? OnTrackHealth { get; set; }
        public Func<string>? OnDiagnostics { get; set; }
        public string Diagnostics => OnDiagnostics?.Invoke() ?? "";
        public void CheckTrackHealth(uint track) => OnTrackHealth?.Invoke(track);
        public void SetAudioRecoveryCutoff(long cutoffPtsUs) { }
        public void SetAudioRecoveryBootstrap(bool initial) { }
        public void SetRecoveryKey(long keyPtsUs) { }
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token)
        {
            if (configuration.Track == 1) DecodedRecoveryKeyPtsUs = PresentedRecoveryKeyPtsUs = null;
            Configured.Enqueue((configuration.Track, configuration.Generation, midstream));
            return ValueTask.CompletedTask;
        }
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) =>
            throw new InvalidOperationException("Tracks must be configured independently.");
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken token) =>
            throw new InvalidOperationException("Recovery configuration required.");
        public ValueTask PresentAsync(Packet media, CancellationToken token)
        {
            Presented.Enqueue(media);
            if (media.Track == 1 && EmitVideoProof)
                DecodedRecoveryKeyPtsUs = PresentedRecoveryKeyPtsUs = media.PtsUs;
            if (media.Track == 1) PresentedVideo.TrySetResult();
            if (media.Track == 2) PresentedAudio.TrySetResult();
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Factory : IPlaybackFactory
    {
        public string Description => "V4 receiver test";
        public bool SupportsStreamRecovery => true;
        public bool SupportsIndependentVideoClock => true;
        public bool SupportsEstimatedAudioLed => true;
        public bool SupportsWindowsEstimatedAudioLed => true;
        public bool SupportsAudioOnly => true;
        public bool SupportsVideoRotation { get; init; } = true;
        public OptionalFeatureCapabilities OptionalFeatures { get; init; } = OptionalFeatureCapabilities.None;
        public HdrReceiverCapabilities HdrCapabilities { get; init; } = HdrReceiverCapabilities.None;
        public Playback Playback { get; init; } = new();
        public int OpenCalls { get; private set; }
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token)
        {
            OpenCalls++;
            return ValueTask.FromResult<IPlayback>(Playback);
        }
    }

    private sealed class PausedReadyStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (buffer.Length == Wire.HeaderSize && buffer.Span[..4].SequenceEqual("SCPY"u8) &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buffer.Span[6..]) == (ushort)PacketType.StreamReady &&
                Interlocked.Increment(ref writes) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            await base.WriteAsync(buffer, token);
        }
    }

    private static Packet Hello(bool? videoRotation = null, bool audioOnly = false)
    {
        var body = JsonData.Object(("role", "sender"), ("name", "V4 test"), ("versions", JsonData.Value(new[] { 4 })),
            ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
            ("uncappedFps", true), ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        if (videoRotation is { } offered) body["videoRotation"] = offered;
        if (audioOnly) body["audioOnlyVersion"] = 1;
        return Packet.Control(PacketType.Hello, 0, body);
    }

    private static async Task<TcpClient> Connect(ReceiverServer server, CancellationToken token)
    {
        var client = new TcpClient();
        try { await client.ConnectAsync(IPAddress.Loopback, server.Port, token); return client; }
        catch { client.Dispose(); throw; }
    }

    private static async Task<string> StartSession(TcpClient control, CancellationToken token, bool rotationSupported = true,
        string audioCodec = "raw", bool windowsEstimatedAudioLed = false)
    {
        var stream = control.GetStream();
        var offer = Hello(videoRotation: true);
        if (windowsEstimatedAudioLed)
        {
            var body = JsonSerializer.SerializeToNode(offer.Object())!.AsObject();
            body["windowsEstimatedAudioLedPresentationVersion"] = 2;
            offer = Packet.Control(PacketType.Hello, 0, body);
        }
        await Wire.WriteAsync(stream, offer, token);
        var hello = await Wire.ReadAsync(stream, token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.Equal(4, Assert.Single(hello.Object().GetProperty("versions").EnumerateArray()).GetInt32());
        Assert.True(JsonObject.Boolean(hello.Object(), "streamRecovery"));
        Assert.Equal(2, JsonObject.Number(hello.Object(), "streamRecoveryVersion"));
        Assert.Equal(1, JsonObject.Number(hello.Object(), "videoClockVersion"));
        Assert.Equal(rotationSupported, hello.Object().TryGetProperty("videoRotation", out var rotation) && rotation.GetBoolean());
        Assert.False(hello.Object().TryGetProperty("audioOnlyVersion", out _));
        if (windowsEstimatedAudioLed) VideoClockProtocol.RequireWindowsAcknowledgement(hello.Object(), true);
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings(audioCodec: audioCodec))!.AsObject();
        request["video"]!["maxSize"] = 640;
        if (windowsEstimatedAudioLed) request["videoClock"] = VideoClockProtocol.WindowsEstimatedSelection;
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 9, request), token);
        var accepted = await Wire.ReadAsync(stream, token);
        Assert.Equal(PacketType.SessionAccept, accepted.Type);
        ReceiverOptionProtocol.RequireAcknowledgement(accepted.Object(), new(false, 250, 250));
        return JsonObject.Text(accepted.Object(), "mediaToken", 64);
    }

    [Fact]
    public async Task WindowsEstimatedV2NegotiatesWithoutSelectingAndroidIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback,
            clockTestDiagnostics: diagnostics);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var offer = JsonSerializer.SerializeToNode(Hello().Object())!.AsObject();
        offer["windowsEstimatedAudioLedPresentationVersion"] = 2;
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Hello, 0, offer), timeout.Token);
        var hello = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        VideoClockProtocol.RequireWindowsAcknowledgement(hello.Object(), true);
        Assert.False(VideoClockProtocol.EstimatedCapability(hello.Object()));
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        request["videoClock"] = VideoClockProtocol.WindowsEstimatedSelection;
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.SessionRequest, 9, request), timeout.Token);
        Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Stop, 9,
            JsonData.Object(("reason", "test"))), timeout.Token);
        Assert.Equal(PacketType.SessionEnd, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        Assert.True(diagnostics.TryRead(out var observation));
        Assert.Equal(VideoClockProtocol.WindowsEstimatedProfile, observation!.Profile);
        Assert.Equal(2, observation.WindowsEstimatedVersion);
        Assert.Null(observation.EstimatedVersion);
        Assert.Equal(2, observation.RecoveryVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetiredWindowsOfferOrSelectionCannotReachPlayback(bool retiredOffer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var offer = JsonSerializer.SerializeToNode(Hello().Object())!.AsObject();
        offer["windowsEstimatedAudioLedPresentationVersion"] = retiredOffer ? 1 : 2;
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Hello, 0, offer), timeout.Token);
        var hello = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.Equal(!retiredOffer, VideoClockProtocol.WindowsEstimatedCapability(hello.Object()));
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        request["videoClock"] = VideoClockProtocol.WindowsEstimatedSelection;
        if (!retiredOffer)
            request["videoClock"]!["sourceTiming"] = "windows-wgc-process-loopback-estimated-pcm-v1";
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.SessionRequest, 9, request), timeout.Token);
        var reply = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, reply.Type);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(reply.Object(), "code"));
        Assert.Equal(0, factory.OpenCalls);
    }

    [Theory]
    [InlineData("av1", false, false, true)]
    [InlineData("av1", false, true, false)]
    [InlineData("av1", false, true, true)]
    [InlineData("h265", true, false, true)]
    [InlineData("h265", true, true, false)]
    [InlineData("h265", true, true, true)]
    public async Task WindowsCombinationIntersectionMustReachTheActualPlaybackBeforeAcceptance(
        string codec, bool hdr, bool offered, bool playbackSupport)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var feature = hdr ? VideoClockProtocol.WindowsHevcHdr10 : VideoClockProtocol.WindowsAv1Sdr;
        var factory = new Factory
        {
            OptionalFeatures = VideoClockProtocol.WindowsCombinations,
            HdrCapabilities = new(true, false, true),
            Playback = new() { OptionalFeatures = playbackSupport ? new(feature) : OptionalFeatureCapabilities.None }
        };
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var stream = control.GetStream();
        var hello = JsonSerializer.SerializeToNode(Hello().Object())!.AsObject();
        hello["windowsEstimatedAudioLedPresentationVersion"] = 2;
        hello["hdrVideoVersion"] = 1;
        if (offered) hello["optionalFeatures"] = new OptionalFeatureCapabilities(feature).WireValue;
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, hello), timeout.Token);
        var acknowledgement = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(PacketType.Hello, acknowledgement.Type);
        VideoClockProtocol.RequireWindowsAcknowledgement(acknowledgement.Object(), true);
        var negotiated = OptionalFeatureProtocol.Capabilities(acknowledgement.Object());
        Assert.Equal(offered, negotiated.Supports(feature));
        Assert.False(negotiated.Supports(hdr ? VideoClockProtocol.WindowsAv1Sdr : VideoClockProtocol.WindowsHevcHdr10));
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        request["video"]!["codec"] = codec;
        request["videoClock"] = VideoClockProtocol.WindowsEstimatedSelection;
        HdrVideoProtocol.AddFormat(request, new(hdr));
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 9, request), timeout.Token);
        var reply = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(offered ? 1 : 0, factory.OpenCalls);
        if (offered && playbackSupport)
        {
            Assert.Equal(PacketType.SessionAccept, reply.Type);
            Assert.True(OptionalFeatureProtocol.SessionCapabilities(reply.Object(), negotiated).Supports(feature));
            Assert.Equal(hdr, HdrVideoProtocol.Format(reply.Object()).Hdr10);
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 9,
                JsonData.Object(("reason", "test"))), timeout.Token);
            Assert.Equal(PacketType.SessionEnd, (await ReadControl(stream, timeout.Token)).Type);
        }
        else
        {
            Assert.Equal(PacketType.Reject, reply.Type);
            Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(reply.Object(), "code"));
        }
        control.Dispose();
        if (offered) await factory.Playback.Disposed.Task.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task AndroidEstimatedAudioLedV2NegotiatesThroughProductionControl()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback,
            clockTestDiagnostics: diagnostics);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var offer = JsonSerializer.SerializeToNode(Hello().Object())!.AsObject();
        offer["estimatedAudioLedPresentationVersion"] = 2;
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Hello, 0, offer), timeout.Token);
        var hello = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.True(VideoClockProtocol.EstimatedCapability(hello.Object(), acknowledgement: true));
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        request["videoClock"] = VideoClockProtocol.EstimatedSelection;
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.SessionRequest, 9, request), timeout.Token);
        Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Stop, 9,
            JsonData.Object(("reason", "test"))), timeout.Token);
        Assert.Equal(PacketType.SessionEnd, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        Assert.True(diagnostics.TryRead(out var observation));
        Assert.NotNull(observation);
        Assert.Equal(ReceiverClockTestEventKind.Negotiated, observation.Kind);
        Assert.Equal(VideoClockProtocol.EstimatedProfile, observation.Profile);
        Assert.Equal(1, observation.SelectedVersion);
        Assert.Equal(1, observation.VideoClockVersion);
        Assert.Equal(2, observation.EstimatedVersion);
        Assert.Equal(2, observation.RecoveryVersion);
        Assert.False(diagnostics.TryRead(out _));
    }

    [Fact]
    public async Task DeepUnknownSessionRequestOptionsDoNotUseTelemetryDepthLimit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
        request["unknownOption"] = JsonNode.Parse(
            new string('[', 18) + "0" + new string(']', 18));
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.SessionRequest, 9, request), timeout.Token);
        var accepted = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.SessionAccept, accepted.Type);
        Assert.False(accepted.Object().TryGetProperty("sessionTelemetry", out _));
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Stop, 9,
            JsonData.Object(("reason", "test"))), timeout.Token);
        Assert.Equal(PacketType.SessionEnd, (await ReadControl(control.GetStream(), timeout.Token)).Type);
    }

    [Fact]
    public async Task EarlyCompressedMediaWaitsForControlCommitWithoutBlockingControl()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token, audioCodec: "opus");
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        var configuration = QueueAndTrackTests.Configuration(2, codec: "opus") with { Session = 9 };
        var body = JsonSerializer.SerializeToNode(configuration.Object())!.AsObject();
        body["audioRecovery"] = "deferred-v1";
        await Wire.WriteAsync(audio.GetStream(), configuration with { Payload = JsonData.Bytes(body) }, timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        var nonce = JsonObject.Text(ready.Object(), "readyNonce");
        var first = new Packet(PacketType.AudioPacket, 9, 2, 1, 100_000, 0, [0xf8, 0xff, 0xfe]);
        await Wire.WriteAsync(audio.GetStream(), first, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
            JsonData.Object(("nonce", 17))), timeout.Token);
        Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        Assert.Empty(factory.Playback.Presented);
        var commit = new Packet(PacketType.AudioRecoveryCommit, 9, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1), ("readyNonce", nonce),
                ("recoveryPtsUs", "100000"), ("bootstrap", "initial"))));
        await Wire.WriteAsync(control.GetStream(), commit, timeout.Token);
        await factory.Playback.PresentedAudio.Task.WaitAsync(timeout.Token);
        Assert.Equal(first.PtsUs, Assert.Single(factory.Playback.Presented).PtsUs);
    }

    [Fact]
    public async Task ExpiredWindowsAudioCommitLeavesControlAndVideoAliveWithAudioOnlyTimeout()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback,
            enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token, audioCodec: "opus", windowsEstimatedAudioLed: true);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        var body = WindowsVideoClockProfileTests.Configuration("opus");
        body["incarnation"] = 1;
        var config = QueueAndTrackTests.Configuration(2, codec: "opus") with
        {
            Session = 9, Payload = JsonSerializer.SerializeToUtf8Bytes(body)
        };
        await Wire.WriteAsync(audio.GetStream(), config, timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var recovery = (RecoveryPlayback)connection.GetType().GetField("playbackForMedia", flags)!.GetValue(connection)!;
        Assert.True(recovery.RetireLane(2, 1));
        await recovery.TrackRetirementCompletion(2).WaitAsync(timeout.Token);
        using var replacement = await Connect(server, timeout.Token);
        await Wire.WriteAsync(replacement.GetStream(), MediaHello(ownerToken, incarnation: 2), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(replacement.GetStream(), timeout.Token)).Type);
        body["incarnation"] = 2;
        await Wire.WriteAsync(replacement.GetStream(), config with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) }, timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(recovery)!;
        var track = tracks.GetValue(1)!;
        lock (track.GetType().GetField("Gate")!.GetValue(track)!)
        {
            var deadline = (RecoveryDeadline)track.GetType().GetField("Deadline")!.GetValue(track)!;
            typeof(RecoveryDeadline).GetField("started", flags)!.SetValue(deadline, Environment.TickCount64 - 10_000);
        }
        await Wire.WriteAsync(control.GetStream(), new(PacketType.AudioRecoveryCommit, 9, 2, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 2),
                ("readyNonce", JsonObject.Text(ready.Object(), "readyNonce")),
                ("recoveryPtsUs", "4993507"), ("bootstrap", "initial")))), timeout.Token);
        var error = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Error, error.Type);
        Assert.Equal("TIMEOUT", JsonObject.Text(error.Object(), "code"));
        Assert.False(JsonObject.Boolean(error.Object(), "fatal"));
        Assert.Equal(2, JsonObject.Number(error.Object(), "track"));
        Assert.Equal(2, JsonObject.Number(error.Object(), "incarnation"));
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
            JsonData.Object(("nonce", 53))), timeout.Token);
        Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(video.GetStream(), VideoConfiguration(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(video.GetStream(), VideoFrame(), timeout.Token);
        await factory.Playback.PresentedVideo.Task.WaitAsync(timeout.Token);
        Assert.DoesNotContain(factory.Playback.Presented, packet => packet.Track == 2);
    }

    [Fact]
    public async Task ExpiredAudioReadySettlementLeavesControlAndVideoAlive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback,
            enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token, audioCodec: "opus", windowsEstimatedAudioLed: true);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        var body = WindowsVideoClockProfileTests.Configuration("opus");
        body["incarnation"] = 1;
        var config = QueueAndTrackTests.Configuration(2, codec: "opus") with
        {
            Session = 9, Payload = JsonSerializer.SerializeToUtf8Bytes(body)
        };
        await Wire.WriteAsync(audio.GetStream(), config, timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var recovery = (RecoveryPlayback)connection.GetType().GetField("playbackForMedia", flags)!.GetValue(connection)!;
        Assert.True(recovery.RetireLane(2, 1));
        await recovery.TrackRetirementCompletion(2).WaitAsync(timeout.Token);
        using var replacement = await Connect(server, timeout.Token);
        await Wire.WriteAsync(replacement.GetStream(), MediaHello(ownerToken, incarnation: 2), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(replacement.GetStream(), timeout.Token)).Type);
        var transport = (TcpClient)connection.GetType().GetField("client", flags)!.GetValue(connection)!;
        using var stream = new PausedReadyStream(transport.Client);
        connection.GetType().GetField("stream", flags)!.SetValue(connection, stream);
        try
        {
            body["incarnation"] = 2;
            await Wire.WriteAsync(replacement.GetStream(), config with { Payload = JsonSerializer.SerializeToUtf8Bytes(body) }, timeout.Token);
            await stream.Entered.Task.WaitAsync(timeout.Token);
            var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(recovery)!;
            var track = tracks.GetValue(1)!;
            lock (track.GetType().GetField("Gate")!.GetValue(track)!)
            {
                var deadline = (RecoveryDeadline)track.GetType().GetField("Deadline")!.GetValue(track)!;
                typeof(RecoveryDeadline).GetField("started", flags)!.SetValue(deadline, Environment.TickCount64 - 10_000);
            }
            stream.Release.TrySetResult();
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            var error = await ReadControl(control.GetStream(), timeout.Token);
            Assert.Equal(PacketType.Error, error.Type);
            Assert.Equal("TIMEOUT", JsonObject.Text(error.Object(), "code"));
            Assert.False(JsonObject.Boolean(error.Object(), "fatal"));
            Assert.Equal(2, JsonObject.Number(error.Object(), "track"));
            await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
                JsonData.Object(("nonce", 61))), timeout.Token);
            Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            using var video = await Connect(server, timeout.Token);
            await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
            await Wire.WriteAsync(video.GetStream(), VideoConfiguration(), timeout.Token);
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            await Wire.WriteAsync(video.GetStream(), VideoFrame(), timeout.Token);
            await factory.Playback.PresentedVideo.Task.WaitAsync(timeout.Token);
            Assert.DoesNotContain(factory.Playback.Presented, packet => packet.Track == 2);
            Assert.False(factory.Playback.Disposed.Task.IsCompleted);
        }
        finally { stream.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AudioWaitFailureClaimOrdersAgainstVideoRetirementAfterSocketCurrentCheck(
        bool retirementFirst, bool expiredVideoBudget)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        factory.Playback.IsVideoWaitingForAudio = true;
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback,
            enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token, windowsEstimatedAudioLed: true);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(video.GetStream(), VideoConfiguration(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var recovery = (RecoveryPlayback)connection.GetType().GetField("playbackForMedia", flags)!.GetValue(connection)!;
        var channel = ((Array)connection.GetType().GetField("mediaChannels", flags)!.GetValue(connection)!).GetValue(0)!;
        var packet = VideoFrame();
        await recovery.WaitForReadyPublicationAsync(packet, 1, timeout.Token);
        Assert.True(recovery.Admit(packet, 1));
        var error = (ProtocolException)typeof(RecoveryPlayback).GetMethod("AdmissionError", flags)!
            .Invoke(recovery, [packet, new ProtocolException("bounded queue admission", "CONGESTION")])!;
        Assert.True((bool)connection.GetType().GetMethod("IsCurrentMediaLane", flags)!.Invoke(connection, [channel])!);
        if (retirementFirst)
        {
            Assert.True(recovery.RetireLane(1, 1));
            await recovery.TrackRetirementCompletion(1).WaitAsync(timeout.Token);
        }
        Task<bool> failure;
        if (expiredVideoBudget)
        {
            var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(recovery)!;
            var track = tracks.GetValue(0)!;
            lock (track.GetType().GetField("Gate")!.GetValue(track)!)
            {
                track.GetType().GetField("Established")!.SetValue(track, true);
                var deadline = (RecoveryDeadline)track.GetType().GetField("Deadline")!.GetValue(track)!;
                typeof(RecoveryDeadline).GetField("started", flags)!.SetValue(deadline, Environment.TickCount64 - 10_000);
                failure = (Task<bool>)connection.GetType().GetMethod("FailAudioWaitAdmissionAsync", flags)!
                    .Invoke(connection, [recovery, error, channel])!;
            }
        }
        else failure = (Task<bool>)connection.GetType().GetMethod("FailAudioWaitAdmissionAsync", flags)!
            .Invoke(connection, [recovery, error, channel])!;
        if (retirementFirst)
        {
            Assert.False(await failure.WaitAsync(timeout.Token));
            Assert.Equal(0, (int)connection.GetType().GetField("failing", flags)!.GetValue(connection)!);
            using var replacement = await Connect(server, timeout.Token);
            await Wire.WriteAsync(replacement.GetStream(), MediaHello(ownerToken, "video", incarnation: 2), timeout.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(replacement.GetStream(), timeout.Token)).Type);
            await Wire.WriteAsync(replacement.GetStream(), VideoConfiguration(incarnation: 2), timeout.Token);
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
                JsonData.Object(("nonce", 59))), timeout.Token);
            Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        }
        else
        {
            var fatal = await ReadControl(control.GetStream(), timeout.Token);
            Assert.Equal(PacketType.Error, fatal.Type);
            Assert.Equal(expiredVideoBudget ? "TIMEOUT" : "INTERNAL", JsonObject.Text(fatal.Object(), "code"));
            if (expiredVideoBudget)
                Assert.Equal("Video recovery exceeded its original ten-second deadline", JsonObject.Text(fatal.Object(), "message"));
            Assert.True(JsonObject.Boolean(fatal.Object(), "fatal"));
            Assert.True(await failure.WaitAsync(timeout.Token));
            await factory.Playback.Disposed.Task.WaitAsync(timeout.Token);
        }
    }

    private static Packet MediaHello(string token, string channel = "audio", int incarnation = 1) => Packet.Control(PacketType.Hello, 9,
        JsonData.Object(("role", "media"), ("channel", channel), ("token", token), ("incarnation", incarnation)));

    private static Packet VideoConfiguration(uint generation = 1, int incarnation = 1) =>
        new(PacketType.StreamConfig, 9, 1, generation, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", incarnation), ("codec", "h264"), ("width", 640),
                ("height", 480), ("csd", JsonData.Value(new[] { "AAAAAWdCAB70BQHtAAAAAWiA" })))));

    private static Packet VideoFrame(long pts = 0, uint generation = 1) =>
        new(PacketType.VideoFrame, 9, 1, generation, pts, 1, Convert.FromHexString("000000016588"));

    private static async Task<Packet> ReadControl(NetworkStream stream, CancellationToken token)
    {
        while (true)
        {
            var packet = await Wire.ReadAsync(stream, token);
            if (packet.Type != PacketType.Ping) return packet;
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Pong, packet.Session,
                JsonData.Object(("nonce", JsonObject.Number(packet.Object(), "nonce")))), token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VideoAggregateExpiryClosesControlAndAudioWithAttachedOrDetachedVideo(bool detached)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { },
            bindAddress: IPAddress.Loopback, enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        foreach (var (client, channel) in new[] { (video, "video"), (audio, "audio") })
        {
            await Wire.WriteAsync(client.GetStream(), MediaHello(ownerToken, channel), timeout.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(client.GetStream(), timeout.Token)).Type);
        }
        var configuration = new Packet(PacketType.StreamConfig, 9, 1, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1), ("codec", "h264"), ("width", 640), ("height", 480),
                ("csd", JsonData.Value(new[] { "AAAAAWdCAB70BQHtAAAAAWiA" })))));
        await Wire.WriteAsync(video.GetStream(), configuration, timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 }, timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), new(PacketType.AudioPacket, 9, 2, 1, 100_000, 0, new byte[1920]), timeout.Token);
        await factory.Playback.PresentedAudio.Task.WaitAsync(timeout.Token);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var recovery = (RecoveryPlayback)connection.GetType().GetField("playbackForMedia", flags)!.GetValue(connection)!;
        var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(recovery)!;
        var track = tracks.GetValue(0)!;
        factory.Playback.EmitVideoProof = true;
        await Wire.WriteAsync(video.GetStream(), new(PacketType.VideoFrame, 9, 1, 1, 0, 1,
            Convert.FromHexString("000000016588")), timeout.Token);
        Assert.Equal(StreamRecovery.Key, JsonObject.Text((await ReadControl(control.GetStream(), timeout.Token)).Object(), "state"));
        Assert.Equal(StreamRecovery.Complete, JsonObject.Text((await ReadControl(control.GetStream(), timeout.Token)).Object(), "state"));
        Task? proof;
        lock (track.GetType().GetField("Gate")!.GetValue(track)!)
            proof = (Task?)track.GetType().GetField("Proof")!.GetValue(track);
        if (proof is not null) await proof.WaitAsync(timeout.Token);
        Assert.False(recovery.State.VideoRecovering);
        factory.Playback.EmitVideoProof = false;
        await Wire.WriteAsync(video.GetStream(), configuration with { Generation = 2 }, timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        lock (track.GetType().GetField("Gate")!.GetValue(track)!)
        {
            if (detached) Assert.True(recovery.RetireLane(1, 1));
            var deadline = (RecoveryDeadline)track.GetType().GetField("Deadline")!.GetValue(track)!;
            typeof(RecoveryDeadline).GetField("started", flags)!.SetValue(deadline, Environment.TickCount64 - 10_000);
        }
        var failure = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Error, failure.Type);
        Assert.Equal((0u, 0u), (failure.Track, failure.Generation));
        Assert.Equal("TIMEOUT", JsonObject.Text(failure.Object(), "code"));
        Assert.Equal("Video recovery exceeded its original ten-second deadline", JsonObject.Text(failure.Object(), "message"));
        Assert.True(JsonObject.Boolean(failure.Object(), "fatal"));
        Assert.Equal(3, failure.Object().EnumerateObject().Count());
        await factory.Playback.Disposed.Task.WaitAsync(timeout.Token);
        Assert.Equal(0, await audio.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.Equal(0, await video.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.Equal(0, await control.GetStream().ReadAsync(new byte[1], timeout.Token));
    }

    [Fact]
    public async Task InitialVideoReaderTimeoutRetiresOnlyTheAttemptAndAllowsLaneRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        foreach (var (client, channel) in new[] { (video, "video"), (audio, "audio") })
        {
            await Wire.WriteAsync(client.GetStream(), MediaHello(ownerToken, channel), timeout.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(client.GetStream(), timeout.Token)).Type);
        }

        await Wire.WriteAsync(video.GetStream(), VideoConfiguration(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 },
            timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var recovery = (RecoveryPlayback)connection.GetType().GetField("playbackForMedia", flags)!.GetValue(connection)!;
        var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(recovery)!;
        var track = tracks.GetValue(0)!;
        var startup = track.GetType().GetField("Startup", flags)!.GetValue(track)!;
        typeof(RecoveryDeadline).GetField("started", flags)!.SetValue(startup, Environment.TickCount64 - 10_000);
        await Wire.WriteAsync(video.GetStream(), VideoFrame(), timeout.Token);

        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
            JsonData.Object(("nonce", 29))), timeout.Token);
        while (true)
        {
            var response = await ReadControl(control.GetStream(), timeout.Token);
            Assert.NotEqual(PacketType.Error, response.Type);
            if (response.Type == PacketType.Pong)
            {
                Assert.Equal(29, JsonObject.Number(response.Object(), "nonce"));
                break;
            }
        }

        await Wire.WriteAsync(audio.GetStream(), new(PacketType.AudioPacket, 9, 2, 1, 100_000, 0,
            new byte[1920]), timeout.Token);
        await factory.Playback.PresentedAudio.Task.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await video.GetStream().ReadExactlyAsync(new byte[1], timeout.Token));

        using var replacementVideo = await Connect(server, timeout.Token);
        await Wire.WriteAsync(replacementVideo.GetStream(), MediaHello(ownerToken, "video", incarnation: 2),
            timeout.Token);
        Assert.Equal(PacketType.Hello,
            (await Wire.ReadAsync(replacementVideo.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(replacementVideo.GetStream(), VideoConfiguration(2, 2), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
    }

    [Fact]
    public async Task EstablishedVideoReaderExpiryKeepsCanonicalFatalErrorContract()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback,
            enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        factory.Playback.EmitVideoProof = true;
        await Wire.WriteAsync(video.GetStream(), VideoConfiguration(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(video.GetStream(), VideoFrame(), timeout.Token);
        Assert.Equal(StreamRecovery.Key, JsonObject.Text((await ReadControl(control.GetStream(), timeout.Token)).Object(), "state"));
        Assert.Equal(StreamRecovery.Complete, JsonObject.Text((await ReadControl(control.GetStream(), timeout.Token)).Object(), "state"));
        await Wire.WriteAsync(video.GetStream(), VideoConfiguration(2), timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var connection = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
        var recovery = (RecoveryPlayback)connection.GetType().GetField("playbackForMedia", flags)!.GetValue(connection)!;
        var tracks = (Array)typeof(RecoveryPlayback).GetField("tracks", flags)!.GetValue(recovery)!;
        var track = tracks.GetValue(0)!;
        var deadline = (RecoveryDeadline)track.GetType().GetField("Deadline", flags)!.GetValue(track)!;
        typeof(RecoveryDeadline).GetField("started", flags)!.SetValue(deadline, Environment.TickCount64 - 10_000);
        await Wire.WriteAsync(video.GetStream(), VideoFrame(generation: 2), timeout.Token);
        var failure = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Error, failure.Type);
        Assert.Equal((9L, 0u, 0u, -1L, 0u),
            (failure.Session, failure.Track, failure.Generation, failure.PtsUs, failure.Flags));
        Assert.Equal("TIMEOUT", JsonObject.Text(failure.Object(), "code"));
        Assert.Equal("Video recovery exceeded its original ten-second deadline",
            JsonObject.Text(failure.Object(), "message", 256));
        Assert.True(JsonObject.Boolean(failure.Object(), "fatal"));
        Assert.Equal(3, failure.Object().EnumerateObject().Count());
    }

    [Fact]
    public async Task LocalMediaRetirementLeavesControlAndSiblingAudioUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        foreach (var (client, channel) in new[] { (video, "video"), (audio, "audio") })
        {
            await Wire.WriteAsync(client.GetStream(), MediaHello(ownerToken, channel), timeout.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(client.GetStream(), timeout.Token)).Type);
        }
        await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 }, timeout.Token);
        Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = typeof(ReceiverServer).GetField("gate", flags)!.GetValue(server)!;
        lock (gate)
        {
            var owner = typeof(ReceiverServer).GetField("active", flags)!.GetValue(server)!;
            var channels = (Array)owner.GetType().GetField("mediaChannels", flags)!.GetValue(owner)!;
            var retired = channels.GetValue(0)!;
            retired.GetType().GetMethod("Abort")!.Invoke(retired, null);
            // Hold admission while checking the cancelled lane, before its reader removes it.
            Assert.False((bool)owner.GetType().GetMethod("IsCurrentMediaLane", flags)!.Invoke(owner, [retired])!);
        }

        await Wire.WriteAsync(audio.GetStream(), new(PacketType.AudioPacket, 9, 2, 1, 100_000, 0, new byte[1920]), timeout.Token);
        await factory.Playback.PresentedAudio.Task.WaitAsync(timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9,
            JsonData.Object(("nonce", 23))), timeout.Token);
        Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        Assert.False(factory.Playback.Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task V4ConfiguresAudioBeforeVideoAndReconfiguresOnReplacementLane()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        var ack = await Wire.ReadAsync(audio.GetStream(), timeout.Token);
        Assert.Equal("audio", JsonObject.Text(ack.Object(), "channel"));
        Assert.Equal(1, JsonObject.Number(ack.Object(), "incarnation"));
        var first = QueueAndTrackTests.Configuration(2) with { Session = 9 };
        await Wire.WriteAsync(audio.GetStream(), first, timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal((PacketType.StreamReady, 2u, 1u), (ready.Type, ready.Track, ready.Generation));
        Assert.Equal(1, JsonObject.Number(ready.Object(), "incarnation"));
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal("video", JsonObject.Text(
            (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Object(), "channel"));
        using var audio2 = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio2.GetStream(), MediaHello(ownerToken, incarnation: 2), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio2.GetStream(), timeout.Token)).Type);
        var second = QueueAndTrackTests.Configuration(2, 2) with { Session = 9 };
        var body = JsonSerializer.SerializeToNode(second.Object())!.AsObject();
        body["incarnation"] = 2;
        body["recoveryPtsUs"] = "100000";
        second = second with { Payload = JsonData.Bytes(body) };
        await Wire.WriteAsync(audio2.GetStream(), second, timeout.Token);
        ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal((PacketType.StreamReady, 2u, 2u), (ready.Type, ready.Track, ready.Generation));
        Assert.Equal(2, JsonObject.Number(ready.Object(), "incarnation"));
        Assert.Equal(new[] { (2u, 1u, false), (2u, 2u, true) }, factory.Playback.Configured.ToArray());
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Stop, 9, JsonData.Object(("reason", "test"))),
            timeout.Token);
        Assert.Equal(PacketType.SessionEnd, (await ReadControl(control.GetStream(), timeout.Token)).Type);
        Assert.True(factory.Playback.Disposed.Task.IsCompletedSuccessfully);
        Assert.Equal(0, await audio.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.Equal(0, await audio2.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.Equal(0, await video.GetStream().ReadAsync(new byte[1], timeout.Token));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task BlockedNativeHealthDoesNotBlockSiblingHealthOrSessionDeadlineAndRetirementJoinsIt(uint blockedTrack)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedChecks = 0;
        var diagnosticCalls = 0;
        var factory = new Factory();
        factory.Playback.OnDiagnostics = () =>
        {
            Interlocked.Increment(ref diagnosticCalls);
            release.Task.GetAwaiter().GetResult();
            return "Blocked native diagnostics";
        };
        factory.Playback.OnTrackHealth = track =>
        {
            if (track == blockedTrack)
            {
                Interlocked.Increment(ref blockedChecks);
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            else if (entered.Task.IsCompleted) siblingChecked.TrySetResult();
        };
        await using var server = new ReceiverServer("Test", factory, _ => { },
            bindAddress: IPAddress.Loopback, enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        try
        {
            foreach (var (client, channel) in new[] { (video, "video"), (audio, "audio") })
            {
                await Wire.WriteAsync(client.GetStream(), MediaHello(ownerToken, channel), timeout.Token);
                Assert.Equal(PacketType.Hello,
                    (await Wire.ReadAsync(client.GetStream(), timeout.Token)).Type);
            }
            var videoConfiguration = new Packet(PacketType.StreamConfig, 9, 1, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("incarnation", 1), ("codec", "h264"), ("width", 640), ("height", 480),
                    ("csd", JsonData.Value(new[] { "AAAAAWdCAB70BQHtAAAAAWiA" })))));
            await Wire.WriteAsync(video.GetStream(), videoConfiguration, timeout.Token);
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 },
                timeout.Token);
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            await entered.Task.WaitAsync(timeout.Token);
            await siblingChecked.Task.WaitAsync(timeout.Token);
            Assert.Equal(1, Volatile.Read(ref blockedChecks));
            var connection = typeof(ReceiverServer).GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;
            connection.GetType().GetField("lastInput", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(connection, Environment.TickCount64 - 20_000);
            var failure = await ReadControl(control.GetStream(), timeout.Token);
            Assert.Equal(PacketType.Error, failure.Type);
            Assert.Equal("TIMEOUT", JsonObject.Text(failure.Object(), "code"));
            Assert.Equal(0, Volatile.Read(ref diagnosticCalls));
            Assert.False(factory.Playback.Disposed.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await factory.Playback.Disposed.Task.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task RetiredHealthFailureIsIgnoredAndCurrentHealthFailureRetiresOnlyAudio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCurrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var factory = new Factory();
        factory.Playback.OnTrackHealth = track =>
        {
            if (track != 2) return;
            if (Interlocked.Increment(ref checks) == 1)
            {
                entered.TrySetResult();
                releaseOld.Task.GetAwaiter().GetResult();
                throw new IOException("Retired audio health failure");
            }
            replacementChecked.TrySetResult();
            releaseCurrent.Task.GetAwaiter().GetResult();
            throw new IOException("Current audio health failure");
        };
        await using var server = new ReceiverServer("Test", factory, _ => { },
            bindAddress: IPAddress.Loopback, enableSessionTelemetry: false);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var video = await Connect(server, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        try
        {
            foreach (var (client, channel) in new[] { (video, "video"), (audio, "audio") })
            {
                await Wire.WriteAsync(client.GetStream(), MediaHello(ownerToken, channel), timeout.Token);
                Assert.Equal(PacketType.Hello,
                    (await Wire.ReadAsync(client.GetStream(), timeout.Token)).Type);
            }
            var videoConfiguration = new Packet(PacketType.StreamConfig, 9, 1, 1, -1, 0,
                JsonData.Bytes(JsonData.Object(("incarnation", 1), ("codec", "h264"), ("width", 640), ("height", 480),
                    ("csd", JsonData.Value(new[] { "AAAAAWdCAB70BQHtAAAAAWiA" })))));
            await Wire.WriteAsync(video.GetStream(), videoConfiguration, timeout.Token);
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 },
                timeout.Token);
            Assert.Equal(PacketType.StreamReady, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            await entered.Task.WaitAsync(timeout.Token);
            using var audio2 = await Connect(server, timeout.Token);
            await Wire.WriteAsync(audio2.GetStream(), MediaHello(ownerToken, incarnation: 2), timeout.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio2.GetStream(), timeout.Token)).Type);
            var replacement = QueueAndTrackTests.Configuration(2, 2) with { Session = 9 };
            var body = JsonSerializer.SerializeToNode(replacement.Object())!.AsObject();
            body["incarnation"] = 2;
            body["recoveryPtsUs"] = "100000";
            await Wire.WriteAsync(audio2.GetStream(), replacement with { Payload = JsonData.Bytes(body) }, timeout.Token);
            releaseOld.TrySetResult();
            var ready = await ReadControl(control.GetStream(), timeout.Token);
            Assert.Equal((PacketType.StreamReady, 2u, 2u), (ready.Type, ready.Track, ready.Generation));
            await replacementChecked.Task.WaitAsync(timeout.Token);
            releaseCurrent.TrySetResult();
            Assert.Equal(0, await audio2.GetStream().ReadAsync(new byte[1], timeout.Token));
            await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9, JsonData.Object(("nonce", 3))), timeout.Token);
            Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
            Assert.False(factory.Playback.Disposed.Task.IsCompleted);
        }
        finally
        {
            releaseOld.TrySetResult();
            releaseCurrent.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RotationOfferControlsAckAndFrameAdmission(bool supported)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var factory = new Factory { SupportsVideoRotation = supported };
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token, supported);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        var config = new Packet(PacketType.StreamConfig, 9, 1, 1, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1), ("codec", "h264"), ("width", 640), ("height", 480),
                ("csd", JsonData.Value(new[] { "AAAAAWdCAB70BQHtAAAAAWiA" })))));
        await Wire.WriteAsync(video.GetStream(), config, timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal((PacketType.StreamReady, 1u, 1u), (ready.Type, ready.Track, ready.Generation));
        var frame = new Packet(PacketType.VideoFrame, 9, 1, 1, 1_000_000, 3,
            Convert.FromHexString("000000016588"));
        await Wire.WriteAsync(video.GetStream(), frame, timeout.Token);
        if (supported)
        {
            await factory.Playback.PresentedVideo.Task.WaitAsync(timeout.Token);
            var presented = Assert.Single(factory.Playback.Presented);
            Assert.Equal(90, presented.VideoRotationDegrees);
            Assert.Equal(frame.PtsUs, presented.PtsUs);
        }
        else
        {
            var error = await ReadControl(control.GetStream(), timeout.Token);
            Assert.Equal(PacketType.Error, error.Type);
            Assert.Equal("PROTOCOL", JsonObject.Text(error.Object(), "code"));
            Assert.Empty(factory.Playback.Presented);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task RotationAckIsAbsentWhenSenderDoesNotOfferIt(bool? offer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(videoRotation: offer), timeout.Token);
        var hello = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.False(hello.Object().TryGetProperty("videoRotation", out _));
    }

    [Fact]
    public async Task OldMediaAfterNewConfigIsDiscardedWithoutTerminatingSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 },
            timeout.Token);
        Assert.Equal(1u, (await ReadControl(control.GetStream(), timeout.Token)).Generation);
        var second = QueueAndTrackTests.Configuration(2, 2) with { Session = 9 };
        var body = JsonSerializer.SerializeToNode(second.Object())!.AsObject();
        body["incarnation"] = 2;
        body["recoveryPtsUs"] = "100000";
        using var audio2 = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio2.GetStream(), MediaHello(ownerToken, incarnation: 2), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio2.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio2.GetStream(), second with { Payload = JsonData.Bytes(body) }, timeout.Token);
        Assert.Equal(2u, (await ReadControl(control.GetStream(), timeout.Token)).Generation);
        await Wire.WriteAsync(audio2.GetStream(), QueueAndTrackTests.Media(100_000, 2) with { Session = 9 }, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9, JsonData.Object(("nonce", 1))), timeout.Token);
        Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
    }

    [Fact]
    public async Task ControlRejectsAFrameWhoseHeaderSwitchesToV3()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var notices = new ConcurrentQueue<ReceiverNotice>();
        await using var server = new ReceiverServer("Test", new Factory(), notices.Enqueue, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(), timeout.Token);
        Assert.Equal(PacketType.Hello,
            (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        await control.GetStream().WriteAsync(new byte[] { 0x53, 0x43, 0x50, 0x59, 0, 3 }, timeout.Token);
        var rejection = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("VERSION", JsonObject.Text(rejection.Object(), "code"));
        Assert.DoesNotContain(notices, notice => notice.State == "Control closed");
    }

    [Fact]
    public async Task IncompleteUnsupportedHeaderIsRejectedWithoutWaitingForTheRemainder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var stream = control.GetStream();
        await stream.WriteAsync(new byte[] { 0x53, 0x43, 0x50, 0x59, 0, 3 }, timeout.Token);
        var rejection = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("VERSION", JsonObject.Text(rejection.Object(), "code"));
        control.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
    }

    [Fact]
    public async Task MalformedMagicWithUnreadFrameStillReturnsProtocolRejection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        using var frame = new MemoryStream();
        await Wire.WriteAsync(frame, Hello(), timeout.Token);
        var bytes = frame.ToArray();
        bytes[0] = 0;
        await control.GetStream().WriteAsync(bytes, timeout.Token);
        var rejection = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("PROTOCOL", JsonObject.Text(rejection.Object(), "code"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProductionRejectsV3OrMixedVersionHello(bool v3Header)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var hello = Hello();
        if (!v3Header)
        {
            var body = JsonSerializer.SerializeToNode(hello.Object())!.AsObject();
            body["versions"] = JsonData.Value(new[] { 3, 4 });
            hello = hello with { Payload = JsonData.Bytes(body) };
        }
        using var encoded = new MemoryStream();
        await Wire.WriteAsync(encoded, hello, timeout.Token);
        var bytes = encoded.ToArray();
        if (v3Header) bytes[5] = 3;
        await control.GetStream().WriteAsync(bytes, timeout.Token);
        var rejection = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("VERSION", JsonObject.Text(rejection.Object(), "code"));
    }

    [Fact]
    public async Task AudioOnlyRejectsDisabledVideoSocket()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(audioOnly: true), timeout.Token);
        var hello = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(1, JsonObject.Number(hello.Object(), "audioOnlyVersion"));
        var request = JsonSerializer.SerializeToNode(RequestTests.Settings())!.AsObject();
        request["video"]!["enabled"] = false;
        request.Remove("videoClock");
        request["receiverOptions"] = ReceiverOptionProtocol.WireValue(new(false, null, 250));
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.SessionRequest, 9, request),
            timeout.Token);
        var accepted = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.SessionAccept, accepted.Type);
        TrackNegotiation.RequireTracks(accepted.Object(), false, true);
        var ownerToken = JsonObject.Text(accepted.Object(), "mediaToken", 64);
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello,
            (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Reject,
            (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 },
            timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal((PacketType.StreamReady, 2u), (ready.Type, ready.Track));
    }

    [Fact]
    public async Task VideoOnlyConfiguresWithoutDisabledAudioSocket()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new Factory();
        await using var server = new ReceiverServer("Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(), timeout.Token);
        Assert.Equal(PacketType.Hello,
            (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(control.GetStream(),
            Packet.Control(PacketType.SessionRequest, 9, RequestTests.Settings(false)), timeout.Token);
        var accepted = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        TrackNegotiation.RequireTracks(accepted.Object(), true, false);
        var ownerToken = JsonObject.Text(accepted.Object(), "mediaToken", 64);
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello,
            (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        using var fixture = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
        var source = fixture.RootElement.GetProperty("generations")[0];
        var config = QueueAndTrackTests.Configuration(1) with { Session = 9 };
        var body = JsonSerializer.SerializeToNode(config.Object())!.AsObject();
        body["width"] = source.GetProperty("width").GetInt32();
        body["height"] = source.GetProperty("height").GetInt32();
        body["csd"] = JsonData.Value(new[] { source.GetProperty("frames")[0].GetProperty("configuration").GetString()! });
        await Wire.WriteAsync(video.GetStream(), config with { Payload = JsonData.Bytes(body) }, timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal((PacketType.StreamReady, 1u), (ready.Type, ready.Track));
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Reject, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(control.GetStream(), Packet.Control(PacketType.Ping, 9, JsonData.Object(("nonce", 1))), timeout.Token);
        Assert.Equal(PacketType.Pong, (await ReadControl(control.GetStream(), timeout.Token)).Type);
    }

    [Fact]
    public async Task MediaRejectsV3HeadersAndCannotDuplicateAnIncarnation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ReceiverServer("Test", new Factory(), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = await Connect(server, timeout.Token);
        var ownerToken = await StartSession(control, timeout.Token);
        using var mismatch = await Connect(server, timeout.Token);
        var bad = Packet.Control(PacketType.Hello, 9, JsonData.Object(("role", "media"), ("channel", "audio"),
            ("token", ownerToken), ("incarnation", 1)));
        using var encoded = new MemoryStream();
        await Wire.WriteAsync(encoded, bad, timeout.Token);
        var oldHello = encoded.ToArray();
        oldHello[5] = 3;
        await mismatch.GetStream().WriteAsync(oldHello, timeout.Token);
        var rejected = await Wire.ReadAsync(mismatch.GetStream(), timeout.Token);
        Assert.Equal("VERSION", JsonObject.Text(rejected.Object(), "code"));
        using var audio = await Connect(server, timeout.Token);
        await Wire.WriteAsync(audio.GetStream(), MediaHello(ownerToken), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(audio.GetStream(), timeout.Token)).Type);
        using var duplicate = await Connect(server, timeout.Token);
        await Wire.WriteAsync(duplicate.GetStream(), MediaHello(ownerToken), timeout.Token);
        rejected = await Wire.ReadAsync(duplicate.GetStream(), timeout.Token);
        Assert.Equal("PROTOCOL", JsonObject.Text(rejected.Object(), "code"));
        using var video = await Connect(server, timeout.Token);
        await Wire.WriteAsync(video.GetStream(), MediaHello(ownerToken, "video"), timeout.Token);
        Assert.Equal(PacketType.Hello,
            (await Wire.ReadAsync(video.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(audio.GetStream(), QueueAndTrackTests.Configuration(2) with { Session = 9 },
            timeout.Token);
        var ready = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.StreamReady, ready.Type);
        using var frame = new MemoryStream();
        await Wire.WriteAsync(frame, QueueAndTrackTests.Media(0, track: 2) with { Session = 9 }, timeout.Token);
        var oldFrame = frame.ToArray();
        oldFrame[5] = 3;
        await audio.GetStream().WriteAsync(oldFrame, timeout.Token);
        var terminal = await ReadControl(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Error, terminal.Type);
        Assert.Equal("VERSION", JsonObject.Text(terminal.Object(), "code"));
    }
}
