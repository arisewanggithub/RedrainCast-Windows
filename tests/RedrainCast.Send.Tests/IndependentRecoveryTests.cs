using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class IndependentRecoveryTests
{
    [Theory]
    [InlineData(true, true, 2, true)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, true, 3, false)]
    [InlineData(true, true, null, false)]
    [InlineData(true, false, 1, false)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, 2, false)]
    public async Task RecoveryAcknowledgementRequiresMutualV2WithoutSharedV1Fallback(
        bool offered, bool capability, int? version, bool requestsSession)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Video { SupportsStreamRecovery = offered };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port,
            "Negotiation", false), new(), source, _ => { }, limit.Token);
        if (!offered)
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => run.WaitAsync(limit.Token));
            Assert.False(listener.Pending());
            return;
        }
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        var offer = (await Wire.ReadAsync(stream, limit.Token)).Json();
        Assert.Equal(offered, offer.TryGetProperty("streamRecovery", out _));
        if (offered) Assert.Equal(2, StrictJson.Integer(offer, "streamRecoveryVersion"));
        var acknowledgement = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Negotiation"), ("uncappedFps", true), ("streamRecovery", capability), ("videoClockVersion", 1));
        acknowledgement["audioRecoveryCommitRevision"] = StreamRecovery.AudioCommitRevision;
        acknowledgement["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
        if (version is { } revision) acknowledgement["streamRecoveryVersion"] = revision;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, acknowledgement), limit.Token);
        if (requestsSession)
        {
            var request = await Wire.ReadAsync(stream, limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
                new { code = "BUSY", message = "negotiation complete" }), limit.Token);
        }
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        if (requestsSession) Assert.Contains("negotiation complete", error.Message);
        else Assert.IsType<ProtocolException>(error.InnerException);
    }

    [Fact]
    public async Task ThreeSocketsKeepHealthyAudioFlowingAcrossVideoRecoveryWithoutKeyProof()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        Assert.True(fixture.Sound.Started);
        await fixture.SendAudio();
        Assert.Equal(1u, (await fixture.ReadMedia(2)).Generation);
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        await fixture.SendAudio();
        var initialAudio = await fixture.ReadMedia(2);
        Assert.Equal(1u, initialAudio.Generation);
        await fixture.Proof(StreamRecovery.Request, 1, 1);
        var reset = await fixture.ReadMedia(1);
        Assert.Equal(MessageType.StreamConfig, reset.Type);
        Assert.Equal(2u, reset.Generation);
        await fixture.SendAudio();
        var healthyAudio = await fixture.ReadMedia(2);
        Assert.Equal(MessageType.AudioPacket, healthyAudio.Type);
        Assert.Equal(1u, healthyAudio.Generation);
        Assert.Equal(fixture.LastAudio!.PtsUs, healthyAudio.PtsUs);
        Assert.Equal(fixture.LastAudio.Data, healthyAudio.Payload);
        await fixture.Ready(1, 2);
        await fixture.Barrier();
        await fixture.SendVideo();
        var key = await fixture.ReadMedia(1);
        Assert.Equal(2u, key.Generation);
        await fixture.Proof(StreamRecovery.Key, 1, 2, key.PtsUs);
        await fixture.Proof(StreamRecovery.Complete, 1, 2, key.PtsUs);
        await fixture.Barrier();
        await fixture.SendAudio();
        Assert.Equal(1u, (await fixture.ReadMedia(2)).Generation);
        await fixture.Stop();
    }

    [Fact]
    public async Task ThreeSocketsAudioRecoveryHasOwnConfigCutoffAndLeavesVideoGenerationUnchanged()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(1, 1);
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        await fixture.SendVideo();
        var firstKey = await fixture.ReadMedia(1);
        await fixture.Proof(StreamRecovery.Key, 1, 1, firstKey.PtsUs);
        await fixture.Proof(StreamRecovery.Complete, 1, 1, firstKey.PtsUs);
        await fixture.SendAudio();
        await fixture.ReadMedia(2);
        await fixture.Proof(StreamRecovery.Request, 2, 1);
        var config = await fixture.ReplaceAudioLane();
        Assert.Equal(MessageType.StreamConfig, config.Type);
        Assert.Equal(1u, config.Generation);
        Assert.True(config.Json().TryGetProperty("recoveryPtsUs", out _));
        Assert.Equal("raw", config.Json().GetProperty("codec").GetString());
        await fixture.SendVideo();
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        await fixture.SendAudio();
        var recovered = await fixture.ReadMedia(2);
        Assert.Equal(1u, recovered.Generation);
        Assert.Equal(fixture.LastAudio!.PtsUs, recovered.PtsUs);
        Assert.Equal(fixture.LastAudio.Data, recovered.Payload);
        await fixture.Proof(StreamRecovery.Complete, 2, 1, recovered.PtsUs);
        await fixture.Barrier();
        await fixture.SendVideo();
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Stop();
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task CompressedAudioRecoveryUsesControlCommitAndReplacementLane(string codec)
    {
        await using var fixture = new SocketFixture(codec);
        await fixture.Connect();
        await fixture.Ready(1, 1);
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        var frames = codec == "opus" ? 960 : 1024;
        var anchor = NowUs() - 100_000;
        await fixture.SendAudio(anchor);
        var initialCommit = await fixture.ReadAudioCommit();
        Assert.Equal("initial", StrictJson.String(initialCommit.Json(), "bootstrap", 16));
        var first = await fixture.ReadMedia(2);
        Assert.Equal(first.PtsUs, StreamRecovery.Timestamp(initialCommit.Json(), "recoveryPtsUs"));
        await fixture.Proof(StreamRecovery.Complete, 2, 1, first.PtsUs);
        await fixture.Barrier();
        await fixture.Proof(StreamRecovery.Request, 2, 1);
        var configuration = await fixture.ReplaceAudioLane();
        Assert.Equal(1u, configuration.Generation);
        Assert.Equal(codec, StrictJson.String(configuration.Json(), "codec", 16));
        Assert.Equal(StrictJson.Parse(JsonData.Bytes(fixture.Sound.Configuration)).GetProperty("csd")[0].GetString(),
            configuration.Json().GetProperty("csd")[0].GetString());
        if (codec == "opus")
        {
            Assert.Equal(6_500_000, StrictJson.Integer(configuration.Json(), "codecDelayNs"));
            Assert.Equal(80_000_000, StrictJson.Integer(configuration.Json(), "seekPrerollNs"));
        }
        Assert.Equal("deferred-v1", StrictJson.String(configuration.Json(), "audioRecovery", 32));
        Assert.False(configuration.Json().TryGetProperty("recoveryPtsUs", out _));
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        for (var index = 1; index <= 5; index++)
            await fixture.SendAudio(anchor + index * frames * 1_000_000L / 48000);
        var commit = await fixture.ReadAudioCommit();
        Assert.Equal("midstream", StrictJson.String(commit.Json(), "bootstrap", 16));
        var recovered = await fixture.ReadMedia(2);
        Assert.Equal(recovered.PtsUs, StreamRecovery.Timestamp(commit.Json(), "recoveryPtsUs"));
        await fixture.Proof(StreamRecovery.Complete, 2, 1, recovered.PtsUs);
        await fixture.Barrier();
        await fixture.SendVideo();
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Stop();
    }

    [Fact]
    public async Task PeerAudioFailureRetiresOnlyAudioWithoutEcho()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(1, 1);
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        await fixture.SendAudioFailure(1, 1);
        await fixture.Barrier();
        await Assert.ThrowsAnyAsync<IOException>(() => fixture.ReadMedia(2));
        await fixture.SendVideo();
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Stop();
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task NativeEncodedAudioTraversesSenderTransportWithoutPcmSplitting(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 128000);
        await using var fixture = new SocketFixture(codec);
        await fixture.Connect();
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        var origin = NowUs();
        var received = 0;
        for (var index = 0; index < 12; index++)
        {
            var pcm = new AudioPacket(new byte[encoder.FrameSize * 4],
                origin + index * encoder.FrameSize * 1_000_000L / 48000);
            foreach (var encoded in encoder.Encode(pcm))
            {
                await fixture.Sound.Offer(encoded);
                if (received == 0)
                    Assert.Equal("initial", StrictJson.String((await fixture.ReadAudioCommit()).Json(), "bootstrap", 16));
                var packet = await fixture.ReadMedia(2);
                Assert.Equal(MessageType.AudioPacket, packet.Type);
                Assert.Equal(encoded.PtsUs, packet.PtsUs);
                Assert.Equal(encoded.Data, packet.Payload);
                received++;
            }
        }
        Assert.InRange(received, 9, 12);
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        await fixture.SendVideo();
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Stop();
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public async Task PositionedNativeAudioKeepsInitialAndRestartCoverageThroughTransportAndReceiverDecoder(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 192000);
        await using var fixture = new SocketFixture(codec);
        await fixture.Connect();
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        var origin = NowUs() - 100_000;
        var encoded = new List<AudioPacket>();
        for (var index = 0; index < 40; index++)
        {
            var data = new byte[480 * 4];
            for (var frame = 0; frame < 480; frame++)
            {
                var sample = (short)(10000 * Math.Sin(2 * Math.PI * 1000 * (index * 480 + frame) / 48000));
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4), sample);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4 + 2), sample);
            }
            var jitter = index switch { 10 => 1800, 11 => -1800, 24 => 1800, 25 => -1800, _ => 0 };
            encoded.AddRange(encoder.Encode(new(data, origin + index * 10_000L + Math.Min(2, index) + jitter)
            {
                PcmFramePosition = 4_000_000UL + (ulong)(index * 480)
            }));
        }
        var format = RedrainCast.Receive.Core.AudioFormat.Parse(StrictJson.Parse(JsonData.Bytes(encoder.Configuration)), codec);
        using var initial = new RedrainCast.Receive.Media.AudioDecoder(format);
        var initialPackets = encoded.TakeWhile(packet => packet.PtsUs < origin + 240_000).ToArray();
        var initialFrames = 0;
        foreach (var packet in initialPackets)
        {
            await fixture.Sound.Offer(packet);
            if (initialFrames == 0 && packet == initialPackets[0])
                Assert.Equal("initial", StrictJson.String((await fixture.ReadAudioCommit()).Json(), "bootstrap", 16));
            var wire = await fixture.ReadMedia(2);
            Assert.Equal(1u, wire.Generation);
            Assert.Equal(packet.PtsUs, wire.PtsUs);
            Assert.Equal(packet.Data, wire.Payload);
            initialFrames += initial.Decode(new(RedrainCast.Receive.Core.PacketType.AudioPacket, wire.Session,
                2, wire.Generation, wire.PtsUs, 0, wire.Payload)).Data.Length / 4;
        }
        Assert.True(initialFrames > 4800);
        Assert.InRange(initialPackets[0].PtsUs - (origin - encoder.InitialPadding * 1_000_000L / 48000), 0, 21);
        await fixture.Proof(StreamRecovery.Request, 2, 1);
        var configuration = await fixture.ReplaceAudioLane();
        Assert.Equal(MessageType.StreamConfig, configuration.Type);
        Assert.Equal(1u, configuration.Generation);
        Assert.Equal("deferred-v1", StrictJson.String(configuration.Json(), "audioRecovery", 32));
        Assert.False(configuration.Json().TryGetProperty("recoveryPtsUs", out _));
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        foreach (var packet in encoded.Skip(initialPackets.Length))
            await fixture.Sound.Offer(packet);
        var commit = await fixture.ReadAudioCommit();
        Assert.Equal(MessageType.AudioRecoveryCommit, commit.Type);
        Assert.Equal("midstream", StrictJson.String(commit.Json(), "bootstrap", 16));
        var marker = StreamRecovery.Timestamp(commit.Json(), "recoveryPtsUs");
        using var recovered = new RedrainCast.Receive.Media.AudioDecoder(format with { PreSkip = 0 });
        var chain = new List<Message>();
        var recoveredFrames = 0;
        while (recoveredFrames == 0)
        {
            var wire = await fixture.ReadMedia(2);
            Assert.Equal(MessageType.AudioPacket, wire.Type);
            Assert.Equal(1u, wire.Generation);
            var original = Assert.Single(encoded, packet => packet.PtsUs == wire.PtsUs);
            Assert.Equal(original.Data, wire.Payload);
            recoveredFrames += recovered.Decode(new(RedrainCast.Receive.Core.PacketType.AudioPacket, wire.Session,
                2, wire.Generation, wire.PtsUs, 0, wire.Payload)).Data.Length / 4;
            chain.Add(wire);
        }
        Assert.True(recoveredFrames > 0);
        Assert.Equal(marker, chain[0].PtsUs);
        await fixture.Proof(StreamRecovery.Complete, 2, 1, marker);
        await fixture.Barrier();
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        await fixture.SendVideo();
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Stop();
    }

    [Fact]
    public async Task InitialAudioStartsWithoutVideoReadinessAndVideoStartsWithoutAudioProof()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        Assert.True(fixture.Sound.Started);
        await fixture.SendAudio();
        var audio = await fixture.ReadMedia(2);
        Assert.Equal(MessageType.AudioPacket, audio.Type);
        Assert.Equal(1u, audio.Generation);
        Assert.Equal(fixture.LastAudio!.PtsUs, audio.PtsUs);
        Assert.Equal(fixture.LastAudio.Data, audio.Payload);
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        await fixture.SendVideo();
        var key = await fixture.ReadMedia(1);
        Assert.Equal(1u, key.Generation);
        await fixture.Stop();
    }

    [Fact]
    public async Task VideoKeyAndCompleteDoNotWaitForInitialAudioReady()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        Assert.False(fixture.Sound.Started);
        await fixture.SendVideo();
        var key = await fixture.ReadMedia(1);
        Assert.Equal(MessageType.VideoFrame, key.Type);
        await fixture.Proof(StreamRecovery.Key, 1, 1, key.PtsUs);
        await fixture.Proof(StreamRecovery.Complete, 1, 1, key.PtsUs);
        await fixture.Barrier();
        await fixture.SendVideo(key: false);
        Assert.Equal(1u, (await fixture.ReadMedia(1)).Generation);
        Assert.False(fixture.Sound.Started);
        await fixture.Stop();
    }

    [Fact]
    public async Task FreshVerifiedVideoIsRequiredAndHardwareSyncRequestsArePacedAcrossAttempts()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(1, 1);
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        await fixture.SendVideo(NowUs() - 500_000, true);
        await fixture.SendVideo(NowUs(), false);
        var fresh = NowUs();
        await fixture.SendVideo(fresh, true);
        var key = await fixture.ReadMedia(1);
        Assert.Equal(fresh, key.PtsUs);
        Assert.Equal(1u, key.Flags);
        await fixture.Proof(StreamRecovery.Request, 1, 1);
        Assert.Equal(2u, (await fixture.ReadMedia(1)).Generation);
        await fixture.Ready(1, 2);
        await fixture.Barrier();
        await Task.Delay(1100);
        var requests = fixture.SyncRequests;
        Assert.InRange(requests.Length, 1, 3);
        for (var index = 1; index < requests.Length; index++) Assert.True(requests[index] - requests[index - 1] >= 500);
        await fixture.Stop();
    }

    [Fact]
    public async Task HardwareSyncCadenceUsesActualRequestTimeAfterRecoveryGateContention()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var fixture = new StateFixture();
        fixture.SetTrack(1, "Phase", "WaitSource");
        Task monitored;
        lock (fixture.Gate)
        {
            var heartbeat = fixture.CallAsync("HeartbeatAsync");
            monitored = fixture.CallAsync("Monitor", heartbeat, "TIMEOUT");
            Thread.Sleep(300);
        }
        try
        {
            await Task.Delay(1100, limit.Token);
            var requests = fixture.SyncRequestTimes;
            Assert.True(requests.Length >= 2);
            for (var index = 1; index < requests.Length; index++)
                Assert.True(requests[index] - requests[index - 1] >= 500);
        }
        finally
        {
            fixture.Call("StopMedia");
            await monitored.WaitAsync(limit.Token);
        }
        Assert.Null(fixture.TerminalError);
    }

    [Fact]
    public async Task DuplicateReadinessIsIdempotentAndDoesNotBlockHealthyAudio()
    {
        await using var fixture = new SocketFixture();
        await fixture.Connect();
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        await fixture.Ready(1, 1);
        await fixture.Barrier();
        await fixture.Ready(2, 1);
        await fixture.Barrier();
        Assert.True(fixture.Sound.Started);
        await fixture.SendAudio();
        Assert.Equal(MessageType.AudioPacket, (await fixture.ReadMedia(2)).Type);
        await fixture.Stop();
    }

    [Fact]
    public void VideoFrameRequiresMatchingEmbeddedConfiguration()
    {
        var csd = Configuration();
        VideoBitstream.ValidateConfiguration("h264", csd, 640, 360);
        VideoBitstream.ValidateFrame("h264", [.. csd, .. Key], csd);
        var changed = csd.ToArray();
        changed[6] ^= 1;
        Assert.Throws<ProtocolException>(() => VideoBitstream.ValidateFrame("h264", [.. changed, .. Key], csd));
        VideoBitstream.ValidateFrame("h264", Key, csd);
    }

    [Theory]
    [InlineData(750_000, 750_000, 1_000_000, true)]
    [InlineData(749_999, 500_000, 1_000_000, false)]
    [InlineData(900_000, 900_001, 1_000_000, false)]
    [InlineData(1_050_000, 900_000, 1_000_000, true)]
    [InlineData(1_050_001, 900_000, 1_000_000, false)]
    public void FreshKeyAdmissionChecksExactSourceTimeBoundaries(long pts, long ready, long now, bool admitted)
    {
        var type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        var result = (bool)type.GetMethod("FreshKeyTimestamp", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [pts, ready, now])!;
        Assert.Equal(admitted, result);
    }

    [Fact]
    public void AudioProofRequiresWrittenExclusiveSourceIntervalsNotQueuedPacketsOrHoles()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.AudioQueue.Enqueue(fixture.Packet(1_000_000));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_000_000));
        fixture.Call("Written", fixture.Packet(1_000_000));
        fixture.Call("Written", fixture.Packet(1_040_000));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_020_000));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_030_000));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_100_000));
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_019_999);
        Assert.Equal("Active", fixture.AudioPhase);
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_019_999);
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_019_998));
    }

    [Fact]
    public void CompressedCompletionWaitsForCurrentInflightWriteAndMatchesCommit()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.Set("audioFormat", new AudioPacketFormat("opus", 960));
        fixture.Set("communicatedAudioCutoff", 1_000_000L);
        fixture.Set("audioReadyNonce", "0123456789abcdef0123456789abcdef");
        var writing = new Message(MessageType.AudioPacket, 73, 2, 2, 1_000_000, 0, [0xf8, 0xff, 0xfe]);
        fixture.SetTrack(2, "Writing", writing);
        fixture.SetTrack(2, "WritingStarted", true);
        Assert.Throws<ProtocolException>(() => fixture.CompressedProof(1_000_001, "0123456789abcdef0123456789abcdef"));
        Assert.Throws<ProtocolException>(() => fixture.CompressedProof(1_000_000, "ffffffffffffffffffffffffffffffff"));
        fixture.CompressedProof(1_000_000, "0123456789abcdef0123456789abcdef");
        Assert.Equal("WaitProof", fixture.AudioPhase);
        fixture.Call("Written", writing);
        Assert.Equal("Active", fixture.AudioPhase);
    }

    [Fact]
    public async Task FailedCompressedInflightWriteDiscardsRacingCompletion()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var attemptEnded = new CancellationTokenSource();
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.Set("audioFormat", new AudioPacketFormat("opus", 960));
        fixture.Set("communicatedAudioCutoff", 1_000_000L);
        fixture.Set("audioReadyNonce", "0123456789abcdef0123456789abcdef");
        fixture.SetTrack(2, "ReadyGeneration", 2u);
        fixture.SetTrack(2, "ReadyIncarnation", 1);
        var packet = new Message(MessageType.AudioPacket, 73, 2, 2, 1_000_000, 0, [0xf8, 0xff, 0xfe]);
        fixture.Call("Enqueue", fixture.AudioQueue, fixture.AudioWake, packet);
        using var stream = new PendingPayloadStream(fixture.TransportSocket, "transport");
        var writer = fixture.CallAsync("WriteLaneAttemptAsync", 2u, 1, stream, attemptEnded.Token);
        try
        {
            await stream.Started.Task.WaitAsync(limit.Token);
            fixture.CompressedProof(1_000_000, "0123456789abcdef0123456789abcdef");
            Assert.Equal("WaitProof", fixture.AudioPhase);
            stream.Release.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => writer.WaitAsync(limit.Token));
            fixture.CompressedProof(1_000_000, "0123456789abcdef0123456789abcdef");
            Assert.Equal("WaitProof", fixture.AudioPhase);
            Assert.True(fixture.AudioDeadline.Pending);
        }
        finally { stream.Release.TrySetResult(); attemptEnded.Cancel(); }
    }

    [Fact]
    public void CompressedCompletionFromRetiringLaneCannotReviveAttempt()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.Set("audioFormat", new AudioPacketFormat("opus", 960));
        fixture.Set("communicatedAudioCutoff", 1_000_000L);
        fixture.Set("audioReadyNonce", "0123456789abcdef0123456789abcdef");
        fixture.SetTrack(2, "Writing", new Message(MessageType.AudioPacket, 73, 2, 2, 1_000_000, 0,
            [0xf8, 0xff, 0xfe]));
        fixture.SetTrack(2, "WritingStarted", true);
        fixture.CompressedProof(1_000_000, "0123456789abcdef0123456789abcdef");
        fixture.Call("BeginAttempt", 2u, "replace lane", null, -1L, -1L);
        fixture.CompressedProof(1_000_000, "0123456789abcdef0123456789abcdef");
        Assert.Equal("WaitReady", fixture.AudioPhase);
        Assert.True(fixture.AudioDeadline.Pending);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void RawConfigurationCutoffPersistsAcrossReplacementLane(uint generation)
    {
        using var fixture = new StateFixture();
        fixture.SetTrack(2, "Generation", generation);
        fixture.Call("PrepareLaneAttempt", 2u);
        Assert.False(Assert.Single(fixture.AudioQueue).Json().TryGetProperty("recoveryPtsUs", out _));
        fixture.Call("PrepareLaneAttempt", 2u);
        Assert.False(Assert.Single(fixture.AudioQueue).Json().TryGetProperty("recoveryPtsUs", out _));
        fixture.Call("ClearQueue", fixture.AudioQueue);
        fixture.Set("initialAudioCutoffPending", false);
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.SetTrack(2, "Cutoff", 1_000_000L);
        fixture.AudioQueue.Enqueue(fixture.Packet(1_000_000));
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitProof", fixture.AudioPhase);
        fixture.Call("PrepareLaneAttempt", 2u);
        Assert.True(StreamRecovery.Timestamp(Assert.Single(fixture.AudioQueue).Json(), "recoveryPtsUs") > 0);
        fixture.SetTrack(2, "RestartLane", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        fixture.Call("BeginAttempt", 2u, "transport recovery", null, -1L, -1L);
        Assert.Equal(generation, fixture.TrackField<uint>(2, "Generation"));
        Assert.Empty(fixture.AudioQueue);
        fixture.Call("PrepareLaneAttempt", 2u);
        Assert.True(StreamRecovery.Timestamp(Assert.Single(fixture.AudioQueue).Json(), "recoveryPtsUs") > 0);
        fixture.Call("ClearQueue", fixture.AudioQueue);
        fixture.Set("initialAudioCutoffPending", false);
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.SetTrack(2, "Cutoff", 2_000_000L);
        fixture.AudioQueue.Enqueue(fixture.Packet(2_000_000));
        fixture.Call("ReleaseAudio");
        fixture.Call("PrepareLaneAttempt", 2u);
        Assert.True(StreamRecovery.Timestamp(Assert.Single(fixture.AudioQueue).Json(), "recoveryPtsUs") > 0);
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    [InlineData(2u, true)]
    public void EveryAudioIncarnationRequiresFreshWholeRawCoverageAndSettledMatchingProof(
        uint generation, bool wireCutoff)
    {
        using var fixture = new StateFixture();
        fixture.SetTrack(2, "Generation", generation);
        fixture.SetTrack(2, "Incarnation", 2);
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.SetTrack(2, "Cutoff", 1_000_000L);
        if (wireCutoff) fixture.Set("communicatedAudioCutoff", 1_000_000L);
        fixture.AudioDeadline.Begin(fixture.AttemptAt);
        var straddling = fixture.Packet(990_000);
        fixture.AudioQueue.Enqueue(straddling);
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitSource", fixture.AudioPhase);
        Assert.Empty(fixture.AudioQueue);
        Assert.True(fixture.AudioDeadline.Pending);
        Assert.Throws<ProtocolException>(() =>
            fixture.Proof(StreamRecovery.Complete, 2, (int)generation, 999_999));
        var fresh = fixture.Packet(1_010_000);
        fixture.AudioQueue.Enqueue(fresh);
        fixture.Call("ReleaseAudio");
        Assert.Same(fresh, Assert.Single(fixture.AudioQueue));
        Assert.Equal("WaitProof", fixture.AudioPhase);
        Assert.Throws<ProtocolException>(() =>
            fixture.Proof(StreamRecovery.Complete, 2, (int)generation, fresh.PtsUs));
        fixture.SetTrack(2, "Writing", fresh);
        fixture.Proof(StreamRecovery.Complete, 2, (int)generation, fresh.PtsUs, incarnation: 1);
        Assert.Equal("WaitProof", fixture.AudioPhase);
        fixture.Proof(StreamRecovery.Complete, 2, (int)generation, fresh.PtsUs);
        Assert.Equal("WaitProof", fixture.AudioPhase);
        Assert.True(fixture.AudioDeadline.Pending);
        fixture.Call("Written", fresh);
        Assert.Equal("Active", fixture.AudioPhase);
        Assert.False(fixture.AudioDeadline.Pending);
        fixture.Proof(StreamRecovery.Complete, 2, (int)generation, fresh.PtsUs);
        Assert.Throws<ProtocolException>(() =>
            fixture.Proof(StreamRecovery.Complete, 2, (int)generation, fresh.PtsUs + 1));
    }

    [Fact]
    public void InitialAudioReadyStartsDeadlineButNeitherReadinessNorSilenceCompletesRecovery()
    {
        using var fixture = new StateFixture();
        fixture.Call("PrepareLaneAttempt", 2u);
        var config = Assert.Single(fixture.AudioQueue);
        Assert.False(config.Json().TryGetProperty("recoveryPtsUs", out _));
        fixture.Call("Written", config);
        fixture.Call("Dequeue", fixture.AudioQueue);
        fixture.SetTrack(2, "Announced", 1u);
        fixture.SetTrack(2, "AnnouncedIncarnation", 1);
        var ready = new Message(MessageType.StreamReady, 73, 2, 1, -1, 0,
            """{"ok":true,"incarnation":1}"""u8.ToArray());
        fixture.Call("HandleReady", ready, ready.Json());
        Assert.Equal("WaitSource", fixture.AudioPhase);
        Assert.True(fixture.AudioDeadline.Pending);
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 1,
            fixture.TrackField<long>(2, "Cutoff")));
        Assert.Equal("WaitSource", fixture.AudioPhase);
        Assert.DoesNotContain("Streaming", fixture.Diagnostics);
    }

    [Fact]
    public void WrittenConfigurationCutoffRemainsTheProofFloorEvenWhenLocalBoundaryIsEarlier()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        var config = new Message(MessageType.StreamConfig, 73, 2, 2, -1, 0,
            JsonData.Bytes(JsonData.Object(("incarnation", 1), ("recoveryPtsUs", "1020000"))));
        fixture.Call("Written", config);
        fixture.SetTrack(2, "Writing", fixture.Packet(1_010_000));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_019_999));
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_020_000);
        Assert.Equal("WaitProof", fixture.AudioPhase);
        fixture.Call("Written", fixture.Packet(1_010_000));
        Assert.Equal("Active", fixture.AudioPhase);
    }

    [Fact]
    public async Task InitialRawStraddleWaitsForFreshWholePacketAndCompleteSettlesAfterRealWireWrite()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var attemptEnded = new CancellationTokenSource();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new StateFixture(onStatus: text =>
        {
            if (text.StartsWith("Recovery COMPLETE: track=2", StringComparison.Ordinal))
                completed.TrySetResult();
        });
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.SetTrack(2, "Cutoff", 1_000_000L);
        fixture.SetTrack(2, "ReadyGeneration", 1u);
        fixture.SetTrack(2, "ReadyIncarnation", 1);
        fixture.SetTrack(2, "Announced", 1u);
        fixture.AudioDeadline.Begin(fixture.AttemptAt);
        fixture.AudioQueue.Enqueue(fixture.Packet(990_000));
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitSource", fixture.AudioPhase);
        Assert.Empty(fixture.AudioQueue);
        var fresh = fixture.Packet(1_010_000);
        fixture.Call("Enqueue", fixture.AudioQueue, fixture.AudioWake, fresh);
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitProof", fixture.AudioPhase);
        using var stream = new GatedWireStream(fixture.TransportSocket);
        using var peer = fixture.OpenPeerStream();
        var writer = fixture.CallAsync("WriteLaneAttemptAsync", 2u, 1, stream, attemptEnded.Token);
        try
        {
            await stream.Started.Task.WaitAsync(limit.Token);
            Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 1, 999_999));
            fixture.Proof(StreamRecovery.Complete, 2, 1, fresh.PtsUs);
            Assert.Equal("WaitProof", fixture.AudioPhase);
            Assert.False(completed.Task.IsCompleted);
            stream.Release.TrySetResult();
            var actual = await Wire.ReadAsync(peer, limit.Token);
            Assert.Equal(fresh, actual with { Payload = fresh.Payload });
            Assert.Equal(fresh.Payload, actual.Payload);
            await completed.Task.WaitAsync(limit.Token);
            Assert.Equal("Active", fixture.AudioPhase);
            Assert.False(fixture.AudioDeadline.Pending);
        }
        finally
        {
            stream.Release.TrySetResult();
            attemptEnded.Cancel();
            await writer.WaitAsync(limit.Token);
        }
    }

    [Fact]
    public void PcmRecoveryDropsWholeStraddlingPacketAndWaitsForFreshSourceInsteadOfWallClockRetry()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitSource", fixture.AudioPhase);
        Assert.Equal(2u, fixture.TrackField<uint>(2, "Generation"));
        var packet = fixture.Packet(990_000);
        fixture.AudioQueue.Enqueue(packet);
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitSource", fixture.AudioPhase);
        Assert.Empty(fixture.AudioQueue);
        Assert.Equal(990_000, packet.PtsUs);
        Assert.Equal(3840, packet.Payload.Length);
        var fresh = fixture.Packet(1_010_000);
        fixture.AudioQueue.Enqueue(fresh);
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitProof", fixture.AudioPhase);
        Assert.Same(fresh, Assert.Single(fixture.AudioQueue));
    }

    [Fact]
    public void DelayedRawRecoveryReadyKeepsNewestCompleteUnsentPacketWithoutRetiming()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "Phase", "WaitSource");
        var older = fixture.Packet(990_000);
        var newest = fixture.Packet(1_010_000);
        fixture.AudioQueue.Enqueue(older);
        fixture.AudioQueue.Enqueue(newest);
        fixture.Call("ReleaseAudio");
        Assert.Same(newest, Assert.Single(fixture.AudioQueue));
        Assert.Equal(1_010_000, newest.PtsUs);
        Assert.Equal(1_000_000, fixture.TrackField<long>(2, "Cutoff"));
        Assert.Equal("WaitProof", fixture.AudioPhase);
    }

    [Theory]
    [InlineData("aac", 960)]
    [InlineData("aac", 1024)]
    [InlineData("opus", 960)]
    public void CompressedRecoveryCommitsSelectedWarmupAccessUnit(string codec, int frames)
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        var format = new AudioPacketFormat(codec, frames);
        fixture.Set("audioFormat", format);
        var data = codec == "opus" ? new byte[] { 0xf8, 0xff, 0xfe } : [1, 2, 3];
        const string nonce = "0123456789abcdef0123456789abcdef";
        fixture.Set("audioReadyNonce", nonce);
        fixture.Set("initialAudioCutoffPending", false);
        fixture.SetTrack(2, "Phase", "WaitSource");
        const long origin = 3_000_000;
        for (var index = 0; index < 5; index++)
        {
            fixture.AudioQueue.Enqueue(new(MessageType.AudioPacket, 73, 2, 2,
                origin + index * frames * 1_000_000L / RecoveryAudio.Rate, 0, data)
                { EncoderEpochFirstAccessUnit = false });
        }
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitProof", fixture.AudioPhase);
        var queued = fixture.AudioQueue.ToArray();
        var commit = queued[0];
        Assert.Equal(MessageType.AudioRecoveryCommit, commit.Type);
        Assert.Equal(nonce, commit.Json().GetProperty("readyNonce").GetString());
        Assert.Equal("midstream", commit.Json().GetProperty("bootstrap").GetString());
        var marker = StreamRecovery.Timestamp(commit.Json(), "recoveryPtsUs");
        var packets = queued.Skip(1).ToArray();
        Assert.NotEmpty(packets);
        Assert.All(packets, packet => Assert.Equal(MessageType.AudioPacket, packet.Type));
        Assert.Equal(packets[0].PtsUs, marker);
        Assert.True(packets.Sum(packet => format.Frames(packet.Payload) * 1_000_000L / RecoveryAudio.Rate) >=
            RecoveryAudio.PrerollUs(codec, frames));
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void EncoderFirstAccessUnitSelectsInitialBootstrap(string codec)
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.Set("audioFormat", new AudioPacketFormat(codec));
        fixture.Set("audioReadyNonce", "0123456789abcdef0123456789abcdef");
        fixture.Set("initialAudioCutoffPending", false);
        fixture.SetTrack(2, "Phase", "WaitSource");
        var data = codec == "opus" ? new byte[] { 0xf8, 0xff, 0xfe } : [1, 2, 3];
        fixture.AudioQueue.Enqueue(new(MessageType.AudioPacket, 73, 2, 2, 4_000_000, 0, data)
            { EncoderEpochFirstAccessUnit = true });
        fixture.Call("ReleaseAudio");
        var commit = fixture.AudioQueue.Peek();
        Assert.Equal("initial", commit.Json().GetProperty("bootstrap").GetString());
        Assert.Equal(4_000_000, StreamRecovery.Timestamp(commit.Json(), "recoveryPtsUs"));
    }

    [Fact]
    public void MissingCompressedEpochMarkerFailsExplicitly()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.Set("audioFormat", new AudioPacketFormat("opus", 960));
        fixture.Set("audioReadyNonce", "0123456789abcdef0123456789abcdef");
        fixture.Set("initialAudioCutoffPending", false);
        fixture.SetTrack(2, "Phase", "WaitSource");
        for (var index = 0; index < 4; index++)
            fixture.AudioQueue.Enqueue(new(MessageType.AudioPacket, 73, 2, 2,
                1_000_000 + index * 20_000, 0, [0xf8, 0xff, 0xfe]));
        var error = Assert.Throws<IOException>(() => fixture.Call("ReleaseAudio"));
        Assert.Contains("epoch start", error.Message);
    }

    [Fact]
    public void LostPcmSourceWindowRestartsOnlyAudioAndDoesNotRefreshItsDeadline()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.VideoQueue.Enqueue(new(MessageType.VideoFrame, 73, 1, 1, 1_000_000, 1, Key));
        fixture.AudioQueue.Enqueue(fixture.Packet(1_250_001));
        fixture.Call("ReleaseAudio");
        Assert.Equal("WaitReady", fixture.AudioPhase);
        Assert.Equal(2u, fixture.TrackField<uint>(2, "Generation"));
        Assert.Single(fixture.VideoQueue);
        Assert.Empty(fixture.AudioQueue);
        fixture.Call("PrepareLaneAttempt", 2u);
        var configuration = Assert.Single(fixture.AudioQueue);
        Assert.Equal(MessageType.StreamConfig, configuration.Type);
        Assert.Equal(2u, configuration.Generation);
        Assert.False(configuration.Json().TryGetProperty("recoveryPtsUs", out _));
        Assert.Throws<TimeoutException>(() => fixture.AudioDeadline.Check(fixture.AttemptAt + 10_000));
    }

    [Fact]
    public void InflightProofWaitsForSuccessfulWriteAndKeepsOriginalDeadline()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "Writing", fixture.Packet(1_000_000));
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_010_000);
        Assert.Equal("WaitProof", fixture.AudioPhase);
        Assert.True(fixture.AudioDeadline.Pending);
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 2, 1_010_001));
        fixture.Call("Written", fixture.Packet(1_000_000));
        Assert.Equal("Active", fixture.AudioPhase);
        Assert.False(fixture.AudioDeadline.Pending);
    }

    [Fact]
    public void RetiredInflightAudioWriteCannotCompleteOrRefreshTheNewAttempt()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        var old = fixture.Packet(1_000_000);
        fixture.SetTrack(2, "Writing", old);
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_010_000);
        fixture.Proof(StreamRecovery.Request, 2, 2);
        fixture.SetTrack(2, "Incarnation", 2);
        fixture.Call("Written", old);
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_010_000, incarnation: 1);
        Assert.Equal(2u, fixture.TrackField<uint>(2, "Generation"));
        Assert.Equal("WaitReady", fixture.AudioPhase);
        Assert.Throws<TimeoutException>(() => fixture.AudioDeadline.Check(fixture.AttemptAt + 10_000));
    }

    [Fact]
    public void RepeatedAudioAttemptsRetainTheExactFirstUnresolvedDeadline()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            fixture.Call("BeginAttempt", 2u, "repeated source-window loss", null, -1L, -1L);
            Assert.Equal(2u, fixture.TrackField<uint>(2, "Generation"));
            fixture.AudioDeadline.Check(fixture.AttemptAt + 9_999);
            Assert.Throws<TimeoutException>(() => fixture.AudioDeadline.Check(fixture.AttemptAt + 10_000));
        }
    }

    [Fact]
    public void StaleProofIsIgnoredFutureProofAndMixedTimestampShapesFail()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.Proof(StreamRecovery.Complete, 2, 1, 0);
        Assert.Equal("WaitProof", fixture.AudioPhase);
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 3, 1_000_000));
        Assert.Throws<ProtocolException>(() => fixture.Call("HandleProof", StreamRecovery.Complete,
            StrictJson.Parse("""{"track":2,"generation":1,"audioPtsUs":"0","keyPtsUs":"0"}"""u8)));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Key, 2, 2, 1_000_000));
        Assert.Throws<ProtocolException>(() => fixture.Call("HandleProof", StreamRecovery.Complete,
            StrictJson.Parse("""{"track":2,"generation":2,"audioPtsUs":"01"}"""u8)));
        Assert.Throws<ProtocolException>(() => fixture.Call("HandleProof", StreamRecovery.Complete,
            StrictJson.Parse("""{"track":2,"generation":2,"audioPtsUs":1000000}"""u8)));
    }

    [Fact]
    public void DisabledAudioTrackCannotRequestOrProveRecovery()
    {
        using var fixture = new StateFixture(withAudio: false);
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Request, 2, 1));
        Assert.Throws<ProtocolException>(() => fixture.Proof(StreamRecovery.Complete, 2, 1, 0));
    }

    [Fact]
    public void RequestCoalescingAndProofCapacityRetireOnlyAudioUnderOriginalDeadline()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.VideoQueue.Enqueue(new(MessageType.VideoFrame, 73, 1, 1, 1_000_000, 1, Key));
        fixture.SetTrack(2, "Phase", "WaitReady");
        fixture.Proof(StreamRecovery.Request, 2, 2);
        Assert.Equal(2u, fixture.TrackField<uint>(2, "Generation"));
        fixture.SetTrack(2, "Phase", "WaitProof");
        for (var index = 0; index < 4096; index++)
            fixture.Call("Written", fixture.Packet(1_000_000 + index * 40_000L));
        fixture.Call("Written", fixture.Packet(1_000_000 + 4096 * 40_000L));
        Assert.Equal(2u, fixture.TrackField<uint>(2, "Generation"));
        Assert.Single(fixture.VideoQueue);
        Assert.Equal(1u, fixture.TrackField<uint>(1, "Generation"));
        Assert.Empty(fixture.AudioQueue);
        Assert.True(fixture.AudioDeadline.Pending);
        fixture.AudioDeadline.Check(fixture.AttemptAt + 9_999);
        Assert.Throws<TimeoutException>(() => fixture.AudioDeadline.Check(fixture.AttemptAt + 10_000));
    }

    [Fact]
    public void DelayedVideoProofIsNotRecheckedAgainstCaptureAgeButOriginalDeadlineIsEnforced()
    {
        using var fixture = new StateFixture();
        fixture.SetTrack(1, "Phase", "WaitProof");
        fixture.SetTrack(1, "SentKey", 0L);
        fixture.Proof(StreamRecovery.Key, 1, 1, 0);
        fixture.Proof(StreamRecovery.Key, 1, 1, 0);
        var diagnostic = Assert.Single(fixture.Diagnostics, text => text.StartsWith("Recovery decoded KEY:", StringComparison.Ordinal));
        Assert.Contains("generation=1", diagnostic);
        Assert.Contains("keyPtsUs=0", diagnostic);
        Assert.Contains("sourceAgeUs=", diagnostic);
        fixture.Proof(StreamRecovery.Complete, 1, 1, 0);
        Assert.Equal("Active", fixture.TrackField<object>(1, "Phase").ToString());
        fixture.SetTrack(1, "Phase", "WaitProof");
        fixture.TrackField<RecoveryDeadline>(1, "Deadline").Begin(Environment.TickCount64 - 10_000);
        fixture.Proof(StreamRecovery.Key, 1, 1, 0);
        Assert.True(fixture.TrackField<bool>(1, "Failed"));
        Assert.False(fixture.TrackField<bool>(2, "Failed"));
        Assert.Null(fixture.TerminalError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InitialStreamingNotificationHandlesEitherIndependentCompletionOrder(bool videoFirst)
    {
        using var fixture = new StateFixture();
        fixture.SetTrack(1, "Phase", "WaitProof");
        fixture.SetTrack(1, "SentKey", 0L);
        fixture.SetTrack(2, "Phase", "WaitSource");
        fixture.SetTrack(2, "Cutoff", 1_000_000L);
        fixture.AudioQueue.Enqueue(fixture.Packet(1_000_000));
        void VideoCompleted()
        {
            fixture.Proof(StreamRecovery.Key, 1, 1, 0);
            fixture.Proof(StreamRecovery.Complete, 1, 1, 0);
        }
        void AudioCompleted()
        {
            fixture.Call("ReleaseAudio");
            Assert.Equal("WaitProof", fixture.AudioPhase);
            fixture.Call("Written", fixture.Packet(1_000_000));
            fixture.Proof(StreamRecovery.Complete, 2, 1, 1_000_000);
        }
        if (videoFirst) VideoCompleted();
        else AudioCompleted();
        Assert.DoesNotContain("Streaming", fixture.Diagnostics);
        Assert.Equal("Active", fixture.TrackField<object>(videoFirst ? 1 : 2, "Phase").ToString());
        if (videoFirst) AudioCompleted();
        else VideoCompleted();
        Assert.Single(fixture.Diagnostics, text => text == "Streaming");
        Assert.Equal("Active", fixture.AudioPhase);
        Assert.Equal("Active", fixture.TrackField<object>(1, "Phase").ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task IndependentByteBudgetIncludesBlockedWriteAtExactBoundaryAndResetsOnlyPressuredLane(int lane)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var fixture = new StateFixture();
        foreach (var track in new[] { 1, 2 })
        {
            fixture.SetTrack(track, "Phase", "Active");
            fixture.SetTrack(track, "Announced", 1u);
            fixture.SetTrack(track, "ReadyGeneration", 1u);
        }
        var restartAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SetTrack(2, "RestartLane", restartAudio);
        var writingBytes = lane == 1 ? 4 * 1024 * 1024 : 16 * 1024;
        var queuedPacketBytes = lane == 1 ? 1024 * 1024 : 16 * 1024;
        var maximum = lane == 1 ? 8 * 1024 * 1024 : 512 * 1024;
        Message Packet(int bytes, long pts = 1_000_000) => new(lane == 1 ? MessageType.VideoFrame : MessageType.AudioPacket,
            73, (uint)lane, 1, pts, 0, new byte[bytes]);
        var queue = lane == 1 ? fixture.VideoQueue : fixture.AudioQueue;
        var wake = lane == 1 ? fixture.VideoWake : fixture.AudioWake;
        var writingPacket = Packet(writingBytes, 0);
        fixture.Call("Enqueue", queue, wake, writingPacket);
        using var stream = new PendingPayloadStream(fixture.TransportSocket, "success");
        var writer = fixture.CallAsync("WriteLaneAsync", queue, wake, stream);
        var monitored = fixture.CallAsync("Monitor", writer, lane == 1 ? "CAPTURE_FAILED" : "AUDIO_FAILED");
        await stream.Started.Task.WaitAsync(limit.Token);
        for (var bytes = 0; bytes < maximum - writingBytes - queuedPacketBytes; bytes += queuedPacketBytes)
            fixture.Call("Enqueue", queue, wake, Packet(queuedPacketBytes));
        var otherQueue = lane == 1 ? fixture.AudioQueue : fixture.VideoQueue;
        var healthy = new Message(lane == 1 ? MessageType.AudioPacket : MessageType.VideoFrame, 73,
            lane == 1 ? 2u : 1u, 1, 1_000_000, 0, new byte[4096]);
        fixture.Call("Enqueue", otherQueue, lane == 1 ? fixture.AudioWake : fixture.VideoWake, healthy);
        Assert.False(fixture.Full(lane, Packet(queuedPacketBytes), maximum));
        Assert.True(fixture.Full(lane, Packet(queuedPacketBytes + 4), maximum));
        Assert.Same(writingPacket, fixture.TrackField<Message>(lane, "Writing"));
        fixture.Call("BeginAttempt", (uint)lane, "blocked-write byte pressure", null, -1L, -1L);
        Assert.Equal(lane == 1 ? 2u : 1u, fixture.TrackField<uint>(lane, "Generation"));
        Assert.Equal(1u, fixture.TrackField<uint>(lane == 1 ? 2 : 1, "Generation"));
        Assert.Same(healthy, Assert.Single(otherQueue));
        Assert.Same(writingPacket, fixture.TrackField<Message>(lane, "Writing"));
        if (lane == 1)
        {
            Assert.Equal(MessageType.StreamConfig, Assert.Single(queue).Type);
            Assert.False(restartAudio.Task.IsCompleted);
        }
        else
        {
            Assert.Empty(queue);
            Assert.True(restartAudio.Task.IsCompletedSuccessfully);
        }
        Assert.False(writer.IsCompleted);
        fixture.Call("StopMedia");
        stream.Release.TrySetResult();
        await monitored.WaitAsync(limit.Token);
        Assert.Null(fixture.TerminalError);
    }

    [Fact]
    public void StartupDeadlinesBelongOnlyToTheirUnresolvedTracks()
    {
        using var fixture = new StateFixture();
        fixture.Call("CheckDeadline", 1u);
        fixture.Call("CheckDeadline", 2u);
        fixture.AudioDeadline.Begin(Environment.TickCount64 - 10_000);
        fixture.Call("CheckDeadline", 1u);
        Assert.Throws<TimeoutException>(() => fixture.Call("CheckDeadline", 2u));
    }

    [Fact]
    public void AudioLaneReplacementKeepsTheOriginalRecoveryDeadline()
    {
        using var fixture = new StateFixture();
        var deadline = fixture.AudioDeadline;
        var started = Environment.TickCount64 - 1000;
        deadline.Begin(started);
        fixture.Call("PrepareLaneAttempt", 2u);
        fixture.Call("PrepareLaneAttempt", 2u);
        Assert.Same(deadline, fixture.AudioDeadline);
        deadline.Check(started + 9_999);
        Assert.Throws<TimeoutException>(() => deadline.Check(started + 10_000));
    }

    [Fact]
    public void ReservedAudioFrameCannotStartAfterTerminalFailure()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        var packet = fixture.Packet(1_000_000);
        fixture.SetTrack(2, "Writing", packet);
        using var stream = new PendingPayloadStream(fixture.TransportSocket, "success");
        fixture.Call("FailLane", 2u, new IOException("audio failed"), "AUDIO_FAILED");
        Assert.Null(fixture.CallAsync("StartAudioLaneWrite", stream, packet, 1, CancellationToken.None));
        Assert.Equal(0, stream.WriteCalls);
        Assert.True(fixture.TrackField<bool>(2, "Failed"));
        Assert.False(fixture.TrackField<bool>(1, "Failed"));
    }

    [Fact]
    public void PeerAudioFailureCannotMatchAConfigurationThatHasNotStartedWriting()
    {
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "Writing", new Message(MessageType.StreamConfig, 73, 2, 2, -1, 0,
            JsonData.Bytes(new Sound().Configuration)));
        var failure = new AudioTrackFailure("AUDIO_FAILED", "failed", 2, 1);
        Assert.Throws<ProtocolException>(() =>
            fixture.Call("FailLaneCore", 2u, new IOException("peer failure"), "AUDIO_FAILED", failure));
        Assert.False(fixture.TrackField<bool>(2, "Failed"));
    }

    [Fact]
    public async Task PeerAudioFailureCanMatchAStartedConfigurationWithoutRevivingLane()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.AudioQueue.Enqueue(new Message(MessageType.StreamConfig, 73, 2, 2, -1, 0,
            JsonData.Bytes(new Sound().Configuration)));
        using var stream = new PendingPayloadStream(fixture.TransportSocket, "success");
        var writer = fixture.CallAsync("WriteLaneAttemptAsync", 2u, 1, stream, CancellationToken.None);
        await stream.Started.Task.WaitAsync(limit.Token);
        var failure = new AudioTrackFailure("AUDIO_FAILED", "failed", 2, 1);
        fixture.Call("FailLaneCore", 2u, new IOException("peer failure"), "AUDIO_FAILED", failure);
        stream.Release.TrySetResult();
        await writer.WaitAsync(limit.Token);
        Assert.True(fixture.TrackField<bool>(2, "Failed"));
        Assert.False(fixture.TrackField<bool>(1, "Failed"));
        Assert.Equal(0u, fixture.TrackField<uint>(2, "Announced"));
    }

    [Fact]
    public async Task StartedAudioFrameFinishesAfterTerminalFailureWithoutRevivingLane()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "ReadyGeneration", 2u);
        fixture.SetTrack(2, "ReadyIncarnation", 1);
        fixture.AudioQueue.Enqueue(fixture.Packet(1_000_000));
        using var stream = new PendingPayloadStream(fixture.TransportSocket, "success");
        var writer = fixture.CallAsync("WriteLaneAttemptAsync", 2u, 1, stream, CancellationToken.None);
        await stream.Started.Task.WaitAsync(limit.Token);
        fixture.Call("FailLane", 2u, new IOException("audio failed"), "AUDIO_FAILED");
        stream.Release.TrySetResult();
        await writer.WaitAsync(limit.Token);
        Assert.Equal(2, stream.WriteCalls);
        Assert.True(fixture.TrackField<bool>(2, "Failed"));
        Assert.False(fixture.TrackField<bool>(1, "Failed"));
        Assert.Equal("WaitReady", fixture.AudioPhase);
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("transport", true)]
    [InlineData("write-timeout", true)]
    [InlineData("success", false)]
    public async Task PostWriteCallbackIsSerializedWithStopWithoutHidingTransportOrRecoveryDeadlineFailure(
        string outcome, bool stopping)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var fixture = new StateFixture();
        fixture.PrepareAudio();
        fixture.SetTrack(2, "ReadyGeneration", 2u);
        fixture.SetTrack(2, "ReadyIncarnation", 1);
        fixture.SetTrack(2, "Announced", 2u);
        var packet = fixture.Packet(1_000_000);
        fixture.AudioQueue.Enqueue(packet);
        using var stream = new PendingPayloadStream(fixture.TransportSocket, outcome);
        var writer = fixture.CallAsync("WriteLaneAttemptAsync", 2u, 1, stream, CancellationToken.None);
        var monitored = fixture.CallAsync("Monitor", writer, "AUDIO_FAILED");
        await stream.Started.Task.WaitAsync(limit.Token);
        fixture.Proof(StreamRecovery.Complete, 2, 2, 1_010_000);
        fixture.AudioDeadline.Complete(Environment.TickCount64);
        fixture.AudioDeadline.Begin(Environment.TickCount64 - 10_000);
        if (stopping) fixture.Call("StopMedia");
        stream.Release.TrySetResult();
        await monitored.WaitAsync(limit.Token);
        Assert.Equal(2, stream.WriteCalls);
        Assert.Equal(!stopping && outcome == "success" ? "WaitReady" : "WaitProof", fixture.AudioPhase);
        Assert.True(fixture.AudioDeadline.Pending);
        Assert.Empty(fixture.AudioQueue);
        if (outcome == "success" && stopping) Assert.Null(fixture.TerminalError);
        else if (outcome == "transport") Assert.IsType<IOException>(fixture.TerminalError);
        else if (outcome == "write-timeout") Assert.IsType<TimeoutException>(fixture.TerminalError);
        else
        {
            Assert.Null(fixture.TerminalError);
            Assert.True(fixture.TrackField<bool>(2, "Failed"));
            Assert.False(fixture.TrackField<bool>(1, "Failed"));
        }
    }

    [Fact]
    public async Task StartedControlFrameSurvivesCallerCancellationAndFinishesBeforeStop()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        OrderedControlStream? stream = null;
        using var fixture = new StateFixture(createControl: socket => stream = new OrderedControlStream(socket));
        var ping = fixture.CallAsync("SendControlAsync", Message.Control(MessageType.Ping, 73, new { nonce = 11 }), caller.Token);
        await stream!.Started.Task.WaitAsync(limit.Token);
        caller.Cancel();
        fixture.Call("StopMedia");
        var terminal = fixture.CallAsync("SendControlAsync", Message.Control(MessageType.Stop, 73, new { reason = "user" }), limit.Token);
        Assert.False(ping.IsCompleted);
        Assert.False(terminal.IsCompleted);
        Assert.Equal(2, stream.WriteCalls);
        stream.Release.TrySetResult();
        await Task.WhenAll(ping, terminal).WaitAsync(limit.Token);
        Assert.Equal(4, stream.WriteCalls);
        using var packets = new MemoryStream(stream.Bytes.ToArray());
        Assert.Equal(MessageType.Ping, (await Wire.ReadAsync(packets, limit.Token)).Type);
        Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(packets, limit.Token)).Type);
        Assert.Equal(packets.Length, packets.Position);
    }

    private sealed class OrderedControlStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public MemoryStream Bytes { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WriteCalls { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++WriteCalls == 2)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            await Bytes.WriteAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Bytes.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class PendingPayloadStream(Socket socket, string outcome) : NetworkStream(socket, ownsSocket: false)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WriteCalls { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++WriteCalls == 1) return;
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (outcome == "transport") throw new IOException("independent failed TCP payload");
            if (outcome == "write-timeout") throw new OperationCanceledException("independent TCP write deadline", cancellationToken);
        }
    }

    private sealed class GatedWireStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private int writes;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref writes) == 2)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static long NowUs() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
    private static readonly byte[] Key = [0, 0, 0, 1, 0x65, 0xb8];

    private static byte[] Configuration()
    {
        var bits = new List<int>();
        void Add(uint value, int count)
        {
            for (var index = count - 1; index >= 0; index--) bits.Add((int)(value >> index & 1));
        }
        void Unsigned(uint value)
        {
            var count = 32 - System.Numerics.BitOperations.LeadingZeroCount(value + 1);
            Add(0, count - 1); Add(value + 1, count);
        }
        Add(66, 8); Add(0, 8); Add(30, 8);
        Unsigned(0); Unsigned(0); Unsigned(0); Unsigned(0); Unsigned(1); Add(0, 1);
        Unsigned(39); Unsigned(22); Add(1, 1); Add(1, 1); Add(1, 1);
        Unsigned(0); Unsigned(0); Unsigned(0); Unsigned(4); Add(0, 1); Add(1, 1);
        var sps = new byte[1 + (bits.Count + 7) / 8];
        sps[0] = 0x67;
        for (var index = 0; index < bits.Count; index++) sps[1 + index / 8] |= (byte)(bits[index] << (7 - index % 8));
        return AnnexB.Join([sps, [0x68, 0xce, 0x06, 0xe2]]);
    }

    private sealed class Video : IRecoverableVideoSource
    {
        private readonly Channel<EncodedVideo> frames = Channel.CreateUnbounded<EncodedVideo>();
        public System.Collections.Concurrent.ConcurrentQueue<long> SyncRequests { get; } = new();
        public string EncoderName => "Synthetic baseline recovery";
        public int Width => 640;
        public int Height => 360;
        public bool SupportsStreamRecovery { get; init; } = true;
        public ValueTask RequestKeyFrameAsync(CancellationToken token)
        {
            SyncRequests.Enqueue(Environment.TickCount64);
            return ValueTask.CompletedTask;
        }
        public ValueTask Offer(long? pts = null, bool key = true) =>
            frames.Writer.WriteAsync(new(key ? Key : [0, 0, 0, 1, 0x41, 0xe0], pts ?? NowUs(), Configuration()));
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            yield return new(Key, NowUs() - 1_000_000, Configuration());
            await foreach (var frame in frames.Reader.ReadAllAsync(token)) yield return frame;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Sound(string codec = "raw") : IAudioSource
    {
        private readonly Channel<AudioPacket> packets = Channel.CreateUnbounded<AudioPacket>();
        public bool Started { get; private set; }
        public System.Text.Json.Nodes.JsonNode Configuration
        {
            get
            {
                var json = JsonData.Object(("codec", codec), ("sampleRate", 48000), ("channels", 2));
                if (codec == "raw")
                {
                    json["sampleFormat"] = "s16le";
                    json["csd"] = JsonData.Value(Array.Empty<string>());
                }
                else if (codec == "aac") json["csd"] = JsonData.Value(new[] { "EZA=" });
                else
                {
                    byte[] head = [.. "OpusHead"u8, 1, 2, 0x38, 1, 0x80, 0xbb, 0, 0, 0, 0, 0];
                    json["csd"] = JsonData.Value(new[] { Convert.ToBase64String(head) });
                    json["codecDelayNs"] = 6_500_000;
                    json["seekPrerollNs"] = 80_000_000;
                }
                return json;
            }
        }
        public void BeginTransmission() => Started = true;
        public ValueTask Offer(AudioPacket packet) => packets.Writer.WriteAsync(packet);
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken token) => packets.Reader.ReadAllAsync(token);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SocketFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(12)), stop = new();
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> sockets = [];
        private readonly Dictionary<int, TcpClient> media = [];
        private readonly Video source = new();
        private readonly string codec;
        private bool sentAudio;
        private int audioIncarnation = 1;
        private const string AudioNonce = "0123456789abcdef0123456789abcdef";
        public Sound Sound { get; }
        public AudioPacket? LastAudio { get; private set; }
        public long[] SyncRequests => source.SyncRequests.ToArray();
        private readonly Task run;
        private long session;
        private NetworkStream Control => sockets[0].GetStream();
        public SocketFixture(string codec = "raw")
        {
            this.codec = codec;
            Sound = new(codec);
            listener.Start();
            run = new SenderSession().RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic receiver", false),
                new(EnableAudio: true, AudioCodec: codec), source, _ => { }, stop.Token, Sound);
        }
        public async Task Connect()
        {
            sockets.Add(await listener.AcceptTcpClientAsync(limit.Token));
            var hello = await Wire.ReadAsync(Control, limit.Token);
            Assert.True(StrictJson.Boolean(hello.Json(), "streamRecovery"));
            Assert.Equal(2, StrictJson.Integer(hello.Json(), "streamRecoveryVersion"));
            var response = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
                ("name", "Synthetic receiver"), ("uncappedFps", true), ("streamRecovery", true),
                ("streamRecoveryVersion", 2), ("videoClockVersion", 1),
                ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision));
            response["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
            await Wire.WriteAsync(Control, Message.Control(MessageType.Hello, 0, response), limit.Token);
            var request = await Wire.ReadAsync(Control, limit.Token);
            session = request.Session;
            await Wire.WriteAsync(Control, Message.Control(MessageType.SessionAccept, session,
                new { tracks = new[] { 1, 2 }, mediaToken = new string('A', 64),
                    receiverOptions = request.Json().GetProperty("receiverOptions") }), limit.Token);
            for (var index = 0; index < 2; index++)
            {
                var socket = await listener.AcceptTcpClientAsync(limit.Token);
                sockets.Add(socket);
                var association = await Wire.ReadAsync(socket.GetStream(), limit.Token);
                var channel = StrictJson.String(association.Json(), "channel", 16);
                Assert.Contains(channel, new[] { "video", "audio" });
                Assert.True(media.TryAdd(channel == "video" ? 1 : 2, socket));
                Assert.Equal(1, StrictJson.Integer(association.Json(), "incarnation"));
                await Wire.WriteAsync(socket.GetStream(), Message.Control(MessageType.Hello, session,
                    new { channel, incarnation = 1 }), limit.Token);
            }
            Assert.Equal(MessageType.StreamConfig, (await ReadMedia(1)).Type);
            var audioConfig = await ReadMedia(2);
            Assert.Equal(MessageType.StreamConfig, audioConfig.Type);
            Assert.False(audioConfig.Json().TryGetProperty("recoveryPtsUs", out _));
        }
        public Task Ready(uint track, uint generation)
        {
            var body = JsonData.Object(("ok", true), ("incarnation", track == 2 ? audioIncarnation : 1));
            if (track == 2 && codec != "raw") body["readyNonce"] = AudioNonce;
            return Wire.WriteAsync(Control,
                new(MessageType.StreamReady, session, track, generation, -1, 0, JsonData.Bytes(body)), limit.Token).AsTask();
        }
        public Task<Message> ReadMedia(int track) => Wire.ReadAsync(media[track].GetStream(), limit.Token).AsTask();
        public async Task<Message> ReplaceAudioLane()
        {
            var socket = await listener.AcceptTcpClientAsync(limit.Token);
            sockets.Add(socket);
            var hello = await Wire.ReadAsync(socket.GetStream(), limit.Token);
            Assert.Equal("audio", StrictJson.String(hello.Json(), "channel", 16));
            var incarnation = StrictJson.Integer(hello.Json(), "incarnation");
            Assert.True(incarnation > audioIncarnation);
            audioIncarnation = incarnation;
            media[2] = socket;
            await Wire.WriteAsync(socket.GetStream(), Message.Control(MessageType.Hello, session,
                new { channel = "audio", incarnation }), limit.Token);
            return await ReadMedia(2);
        }
        public async Task<Message> ReadAudioCommit()
        {
            while (true)
            {
                var packet = await Wire.ReadAsync(Control, limit.Token);
                if (packet.Type == MessageType.Ping) continue;
                Assert.Equal(MessageType.AudioRecoveryCommit, packet.Type);
                return packet;
            }
        }
        public int MediaAvailable(int track) => media[track].Available;
        public Task SendVideo(long? pts = null, bool key = true) => source.Offer(pts, key).AsTask();
        public Task SendAudio(long? pts = null)
        {
            var timestamp = pts ?? NowUs();
            LastAudio = new(codec == "raw" ? Enumerable.Repeat((byte)0x35, 3840).ToArray() :
                codec == "opus" ? [0xf8, 0xff, 0xfe] : [1, 2, 3], timestamp)
                { EncoderEpochFirstAccessUnit = codec == "raw" ? null : !sentAudio };
            sentAudio = true;
            return Sound.Offer(LastAudio).AsTask();
        }
        public Task Proof(string state, int track, int generation, long pts = -1)
        {
            var json = JsonData.Object(("state", state), ("message", "Independent track recovery"), ("track", track),
                ("generation", generation), ("incarnation", track == 2 ? audioIncarnation : 1));
            if (pts >= 0) json[track == 1 ? "keyPtsUs" : "audioPtsUs"] = StreamRecovery.Timestamp(pts);
            if (track == 2 && codec != "raw" && state == StreamRecovery.Complete) json["readyNonce"] = AudioNonce;
            return Wire.WriteAsync(Control, Message.Control(MessageType.Status, session, json), limit.Token).AsTask();
        }
        public Task SendAudioFailure(int generation, int incarnation) =>
            Wire.WriteAsync(Control, Message.Control(MessageType.Error, session,
                JsonData.Object(("code", "AUDIO_FAILED"), ("message", "peer audio failed"), ("fatal", false),
                    ("track", 2), ("generation", generation), ("incarnation", incarnation))), limit.Token).AsTask();
        public async Task<AudioTrackFailure> ReadAudioFailure()
        {
            while (true)
            {
                var packet = await Wire.ReadAsync(Control, limit.Token);
                if (packet.Type == MessageType.Ping) continue;
                Assert.Equal(MessageType.Error, packet.Type);
                return StreamRecovery.ParseAudioTrackFailure(packet.Json());
            }
        }
        public async Task Barrier()
        {
            await Wire.WriteAsync(Control, Message.Control(MessageType.Ping, session, new { nonce = 17 }), limit.Token);
            while (true)
            {
                var packet = await Wire.ReadAsync(Control, limit.Token);
                if (packet.Type == MessageType.Pong) break;
                Assert.Equal(MessageType.Ping, packet.Type);
            }
        }
        public async Task Stop()
        {
            stop.Cancel();
            while (true)
            {
                var packet = await Wire.ReadAsync(Control, limit.Token);
                if (packet.Type == MessageType.Stop) break;
                Assert.Equal(MessageType.Ping, packet.Type);
            }
            await Wire.WriteAsync(Control, Message.Control(MessageType.SessionEnd, session, new { reason = "user" }), limit.Token);
            await run.WaitAsync(limit.Token);
        }
        public async Task AssertFailure(string expected)
        {
            while (true)
            {
                var packet = await Wire.ReadAsync(Control, limit.Token);
                if (packet.Type == MessageType.Ping) continue;
                Assert.Equal(MessageType.Error, packet.Type);
                Assert.True(StrictJson.Boolean(packet.Json(), "fatal"));
                Assert.Equal("PROTOCOL", StrictJson.String(packet.Json(), "code", 80));
                break;
            }
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
            Assert.Contains(expected, error.Message);
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            foreach (var socket in sockets) socket.Dispose();
            listener.Stop();
            try { await run.WaitAsync(TimeSpan.FromSeconds(12)); }
            catch (IOException) { }
            stop.Dispose(); limit.Dispose();
        }
    }

    private sealed class StateFixture : IDisposable
    {
        private static readonly Type Type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Socket peer;
        private readonly NetworkStream control;
        private readonly object sender;
        public System.Collections.Concurrent.ConcurrentQueue<string> Diagnostics { get; } = new();
        public long AttemptAt { get; } = Environment.TickCount64;
        public StateFixture(bool withAudio = true, Func<Socket, NetworkStream>? createControl = null,
            Action<string>? onStatus = null)
        {
            listener.Start();
            socket.Connect(listener.LocalEndpoint);
            peer = listener.AcceptSocket();
            control = createControl?.Invoke(socket) ?? new(socket, ownsSocket: false);
            sender = Activator.CreateInstance(Type, BindingFlags.Instance | BindingFlags.NonPublic, null,
                [new CaptureSettings(EnableAudio: withAudio, AudioCodec: "raw"), new Video(), withAudio ? new Sound() : null,
                    (Action<string>)(text => { Diagnostics.Enqueue(text); onStatus?.Invoke(text); }),
                    73L, control, null, null], null)!;
            Set("audioConfiguration", JsonData.Bytes(new Sound().Configuration));
            Set("configuration", Configuration());
            SetTrack(1, "Incarnation", 1);
            SetTrack(2, "Incarnation", 1);
        }
        public Queue<Message> AudioQueue => Field<Queue<Message>>("audio");
        public Queue<Message> VideoQueue => Field<Queue<Message>>("video");
        public object Gate => TrackField<object>(1, "Gate");
        public long[] SyncRequestTimes => Field<Video>("source").SyncRequests.ToArray();
        public SemaphoreSlim AudioWake => Field<SemaphoreSlim>("audioWake");
        public SemaphoreSlim VideoWake => Field<SemaphoreSlim>("videoWake");
        public Socket TransportSocket => socket;
        public NetworkStream OpenPeerStream() => new(peer, ownsSocket: false);
        public Exception? TerminalError => (Exception?)Field<object>("terminal").GetType().GetProperty("Error")!.GetValue(Field<object>("terminal"));
        public string AudioPhase => TrackField<object>(2, "Phase").ToString()!;
        public RecoveryDeadline AudioDeadline => TrackField<RecoveryDeadline>(2, "Deadline");
        private object Track(int track) => Field<object>(track == 1 ? "videoRecovery" : "audioRecovery");
        public T TrackField<T>(int track, string name) => (T)Track(track).GetType().GetField(name)!.GetValue(Track(track))!;
        public void SetTrack(int track, string name, object value)
        {
            var field = Track(track).GetType().GetField(name)!;
            field.SetValue(Track(track), field.FieldType.IsEnum ? Enum.Parse(field.FieldType, (string)value) : value);
        }
        private T Field<T>(string name) => (T)Type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        public void Set(string name, object value) => Type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sender, value);
        public void Call(string name, params object?[] arguments)
        {
            try { Type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, arguments); }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); }
        }
        public Task CallAsync(string name, params object?[] arguments) =>
            (Task)Type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, arguments)!;
        public bool Full(int track, Message incoming, int maximumBytes) =>
            (bool)Type.GetMethod("Full", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender,
                [track == 1 ? VideoQueue : AudioQueue, incoming, maximumBytes])!;
        public void PrepareAudio()
        {
            SetTrack(2, "Generation", 2u); SetTrack(2, "Phase", "WaitProof"); SetTrack(2, "Cutoff", 1_000_000L);
            SetTrack(2, "RestartLane", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            AudioDeadline.Begin(AttemptAt);
        }
        public Message Packet(long pts) => new(MessageType.AudioPacket, 73, 2, TrackField<uint>(2, "Generation"),
            pts, 0, new byte[3840]);
        public void Proof(string state, int track, int generation, long pts = -1, int? incarnation = null)
        {
            var json = JsonData.Object(("state", state), ("message", "proof"), ("track", track),
                ("generation", generation), ("incarnation", incarnation ?? TrackField<int>(track, "Incarnation")));
            if (pts >= 0) json[track == 1 ? "keyPtsUs" : "audioPtsUs"] = StreamRecovery.Timestamp(pts);
            Call("HandleProof", state, StrictJson.Parse(JsonData.Bytes(json)));
        }
        public void CompressedProof(long pts, string nonce)
        {
            var json = JsonData.Object(("state", StreamRecovery.Complete), ("message", "Independent track recovery"), ("track", 2),
                ("generation", TrackField<uint>(2, "Generation")), ("incarnation", TrackField<int>(2, "Incarnation")),
                ("audioPtsUs", StreamRecovery.Timestamp(pts)), ("readyNonce", nonce));
            Call("HandleProof", StreamRecovery.Complete, StrictJson.Parse(JsonData.Bytes(json)));
        }
        public void Dispose()
        {
            Call("StopMedia");
            foreach (var name in new[] { "videoCleanup", "audioCleanup" })
                Field<Task?>(name)?.GetAwaiter().GetResult();
            Field<CancellationTokenSource>("media").Dispose();
            Field<CancellationTokenSource>("transport").Dispose();
            Field<CancellationTokenSource>("laneWrites").Dispose();
            Field<SemaphoreSlim>("videoWake").Dispose();
            Field<SemaphoreSlim>("audioWake").Dispose();
            Field<SemaphoreSlim>("controlGate").Dispose();
            control.Dispose(); peer.Dispose(); socket.Dispose(); listener.Stop();
        }
    }
}
