using System.Buffers.Binary;
using System.Security.Cryptography;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using Xunit;
using ReceiverWire = RedrainCast.Receive.Core.Wire;
using SenderWire = RedrainCast.Send.Core.Wire;

namespace RedrainCast.Tests;

public sealed class AndroidWindowsV3GoldenWireTests
{
    // SHA-256 of the decoded frames in Android protocol\fixtures\windows-v3-*.hex.
    private static readonly (string Name, string Sha256)[] Fixtures =
    [
        ("accept", "B58AFD1139BA1DBE583F8B85DF11261229379BC81F717CC08F895FADF1DA14A9"),
        ("attach", "54A146BE8B378F3D4DDF93B14F5F28FB8423C0049859C5466EF8B1DC5A4169BA"),
        ("config", "B90A03786C39AFB4DE51B1313B1769116FF84B5F65CC62CE2737EC5D17080CB8"),
        ("frame", "88DC013479636806AF93D8FCA019605A9BACDE7A5B8335AD94F515CAF1CA6988"),
        ("hello", "F478C156EAD6748C2D32B70602B317D638C60E328DC8DB86BF94379F914D0B49"),
        ("pcm", "8C5F7213AC82CBF404413E90834A8541F9444507234933AC4E1F36D81ED8029E"),
        ("ready", "7201F22566E9DBBF06D0EDB33471B00CB038F78FA54123CACEA68FB0DED2F03F"),
        ("rotation-frame-0", "3FD545ACF39992CC006239FE541D86A474F32A7663F874CD5DB04D64EF682E02"),
        ("rotation-frame-1", "88DC013479636806AF93D8FCA019605A9BACDE7A5B8335AD94F515CAF1CA6988"),
        ("rotation-frame-2", "FCA51E627A6B6E59BC632D612ADD9AF9DB45FC1F3C003C63EE9076772BC9CC6F"),
        ("rotation-frame-3", "D62C523246CD1DC604135ED3B4693DB1D116EA69E71D0AA4D5D92144DA1DA53E"),
        ("rotation-frame-4", "770168611400123E5A70E7EB443F7955C6EFC80A99DDEB5519AE2A2295146943"),
        ("rotation-frame-5", "43BDD44EB1A27803C8FDEE5B66BFFF5677855A25C0D1B7EC1761921D364A1CF5"),
        ("rotation-frame-6", "E051075456F9D1D264A4066B5BB9909AD648DFFDB01EE2F2CBBA5CC3C11DA25D"),
        ("rotation-frame-7", "1B8334623D277B83A1213B50F5A7F35ECCB30C274DC908DAAE85938B39EC34FC"),
        ("rotation-receiver-hello", "0A190CDA5CADAD923BFA20DACD757128DBE9706B3B092631711F593EEEF1F43D"),
        ("rotation-sender-hello", "386300E37E76D18293E3AB0FFA43A8ED625E9F11D769C6CD00CAD77CCD997767"),
        ("stop", "E5A55686769311B2D59E3D50735AF59D1E8D0DD7387C3E66B6696C673E35DA7A")
    ];

    public static IEnumerable<object[]> Cases =>
        Fixtures.Select(fixture => new object[] { fixture.Name, fixture.Sha256 });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ArchivedPayloadSemanticsRemainPinnedWhileV4ReadersRejectV3(string name, string sha256)
    {
        var bytes = Load(name, sha256);
        var packet = ReadHistoricalPacket(bytes);
        AssertPacket(name, packet);

        using var receiverInput = new MemoryStream(bytes);
        var receiverError = await Assert.ThrowsAsync<RedrainCast.Receive.Core.ProtocolException>(
            () => ReceiverWire.ReadAsync(receiverInput).AsTask());
        Assert.Equal("VERSION", receiverError.Code);
        using var senderInput = new MemoryStream(bytes);
        await Assert.ThrowsAsync<RedrainCast.Send.Core.ProtocolException>(
            () => SenderWire.ReadAsync(senderInput, default).AsTask());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ExplicitV3ReceiverCodecRequestsAreRejected(string name, string sha256)
    {
        var bytes = Load(name, sha256);
        var historical = ReadHistoricalPacket(bytes);
        using var input = new MemoryStream(bytes);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => ReceiverWire.ReadAsync(input, version: 3).AsTask());
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => ReceiverWire.WriteAsync(output, historical, version: 3).AsTask());
        Assert.Equal(0, output.Length);
    }

    private static byte[] Load(string name, string sha256)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "android-windows-v3", $"windows-v3-{name}.hex");
        var bytes = Convert.FromHexString(File.ReadAllText(path).Trim());
        Assert.Equal(sha256, Convert.ToHexString(SHA256.HashData(bytes)));
        return bytes;
    }

    private static void AssertPacket(string name, Packet packet)
    {
        var type = name switch
        {
            "accept" => PacketType.SessionAccept,
            "config" => PacketType.StreamConfig,
            "ready" => PacketType.StreamReady,
            "pcm" => PacketType.AudioPacket,
            "stop" => PacketType.Stop,
            "frame" => PacketType.VideoFrame,
            _ when name.StartsWith("rotation-frame-", StringComparison.Ordinal) => PacketType.VideoFrame,
            _ => PacketType.Hello
        };
        var media = type is PacketType.VideoFrame or PacketType.AudioPacket;
        var tracked = media || type is PacketType.StreamConfig or PacketType.StreamReady;
        var flags = name.StartsWith("rotation-frame-", StringComparison.Ordinal)
            ? uint.Parse(name["rotation-frame-".Length..])
            : name == "frame" ? 1u : 0u;
        Assert.Equal(type, packet.Type);
        Assert.Equal(name is "hello" or "rotation-sender-hello" or "rotation-receiver-hello" ? 0L : 73L, packet.Session);
        Assert.Equal(tracked ? (type == PacketType.AudioPacket ? 2u : 1u) : 0u, packet.Track);
        Assert.Equal(tracked ? 1u : 0u, packet.Generation);
        Assert.Equal(media ? 123456789L : -1L, packet.PtsUs);
        Assert.Equal(flags, packet.Flags);
        if (type == PacketType.VideoFrame)
        {
            Assert.Equal((int)(flags >> 1) * 90, packet.VideoRotationDegrees);
            Assert.Equal(Convert.FromHexString("00000001651234"), packet.Payload);
        }
        else if (type == PacketType.AudioPacket)
            Assert.Equal(3840, packet.Payload.Length);
        else
        {
            var json = packet.Object();
            switch (name)
            {
                case "hello":
                case "rotation-sender-hello":
                    Assert.Equal("sender", json.GetProperty("role").GetString());
                    break;
                case "rotation-receiver-hello":
                    Assert.Equal("receiver", json.GetProperty("role").GetString());
                    break;
                case "attach":
                    Assert.Equal("media", json.GetProperty("role").GetString());
                    Assert.Equal("video", json.GetProperty("channel").GetString());
                    break;
                case "accept":
                    Assert.Equal(new[] { 1, 2 }, json.GetProperty("tracks").EnumerateArray().Select(value => value.GetInt32()).ToArray());
                    break;
                case "config":
                    Assert.Equal("h264", json.GetProperty("codec").GetString());
                    Assert.Equal(720, json.GetProperty("width").GetInt32());
                    Assert.Equal(1280, json.GetProperty("height").GetInt32());
                    break;
                case "ready":
                    Assert.True(json.GetProperty("ok").GetBoolean());
                    break;
                case "stop":
                    Assert.Equal("user", json.GetProperty("reason").GetString());
                    break;
            }
            if (name is "rotation-sender-hello" or "rotation-receiver-hello")
                Assert.True(json.GetProperty("videoRotation").GetBoolean());
        }
    }

    // Decode the archived literal layout only for historical field and payload assertions.
    private static Packet ReadHistoricalPacket(byte[] bytes)
    {
        Assert.Equal("SCPY"u8.ToArray(), bytes[..4]);
        Assert.Equal(3, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4)));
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
