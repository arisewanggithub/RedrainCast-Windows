using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class WireVersionTests
{
    [Fact]
    public async Task DefaultListenerAdvertisesV4AndRequiresExclusiveOffer()
    {
        await using var server = new ReceiverServer("Test", new UnavailablePlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start();
        Assert.Equal(Wire.Version, JsonObject.Number(JsonObject.Parse(server.Advertisement), "version"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0,
            JsonData.Object(("role", "sender"), ("name", "Test"),
                ("versions", JsonData.Value(new[] { 3, Wire.Version })),
                ("streamRecovery", JsonData.Value(true)), ("streamRecoveryVersion", 2),
                ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1))), timeout.Token);
        var rejection = await Wire.ReadAsync(client.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("VERSION", JsonObject.Text(rejection.Object(), "code"));
    }

    [Fact]
    public async Task WriterEmitsV4WithExistingHeaderLayoutAndMessageId()
    {
        var packet = new Packet(PacketType.Ping, 42, 0, 0, -1, 0, "{}"u8.ToArray());
        using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, packet);
        var bytes = stream.ToArray();
        Assert.Equal(42, bytes.Length);
        Assert.Equal("SCPY"u8.ToArray(), bytes[..4]);
        Assert.Equal(4, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)));
        Assert.Equal(12, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(6)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)));
        Assert.Equal(42, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(16)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)));
        Assert.Equal(packet.Payload, bytes[40..]);
        stream.Position = 0;
        var decoded = await Wire.ReadAsync(stream);
        Assert.Equal(packet.Type, decoded.Type);
        Assert.Equal(packet.Payload, decoded.Payload);
    }

    [Fact]
    public async Task ReaderRejectsV3BeforeReadingTheRemainingHeader()
    {
        byte[] prefix = [0x53, 0x43, 0x50, 0x59, 0, 3];
        using var stream = new MemoryStream(prefix);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Wire.ReadAsync(stream).AsTask());
        Assert.Equal("VERSION", error.Code);
        Assert.Equal("Protocol version 4 required.", error.Message);
        Assert.Equal(6, stream.Position);
    }
}
