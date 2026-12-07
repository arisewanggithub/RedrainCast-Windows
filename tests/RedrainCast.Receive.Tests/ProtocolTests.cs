using System.Buffers.Binary;
using System.Text;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ProtocolTests
{
    [Theory]
    [InlineData(0u, 0)]
    [InlineData(1u, 0)]
    [InlineData(2u, 90)]
    [InlineData(3u, 90)]
    [InlineData(4u, 180)]
    [InlineData(5u, 180)]
    [InlineData(6u, 270)]
    [InlineData(7u, 270)]
    public async Task RotationFlagsRoundTripWithoutChangingPtsOrPayload(uint flags, int degrees)
    {
        var packet = new Packet(PacketType.VideoFrame, 1, 1, 1, 1234567890123, flags, [1, 2, 3]);
        foreach (var version in new[] { Wire.Version })
        {
            using var stream = new MemoryStream();
            await Wire.WriteAsync(stream, packet, version: version);
            stream.Position = 0;
            var result = await Wire.ReadAsync(stream, version: version);
            Assert.Equal(degrees, result.VideoRotationDegrees);
            Assert.Equal(flags, result.Flags);
            Assert.Equal(packet.PtsUs, result.PtsUs);
            Assert.Equal(packet.Payload, result.Payload);
        }
    }

    [Fact]
    public async Task HeaderIsExactlyBigEndianV4()
    {
        var packet = new Packet(PacketType.VideoFrame, 0x0102030405060708, 1, 2, 0x1112131415161718, 1, [0xAA]);
        using var output = new MemoryStream();
        await Wire.WriteAsync(output, packet, version: Wire.Version);
        Assert.Equal("53435059000400080000000100000001010203040506070800000001000000021112131415161718AA",
            Convert.ToHexString(output.ToArray()));
        output.Position = 0;
        var result = await Wire.ReadAsync(output, version: Wire.Version);
        Assert.Equal(packet with { Payload = result.Payload }, result);
        Assert.Equal(packet.Payload, result.Payload);
    }

    [Fact]
    public async Task AudioRecoveryCommitUsesTrackedV4AudioHeader()
    {
        var packet = new Packet(PacketType.AudioRecoveryCommit, 5, 2, 3, -1, 0,
            """{"incarnation":1,"readyNonce":"0123456789abcdef0123456789abcdef","recoveryPtsUs":"42","bootstrap":"midstream"}"""u8.ToArray());
        using var output = new MemoryStream();
        await Wire.WriteAsync(output, packet);
        Assert.Equal(16, BinaryPrimitives.ReadUInt16BigEndian(output.ToArray().AsSpan(6)));
        output.Position = 0;
        var result = await Wire.ReadAsync(output);
        Assert.Equal(packet with { Payload = result.Payload }, result);
        Assert.Equal(packet.Payload, result.Payload);
    }

    [Theory]
    [InlineData("2.0")]
    [InlineData("2e0")]
    [InlineData("true")]
    [InlineData("\"2\"")]
    [InlineData("1")]
    public void InvalidHelloCommitRevisionReportsVersion(string value)
    {
        var packet = new Packet(PacketType.Hello, 0, 0, 0, -1, 0,
            Encoding.UTF8.GetBytes($"{{\"audioRecoveryCommitRevision\":{value}}}"));
        var error = Assert.Throws<ProtocolException>(() => packet.Object());
        Assert.Equal("VERSION", error.Code);
    }

    [Fact]
    public async Task FragmentationAndCoalescingPreservePackets()
    {
        using var bytes = new MemoryStream();
        await Wire.WriteAsync(bytes, Packet.Control(PacketType.Ping, 5, new { nonce = -123 }));
        await Wire.WriteAsync(bytes, Packet.Control(PacketType.Pong, 5, new { nonce = -123 }));
        using var input = new FragmentedStream(bytes.ToArray());
        Assert.Equal(PacketType.Ping, (await Wire.ReadAsync(input)).Type);
        Assert.Equal(PacketType.Pong, (await Wire.ReadAsync(input)).Type);
        Assert.Equal(bytes.Length, input.Position);
    }

    [Theory]
    [InlineData("16030100", "PROTOCOL")]
    [InlineData("534350590002", "VERSION")]
    [InlineData("534350590001", "VERSION")]
    public async Task MagicAndVersionFailWithoutWaitingForRemainingHeader(string hex, string code)
    {
        using var input = new MemoryStream(Convert.FromHexString(hex));
        var error = await Assert.ThrowsAsync<ProtocolException>(async () => await Wire.ReadAsync(input));
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData(2, 0, 0, 0, 0, -1, 0)]
    [InlineData(99, 0, 0, 0, 0, -1, 0)]
    [InlineData(8, 4194305, 0, 1, 1, 0, 0)]
    [InlineData(9, 262145, 0, 2, 1, 0, 0)]
    [InlineData(1, 65537, 0, 0, 0, -1, 0)]
    [InlineData(8, 0, 0, 1, 1, 0, 0)]
    [InlineData(8, 1, 0, 2, 1, 0, 0)]
    [InlineData(9, 1, 0, 1, 1, 0, 0)]
    [InlineData(8, 1, 8, 1, 1, 0, 0)]
    [InlineData(9, 1, 1, 2, 1, 0, 0)]
    [InlineData(16, 2, 0, 1, 1, -1, 0)]
    [InlineData(16, 2, 1, 2, 1, -1, 0)]
    [InlineData(16, 2, 0, 2, 1, 0, 0)]
    [InlineData(1, 1, 2, 0, 0, -1, 0)]
    [InlineData(8, 1, 0, 1, 0, 0, 0)]
    [InlineData(8, 1, 0, 1, 1, -1, 0)]
    [InlineData(1, 0, 0, 1, 0, -1, 0)]
    [InlineData(8, 1, 0, 1, 1, 0, -1)]
    public async Task InvalidHeaderFailsBeforePayloadRead(int type, int length, int flags, int track,
        int generation, long pts, long session)
    {
        var header = new byte[40];
        "SCPY"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), Wire.Version);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), (ushort)type);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), flags);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(16), session == 0 ? 1 : session);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(24), track);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(28), generation);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(32), pts);
        using var input = new MemoryStream(header);
        var error = await Assert.ThrowsAsync<ProtocolException>(
            async () => await Wire.ReadAsync(input, version: Wire.Version));
        Assert.Equal("PROTOCOL", error.Code);
    }

    [Theory]
    [InlineData("{}{}")]
    [InlineData("[]")]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"x\":{\"y\":1,\"y\":2}}")]
    [InlineData("{\"x\":2147483648}")]
    [InlineData("{\"x\":1.5}")]
    [InlineData("{\"x\":NaN}")]
    [InlineData("{\"x\":\"\\uD800\"}")]
    [InlineData("{\"\\uD800\":1}")]
    public void StrictJsonRejectsInvalidObjects(string json) =>
        Assert.Throws<ProtocolException>(() => JsonObject.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void InvalidUtf8IsNotReplaced() =>
        Assert.Throws<ProtocolException>(() => JsonObject.Parse([123, 34, 120, 34, 58, 34, 255, 34, 125]));

    [Fact]
    public void UnknownFieldsAreIgnoredButStillStructurallyValidated()
    {
        var json = JsonObject.Parse("""{"role":"sender","sessionCode":"ignored","extra":[{"n":1}]}"""u8);
        Assert.Equal("sender", JsonObject.Text(json, "role"));
        Assert.Throws<ProtocolException>(() => JsonObject.Parse("""{"extra":{"duplicate":1,"duplicate":2}}"""u8));
    }

    [Fact]
    public async Task PayloadProgressReportsPartialReadsWithoutChangingPacketBytes()
    {
        using var bytes = new MemoryStream();
        await Wire.WriteAsync(bytes, new(PacketType.VideoFrame, 1, 1, 1, 0, 1, [1, 2, 3, 4]));
        using var input = new FragmentedStream(bytes.ToArray());
        var progress = new List<int>();
        var packet = await Wire.ReadAsync(input, default, (incoming, received, total) =>
        {
            Assert.Equal(PacketType.VideoFrame, incoming.Type);
            Assert.Equal(4, total);
            progress.Add(received);
        });
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, progress);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, packet.Payload);
    }

    [Fact]
    public async Task PayloadProgressDoesNotMaskTruncatedInput()
    {
        using var bytes = new MemoryStream();
        await Wire.WriteAsync(bytes, new(PacketType.VideoFrame, 1, 1, 1, 0, 1, [1, 2, 3, 4]));
        using var input = new FragmentedStream(bytes.ToArray()[..^1]);
        var receivedBytes = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await Wire.ReadAsync(input, default, (_, received, _) => receivedBytes = received));
        Assert.Equal(3, receivedBytes);
    }

    [Fact]
    public async Task TruncatedPayloadIsAnError()
    {
        using var bytes = new MemoryStream();
        await Wire.WriteAsync(bytes, Packet.Control(PacketType.Hello, 0, new { role = "sender" }));
        using var input = new MemoryStream(bytes.ToArray()[..^1]);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await Wire.ReadAsync(input));
    }

    private sealed class FragmentedStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }
}
