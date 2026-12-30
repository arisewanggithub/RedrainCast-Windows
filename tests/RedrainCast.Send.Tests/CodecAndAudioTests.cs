using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using RedrainCast.Send.Core;
using RedrainCast.Protocol;
using Xunit;
using Av1Stream = RedrainCast.Receive.Core.Av1Stream;

namespace RedrainCast.Send.Tests;

public sealed class CodecAndAudioTests
{
    private sealed class Bits
    {
        private readonly List<int> bits = [];
        public void Add(uint value, int count) { for (var index = count - 1; index >= 0; index--) bits.Add((int)(value >> index & 1)); }
        public void Unsigned(uint value)
        {
            var length = 32 - System.Numerics.BitOperations.LeadingZeroCount(value + 1);
            Add(0, length - 1); Add(value + 1, length);
        }
        public byte[] Bytes()
        {
            var data = new byte[(bits.Count + 7) / 8];
            for (var index = 0; index < bits.Count; index++) data[index / 8] |= (byte)(bits[index] << (7 - index % 8));
            return data;
        }
    }

    private static byte[] HevcNal(int type, byte[] payload)
    {
        var result = new List<byte> { (byte)(type << 1), 1 };
        var zeros = 0;
        foreach (var value in payload)
        {
            if (zeros >= 2 && value <= 3) { result.Add(3); zeros = 0; }
            result.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }
        return result.ToArray();
    }

    private static byte[] HevcConfiguration()
    {
        var sps = new Bits();
        sps.Add(0, 4); sps.Add(0, 3); sps.Add(1, 1);
        sps.Add(0, 3); sps.Add(1, 5);
        sps.Add(0, 32); sps.Add(0, 32); sps.Add(0, 16); sps.Add(120, 8);
        sps.Unsigned(0); sps.Unsigned(1); sps.Unsigned(640); sps.Unsigned(360);
        sps.Add(0, 1); sps.Unsigned(0); sps.Unsigned(0);
        var pps = new Bits();
        pps.Unsigned(0); pps.Unsigned(0); pps.Add(0, 2); pps.Add(0, 3);
        return AnnexB.Join([HevcNal(32, [0x80]), HevcNal(33, sps.Bytes()), HevcNal(34, pps.Bytes())]);
    }

    private static byte[] HevcPicture(int type, uint sliceType)
    {
        var header = new Bits();
        header.Add(1, 1);
        if (type is >= 16 and <= 23) header.Add(0, 1);
        header.Unsigned(0); header.Unsigned(sliceType);
        return AnnexB.Join([HevcNal(type, header.Bytes())]);
    }

    private static byte[] Av1Configuration(bool reduced)
    {
        var bits = new Bits();
        bits.Add(0, 3); bits.Add(reduced ? 1u : 0u, 1); bits.Add(reduced ? 1u : 0u, 1);
        if (reduced) bits.Add(0, 5);
        else { bits.Add(0, 1); bits.Add(0, 1); bits.Add(0, 5); bits.Add(0, 12); bits.Add(0, 5); }
        bits.Add(3, 4); bits.Add(3, 4); bits.Add(15, 4); bits.Add(15, 4);
        var payload = bits.Bytes();
        return [0x0a, (byte)payload.Length, .. payload];
    }

    private static byte[] Av1SyncConfiguration(uint profile = 0, bool depth = false, bool mono = false,
        uint primaries = 1, uint transfer = 1, uint matrix = 1, uint chromaPosition = 0)
    {
        var bits = new Bits();
        bits.Add(profile, 3); bits.Add(0, 1); bits.Add(0, 1);
        bits.Add(0, 1); bits.Add(0, 1); bits.Add(0, 5); bits.Add(0, 12); bits.Add(0, 5);
        bits.Add(3, 4); bits.Add(3, 4); bits.Add(15, 4); bits.Add(15, 4);
        bits.Add(0, 1); bits.Add(0, 3); bits.Add(0, 4); bits.Add(0, 1); bits.Add(0, 1); bits.Add(0, 1);
        bits.Add(0, 3); bits.Add(depth ? 1u : 0u, 1); bits.Add(mono ? 1u : 0u, 1);
        bits.Add(1, 1); bits.Add(primaries, 8); bits.Add(transfer, 8); bits.Add(matrix, 8);
        bits.Add(0, 1); bits.Add(chromaPosition, 2); bits.Add(0, 1); bits.Add(0, 1);
        bits.Add(1, 1);
        var payload = bits.Bytes();
        return [0x0a, (byte)payload.Length, .. payload];
    }

    [Theory]
    [InlineData(0, false, false, 1, 1, 1, 0, true)]
    [InlineData(1, false, false, 1, 1, 1, 0, false)]
    [InlineData(0, true, false, 1, 1, 1, 0, false)]
    [InlineData(0, false, true, 1, 1, 1, 0, false)]
    [InlineData(0, false, false, 1, 13, 0, 0, false)]
    [InlineData(0, false, false, 9, 16, 9, 0, false)]
    [InlineData(0, false, false, 9, 18, 9, 0, false)]
    [InlineData(0, false, false, 1, 1, 1, 3, false)]
    public void SelectedAv1ConfigurationUsesTheActualReceiverContract(uint profile, bool depth, bool mono,
        uint primaries, uint transfer, uint matrix, uint chromaPosition, bool valid)
    {
        var config = Av1SyncConfiguration(profile, depth, mono, primaries, transfer, matrix, chromaPosition);
        if (valid)
        {
            Av1Bitstream.ValidateConfiguration(config, 16, 16);
            Av1Stream.ValidateConfiguration(config, 16, 16);
            Assert.Equal(config, Av1Bitstream.Configuration([0x81, 0, 0x0c, 0, .. config]));
        }
        else
        {
            Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateConfiguration(config, 16, 16));
            Assert.Throws<RedrainCast.Receive.Core.ProtocolException>(() => Av1Stream.ValidateConfiguration(config, 16, 16));
        }
    }

    [Fact]
    public void SelectedAv1DoesNotNormalizeAwayDuplicateOrMalformedConfiguration()
    {
        var config = Av1SyncConfiguration();
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.Configuration([.. config, .. config]));
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.Configuration([0x81, 0, 0x4c, 0, .. config]));
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateConfiguration(config[..^1], 16, 16));
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateConfiguration(config, 32, 16));
        var old = Av1Configuration(false);
        Av1.ValidateConfiguration(old, 16, 16);
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateConfiguration(old, 16, 16));
    }

    [Theory]
    [InlineData("32021001", true, true)]
    [InlineData("32023001", true, false)]
    [InlineData("1A0110220101", true, true)]
    [InlineData("320110", false, false)]
    [InlineData("1A0110", false, false)]
    [InlineData("1A01102200", false, false)]
    [InlineData("2201011A0110", false, false)]
    [InlineData("32021001220101", false, false)]
    [InlineData("320210013A0110", false, false)]
    [InlineData("320210011200", false, false)]
    [InlineData("3202100132021001", false, false)]
    [InlineData("32028001", false, false)]
    [InlineData("32020001", false, false)]
    [InlineData("320210", false, false)]
    [InlineData("3608021001", false, false)]
    [InlineData("4A0110", false, false)]
    public void SelectedAv1RejectsHeaderOnlyPartialLayeredHiddenAndMixedPictures(string hex, bool valid, bool key)
    {
        var data = Convert.FromHexString(hex);
        var config = Av1SyncConfiguration();
        if (valid)
        {
            Assert.Equal(key, Av1Bitstream.ValidateFrame(data, config, selected: true));
            Assert.Equal(key, Av1Stream.ValidateFrame(data, config));
            Assert.Equal(key, Av1.IsKeyFrame(data, config));
        }
        else Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateFrame(data, config, selected: true));
    }

    [Fact]
    public void SelectedAv1ChecksEverySequenceHeaderWithoutChangingIndependentAdmission()
    {
        var config = Av1SyncConfiguration();
        byte[] key = [0x32, 2, 0x10, 1];
        Assert.True(Av1Bitstream.ValidateFrame([.. config, .. key], config, selected: true));
        byte[] duplicate = [.. config, .. config, .. key];
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateFrame(duplicate, config, selected: true));
        VideoBitstream.ValidateFrame("av1", duplicate, config);
        byte[] changed = [.. Av1SyncConfiguration(transfer: 6), .. key];
        Assert.Throws<Av1BitstreamException>(() => Av1Bitstream.ValidateFrame(changed, config, selected: true));
    }

    [Fact]
    public void SelectedAv1RequiresAnInitialKeyAfterExactNativeTimestampQualificationButAllowsLaterInterFrames()
    {
        var identity = EncoderCompatibility.BeginWindowsTimingVerification("av1", false, "Test MFT", 0x10de, 0, null);
        identity.Submitted(123_456_789);
        identity.ObserveOutput(123_456_789);
        identity.Complete(123_456_789);
        var configuration = Av1SyncConfiguration();
        byte[] key = [0x32, 2, 0x10, 1];
        byte[] inter = [0x32, 2, 0x30, 1];
        var error = Assert.Throws<VideoSyncEncoderException>(() =>
            VideoBitstream.ValidateSelectedAv1Output(inter, configuration, 16, 16, initial: true));
        Assert.True(VideoSyncEncoderException.Contains(new IOException("Worker wrapper", error)));
        VideoBitstream.ValidateSelectedAv1Output(key, configuration, 16, 16, initial: true);
        VideoBitstream.ValidateSelectedAv1Output(inter, configuration, 16, 16, initial: false);
        VideoBitstream.ValidateFrame("av1", inter, configuration);
    }

    private static byte[] PaddedAv1Configuration(int payloadBytes)
    {
        var configuration = Av1SyncConfiguration();
        var payload = new byte[payloadBytes];
        configuration.AsSpan(2).CopyTo(payload);
        var header = new List<byte> { 0x0a };
        var remaining = payloadBytes;
        do
        {
            var part = remaining & 127;
            remaining >>= 7;
            header.Add((byte)(part | (remaining == 0 ? 0 : 128)));
        } while (remaining != 0);
        return [.. header, .. payload];
    }

    [Theory]
    [InlineData(4 * 1024 - 3, true)]
    [InlineData(4 * 1024 - 2, false)]
    [InlineData(50 * 1024 - 4, false)]
    [InlineData(65_537 - 4, false)]
    public async Task SelectedAv1CsdBudgetCoversBothWorkerPipeAndFullBase64ControlEnvelope(int payloadBytes, bool accepted)
    {
        var configuration = PaddedAv1Configuration(payloadBytes);
        byte[] key = [0x32, 2, 0x10, 1];
        Av1Stream.ValidateConfiguration(configuration, 16, 16);
        var envelope = JsonData.Object(("codec", "av1"), ("width", 3840), ("height", 3840),
            ("csd", JsonData.Value(new[] { Convert.ToBase64String(configuration) })), ("incarnation", int.MaxValue));
        var payload = JsonData.Bytes(envelope);
        if (!accepted)
        {
            Assert.Throws<VideoSyncEncoderException>(() =>
                VideoBitstream.ValidateSelectedAv1Output(key, configuration, 16, 16, initial: true));
            if (configuration.Length == 50 * 1024)
            {
                Assert.True(configuration.Length < 65536);
                Assert.True(payload.Length > 65536);
            }
            return;
        }
        Assert.Equal(4 * 1024, configuration.Length);
        VideoBitstream.ValidateSelectedAv1Output(key, configuration, 16, 16, initial: true);
        Assert.InRange(payload.Length, 1, 65536);
        using var pipe = new MemoryStream();
        await new PacketPipeWriter(pipe, 16, 16).WriteAsync(new(key, 123, configuration), CancellationToken.None);
        using var control = new MemoryStream();
        await Wire.WriteAsync(control, new(MessageType.StreamConfig, 1, 1, 1, -1, 0, payload), CancellationToken.None);
    }

    [Theory]
    [InlineData("h264", false)]
    [InlineData("h265", false)]
    [InlineData("av1", false)]
    [InlineData("h264", true)]
    [InlineData("h265", true)]
    [InlineData("av1", true)]
    public void SettingsPersistAndRequestTheExactCodecAndAudioChoice(string codec, bool audio)
    {
        var settings = CaptureSettings.ParseInput("1920", "8", 60, "auto", CultureInfo.InvariantCulture, codec, audio).Settings!
            with { AudioCodec = "raw" };
        Assert.Equal(settings, JsonSerializer.Deserialize<CaptureSettings>(JsonSerializer.Serialize(settings)));
        var request = JsonSerializer.SerializeToElement(settings.Request("Hardware"));
        Assert.Equal(codec, request.GetProperty("video").GetProperty("codec").GetString());
        Assert.Equal(audio, request.GetProperty("audio").GetProperty("enabled").GetBoolean());
        Assert.Equal("raw", request.GetProperty("audio").GetProperty("codec").GetString());
        Assert.Throws<ArgumentException>(() => new CaptureSettings(VideoCodec: "vp9").Validate());
    }

    [Fact]
    public void HevcUsesRealParameterSetsAndRejectsBFramesOrDimensionSubstitution()
    {
        var configuration = HevcConfiguration();
        Hevc.ValidateConfiguration(configuration, 640, 360);
        Assert.Throws<ProtocolException>(() => Hevc.ValidateConfiguration(configuration, 1280, 720));
        Assert.True(Hevc.IsKeyFrame(HevcPicture(19, 2)));
        Hevc.ValidateAccessUnit(HevcPicture(19, 2), configuration);
        Hevc.ValidateAccessUnit(HevcPicture(1, 1), configuration);
        Assert.Throws<ProtocolException>(() => Hevc.ValidateAccessUnit(HevcPicture(1, 0), configuration));
        Assert.Throws<ProtocolException>(() => Hevc.ParameterSets(AnnexB.Join([HevcNal(33, [0x80])])));
    }

    [Fact]
    public void HvccIsConvertedToAnnexBWithoutInventingParameters()
    {
        var expected = HevcConfiguration();
        var units = AnnexB.Units(expected);
        using var stream = new MemoryStream();
        var header = new byte[23]; header[0] = 1; header[22] = (byte)units.Count;
        stream.Write(header);
        foreach (var unit in units)
        {
            stream.WriteByte((byte)(0x80 | (unit[0] >> 1 & 63)));
            stream.Write([0, 1]);
            var length = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)unit.Length);
            stream.Write(length); stream.Write(unit);
        }
        Assert.Equal(expected, Hevc.ParameterSets(stream.ToArray()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    public void HevcAdmitsOnlyRecoverableTrailTsaStsaOrIrapPictures(int type)
    {
        var picture = HevcPicture(type, type >= 16 ? 2u : 1u);
        Hevc.ValidateAccessUnit(picture, HevcConfiguration());
        Assert.Equal(type >= 16, Hevc.IsKeyFrame(picture));
        VideoBitstream.ValidateFrame("h265", picture, HevcConfiguration());
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    public void HevcRejectsLeadingAndReservedPicturesBeforeRecoveryAdmission(int type)
    {
        var picture = HevcPicture(type, 2);
        Assert.False(Hevc.IsKeyFrame(picture));
        Assert.Throws<ProtocolException>(() => Hevc.ValidateAccessUnit(picture, HevcConfiguration()));
        Assert.Throws<ProtocolException>(() => VideoBitstream.ValidateFrame("h265", picture, HevcConfiguration()));
    }

    [Fact]
    public void Av1DistinguishesSequenceLimitsFromActualFrameSizeAndValidatesDisplayedKeyframes()
    {
        var configuration = Av1Configuration(false);
        Av1.ValidateConfiguration(configuration, 16, 16);
        Av1.ValidateConfiguration(configuration, 8, 8);
        Assert.Throws<ProtocolException>(() => Av1.ValidateConfiguration(configuration, 32, 16));
        byte[] key = [0x32, 1, 0x10];
        byte[] inter = [0x32, 1, 0x30];
        Assert.True(Av1.IsKeyFrame(key, configuration));
        Assert.False(Av1.IsKeyFrame(inter, configuration));
        Av1.ValidateAccessUnit(key, configuration);
        Av1.ValidateAccessUnit(inter, configuration);
        Assert.Throws<ProtocolException>(() => Av1.ValidateAccessUnit([0x32, 1, 0], configuration));
        Assert.Throws<ProtocolException>(() => Av1.ValidateAccessUnit([0x32, 1, 0x80], configuration));
        Assert.Equal(configuration, Av1.SequenceHeader([0x81, 0, 0, 0, .. configuration]));
        var reduced = Av1Configuration(true);
        Av1.ValidateConfiguration(reduced, 16, 16);
        Assert.True(Av1.IsKeyFrame([0x32, 1, 0], reduced));
    }

    [Theory]
    [InlineData("0A")]
    [InlineData("0A8000")]
    [InlineData("0A05FF")]
    [InlineData("0801FF")]
    public void MalformedAv1ConfigurationFailsExplicitly(string hex) =>
        Assert.Throws<ProtocolException>(() => Av1.SequenceHeader(Convert.FromHexString(hex)));

    [Fact]
    public void AudioQueuePreservesFifoAndFailsInsteadOfDroppingOrGrowing()
    {
        var queue = new AudioQueue();
        queue.Enqueue(new([1, 2, 3, 4], 1000));
        Assert.Throws<ProtocolException>(() => queue.Enqueue(new([1, 2, 3], 2000)));
        Assert.Throws<ProtocolException>(() => queue.Enqueue(new([0, 0, 0, 0], 999)));
        Assert.Throws<IOException>(() => queue.Enqueue(new([0, 0, 0, 0], 501001)));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, queue.Dequeue().Data);
    }

    [Fact]
    public void MuteRestorationOnlyChangesStateStillOwnedByTheApp()
    {
        var own = new MuteOwnership(false);
        Assert.False(own.ShouldRestore(true));
        own.MarkAppMute();
        own.Observe(new(true, 1, [1]), own.Context);
        Assert.True(own.ShouldRestore(true));
        Assert.False(own.ShouldRestore(false));
        Assert.True(own.Observe(new(false, 1, [1]), Guid.NewGuid()));
        Assert.False(own.ShouldRestore(false));
        own.MarkAppMute();
        Assert.True(own.ShouldRestore(true));
        var alreadyMuted = new MuteOwnership(true);
        alreadyMuted.MarkAppMute();
        Assert.False(alreadyMuted.ShouldRestore(true));
    }
}
