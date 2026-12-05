using System.Buffers.Binary;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class WireVersionTests
{
    [Fact]
    public async Task WriterEmitsV4WithExistingHeaderLayoutAndMessageId()
    {
        var message = new Message(MessageType.Ping, 42, 0, 0, -1, 0, "{}"u8.ToArray());
        using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, message, CancellationToken.None);
        var bytes = stream.ToArray();
        Assert.Equal(42, bytes.Length);
        Assert.Equal("SCPY"u8.ToArray(), bytes[..4]);
        Assert.Equal(4, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)));
        Assert.Equal(12, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(6)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)));
        Assert.Equal(42, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(16)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)));
        Assert.Equal(message.Payload, bytes[40..]);
        stream.Position = 0;
        var decoded = await Wire.ReadAsync(stream, CancellationToken.None);
        Assert.Equal(message.Type, decoded.Type);
        Assert.Equal(message.Payload, decoded.Payload);
    }

    [Fact]
    public async Task ReaderRejectsV3BeforeReadingTheRemainingHeader()
    {
        byte[] prefix = [0x53, 0x43, 0x50, 0x59, 0, 3];
        using var stream = new MemoryStream(prefix);
        await Assert.ThrowsAsync<ProtocolException>(() => Wire.ReadAsync(stream, CancellationToken.None).AsTask());
        Assert.Equal(6, stream.Position);
    }
}
