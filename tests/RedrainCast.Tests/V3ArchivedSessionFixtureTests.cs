using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using Xunit;
using ReceiverWire = RedrainCast.Receive.Core.Wire;
using SenderWire = RedrainCast.Send.Core.Wire;

namespace RedrainCast.Tests;

public sealed class V3ArchivedSessionFixtureTests
{
    private const string FixtureHash = "0AEEC15D147A63D16FBD3AEAC50AFBB66BCDD973037A5ACD9201EE6A10782AD6";

    public static IEnumerable<object[]> Cases
    {
        get
        {
            using var fixture = Load();
            return fixture.RootElement.GetProperty("cases").EnumerateArray()
                .Select(item => new object[] { item.GetProperty("name").GetString()! }).ToArray();
        }
    }

    [Fact]
    public void FixtureIdentityAndCaseSetArePreserved()
    {
        using var fixture = Load();
        var root = fixture.RootElement;
        Assert.Equal("v3-modeled-h264-raw-640x480-r1", root.GetProperty("id").GetString());
        var cases = root.GetProperty("cases").EnumerateArray().ToArray();
        Assert.Equal(39, cases.Length);
        Assert.Equal(39, cases.Select(item => item.GetProperty("name").GetString()).Distinct().Count());
        Assert.Equal(37, cases.Count(item => item.GetProperty("valid").GetBoolean()));
        Assert.Equal(2, cases.Count(item => !item.GetProperty("valid").GetBoolean()));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ArchivedHeadersAndPayloadsArePinnedButRejectedByV4Codecs(string name)
    {
        using var fixture = Load();
        var item = Find(fixture, name);
        var bytes = Convert.FromHexString(item.GetProperty("hex").GetString()!);
        var payload = item.TryGetProperty("payloadUtf8", out var text)
            ? Encoding.UTF8.GetBytes(text.GetString()!)
            : Convert.FromHexString(item.GetProperty("payloadHex").GetString()!);
        Assert.True(bytes.AsSpan(0, 4).SequenceEqual("SCPY"u8));
        Assert.Equal(item.GetProperty("version").GetInt32(), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)));
        Assert.Equal(item.GetProperty("type").GetInt32(), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(6)));
        Assert.Equal(item.GetProperty("payloadBytes").GetInt32(), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)));
        Assert.Equal(item.GetProperty("flags").GetUInt32(), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(12)));
        Assert.Equal(item.GetProperty("session").GetInt64(), BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(16)));
        Assert.Equal(item.GetProperty("track").GetUInt32(), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(24)));
        Assert.Equal(item.GetProperty("generation").GetUInt32(), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(28)));
        Assert.Equal(long.Parse(item.GetProperty("ptsUs").GetString()!), BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)));
        Assert.Equal(payload.Length, item.GetProperty("payloadBytes").GetInt32());
        Assert.Equal(payload, bytes[40..]);

        var historical = ReadHistoricalPacket(bytes);
        Assert.Equal(item.GetProperty("type").GetInt32(), (int)historical.Type);
        Assert.Equal(item.GetProperty("session").GetInt64(), historical.Session);
        Assert.Equal(item.GetProperty("track").GetUInt32(), historical.Track);
        Assert.Equal(item.GetProperty("generation").GetUInt32(), historical.Generation);
        Assert.Equal(long.Parse(item.GetProperty("ptsUs").GetString()!), historical.PtsUs);
        Assert.Equal(item.GetProperty("flags").GetUInt32(), historical.Flags);
        Assert.Equal(payload, historical.Payload);

        if (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)) == 3)
        {
            using var receiverInput = new MemoryStream(bytes);
            var receiverError = await Assert.ThrowsAsync<RedrainCast.Receive.Core.ProtocolException>(
                () => ReceiverWire.ReadAsync(receiverInput).AsTask());
            Assert.Equal("VERSION", receiverError.Code);
            using var senderInput = new MemoryStream(bytes);
            await Assert.ThrowsAsync<RedrainCast.Send.Core.ProtocolException>(
                () => SenderWire.ReadAsync(senderInput, default).AsTask());
        }

        using var explicitV3Input = new MemoryStream(bytes);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => ReceiverWire.ReadAsync(explicitV3Input, version: 3).AsTask());
        using var explicitV3Output = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => ReceiverWire.WriteAsync(explicitV3Output, historical, version: 3).AsTask());
        Assert.Equal(0, explicitV3Output.Length);
    }

    [Fact]
    public async Task ArchivedPayloadSchemaRetainsHistoricalNegotiationAndRecoverySemantics()
    {
        using var fixture = Load();
        var senderHello = (await ReadPacket(fixture, "sender-hello")).Object();
        var receiverHello = (await ReadPacket(fixture, "receiver-hello")).Object();
        foreach (var hello in new[] { senderHello, receiverHello })
        {
            Assert.Equal(3, Assert.Single(hello.GetProperty("versions").EnumerateArray()).GetInt32());
            Assert.True(StreamRecovery.Negotiated(hello));
            Assert.True(TrackNegotiation.Capability(hello, "videoClockVersion"));
            Assert.True(hello.GetProperty("videoRotation").GetBoolean());
        }
        var caps = ReceiverOptionProtocol.Capabilities(senderHello)
            .Intersect(ReceiverOptionProtocol.Capabilities(receiverHello));
        var request = CastRequest.Parse((await ReadPacket(fixture, "session-request")).Object(), caps,
            independentVideoClock: true);
        Assert.Equal(new[] { 1u, 2u }, request.Tracks);
        Assert.True(request.IndependentVideoClock);
        Assert.Equal("h264", request.VideoCodec);
        Assert.Equal("raw", request.AudioCodec);
        Assert.Equal(60, request.FramesPerSecond);
        Assert.Equal(new ReceiverOptions(false, 250, 250), request.EffectiveOptions);
        var accept = (await ReadPacket(fixture, "session-accept")).Object();
        TrackNegotiation.RequireTracks(accept, true, true);
        ReceiverOptionProtocol.RequireAcknowledgement(accept, request.EffectiveOptions);
        var token = fixture.RootElement.GetProperty("token").GetString();
        Assert.Equal(token, accept.GetProperty("mediaToken").GetString());
        foreach (var lane in new[] { "video", "audio" })
        {
            var attach = (await ReadPacket(fixture, $"{lane}-attach")).Object();
            Assert.Equal("media", attach.GetProperty("role").GetString());
            Assert.Equal(lane, attach.GetProperty("channel").GetString());
            Assert.Equal(token, attach.GetProperty("token").GetString());
            Assert.Equal(lane, (await ReadPacket(fixture, $"{lane}-ack")).Object().GetProperty("channel").GetString());
        }

        var state = new TrackState(request);
        foreach (var track in new[] { "video", "audio" })
        {
            var first = await ReadPacket(fixture, $"{track}-config-1");
            var second = await ReadPacket(fixture, $"{track}-config-2");
            state.Configure(first);
            var ready1 = await ReadPacket(fixture, $"{track}-ready-1");
            Assert.True(ready1.Object().GetProperty("ok").GetBoolean());
            state.MarkReady(ready1.Track);
            state.Configure(second);
            var ready2 = await ReadPacket(fixture, $"{track}-ready-2");
            Assert.True(ready2.Object().GetProperty("ok").GetBoolean());
            state.MarkReady(ready2.Track);
            Assert.Equal(first.Track, ready1.Track);
            Assert.Equal(second.Track, ready2.Track);
            Assert.Equal(first.Generation, ready1.Generation);
            Assert.Equal(second.Generation, ready2.Generation);
        }
        var cutoff = StreamRecovery.Timestamp((await ReadPacket(fixture, "audio-config-2")).Object(), "recoveryPtsUs");
        Assert.Equal((await ReadPacket(fixture, "audio-packet-2")).PtsUs, cutoff);
        foreach (var generation in new[] { 1, 2 })
        {
            var key = await ReadPacket(fixture, $"video-key-{generation}");
            foreach (var (name, expectedState) in new[] { ($"video-key-proof-{generation}", StreamRecovery.Key),
                         ($"video-complete-{generation}", StreamRecovery.Complete) })
            {
                var proof = (await ReadPacket(fixture, name)).Object();
                Assert.Equal(expectedState, proof.GetProperty("state").GetString());
                Assert.Equal(1, proof.GetProperty("track").GetInt32());
                Assert.Equal((uint)generation, StreamRecovery.Generation(proof));
                Assert.Equal(key.PtsUs, StreamRecovery.Timestamp(proof, "keyPtsUs"));
            }
        }
        var audioProof = (await ReadPacket(fixture, "audio-complete-2")).Object();
        Assert.Equal(StreamRecovery.Complete, audioProof.GetProperty("state").GetString());
        Assert.Equal(2, audioProof.GetProperty("track").GetInt32());
        Assert.Equal(2u, StreamRecovery.Generation(audioProof));
        Assert.Equal(cutoff, StreamRecovery.Timestamp(audioProof, "audioPtsUs"));
        foreach (var interval in fixture.RootElement.GetProperty("sourceIntervals").EnumerateArray())
        {
            var packet = await ReadPacket(fixture, interval.GetProperty("case").GetString()!);
            var frames = RecoveryAudio.Frames("raw", packet.Payload);
            Assert.Equal(interval.GetProperty("frames").GetInt32(), frames);
            Assert.Equal(interval.GetProperty("generation").GetUInt32(), packet.Generation);
            Assert.Equal(long.Parse(interval.GetProperty("startPtsUs").GetString()!), packet.PtsUs);
            Assert.Equal(long.Parse(interval.GetProperty("endPtsUs").GetString()!), RecoveryAudio.End(packet.PtsUs, frames));
        }
        var stale = await ReadPacket(fixture, "post-config-stale-video");
        Assert.True(Find(fixture, "post-config-stale-video").GetProperty("valid").GetBoolean());
        Assert.Equal("PROTOCOL", Find(fixture, "post-config-stale-video").GetProperty("semanticError").GetString());
        var error = Assert.Throws<RedrainCast.Receive.Core.ProtocolException>(() => state.Media(stale));
        Assert.Equal("PROTOCOL", error.Code);
        state.Media(await ReadPacket(fixture, "video-key-2"));
    }

    [Fact]
    public async Task ArchivedStaleVideoPayloadRemainsInvalidAfterReady()
    {
        using var fixture = Load();
        var request = CastRequest.Parse((await ReadPacket(fixture, "session-request")).Object(),
            new ReceiverOptionCapabilities(true, true, true), independentVideoClock: true);
        var state = new TrackState(request);
        state.Configure(await ReadPacket(fixture, "video-config-1"));
        state.MarkReady((await ReadPacket(fixture, "video-ready-1")).Track);
        state.Configure(await ReadPacket(fixture, "video-config-2"));
        state.MarkReady((await ReadPacket(fixture, "video-ready-2")).Track);
        var error = Assert.Throws<RedrainCast.Receive.Core.ProtocolException>(
            () => state.Media(ReadHistoricalPacket(
                Convert.FromHexString(Find(fixture, "post-config-stale-video").GetProperty("hex").GetString()!))));
        Assert.Equal("PROTOCOL", error.Code);
    }

    private static JsonDocument Load()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "v3-current-session.json"));
        Assert.Equal(103362, bytes.Length);
        Assert.Equal(FixtureHash, Convert.ToHexString(SHA256.HashData(bytes)));
        return JsonDocument.Parse(bytes);
    }

    private static JsonElement Find(JsonDocument fixture, string name) =>
        fixture.RootElement.GetProperty("cases").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == name);

    private static Task<Packet> ReadPacket(JsonDocument fixture, string name) =>
        Task.FromResult(ReadHistoricalPacket(Convert.FromHexString(Find(fixture, name).GetProperty("hex").GetString()!)));

    // The pinned archive is decoded here only to inspect historical payload semantics; current codecs reject its framing.
    private static Packet ReadHistoricalPacket(byte[] bytes)
    {
        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8));
        Assert.Equal(bytes.Length - 40, payloadLength);
        return new Packet((PacketType)BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(6)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(16)),
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(24)),
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(28)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)),
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(12)),
            bytes[40..]);
    }
}
