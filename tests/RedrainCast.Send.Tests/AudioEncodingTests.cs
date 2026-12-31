using System.Buffers.Binary;
using FFmpeg.AutoGen;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class AudioEncodingTests
{
    [Theory]
    [InlineData(960)]
    [InlineData(1024)]
    public void FramingPreservesSamplesAcrossUnevenCapturePacketsWithoutTimestampDrift(int frameSize)
    {
        var framer = new PcmAudioFramer(frameSize);
        var input = Enumerable.Range(0, frameSize * 4 * 13 + 28).Select(index => (byte)(index % 251)).ToArray();
        var result = new List<AudioPacket>();
        var offset = 0;
        foreach (var frames in new[] { 137, 509, 71, 2048, 4096, 8000 })
        {
            var bytes = Math.Min(frames * 4, input.Length - offset);
            if (bytes == 0) break;
            result.AddRange(framer.Push(new(input.AsSpan(offset, bytes).ToArray(), 5_000_000 + offset / 4 * 1_000_000L / 48000)));
            offset += bytes;
        }
        Assert.Equal(13, result.Count);
        Assert.Equal(input.AsSpan(0, frameSize * 4 * 13).ToArray(), result.SelectMany(packet => packet.Data).ToArray());
        for (var index = 0; index < result.Count; index++)
            Assert.Equal(5_000_000 + index * frameSize * 1_000_000L / 48000, result[index].PtsUs);
        Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[4], 9_000_000)).ToArray());
    }

    [Fact]
    public void FramingToleratesBoundedCaptureClockJitterButNeverErasesGapsOrAccumulatingDrift()
    {
        var framer = new PcmAudioFramer(960);
        for (var index = 0; index < 100; index++)
        {
            var jitter = index == 0 ? 0 : index % 2 == 0 ? -200 : 200;
            var frame = Assert.Single(framer.Push(new(new byte[960 * 4], 5_000_000 + index * 20_000 + jitter)));
            Assert.InRange(frame.PtsUs - (5_000_000 + index * 20_000), -200, 200);
        }
        Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[960 * 4], 7_002_000)).ToArray());
        var drifting = new PcmAudioFramer(960);
        for (var index = 0; index <= 26; index++)
            _ = drifting.Push(new(new byte[960 * 4], 5_000_000 + index * 20_200)).ToArray();
        var error = Assert.Throws<ProtocolException>(() =>
            drifting.Push(new(new byte[960 * 4], 5_000_000 + 27 * 20_200)).ToArray());
        Assert.Contains("5 ms", error.Message);
    }

    [Theory]
    [InlineData(50, 0)]
    [InlineData(100, 0)]
    [InlineData(-50, 0)]
    [InlineData(-100, 0)]
    [InlineData(50, 1)]
    [InlineData(100, 1)]
    [InlineData(-50, 1)]
    [InlineData(-100, 1)]
    [InlineData(50, 2)]
    [InlineData(100, 2)]
    [InlineData(-50, 2)]
    [InlineData(-100, 2)]
    public void FramingTracksThreeMinutesOfContinuousDeviceClockSkewWithoutLosingCoverage(int partsPerMillion, int continuity)
    {
        var framer = new PcmAudioFramer(960);
        var intervals = new List<(long Pts, int Frames)>();
        long previous = -1;
        const long origin = 5_000_000;
        for (var index = 0; index < 9000; index++)
        {
            var clock = origin + index * 20_000L + index * 20_000L * partsPerMillion / 1_000_000;
            var jitter = index == 0 ? 0 : index % 2 == 0 ? -100 : 100;
            var packet = Assert.Single(framer.Push(new(new byte[960 * 4], clock + jitter)
            {
                PcmFramePosition = continuity == 1 ? 4_000_000UL + (ulong)(index * 960) : null,
                PcmDiscontinuityChecked = continuity == 2
            }));
            Assert.InRange(packet.PtsUs - clock, -200, 200);
            if (previous >= 0) Assert.InRange(packet.PtsUs - previous, 19_990, 20_010);
            previous = packet.PtsUs;
            intervals.Add((packet.PtsUs, 960));
        }
        Assert.Equal(RecoveryAudioCoverage.Covered,
            RecoveryAudio.Coverage(intervals, origin, previous));
    }

    [Theory]
    [InlineData(960, false)]
    [InlineData(1024, false)]
    [InlineData(960, true)]
    [InlineData(1024, true)]
    public void ValidatedCaptureDistinguishesPcmFromAdjacentQpcVariation(int frameSize, bool flagsChecked)
    {
        var framer = new PcmAudioFramer(frameSize);
        const long origin = 5_000_000;
        const ulong deviceOrigin = 4_000_000;
        const int captureFrames = 480;
        var output = new List<AudioPacket>();
        var input = new List<byte>();
        for (var index = 0; index < 1300; index++)
        {
            var elapsed = index * 10_000L;
            var jitter = index switch { 1198 => 1800, 1199 => -1800, _ => 0 };
            var data = Enumerable.Repeat((byte)(index % 251), captureFrames * 4).ToArray();
            input.AddRange(data);
            output.AddRange(framer.Push(new(data, origin + elapsed + elapsed / 10_000 + jitter)
            {
                PcmFramePosition = flagsChecked ? null : deviceOrigin + (ulong)(index * captureFrames),
                PcmDiscontinuityChecked = flagsChecked
            }));
        }
        Assert.Equal(1300 * captureFrames / frameSize, output.Count);
        Assert.Equal(input.Take(output.Count * frameSize * 4), output.SelectMany(packet => packet.Data));
        for (var index = 0; index < output.Count; index++)
        {
            var elapsed = index * frameSize * 1_000_000L / 48000;
            Assert.InRange(output[index].PtsUs - (origin + elapsed + elapsed / 10_000), -100, 100);
            if (index > 0) Assert.True(output[index].PtsUs > output[index - 1].PtsUs);
        }
        Assert.InRange(output[0].PtsUs - origin, 0, 21);
        Assert.Equal(RecoveryAudioCoverage.Covered,
            RecoveryAudio.Coverage(output.Select(packet => (packet.PtsUs, frameSize)), output[0].PtsUs, output[^1].PtsUs));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void DevicePositionEvidenceRejectsEvenOneOverlappingOrMissingFrame(int delta)
    {
        var framer = new PcmAudioFramer(960);
        _ = framer.Push(new(new byte[3840], 5_000_000) { PcmFramePosition = 1000 }).ToArray();
        var error = Assert.Throws<ProtocolException>(() =>
            framer.Push(new(new byte[3840], 5_020_000) { PcmFramePosition = (ulong)(1960 + delta) }).ToArray());
        Assert.Contains("device position is discontinuous", error.Message);
        Assert.Contains("expectedFrame=1960", error.Message);
    }

    [Fact]
    public void RawPcmSplittingPreservesQpcTimesAndDeviceFrameOffsets()
    {
        var source = new AudioPacket(new byte[12000 * 4], 5_000_000)
        {
            PcmFramePosition = 41000, PcmDiscontinuityChecked = true
        };
        var packets = PcmPackets.Split(source).ToArray();
        var frames = 0;
        foreach (var packet in packets)
        {
            Assert.Equal(5_000_000 + frames * 1_000_000L / 48000, packet.PtsUs);
            Assert.Equal(41000UL + (ulong)frames, packet.PcmFramePosition);
            Assert.True(packet.PcmDiscontinuityChecked);
            frames += packet.Data.Length / 4;
        }
        Assert.Equal(12000, frames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DevicePositionEvidenceCannotAppearOrDisappearMidstream(bool positioned)
    {
        var framer = new PcmAudioFramer(960);
        _ = framer.Push(new(new byte[3840], 5_000_000) { PcmFramePosition = positioned ? 1000UL : null }).ToArray();
        Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[3840], 5_020_000)
        {
            PcmFramePosition = positioned ? null : 1960UL
        }).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeFlagValidationCannotAppearOrDisappearMidstream(bool flagsChecked)
    {
        var framer = new PcmAudioFramer(960);
        _ = framer.Push(new(new byte[3840], 5_000_000) { PcmDiscontinuityChecked = flagsChecked }).ToArray();
        Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[3840], 5_020_000)
        {
            PcmDiscontinuityChecked = !flagsChecked
        }).ToArray());
    }

    [Theory]
    [InlineData(4_999_999, "moved backwards")]
    [InlineData(5_026_000, "residualUs=6000")]
    public void ValidatedCaptureDoesNotHideBackwardsOrUntrackedQpc(long pts, string diagnostic)
    {
        foreach (var positioned in new[] { false, true })
        {
            var framer = new PcmAudioFramer(960);
            _ = framer.Push(new(new byte[3840], 5_000_000)
            {
                PcmFramePosition = positioned ? 1000UL : null, PcmDiscontinuityChecked = !positioned
            }).ToArray();
            var error = Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[3840], pts)
            {
                PcmFramePosition = positioned ? 1960UL : null, PcmDiscontinuityChecked = !positioned
            }).ToArray());
            Assert.Contains(diagnostic, error.Message);
        }
    }

    [Fact]
    public void ProcessLoopbackSampleClockPreservesPcmAcrossCaptureTimestampVariation()
    {
        var framer = new PcmAudioFramer(960, collectCaptureEvidence: false, processLoopbackSampleClock: true);
        const long origin = 5_000_000;
        var output = new List<AudioPacket>();
        var input = new List<byte>();
        for (var index = 0; index < 1000; index++)
        {
            var data = Enumerable.Repeat((byte)(index % 251), 480 * 4).ToArray();
            input.AddRange(data);
            var variation = index switch { 400 => 5436, 401 => 6529, _ => 0 };
            output.AddRange(framer.Push(new(data, origin + index * 10_000L + variation)
            {
                PcmDiscontinuityChecked = true
            }));
        }
        Assert.Equal(500, output.Count);
        Assert.Equal(input, output.SelectMany(packet => packet.Data));
        for (var index = 0; index < output.Count; index++)
            Assert.Equal(origin + index * 20_000L, output[index].PtsUs);
    }

    [Fact]
    public void ProcessLoopbackSampleClockRejectsUnvalidatedOrPositionedPackets()
    {
        var framer = new PcmAudioFramer(960, collectCaptureEvidence: false, processLoopbackSampleClock: true);
        Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[1920], 5_000_000)));
        Assert.Throws<ProtocolException>(() => framer.Push(new(new byte[1920], 5_000_000)
        {
            PcmDiscontinuityChecked = true, PcmFramePosition = 100
        }));
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void NativeProcessLoopbackTimingUsesReportedPaddingWithoutClaimingAWireProfile(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 192000, collectCaptureEvidence: false,
            processLoopbackSampleClock: true);
        const long origin = 5_000_007;
        var packets = new List<AudioPacket>();
        var submittedFrames = 0;
        foreach (var frames in new[] { 137, 509, 71, 2048, 4096, 8000, 137, 509 })
        {
            var jitter = submittedFrames == 0 ? 0 : submittedFrames % 2 == 0 ? 100 : -100;
            packets.AddRange(encoder.Encode(new(new byte[frames * 4],
                origin + submittedFrames * 1_000_000L / RecoveryAudio.Rate + jitter)
            {
                PcmDiscontinuityChecked = true
            }));
            submittedFrames += frames;
        }
        Assert.NotEmpty(packets);
        for (var index = 0; index < packets.Count; index++)
        {
            var sample = index * (long)encoder.FrameSize - encoder.InitialPadding;
            var expected = origin + (long)Math.Floor(sample * 1_000_000m / RecoveryAudio.Rate);
            // Legacy independent PTS uses integer truncation, not an estimated wire mapping.
            Assert.InRange(packets[index].PtsUs - expected, -1, 1);
        }
        var config = StrictJson.Parse(JsonData.Bytes(encoder.Configuration));
        foreach (var field in new[] { "estimatedSourcePcmOriginUs", "sourcePcmOriginUs", "sourcePrimingFrames",
                     "sourceClockQualified", "sourceTiming" })
            Assert.False(config.TryGetProperty(field, out _));
        if (codec == "opus")
        {
            var csd = Convert.FromBase64String(config.GetProperty("csd")[0].GetString()!);
            Assert.Equal(encoder.InitialPadding, BinaryPrimitives.ReadUInt16LittleEndian(csd.AsSpan(10)));
            Assert.Equal(encoder.InitialPadding * 1_000_000_000L / RecoveryAudio.Rate,
                config.GetProperty("codecDelayNs").GetInt64());
        }
    }

    [Theory]
    [InlineData("aac", false)]
    [InlineData("aac", true)]
    [InlineData("opus", false)]
    public void EstimatedCodedFixturesValidateNativeDecodeWithKnownOrUnknownPriming(string codec, bool reportedAacDelay)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 192000, collectCaptureEvidence: false,
            processLoopbackSampleClock: true);
        const long origin = 5_000_007;
        var packets = new List<AudioPacket>();
        for (var index = 0; index < 30; index++)
            packets.AddRange(encoder.Encode(new(new byte[960 * 4], origin + index * 20_000)
            {
                PcmDiscontinuityChecked = true
            }));
        Assert.NotEmpty(packets);
        var config = System.Text.Json.Nodes.JsonNode.Parse(JsonData.Bytes(encoder.Configuration))!.AsObject();
        var knownPriming = codec == "opus" || reportedAacDelay;
        var fixtureOrigin = knownPriming ? origin : packets[0].PtsUs;
        config["estimatedSourcePcmOriginUs"] = fixtureOrigin.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (reportedAacDelay) config["sourcePrimingFrames"] = encoder.InitialPadding;
        var format = RedrainCast.Receive.Core.AudioFormat.Parse(StrictJson.Parse(JsonData.Bytes(config)), codec, true);
        Assert.Equal(reportedAacDelay ? encoder.InitialPadding : (int?)null, format.SourcePrimingFrames);
        using var decoder = new RedrainCast.Receive.Media.AudioDecoder(format);
        decoder.SetRecoveryBootstrap(true);
        long decodedFrames = 0;
        for (var index = 0; index < packets.Count; index++)
        {
            var ordinal = index * (long)encoder.FrameSize - (knownPriming ? encoder.InitialPadding : 0);
            var pts = fixtureOrigin + (long)Math.Floor(ordinal * 1_000_000m / RecoveryAudio.Rate);
            var decoded = decoder.Decode(new(RedrainCast.Receive.Core.PacketType.AudioPacket, 1, 2, 1,
                pts, 0, packets[index].Data));
            Assert.True(decoder.SourceTimingUsable);
            if (decoded.Data.Length > 0) Assert.True(decoded.PtsUs >= fixtureOrigin);
            decodedFrames += decoded.Data.Length / 4;
        }
        Assert.Equal(packets.Count * (long)encoder.FrameSize - (knownPriming ? encoder.InitialPadding : 0), decodedFrames);
    }

    [Theory]
    [InlineData("aac", false)]
    [InlineData("opus", false)]
    [InlineData("aac", true)]
    [InlineData("opus", true)]
    public void NativeEncodingKeepsValidatedPcmAudibleAcrossQpcVariation(string codec, bool flagsChecked)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 192000);
        const long origin = 5_000_000;
        var packets = new List<AudioPacket>();
        for (var index = 0; index < 1300; index++)
        {
            var data = new byte[480 * 4];
            for (var frame = 0; frame < 480; frame++)
            {
                var sample = (short)(10000 * Math.Sin(2 * Math.PI * 1000 * (index * 480 + frame) / 48000));
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4), sample);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4 + 2), sample);
            }
            var jitter = index switch { 1198 => 1800, 1199 => -1800, _ => 0 };
            packets.AddRange(encoder.Encode(new(data, origin + index * 10_000L + jitter)
            {
                PcmFramePosition = flagsChecked ? null : 4_000_000UL + (ulong)(index * 480),
                PcmDiscontinuityChecked = flagsChecked
            }));
        }
        Assert.InRange(packets.Count, 1300 * 480 / encoder.FrameSize - 3, 1300 * 480 / encoder.FrameSize);
        for (var index = 0; index < packets.Count; index++)
        {
            var expected = origin + (index * encoder.FrameSize - encoder.InitialPadding) * 1_000_000L / 48000;
            Assert.InRange(packets[index].PtsUs - expected, -25, 25);
        }
        var json = StrictJson.Parse(JsonData.Bytes(encoder.Configuration));
        var decoded = Decode(codec, Convert.FromBase64String(json.GetProperty("csd")[0].GetString()!), packets);
        var tail = decoded.AsSpan(decoded.Length - 4800 * 4);
        double energy = 0;
        for (var offset = 0; offset < tail.Length; offset += 4)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(tail[offset..]);
            energy += (double)sample * sample;
        }
        Assert.InRange(Math.Sqrt(energy / 4800), 5500, 8500);
        Assert.Equal(RecoveryAudioCoverage.Covered,
            RecoveryAudio.Coverage(packets.Select(packet => (packet.PtsUs, encoder.FrameSize)),
                packets[0].PtsUs, packets[^1].PtsUs));
    }

    [Theory]
    [InlineData("aac", 16000)]
    [InlineData("aac", 512000)]
    [InlineData("opus", 16000)]
    [InlineData("opus", 512000)]
    public void NativeEncoderAcceptsBothSelectedBitrateBounds(string codec, int bitrate)
    {
        using var encoder = new FFmpegAudioEncoder(codec, bitrate);
        var packets = new List<AudioPacket>();
        for (var index = 0; index < 8; index++)
            packets.AddRange(encoder.Encode(new(new byte[encoder.FrameSize * 4],
                5_000_000 + index * encoder.FrameSize * 1_000_000L / 48000)));
        Assert.NotEmpty(packets);
        Assert.True(packets[0].EncoderEpochFirstAccessUnit);
        Assert.All(packets.Skip(1), packet => Assert.False(packet.EncoderEpochFirstAccessUnit));
    }

    [Theory]
    [InlineData("aac", 100)]
    [InlineData("aac", -100)]
    [InlineData("opus", 100)]
    [InlineData("opus", -100)]
    public void NativePacketDelayMappingFollowsContinuousCaptureClockSkew(string codec, int partsPerMillion)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 128000);
        const long origin = 5_000_000;
        var packets = new List<AudioPacket>();
        for (var index = 0; index < 200; index++)
        {
            var elapsed = index * encoder.FrameSize * 1_000_000L / 48000;
            packets.AddRange(encoder.Encode(new(new byte[encoder.FrameSize * 4],
                origin + elapsed + elapsed * partsPerMillion / 1_000_000)));
        }
        for (var index = 0; index < packets.Count; index++)
        {
            var elapsed = (index * encoder.FrameSize - encoder.InitialPadding) * 1_000_000L / 48000;
            var expected = origin + elapsed + elapsed * partsPerMillion / 1_000_000;
            Assert.InRange(packets[index].PtsUs - expected, -25, 25);
        }
        Assert.Equal(RecoveryAudioCoverage.Covered,
            RecoveryAudio.Coverage(packets.Select(packet => (packet.PtsUs, encoder.FrameSize)),
                packets[0].PtsUs, packets[^1].PtsUs));
    }

    [Theory]
    [InlineData("aac", 1024, 3)]
    [InlineData("opus", 960, 3)]
    public void CompressedPacketsAreNeverSplitOrTreatedAsPcm(string codec, int frames, int bytes)
    {
        var format = new AudioPacketFormat(codec);
        var packet = new AudioPacket(codec == "opus" ? new byte[] { 0xf8, 0xff, 0xfe } : new byte[bytes], 50_000);
        Assert.Same(packet, Assert.Single(format.Packets(packet)));
        Assert.Equal(frames, format.Frames(packet.Data));
        Assert.Throws<ProtocolException>(() => format.Packets(new([], 0)).ToArray());
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void ReceiverBootstrapAppliesOpusPreSkipOnlyForInitialAccessUnit(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 128000);
        var format = RedrainCast.Receive.Core.AudioFormat.Parse(
            StrictJson.Parse(JsonData.Bytes(encoder.Configuration)), codec);
        var encoded = new List<AudioPacket>();
        for (var index = 0; index < 6; index++)
            encoded.AddRange(encoder.Encode(new(new byte[encoder.FrameSize * 4],
                5_000_000 + index * encoder.FrameSize * 1_000_000L / 48000)));
        Assert.True(encoded.Count >= 2);
        using var initial = new RedrainCast.Receive.Media.AudioDecoder(format);
        using var midstream = new RedrainCast.Receive.Media.AudioDecoder(format);
        initial.SetRecoveryBootstrap(true);
        midstream.SetRecoveryBootstrap(false);
        var first = encoded[0];
        var packet = new RedrainCast.Receive.Core.Packet(RedrainCast.Receive.Core.PacketType.AudioPacket,
            1, 2, 1, first.PtsUs, 0, first.Data);
        var initialFrames = initial.Decode(packet).Data.Length / 4;
        var midstreamFrames = midstream.Decode(packet).Data.Length / 4;
        Assert.True(midstreamFrames > 0);
        Assert.Equal(codec == "opus" ? format.PreSkip : 0, midstreamFrames - initialFrames);
        Assert.Throws<InvalidOperationException>(() => initial.SetRecoveryBootstrap(false));
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public unsafe void NativeEncoderRoundTripsStereoSamplesAndDelayMetadataAtFixedSenderBitrates(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, CaptureSettings.AudioBitrateForCodec(codec));
        var json = StrictJson.Parse(JsonData.Bytes(encoder.Configuration));
        var format = AudioPacketFormat.Parse(json, codec);
        Assert.Throws<ProtocolException>(() => AudioPacketFormat.Parse(json, codec == "aac" ? "opus" : "aac"));
        var frameSize = codec == "aac" ? 1024 : 960;
        Assert.Equal(frameSize, encoder.FrameSize);
        Assert.InRange(encoder.InitialPadding, 1, frameSize * 2);
        var packets = new List<AudioPacket>();
        const long origin = 5_000_000;
        const int samples = 24000;
        for (var offset = 0; offset < samples;)
        {
            var take = Math.Min(offset % 3 == 0 ? 137 : 509, samples - offset);
            var data = new byte[take * 4];
            for (var index = 0; index < take; index++)
            {
                var sine = Math.Sin(2 * Math.PI * 1000 * (offset + index) / 48000);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(index * 4), (short)(10000 * sine));
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(index * 4 + 2), (short)(2500 * sine));
            }
            packets.AddRange(encoder.Encode(new(data, origin + offset * 1_000_000L / 48000)));
            offset += take;
        }
        Assert.InRange(packets.Count, samples / frameSize - 3, samples / frameSize);
        for (var index = 0; index < packets.Count; index++)
        {
            Assert.Equal(origin + (index * frameSize - encoder.InitialPadding) * 1_000_000L / 48000, packets[index].PtsUs);
            Assert.Equal(frameSize, format.Frames(packets[index].Data));
        }
        var extra = Convert.FromBase64String(json.GetProperty("csd")[0].GetString()!);
        var decoded = Decode(codec, extra, packets);
        Assert.InRange(decoded.Length / 4, (packets.Count - 1) * frameSize, packets.Count * frameSize);
        double left = 0, right = 0, correlation = 0;
        var count = 0;
        for (var offset = frameSize * 4 * 3; offset < decoded.Length; offset += 4)
        {
            var l = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(offset));
            var r = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(offset + 2));
            left += (double)l * l;
            right += (double)r * r;
            correlation += (double)l * r;
            count++;
        }
        Assert.InRange(Math.Sqrt(left / count), 5500, 8500);
        Assert.InRange(Math.Sqrt(right / count), 1300, 2300);
        Assert.InRange(Math.Sqrt(left / right), 3.5, 4.5);
        Assert.InRange(correlation / Math.Sqrt(left * right), 0.95, 1.001);
        encoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => encoder.Encode(new(new byte[4], origin)));
    }

    private static unsafe byte[] Decode(string codec, byte[] extra, List<AudioPacket> packets)
    {
        var decoder = ffmpeg.avcodec_find_decoder_by_name(codec);
        Assert.True(decoder != null);
        var context = ffmpeg.avcodec_alloc_context3(decoder);
        var frame = ffmpeg.av_frame_alloc();
        var packet = ffmpeg.av_packet_alloc();
        SwrContext* converter = null;
        using var output = new MemoryStream();
        try
        {
            Assert.True(context != null && frame != null && packet != null);
            context->flags2 |= 1 << 29;
            context->extradata = (byte*)ffmpeg.av_mallocz((ulong)(extra.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
            Assert.True(context->extradata != null);
            extra.CopyTo(new Span<byte>(context->extradata, extra.Length));
            context->extradata_size = extra.Length;
            SenderAudioRuntime.Check(ffmpeg.avcodec_open2(context, decoder, null), "Open independent test decoder");
            foreach (var encoded in packets)
            {
                SenderAudioRuntime.Check(ffmpeg.av_new_packet(packet, encoded.Data.Length), "Allocate test packet");
                encoded.Data.CopyTo(new Span<byte>(packet->data, packet->size));
                SenderAudioRuntime.Check(ffmpeg.avcodec_send_packet(context, packet), "Decode test packet");
                ffmpeg.av_packet_unref(packet);
                SenderAudioRuntime.Check(ffmpeg.avcodec_receive_frame(context, frame), "Receive independent decoded frame");
                Assert.Equal(48000, frame->sample_rate);
                Assert.Equal(2, frame->ch_layout.nb_channels);
                if (converter == null)
                {
                    AVChannelLayout stereo;
                    ffmpeg.av_channel_layout_default(&stereo, 2);
                    try
                    {
                        SwrContext* created = null;
                        SenderAudioRuntime.Check(ffmpeg.swr_alloc_set_opts2(&created, &stereo, AVSampleFormat.AV_SAMPLE_FMT_S16,
                            48000, &frame->ch_layout, (AVSampleFormat)frame->format, 48000, 0, null), "Allocate test resampler");
                        converter = created;
                        SenderAudioRuntime.Check(ffmpeg.swr_init(converter), "Initialize test resampler");
                    }
                    finally { ffmpeg.av_channel_layout_uninit(&stereo); }
                }
                var pcm = new byte[frame->nb_samples * 4];
                fixed (byte* destination = pcm)
                {
                    var target = destination;
                    var converted = ffmpeg.swr_convert(converter, &target, frame->nb_samples, frame->extended_data, frame->nb_samples);
                    SenderAudioRuntime.Check(converted, "Convert test decoded samples");
                    output.Write(pcm.AsSpan(0, converted * 4));
                }
                ffmpeg.av_frame_unref(frame);
            }
            return output.ToArray();
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.swr_free(&converter);
            ffmpeg.avcodec_free_context(&context);
        }
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void EarlyReplacementCutoffMapsToRealEncoderInput(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 192000);
        var json = StrictJson.Parse(JsonData.Bytes(encoder.Configuration));
        var format = RedrainCast.Receive.Core.AudioFormat.Parse(json, codec);
        var packetFormat = AudioPacketFormat.Parse(json, codec);
        const long origin = 5_000_000;
        const int totalFrames = 19200;
        var source = new short[totalFrames];
        var encoded = new List<AudioPacket>();
        for (var offset = 0; offset + encoder.FrameSize <= source.Length; offset += encoder.FrameSize)
        {
            var input = new byte[encoder.FrameSize * 4];
            for (var index = 0; index < encoder.FrameSize; index++)
            {
                var time = (offset + index) / 48000.0;
                var sample = (short)(9000 * Math.Sin(2 * Math.PI * (311 * time + 1700 * time * time)));
                source[offset + index] = sample;
                BinaryPrimitives.WriteInt16LittleEndian(input.AsSpan(index * 4), sample);
                BinaryPrimitives.WriteInt16LittleEndian(input.AsSpan(index * 4 + 2), sample);
            }
            encoded.AddRange(encoder.Encode(new(input, origin + offset * 1_000_000L / 48000)));
        }
        AudioPacket[]? retained = null;
        long cutoff = -1;
        for (var index = 0; index < encoded.Count; index++)
        {
            var candidate = encoded[index].PtsUs;
            if (candidate < origin) continue;
            var start = Math.Max(0, candidate - RecoveryAudio.PrerollUs(codec, encoder.FrameSize));
            var prefix = encoded.Take(index + 1)
                .Where(packet => RecoveryAudio.End(packet.PtsUs, packetFormat.Frames(packet.Data)) > start).ToArray();
            if (RecoveryAudio.Coverage(prefix.Select(packet => (packet.PtsUs, packetFormat.Frames(packet.Data))),
                start, candidate) != RecoveryAudioCoverage.Covered) continue;
            cutoff = candidate;
            retained = encoded.SkipWhile(packet => packet.PtsUs != prefix[0].PtsUs).ToArray();
            break;
        }
        Assert.NotNull(retained);
        var recovered = Receive(retained, format with { PreSkip = 0 }, origin, source.Length);
        var firstFrame = checked((int)((cutoff - origin) * 48000 / 1_000_000));
        Assert.InRange(firstFrame, 0, source.Length - 4800);
        AssertAligned(source, recovered, firstFrame, firstFrame + 4800);
    }

    [Theory]
    [InlineData("aac", false, false)]
    [InlineData("opus", false, false)]
    [InlineData("aac", true, false)]
    [InlineData("opus", true, false)]
    [InlineData("aac", true, true)]
    [InlineData("opus", true, true)]
    public void ActualReceiverDecoderKeepsAudibleSourceAlignmentAcrossIndependentRecovery(string codec, bool positioned,
        bool flagsChecked)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 128000);
        var json = StrictJson.Parse(JsonData.Bytes(encoder.Configuration));
        var format = RedrainCast.Receive.Core.AudioFormat.Parse(json, codec);
        var packetFormat = AudioPacketFormat.Parse(json, codec);
        const long origin = 5_000_000;
        const int totalFrames = 48000;
        var source = new short[totalFrames];
        for (var index = 0; index < source.Length; index++)
        {
            var time = index / 48000.0;
            source[index] = (short)(9000 * Math.Sin(2 * Math.PI * (311 * time + 1700 * time * time)));
        }
        var encoded = new List<AudioPacket>();
        var captureFrames = positioned ? 480 : encoder.FrameSize;
        for (var offset = 0; offset + captureFrames <= source.Length; offset += captureFrames)
        {
            var input = new byte[captureFrames * 4];
            for (var index = 0; index < captureFrames; index++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(input.AsSpan(index * 4), source[offset + index]);
                BinaryPrimitives.WriteInt16LittleEndian(input.AsSpan(index * 4 + 2), source[offset + index]);
            }
            var elapsed = offset * 1_000_000L / 48000;
            var jitter = positioned ? (offset / captureFrames) switch { 39 => 1800, 40 => -1800, _ => 0 } : 0;
            encoded.AddRange(encoder.Encode(new(input, origin + elapsed + (positioned ? Math.Min(2, elapsed / 10_000) : 0) + jitter)
            {
                PcmFramePosition = positioned && !flagsChecked ? 4_000_000UL + (ulong)offset : null,
                PcmDiscontinuityChecked = flagsChecked
            }));
        }
        var cutoff = origin + 400_000;
        var start = cutoff - RecoveryAudio.PrerollUs(codec);
        var retained = encoded.Where(packet =>
            RecoveryAudio.End(packet.PtsUs, packetFormat.Frames(packet.Data)) > start).ToArray();
        Assert.Equal(RecoveryAudioCoverage.Covered,
            RecoveryAudio.Coverage(retained.Select(packet => (packet.PtsUs, packetFormat.Frames(packet.Data))), start, cutoff));
        var uninterrupted = Receive(encoded, format, origin, source.Length);
        var recovered = Receive(retained, format with { PreSkip = 0 }, origin, source.Length);
        var reappliedSkip = Receive(retained, format, origin, source.Length);
        var firstAudible = (int)((cutoff - origin) * 48000 / 1_000_000);
        var end = (int)((encoded[^1].PtsUs - origin) * 48000 / 1_000_000);
        AssertAligned(source, uninterrupted, firstAudible, end);
        AssertAligned(source, recovered, firstAudible, end);
        AssertAligned(uninterrupted, recovered, firstAudible, end);
        AssertAligned(source, reappliedSkip, firstAudible, end);
        if (codec == "opus")
        {
            var initial = RedrainCast.Receive.Core.AudioFormat.Parse(json, codec).PreSkip;
            Assert.Equal(encoder.InitialPadding, initial);
            Assert.InRange(encoded[0].PtsUs + initial * 1_000_000L / 48000 - origin, 0, positioned ? 21 : 0);
        }
        else Assert.InRange(encoded[0].PtsUs - (origin - encoder.InitialPadding * 1_000_000L / 48000),
            0, positioned ? 21 : 0);
    }

    private static short[] Receive(IEnumerable<AudioPacket> packets, RedrainCast.Receive.Core.AudioFormat format,
        long origin, int frames)
    {
        using var decoder = new RedrainCast.Receive.Media.AudioDecoder(format);
        var result = new short[frames];
        foreach (var packet in packets)
        {
            var decoded = decoder.Decode(new(RedrainCast.Receive.Core.PacketType.AudioPacket, 19, 2, 1,
                packet.PtsUs, 0, packet.Data));
            var first = (int)Math.Round((decoded.PtsUs - origin) * 48000.0 / 1_000_000);
            for (var index = 0; index < decoded.Data.Length / 4; index++)
                if (first + index >= 0 && first + index < result.Length)
                    result[first + index] = BinaryPrimitives.ReadInt16LittleEndian(decoded.Data.AsSpan(index * 4));
        }
        return result;
    }

    private static void AssertAligned(short[] expected, short[] actual, int start, int end)
    {
        double firstEnergy = 0, secondEnergy = 0, cross = 0;
        for (var index = start; index < end; index++)
        {
            firstEnergy += (double)expected[index] * expected[index];
            secondEnergy += (double)actual[index] * actual[index];
            cross += (double)expected[index] * actual[index];
        }
        Assert.InRange(Math.Sqrt(secondEnergy / firstEnergy), 0.9, 1.1);
        Assert.InRange(cross / Math.Sqrt(firstEnergy * secondEnergy), 0.98, 1.001);
    }
}
