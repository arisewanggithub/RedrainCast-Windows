using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class V3WireCompatibilityTests
{
    [Theory]
    [InlineData("5343505900030001000000350000000000000000000000000000000000000000FFFFFFFFFFFFFFFF7B22726F6C65223A2273656E646572222C2276657273696F6E73223A5B335D2C226E616D65223A225265647261696E43617374227D", PacketType.Hello)]
    [InlineData("53435059000300010000006D0000000000000000000000490000000000000000FFFFFFFFFFFFFFFF7B22726F6C65223A226D65646961222C226368616E6E656C223A22766964656F222C22746F6B656E223A2261616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161227D", PacketType.Hello)]
    [InlineData("53435059000300070000000B0000000000000000000000490000000100000001FFFFFFFFFFFFFFFF7B226F6B223A747275657D", PacketType.StreamReady)]
    [InlineData("534350590003000800000007000000010000000000000049000000010000000100000000075BCD1500000001651234", PacketType.VideoFrame)]
    public async Task HistoricalAndroidFixturesAreRejectedBeforeBody(string hex, PacketType type)
    {
        var fixture = Convert.FromHexString(hex);
        Assert.Equal((ushort)type, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(fixture.AsSpan(6)));
        using var input = new MemoryStream(fixture);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Wire.ReadAsync(input).AsTask());
        Assert.Equal("VERSION", error.Code);
        Assert.Equal(6, input.Position);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task ReaderRejectsOtherVersionBeforeRemainingHeader(int frameVersion)
    {
        byte[] prefix = [0x53, 0x43, 0x50, 0x59, 0, (byte)frameVersion];
        using var input = new MemoryStream(prefix);
        var error = await Assert.ThrowsAsync<ProtocolException>(
            () => Wire.ReadAsync(input).AsTask());
        Assert.Equal("VERSION", error.Code);
        Assert.Equal(6, input.Position);
    }

    [Fact]
    public async Task ReaderRejectsUnknownVersionBeforeRemainingHeader()
    {
        using var input = new MemoryStream([0x53, 0x43, 0x50, 0x59, 0, 5]);
        var error = await Assert.ThrowsAsync<ProtocolException>(
            () => Wire.ReadAsync(input).AsTask());
        Assert.Equal("VERSION", error.Code);
        Assert.Equal(6, input.Position);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task UnsupportedWriterVersionCannotEmitBytes(int version)
    {
        using var output = new MemoryStream();
        var packet = new Packet(PacketType.Ping, 0, 0, 0, -1, 0, "{}"u8.ToArray());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Wire.WriteAsync(output, packet, version: version).AsTask());
        Assert.Equal(0, output.Length);
    }
}
