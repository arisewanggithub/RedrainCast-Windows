using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task ArchivalV3FrameLayoutRoundTripsWithCurrentV4Header()
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "v3.json")));
        foreach (var item in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var bytes = Convert.FromHexString(item.GetProperty("hex").GetString()!);
            if (bytes.Length >= 6 && bytes[4] == 0 && bytes[5] == 3) bytes[5] = 4;
            using var source = new MemoryStream(bytes);
            if (!item.GetProperty("valid").GetBoolean())
            {
                await Assert.ThrowsAnyAsync<IOException>(async () => await Wire.ReadAsync(source, default));
                continue;
            }
            var message = await Wire.ReadAsync(source, default);
            using var target = new MemoryStream();
            await Wire.WriteAsync(target, message, default);
            Assert.Equal(bytes, target.ToArray());
        }
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":1.5}")]
    [InlineData("{\"a\":2147483648}")]
    [InlineData("[]")]
    [InlineData("{\"a\":NaN}")]
    [InlineData("{\"a\":{\"x\":1,\"x\":2}}")]
    [InlineData("{\"a\":\"\\uD800\"}")]
    public void StrictJsonRejectsInvalidObjects(string text) =>
        Assert.Throws<ProtocolException>(() => StrictJson.Parse(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void StrictJsonRejectsMalformedUtf8() =>
        Assert.Throws<ProtocolException>(() => StrictJson.Parse([123, 34, 97, 34, 58, 34, 255, 34, 125]));

    [Theory]
    [InlineData(MessageType.Hello, """{"other":1.0}""")]
    [InlineData(MessageType.Hello, """{"liveDiagnostics":1.0}""")]
    [InlineData(MessageType.SessionAccept, """{"liveDiagnosticTail":1e0}""")]
    [InlineData(MessageType.Hello, """{"uncappedFps":true,"uncappedFps":false}""")]
    [InlineData(MessageType.Hello, """{"sessionTelemetry":{"version":2.0,"intervalMs":1000,"maxBatchBytes":8192}}""")]
    [InlineData(MessageType.SessionAccept, """{"tracks":[1.0]}""")]
    public async Task InboundControlUsesStrictJsonWithoutDiagnosticExceptions(MessageType type, string json)
    {
        using var wire = RawControl(type, Encoding.UTF8.GetBytes(json));
        await Assert.ThrowsAsync<ProtocolException>(async () => await Wire.ReadAsync(wire, default));
    }

    [Theory]
    [InlineData(MessageType.Hello)]
    [InlineData(MessageType.SessionAccept)]
    public async Task InboundHandshakeStillCarriesSessionTelemetry(MessageType type)
    {
        using var wire = RawControl(type, """{"sessionTelemetry":{"version":2,"intervalMs":1000,"maxBatchBytes":8192}}"""u8.ToArray());
        var packet = await Wire.ReadAsync(wire, default);
        Assert.True(SessionTelemetryV2.Negotiated(packet.Json()));
    }

    private static MemoryStream RawControl(MessageType type, byte[] payload)
    {
        var frame = new byte[Wire.HeaderSize + payload.Length];
        "SCPY"u8.CopyTo(frame);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), Wire.Version);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6), (ushort)type);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), (uint)payload.Length);
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(16), type == MessageType.Hello ? 0 : 93);
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(32), -1);
        payload.CopyTo(frame, Wire.HeaderSize);
        return new MemoryStream(frame);
    }

    [Fact]
    public void DiscoveryUsesPacketSourceNotAdvertisedHostOrName()
    {
        var clock = new DiscoveryTestClock();
        var table = new DiscoveryTable(clock);
        var now = DateTimeOffset.UtcNow;
        var packet = Encoding.UTF8.GetBytes(
            """{"protocol":"screencopy","version":4,"name":"TV","port":27184,"state":"available","host":"1.2.3.4","instanceId":"0123456789abcdef0123456789abcdef","addresses":["192.168.1.10","192.168.1.11"]}""");
        Assert.True(table.Observe(packet, IPAddress.Parse("192.168.1.10"), now));
        Assert.True(table.Observe(packet, IPAddress.Parse("192.168.1.11"), now));
        Assert.Equal(2, table.Snapshot(now).Count);
        Assert.Equal("192.168.1.10", table.Snapshot(now)[0].Address.ToString());
        clock.Elapsed = TimeSpan.FromSeconds(5);
        Assert.Empty(table.Snapshot(now));
    }

    [Fact]
    public void DiscoveryCapsEntriesAndDoesNotAcceptAnotherWireVersion()
    {
        var table = new DiscoveryTable();
        var now = DateTimeOffset.UtcNow;
        for (var i = 1; i <= 64; i++)
            table.Observe(Encoding.UTF8.GetBytes(
                $$"""{"protocol":"screencopy","version":4,"name":"TV","port":27184,"state":"busy","instanceId":"{{i.ToString("x32")}}","addresses":["192.168.1.{{i}}"]}"""),
                IPAddress.Parse($"192.168.1.{i}"), now);
        Assert.Throws<ProtocolException>(() => table.Observe(Encoding.UTF8.GetBytes(
            """{"protocol":"screencopy","version":4,"name":"TV","port":27184,"state":"busy","instanceId":"00000000000000000000000000000041","addresses":["192.168.1.65"]}"""),
            IPAddress.Parse("192.168.1.65"), now));
        Assert.Equal(64, table.Snapshot(now).Count);
        Assert.All(table.Snapshot(now), item => Assert.True(item.Busy));
        Assert.False(table.Observe(Encoding.UTF8.GetBytes(
            """{"protocol":"screencopy","version":2,"name":"TV","port":27184,"state":"available"}"""),
            IPAddress.Loopback, now));
    }

    [Fact]
    public void AudioCannotSilentlyBecomeVideoOnly()
    {
        var enabled = JsonSerializer.SerializeToElement(new CaptureSettings(EnableAudio: true).Request("Hardware"));
        Assert.True(enabled.GetProperty("audio").GetProperty("enabled").GetBoolean());
        Assert.Equal("opus", enabled.GetProperty("audio").GetProperty("codec").GetString());
        Assert.Equal("libopus", enabled.GetProperty("audio").GetProperty("encoder").GetString());
        Assert.Equal(256_000, enabled.GetProperty("audio").GetProperty("bitrate").GetInt32());
        var request = JsonSerializer.SerializeToElement(new CaptureSettings().Request("Actual hardware encoder"));
        Assert.False(request.GetProperty("audio").GetProperty("enabled").GetBoolean());
        Assert.Equal("Actual hardware encoder", request.GetProperty("video").GetProperty("encoder").GetString());
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(1080, 1920, 1080, 1920)]
    [InlineData(1365, 767, 1364, 766)]
    public void OutputSizePreservesAspectAndEncoderAlignment(int width, int height, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), new CaptureSettings().OutputSize(width, height));
    }

    [Fact]
    public void QueueFailsInsteadOfDroppingOrGrowing()
    {
        var queue = new VideoQueue();
        for (var i = 0; i < 64; i++) queue.Enqueue(new([1], i * 1000, []));
        Assert.Throws<IOException>(() => queue.Enqueue(new([1], 64000, [])));
        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal(0, first!.PtsUs);
        queue.Enqueue(new([1], 64000, []));
        var span = new VideoQueue();
        span.Enqueue(new([1], 1000, []));
        Assert.Throws<IOException>(() => span.Enqueue(new([1], 501001, [])));
        var bytes = new VideoQueue();
        Assert.Throws<IOException>(() => bytes.Enqueue(new(new byte[8 * 1024 * 1024 + 1], 0, [])));
    }

    [Fact]
    public void AnnexBRequiresRealParameterSetsAndIdr()
    {
        byte[] accessUnit = [0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 3];
        Assert.True(AnnexB.IsIdr(accessUnit));
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2 }, AnnexB.ParameterSets(accessUnit));
        Assert.Throws<ProtocolException>(() => AnnexB.ParameterSets([0, 0, 0, 1, 0x65, 1]));
        Assert.Throws<ProtocolException>(() => AnnexB.Units([0, 0, 0, 2, 0x65, 1]));
    }

    [Theory]
    [InlineData("TV", 27184)]
    [InlineData("192.168.1.2", 0)]
    [InlineData("192.168.1.2", 65536)]
    public void InvalidManualEndpointsAreReported(string host, int port) =>
        Assert.Throws<ArgumentException>(() => ReceiverEndpoint.Manual(host, port));

    [Theory]
    [InlineData("""{"nonce":"1"}""")]
    [InlineData("""{"nonce":null}""")]
    [InlineData("""{"nonce":true}""")]
    public void IntegerFieldsDoNotCoerceOtherJsonTypes(string json) =>
        Assert.Throws<ProtocolException>(() => StrictJson.Integer(StrictJson.Parse(Encoding.UTF8.GetBytes(json)), "nonce"));

    [Theory]
    [InlineData(0xb8, false)]
    [InlineData(0xe0, false)]
    [InlineData(0xa0, true)]
    [InlineData(0x90, true)]
    public void ActualSliceTypesRejectBAndSpWithoutDependingOnOptionalDriverProperties(byte slice, bool invalid)
    {
        byte[] frame = [0, 0, 0, 1, 0x61, slice];
        if (invalid) Assert.Throws<ProtocolException>(() => H264.ValidateAccessUnit(frame));
        else H264.ValidateAccessUnit(frame);
    }

    [Fact]
    public void BaselineSpsDimensionsAreParsedRatherThanAssumed()
    {
        var bits = new List<int>();
        void Write(uint value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add((int)(value >> i & 1)); }
        void Unsigned(uint value)
        {
            var code = value + 1;
            var length = 32 - System.Numerics.BitOperations.LeadingZeroCount(code);
            Write(0, length - 1); Write(code, length);
        }
        Write(66, 8); Write(0, 8); Write(30, 8);
        Unsigned(0); Unsigned(0); Unsigned(0); Unsigned(0);
        Unsigned(1); Write(0, 1); Unsigned(39); Unsigned(22);
        Write(1, 1); Write(1, 1); Write(1, 1);
        Unsigned(0); Unsigned(0); Unsigned(0); Unsigned(4);
        Write(1, 1);
        while (bits.Count % 8 != 0) bits.Add(0);
        var sps = new byte[1 + bits.Count / 8];
        sps[0] = 0x67;
        for (var i = 0; i < bits.Count; i++) sps[1 + i / 8] |= (byte)(bits[i] << (7 - i % 8));
        var csd = AnnexB.Join([sps, [0x68, 0x80]]);
        H264.ValidateConfiguration(csd, 640, 360);
        Assert.Throws<ProtocolException>(() => H264.ValidateConfiguration(csd, 640, 368));
        sps[1] = 100;
        Assert.Throws<ProtocolException>(() => H264.ValidateConfiguration(AnnexB.Join([sps, [0x68, 0x80]]), 640, 360));
    }
}
