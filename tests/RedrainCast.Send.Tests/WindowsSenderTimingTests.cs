using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class WindowsSenderTimingTests
{
    [Fact]
    public void ApprovedFixturesUseCaptureFreshnessAndExactShiftedCommitForBothCodecs()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "fixtures", "windows-sender-timing-v1.json")));
        var root = fixture.RootElement;
        var origin = long.Parse(root.GetProperty("originUs").GetString()!, CultureInfo.InvariantCulture);
        Assert.Equal(origin, long.Parse(root.GetProperty("firstPacketQpc100ns").GetString()!,
            CultureInfo.InvariantCulture) / 10);
        foreach (var item in root.GetProperty("cases").EnumerateArray())
        {
            var codec = item.GetProperty("codec").GetString()!;
            var priming = item.GetProperty("primingFrames").GetInt32();
            var frames = item.GetProperty("framesPerAu").GetInt32();
            var ordinals = item.GetProperty("ordinals").EnumerateArray().Select(value => value.GetInt64()).ToArray();
            for (var index = 0; index < ordinals.Length; index++)
            {
                var timing = new CodedAudioTiming(origin, priming, ordinals[index], frames);
                timing.Validate(codec);
                Assert.Equal(item.GetProperty("wirePtsUs")[index].GetString(), StreamRecovery.Timestamp(timing.WirePtsUs));
                Assert.Equal(item.GetProperty("captureEndUs")[index].GetString(), StreamRecovery.Timestamp(timing.CaptureEndUs));
            }
            var window = item.GetProperty("selectedOrdinals").EnumerateArray()
                .Select(value => new CodedAudioTiming(origin, priming, value.GetInt64(), frames)).ToArray();
            var cutoff = long.Parse(item.GetProperty("cutoffUs").GetString()!, CultureInfo.InvariantCulture);
            Assert.Equal(0, CodedAudioTiming.SelectBootstrap(window, codec, cutoff));
            Assert.True(window[0].WirePtsUs + frames * 1_000_000L / 48000 <= cutoff);
            Assert.Equal(item.GetProperty("commitPtsUs").GetString(), StreamRecovery.Timestamp(window[0].WirePtsUs));
            Assert.Equal(-1, CodedAudioTiming.SelectBootstrap(window, codec, window[0].CaptureEndUs));
            Assert.Equal(item.GetProperty("equalCutoffUs").GetString(), StreamRecovery.Timestamp(window[0].CaptureEndUs));
            var receiverConfig = Configuration(codec, priming);
            receiverConfig["audioRecovery"] = "deferred-v1";
            var receiverFormat = RedrainCast.Receive.Core.AudioFormat.Parse(
                StrictJson.Parse(JsonData.Bytes(receiverConfig)), codec, true, true);
            Assert.True(receiverFormat.WindowsEstimatedAudioLed);
            if (codec == "aac")
            {
                var trim = receiverFormat.TrimEstimatedPriming(window[0].WirePtsUs, frames);
                Assert.Equal(item.GetProperty("originTrimFrames").GetInt32(), trim.Frames);
                Assert.Equal(item.GetProperty("remainingSourceFrames").GetInt32(), frames - trim.Frames);
                Assert.Equal(origin, trim.PtsUs);
            }
            if (codec == "opus")
            {
                Assert.Equal(-1, CodedAudioTiming.SelectBootstrap(window[..3], codec, cutoff));
                var next = window.Append(new CodedAudioTiming(origin, priming, 99840, frames)).ToArray();
                var selection = CodedAudioTiming.SelectBootstrap(next, codec, window[0].CaptureEndUs);
                Assert.Equal(1, selection);
                Assert.Equal(7_013_507, next[selection].WirePtsUs);
            }
        }
    }

    [Fact]
    public void MidstreamWarmupRejectsHolesAndCountsAacFramesRatherThanRoundedDuration()
    {
        CodedAudioTiming Au(long ordinal) => new(5_000_007, 312, ordinal, 960);
        Assert.Throws<ProtocolException>(() => CodedAudioTiming.SelectBootstrap(
            [Au(960), Au(1920), Au(3840), Au(4800)], "opus", 0));
        Assert.Equal(0, CodedAudioTiming.SelectBootstrap([new(5_000_007, 2112, 2048, 1024)], "aac", 5_050_000));
        Assert.Equal(0, CodedAudioTiming.SelectBootstrap([Au(0)], "opus", 0));
        Assert.Equal(-1, CodedAudioTiming.SelectBootstrap([Au(960)], "opus", 0));
    }

    [Theory]
    [InlineData("aac", 0)]
    [InlineData("aac", 8193)]
    [InlineData("opus", -1)]
    [InlineData("opus", 9601)]
    public void UnsupportedReportedPaddingFailsExplicitly(string codec, int priming) =>
        Assert.Throws<ProtocolException>(() => new CodedAudioTiming(5_000_007, priming, 0,
            codec == "aac" ? 1024 : 960).Validate(codec));

    [Theory]
    [InlineData("aac", 1)]
    [InlineData("aac", 8192)]
    [InlineData("opus", 0)]
    [InlineData("opus", 9600)]
    public void ExplicitSupportedPaddingAndMatchingConfigurationAreRequired(string codec, int priming)
    {
        var config = Configuration(codec, priming);
        var json = StrictJson.Parse(JsonData.Bytes(config));
        var format = AudioPacketFormat.Parse(json, codec);
        Assert.Equal((5_000_007L, priming), CodedAudioTiming.Configuration(json, format));
        config.Remove("estimatedSourcePcmOriginUs");
        Assert.Throws<ProtocolException>(() => CodedAudioTiming.Configuration(StrictJson.Parse(JsonData.Bytes(config)), format));
        config["estimatedSourcePcmOriginUs"] = "05000007";
        Assert.Throws<ProtocolException>(() => CodedAudioTiming.Configuration(StrictJson.Parse(JsonData.Bytes(config)), format));
    }

    [Fact]
    public void OrdinalArithmeticIsCheckedAndDoesNotAcceptGuessedCoverage()
    {
        Assert.Throws<OverflowException>(() => CodedAudioTiming.Map(5_000_007, long.MaxValue));
        Assert.Throws<ProtocolException>(() => new CodedAudioTiming(0, 312, 0, 960).Validate("opus"));
        Assert.Throws<ProtocolException>(() => new CodedAudioTiming(5_000_007, 312, -960, 960).Validate("opus"));
        Assert.Throws<ProtocolException>(() => new CodedAudioTiming(5_000_007, 312, 961, 960).Validate("opus"));
        Assert.Throws<ProtocolException>(() => new CodedAudioTiming(5_000_007, 312, 960, 959).Validate("opus"));
        Assert.Equal(4_998_673, new CodedAudioTiming(5_000_007, 2112, 2048, 1024).WirePtsUs);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void SelectedNativeEncoderPublishesOriginOnlyAfterValidatedAuAndPreservesNativeDecode(string codec)
    {
        using var encoder = new FFmpegAudioEncoder(codec, 192000, false, processLoopbackSampleClock: true);
        encoder.EnableWindowsEstimatedTiming();
        Assert.Null(encoder.Configuration["estimatedSourcePcmOriginUs"]);
        Assert.Empty(encoder.Encode(new(new byte[4], 5_000_007) { PcmDiscontinuityChecked = true }));
        Assert.Null(encoder.Configuration["estimatedSourcePcmOriginUs"]);
        var packets = new List<AudioPacket>();
        long received = 1;
        for (var index = 0; index < 30; index++)
        {
            packets.AddRange(encoder.Encode(new(new byte[960 * 4], 5_000_007 + received * 1_000_000 / 48000)
                { PcmDiscontinuityChecked = true }));
            received += 960;
        }
        Assert.NotEmpty(packets);
        var config = StrictJson.Parse(JsonData.Bytes(encoder.Configuration));
        var format = AudioPacketFormat.Parse(config, codec);
        Assert.Equal((5_000_007L, encoder.InitialPadding), CodedAudioTiming.Configuration(config, format));
        var wireConfig = encoder.Configuration.DeepClone();
        wireConfig["audioRecovery"] = "deferred-v1";
        var receiveFormat = RedrainCast.Receive.Core.AudioFormat.Parse(StrictJson.Parse(JsonData.Bytes(wireConfig)), codec, true, true);
        using (var shifted = new RedrainCast.Receive.Media.AudioDecoder(receiveFormat))
        {
            shifted.SetRecoveryBootstrap(true);
            Assert.Throws<RedrainCast.Receive.Core.ProtocolException>(() => shifted.Decode(new(
                RedrainCast.Receive.Core.PacketType.AudioPacket, 1, 2, 1, packets[0].PtsUs + 1, 0, packets[0].Data)));
            Assert.False(shifted.SourceTimingUsable);
        }
        using var decoder = new RedrainCast.Receive.Media.AudioDecoder(receiveFormat);
        decoder.SetRecoveryBootstrap(true);
        long decoded = 0;
        for (var index = 0; index < packets.Count; index++)
        {
            var timing = Assert.IsType<CodedAudioTiming>(packets[index].CodedTiming);
            Assert.Equal(index * (long)encoder.FrameSize, timing.Ordinal);
            Assert.Equal(timing.WirePtsUs, packets[index].PtsUs);
            Assert.Equal(index == 0, packets[index].EncoderEpochFirstAccessUnit);
            decoded += decoder.Decode(new(RedrainCast.Receive.Core.PacketType.AudioPacket, 1, 2, 1,
                packets[index].PtsUs, 0, packets[index].Data)).Data.Length / 4;
            Assert.True(decoder.SourceTimingUsable);
        }
        Assert.Equal(packets.Count * (long)encoder.FrameSize - encoder.InitialPadding, decoded);
    }

    [Theory]
    [InlineData("aac", 2112, 2048, 5_050_000, 4_998_673)]
    [InlineData("opus", 312, 96000, 7_015_000, 6_993_507)]
    public void RecoveryQueuesExactCommitAndReplaysImmutableSourceMapping(string codec, int priming,
        long ordinal, long cutoff, long expectedCommit)
    {
        var (sender, recovery, queue) = Recovery(codec, priming, ordinal, cutoff);
        Invoke(sender, "ReleaseCompressedAudio");
        var commit = Assert.Single(queue, packet => packet.Type == MessageType.AudioRecoveryCommit);
        var value = StreamRecovery.ParseAudioRecoveryCommit(commit.Json());
        Assert.Equal(expectedCommit, value.RecoveryPtsUs);
        Assert.Equal("midstream", value.Bootstrap);
        Assert.Equal(2, value.Incarnation);
        Assert.Equal(new string('a', 32), value.ReadyNonce);
        var firstConfig = (Message)Invoke(sender, "Configuration", 2u)!;
        Set(recovery, "Incarnation", 3);
        var replay = (Message)Invoke(sender, "Configuration", 2u)!;
        var originalJson = JsonNode.Parse(firstConfig.Payload)!.AsObject();
        var replayJson = JsonNode.Parse(replay.Payload)!.AsObject();
        originalJson.Remove("incarnation");
        replayJson.Remove("incarnation");
        Assert.True(JsonNode.DeepEquals(originalJson, replayJson));
        Assert.Equal("deferred-v1", replayJson["audioRecovery"]!.GetValue<string>());
        Assert.Null(replayJson["recoveryPtsUs"]);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("retired")]
    [InlineData("deadline")]
    public void CompleteWarmupCannotBeatCancelledRetiredOrExpiredAdmission(string failure)
    {
        var (sender, recovery, queue) = Recovery("opus", 312, 96000, 7_015_000);
        if (failure == "cancelled") Get<CancellationTokenSource>(sender, "audioLifetime").Cancel();
        if (failure == "retired") Set(recovery, "AttemptRetired", true);
        if (failure == "deadline")
            Get<RecoveryDeadline>(recovery, "Deadline").Begin(Environment.TickCount64 - 10_000);
        var error = Assert.Throws<TargetInvocationException>(() => Invoke(sender, "ReleaseCompressedAudio"));
        Assert.True(error.InnerException is OperationCanceledException or TimeoutException);
        Assert.DoesNotContain(queue, packet => packet.Type == MessageType.AudioRecoveryCommit);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("retired")]
    [InlineData("deadline")]
    public async Task QueuedCommitRechecksAdmissionAfterWaitingForControlWriter(string failure)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (sender, recovery, queue) = Recovery("opus", 312, 96000, 7_015_000);
        Invoke(sender, "ReleaseCompressedAudio");
        var commit = Assert.Single(queue, packet => packet.Type == MessageType.AudioRecoveryCommit);
        var controlGate = Get<SemaphoreSlim>(sender, "controlGate");
        await controlGate.WaitAsync(limit.Token);
        var writing = (Task)Invoke(sender, "WriteAudioCommitAsync", commit, 2, CancellationToken.None)!;
        Assert.False(writing.IsCompleted);
        if (failure == "cancelled") Get<CancellationTokenSource>(sender, "audioLifetime").Cancel();
        if (failure == "retired") Set(recovery, "AttemptRetired", true);
        if (failure == "deadline")
            Get<RecoveryDeadline>(recovery, "Deadline").Begin(Environment.TickCount64 - 10_000);
        controlGate.Release();
        var error = await Record.ExceptionAsync(() => writing.WaitAsync(limit.Token));
        if (failure == "deadline")
        {
            Assert.Null(error);
            Assert.True(Get<bool>(recovery, "Failed"));
            await Get<Task>(sender, "audioCleanup").WaitAsync(limit.Token);
        }
        else Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.False(Get<bool>(sender, "controlBroken"));
    }

    [Theory]
    [InlineData("live")]
    [InlineData("cancelled")]
    [InlineData("retired")]
    [InlineData("deadline")]
    public async Task InitialConfigurationWaitsForValidatedFirstAuAndFinalLiveAdmission(string admission)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new DeferredAudio();
        var sender = NewSender("aac", source);
        var recovery = Get<object>(sender, "audioRecovery");
        Set(recovery, "Incarnation", 1);
        var task = (Task)Invoke(sender, "CaptureAudioAsync")!;
        await source.Entered.Task.WaitAsync(limit.Token);
        Assert.Null(Get<byte[]?>(sender, "audioConfiguration"));
        Assert.Empty(Get<Queue<Message>>(sender, "audio"));
        source.BeforeYield = () =>
        {
            if (admission == "cancelled") Get<CancellationTokenSource>(sender, "audioLifetime").Cancel();
            if (admission == "retired") Set(recovery, "AttemptRetired", true);
            if (admission == "deadline") Set(sender, "setupDeadlineTimestamp", Stopwatch.GetTimestamp() - 1);
        };
        source.Release();
        if (admission != "live")
        {
            var error = await Record.ExceptionAsync(() => task.WaitAsync(limit.Token));
            Assert.True(error is OperationCanceledException or TimeoutException);
            Assert.Null(Get<byte[]?>(sender, "audioConfiguration"));
            Assert.Empty(Get<Queue<Message>>(sender, "audio"));
        }
        else
        {
            await source.Processed.Task.WaitAsync(limit.Token);
            var queue = Get<Queue<Message>>(sender, "audio");
            var config = Assert.Single(queue, packet => packet.Type == MessageType.StreamConfig);
            Assert.Equal("5000007", config.Json().GetProperty("estimatedSourcePcmOriginUs").GetString());
            Assert.Equal(2112, config.Json().GetProperty("sourcePrimingFrames").GetInt32());
            Assert.Equal("deferred-v1", config.Json().GetProperty("audioRecovery").GetString());
            Assert.Single(queue, packet => packet.Type == MessageType.AudioPacket);
            Assert.DoesNotContain(queue, packet => packet.Type == MessageType.AudioRecoveryCommit);
            Get<CancellationTokenSource>(sender, "audioLifetime").Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(limit.Token));
        }
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("priming")]
    [InlineData("ordinal")]
    [InlineData("first")]
    public async Task IncompleteOrUnmatchedFirstAuCannotPublishSourceConfiguration(string missing)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = new DeferredAudio { InvalidEvidence = missing };
        var sender = NewSender("aac", source);
        Set(Get<object>(sender, "audioRecovery"), "Incarnation", 1);
        var task = (Task)Invoke(sender, "CaptureAudioAsync")!;
        await source.Entered.Task.WaitAsync(limit.Token);
        source.Release();
        await Assert.ThrowsAnyAsync<IOException>(() => task.WaitAsync(limit.Token));
        Assert.Null(Get<byte[]?>(sender, "audioConfiguration"));
        Assert.Empty(Get<Queue<Message>>(sender, "audio"));
    }

    private sealed class DeferredAudio : IAudioSource
    {
        private readonly Channel<AudioPacket> packets = Channel.CreateUnbounded<AudioPacket>();
        private bool released;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? BeforeYield;
        public string? InvalidEvidence;
        public JsonNode Configuration
        {
            get
            {
                var config = WindowsSenderTimingTests.Configuration("aac", 2112);
                if (!released || InvalidEvidence == "origin")
                {
                    config.Remove("estimatedSourcePcmOriginUs");
                }
                if (!released || InvalidEvidence == "priming")
                {
                    config.Remove("sourcePrimingFrames");
                }
                return config;
            }
        }
        public void Release()
        {
            released = true;
            var timing = new CodedAudioTiming(5_000_007, 2112, InvalidEvidence == "ordinal" ? 1024 : 0, 1024);
            Assert.True(packets.Writer.TryWrite(new([1], timing.WirePtsUs)
                { EncoderEpochFirstAccessUnit = InvalidEvidence != "first", CodedTiming = timing }));
        }
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            Entered.TrySetResult();
            await foreach (var packet in packets.Reader.ReadAllAsync(token))
            {
                BeforeYield?.Invoke();
                yield return packet;
                Processed.TrySetResult();
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static JsonObject Configuration(string codec, int priming)
    {
        var config = JsonData.Object(("codec", codec), ("sampleRate", 48000), ("channels", 2),
            ("estimatedSourcePcmOriginUs", "5000007"));
        var csd = new byte[] { 0x11, 0x90 };
        if (codec == "aac") config["sourcePrimingFrames"] = priming;
        else
        {
            csd = new byte[19];
            "OpusHead"u8.CopyTo(csd);
            csd[8] = 1;
            csd[9] = 2;
            BinaryPrimitives.WriteUInt16LittleEndian(csd.AsSpan(10), (ushort)priming);
            BinaryPrimitives.WriteUInt32LittleEndian(csd.AsSpan(12), 48000);
            config["codecDelayNs"] = priming * 1_000_000_000L / 48000;
            config["seekPrerollNs"] = 80_000_000;
        }
        config["csd"] = JsonData.Value(new[] { Convert.ToBase64String(csd) });
        return config;
    }

    private static (object Sender, object Recovery, Queue<Message> Queue) Recovery(string codec, int priming,
        long ordinal, long cutoff)
    {
        var sender = NewSender(codec);
        var recovery = Get<object>(sender, "audioRecovery");
        Set(recovery, "Incarnation", 2);
        Set(recovery, "ReadyIncarnation", 2);
        Set(recovery, "ReadyGeneration", 1u);
        Set(recovery, "Cutoff", cutoff);
        Set(sender, "audioReadyNonce", new string('a', 32));
        Set(sender, "audioFormat", new AudioPacketFormat(codec));
        Set(sender, "audioConfiguration", JsonData.Bytes(Configuration(codec, priming)));
        var queue = Get<Queue<Message>>(sender, "audio");
        for (var index = 0; index < (codec == "opus" ? 4 : 1); index++)
        {
            var timing = new CodedAudioTiming(5_000_007, priming, ordinal + index * (codec == "opus" ? 960 : 1024),
                codec == "opus" ? 960 : 1024);
            var packet = new Message(MessageType.AudioPacket, 19, 2, 1, timing.WirePtsUs, 0,
                codec == "opus" ? [0xf8, 0xff, 0xfe] : [1])
                { EncoderEpochFirstAccessUnit = false, CodedTiming = timing };
            Invoke(sender, "Enqueue", queue, Get<SemaphoreSlim>(sender, "audioWake"), packet);
        }
        return (sender, recovery, queue);
    }

    private static object NewSender(string codec, IAudioSource? audio = null)
    {
        var type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        return type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
            [new CaptureSettings(EnableAudio: true, AudioCodec: codec, SyncVideoToAudio: true), null, audio ?? new DeferredAudio(),
                (Action<string>)(_ => { }), 19L, null, null, null]);
    }

    private static T Get<T>(object target, string field) => (T)target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target, string field, object value) => target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Invoke(object target, string method, params object[] arguments) => target.GetType()
        .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, arguments);
}
