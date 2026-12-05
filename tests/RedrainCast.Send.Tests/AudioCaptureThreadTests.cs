using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using RedrainCast.Media;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class AudioCaptureThreadTests
{
    [Fact]
    public unsafe void DiagnosticCaptureRetainsTheNativeSubmicrosecondAnchorWithoutClaimingContinuity()
    {
        var table = stackalloc nint[6];
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)&GetCaptureBuffer;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&ReleaseCaptureBuffer;
        var state = new CaptureBuffer { Table = table, Frames = 2, Position = 0, Qpc = 50_000_007, Flags = 3 };
        var capture = new AudioCom((nint)(&state));
        var epoch = new CaptureAudioEpoch();
        var packet = AudioInterop.ReadProcessLoopbackPacket(capture, true, epoch);
        var evidence = Assert.IsType<CaptureAudioEvidence>(packet.CaptureEvidence);
        Assert.Equal(5_000_000, packet.PtsUs);
        Assert.Equal(CaptureAudioEvidenceStatus.Unverified, evidence.Status);
        Assert.Equal(5_000_021, evidence.TimestampUs(1));
        Assert.Null(packet.PcmFramePosition);
        Assert.Equal(1, state.Releases);
        epoch.Retire("capture stopped");
        Assert.Throws<IOException>(() => evidence.TimestampUs(0));
    }

    [Fact]
    public unsafe void DiagnosticCaptureFailureRetiresEarlierEvidence()
    {
        var table = stackalloc nint[6];
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)&GetCaptureBuffer;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&ReleaseCaptureBuffer;
        var state = new CaptureBuffer { Table = table, Frames = 2, Qpc = 50_000_000, Flags = 2 };
        var capture = new AudioCom((nint)(&state));
        var epoch = new CaptureAudioEpoch();
        var packet = AudioInterop.ReadProcessLoopbackPacket(capture, true, epoch);
        state.Flags = 3;
        Assert.Throws<IOException>(() => AudioInterop.ReadProcessLoopbackPacket(capture, false, epoch));
        Assert.Equal(2, state.Releases);
        Assert.Throws<IOException>(() => packet.CaptureEvidence!.TimestampUs(0));
    }

    [Fact]
    public void DiagnosticCaptureEvidenceReachesTheRealEncoderFramer()
    {
        var epoch = new CaptureAudioEpoch();
        using var encoder = new FFmpegAudioEncoder("opus", 192000, true);
        CaptureAudioEvidence? observed = null;
        encoder.CaptureFrameObserved = evidence => observed = evidence;
        var packet = new AudioPacket(new byte[960 * 4], 5_000_000)
        {
            PcmDiscontinuityChecked = true,
            CaptureEvidence = epoch.Observe(50_000_007, 960, 0, true)
        };
        _ = encoder.Encode(packet);
        Assert.NotNull(observed);
        Assert.Equal(CaptureAudioEvidenceStatus.Unverified, observed.Status);
        Assert.Equal(5_000_021, observed.TimestampUs(1));
        Assert.Throws<IOException>(() => observed.TimestampUs(960));
    }

    [Theory]
    [InlineData(-1800)]
    [InlineData(1800)]
    public unsafe void ProcessLoopbackRepeatedZeroPositionsPreservePcmAndQpcVariation(int jitterUs)
    {
        var table = stackalloc nint[6];
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)&GetCaptureBuffer;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&ReleaseCaptureBuffer;
        var data = stackalloc byte[480 * 4];
        new Span<byte>(data, 480 * 4).Fill(17);
        var state = new CaptureBuffer
        {
            Table = table, Data = data, Frames = 480, Position = 0, Qpc = 50_000_000, Flags = 1
        };
        var capture = new AudioCom((nint)(&state));
        var first = AudioInterop.ReadProcessLoopbackPacket(capture, first: true);
        Assert.Equal(5_000_000, first.PtsUs);
        Assert.Null(first.PcmFramePosition);
        Assert.True(first.PcmDiscontinuityChecked);
        Assert.All(first.Data, value => Assert.Equal((byte)17, value));
        state.Qpc = (ulong)((5_010_000L + jitterUs) * 10);
        state.Flags = 0;
        var second = AudioInterop.ReadProcessLoopbackPacket(capture, first: false);
        Assert.Equal(5_010_000 + jitterUs, second.PtsUs);
        Assert.Null(second.PcmFramePosition);
        Assert.True(second.PcmDiscontinuityChecked);
        Assert.Equal(first.Data, second.Data);
        Assert.Equal(2, state.Releases);
        Assert.Equal(480U, state.ReleasedFrames);
    }

    [Theory]
    [InlineData(1U, false)]
    [InlineData(4U, false)]
    [InlineData(4U, true)]
    public unsafe void ProcessLoopbackNativeErrorFlagsFailAfterReleasingBuffer(uint flags, bool first)
    {
        var table = stackalloc nint[6];
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)&GetCaptureBuffer;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&ReleaseCaptureBuffer;
        var state = new CaptureBuffer
        {
            Table = table, Frames = 480, Position = 0,
            Qpc = 50_100_000, Flags = flags | 2U
        };
        var capture = new AudioCom((nint)(&state));
        var error = Assert.Throws<IOException>(() => AudioInterop.ReadProcessLoopbackPacket(capture, first));
        Assert.Equal(1, state.Releases);
        Assert.Equal(480U, state.ReleasedFrames);
        Assert.Contains("frames=480", error.Message);
        Assert.Contains($"flags={flags | 2U}", error.Message);
    }

    [Fact]
    public unsafe void ProcessLoopbackSilentPacketPreservesTimestampWithoutReadingNullData()
    {
        var table = stackalloc nint[6];
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)&GetCaptureBuffer;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&ReleaseCaptureBuffer;
        var state = new CaptureBuffer
        {
            Table = table, Frames = 480, Position = 41000, Qpc = 50_000_000, Flags = 3
        };
        var capture = new AudioCom((nint)(&state));
        var packet = AudioInterop.ReadProcessLoopbackPacket(capture, first: true);
        Assert.Equal(new byte[480 * 4], packet.Data);
        Assert.Equal(5_000_000, packet.PtsUs);
        Assert.Null(packet.PcmFramePosition);
        Assert.True(packet.PcmDiscontinuityChecked);
        Assert.Equal(1, state.Releases);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public unsafe void RepeatedZeroNativePositionsReachEncoderAndReceiverWithoutFabricatedDeviceClock(string codec)
    {
        var table = stackalloc nint[6];
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)&GetCaptureBuffer;
        table[4] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&ReleaseCaptureBuffer;
        var data = stackalloc byte[480 * 4];
        var state = new CaptureBuffer { Table = table, Data = data, Frames = 480, Position = 0 };
        var capture = new AudioCom((nint)(&state));
        using var encoder = new FFmpegAudioEncoder(codec, 192000, collectCaptureEvidence: false,
            processLoopbackSampleClock: true);
        var format = RedrainCast.Receive.Core.AudioFormat.Parse(StrictJson.Parse(JsonData.Bytes(encoder.Configuration)), codec);
        using var decoder = new RedrainCast.Receive.Media.AudioDecoder(format);
        var packets = 0;
        var decodedFrames = 0;
        long previous = -1;
        for (var index = 0; index < 40; index++)
        {
            for (var frame = 0; frame < 480; frame++)
            {
                var sample = (short)(10000 * Math.Sin(2 * Math.PI * 1000 * (index * 480 + frame) / 48000));
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(new Span<byte>(data + frame * 4, 2), sample);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(new Span<byte>(data + frame * 4 + 2, 2), sample);
            }
            var jitter = index switch { 20 => 5436, 21 => 6529, _ => 0 };
            state.Qpc = (ulong)((5_000_000L + index * 10_000 + jitter) * 10);
            state.Flags = index == 0 ? 1U : 0U;
            var pcm = AudioInterop.ReadProcessLoopbackPacket(capture, first: index == 0);
            Assert.Null(pcm.PcmFramePosition);
            Assert.True(pcm.PcmDiscontinuityChecked);
            Assert.Equal((long)(state.Qpc / 10), pcm.PtsUs);
            foreach (var encoded in encoder.Encode(pcm))
            {
                Assert.True(encoded.PtsUs > previous);
                previous = encoded.PtsUs;
                decodedFrames += decoder.Decode(new(RedrainCast.Receive.Core.PacketType.AudioPacket, 19, 2, 1,
                    encoded.PtsUs, 0, encoded.Data)).Data.Length / 4;
                packets++;
            }
        }
        Assert.InRange(packets, 40 * 480 / encoder.FrameSize - 3, 40 * 480 / encoder.FrameSize);
        Assert.True(decodedFrames > 4800);
        Assert.Equal(40, state.Releases);
    }

    private unsafe struct CaptureBuffer
    {
        public nint* Table;
        public byte* Data;
        public uint Frames, Flags;
        public ulong Position, Qpc;
        public int Releases;
        public uint ReleasedFrames;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int GetCaptureBuffer(nint self, nint* data, uint* frames, uint* flags, ulong* position, ulong* qpc)
    {
        var state = (CaptureBuffer*)self;
        *data = (nint)state->Data;
        *frames = state->Frames;
        *flags = state->Flags;
        *position = state->Position;
        *qpc = state->Qpc;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int ReleaseCaptureBuffer(nint self, uint frames)
    {
        var state = (CaptureBuffer*)self;
        state->Releases++;
        state->ReleasedFrames = frames;
        return 0;
    }

    [Fact]
    public async Task WindowsMmcssRegistersNormalAudioAndRevertsOnTheCaptureThread()
    {
        if (!OperatingSystem.IsWindows()) return;
        var messages = new List<string>();
        await AudioCaptureThread.RunAsync(_ => { }, CancellationToken.None, () => new Lease(() => { }),
            () => new MediaThreadScheduling(MediaThreadTask.Audio, messages.Add), _ => Assert.Fail());
        Assert.Equal(4, messages.Count);
        Assert.Contains("stage=thread_start ", messages[0]);
        Assert.Contains("stage=mmcss_registered ", messages[1]);
        Assert.Contains("stage=mmcss_priority_set ", messages[2]);
        Assert.Contains("stage=mmcss_reverted ", messages[3]);
        Assert.All(messages, message => Assert.Contains("mmcss_task=Audio mmcss_priority=AVRT_PRIORITY_NORMAL", message));
        Assert.Single(messages.Select(message => message.Split("native_tid=")[1].Split(' ')[0]).Distinct());
    }

    [Fact]
    public async Task NativeLifetimeUsesOneDedicatedNonPoolThread()
    {
        var caller = Environment.CurrentManagedThreadId;
        var calls = new List<(string Stage, int Thread, bool Pool)>();
        void Record(string stage) => calls.Add((stage, Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread));
        await AudioCaptureThread.RunAsync(_ => Record("capture"), CancellationToken.None,
            () => { Record("apartment"); return new Lease(() => Record("uninitialize")); },
            () => { Record("register"); return new Lease(() => Record("revert")); }, _ => Assert.Fail());
        Assert.Equal(["apartment", "register", "capture", "revert", "uninitialize"], calls.Select(x => x.Stage));
        Assert.Single(calls.Select(x => x.Thread).Distinct());
        Assert.All(calls, x => { Assert.NotEqual(caller, x.Thread); Assert.False(x.Pool); });
    }

    [Fact]
    public async Task AlreadyCanceledDoesNotAcquireNativeResources()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await AudioCaptureThread.RunAsync(_ => Assert.Fail(), stop.Token,
            () => throw new Exception("unexpected apartment"), () => throw new Exception("unexpected MMCSS"), _ => Assert.Fail());
    }

    [Fact]
    public async Task CancelWakesSynchronousCaptureAndRevertsBeforeCompletion()
    {
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reverted = false;
        var task = AudioCaptureThread.RunAsync(token =>
        {
            entered.SetResult();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
        }, stop.Token, () => new Lease(() => { }), () => new Lease(() => reverted = true), _ => Assert.Fail());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(reverted);
    }

    [Fact]
    public async Task ApartmentFailureReachesAwaiterWithoutStartingCapture()
    {
        var expected = new IOException("COM setup");
        var actual = await Assert.ThrowsAsync<IOException>(() => AudioCaptureThread.RunAsync(_ => Assert.Fail(),
            CancellationToken.None, () => throw expected, () => throw new Exception("unexpected MMCSS"), _ => Assert.Fail()));
        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task RegistrationOrPriorityFailureReleasesApartment()
    {
        var released = false;
        var expected = new IOException("MMCSS setup");
        var actual = await Assert.ThrowsAsync<IOException>(() => AudioCaptureThread.RunAsync(_ => Assert.Fail(),
            CancellationToken.None, () => new Lease(() => released = true), () => throw expected, _ => Assert.Fail()));
        Assert.True(released);
        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task RuntimeFailureIsPropagatedAfterNativeCleanup()
    {
        var releases = new List<string>();
        var expected = new IOException("GetBuffer");
        var actual = await Assert.ThrowsAsync<IOException>(() => AudioCaptureThread.RunAsync(_ => throw expected,
            CancellationToken.None, () => new Lease(() => releases.Add("COM")),
            () => new Lease(() => releases.Add("MMCSS")), _ => Assert.Fail()));
        Assert.Equal(["MMCSS", "COM"], releases);
        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task RevertFailureIsReportedAndDoesNotStrandCompletionOrApartment()
    {
        var released = false;
        var reported = new List<Exception>();
        var expected = new IOException("revert");
        var actual = await Assert.ThrowsAsync<IOException>(() => AudioCaptureThread.RunAsync(_ => { },
            CancellationToken.None, () => new Lease(() => released = true),
            () => new Lease(() => throw expected), reported.Add).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(released);
        Assert.Same(expected, actual);
        Assert.Equal([expected], reported);
    }

    [Fact]
    public async Task RevertFailureDoesNotMaskRuntimeFailure()
    {
        var primary = new IOException("GetBuffer");
        var cleanup = new IOException("revert");
        var actual = await Assert.ThrowsAsync<AggregateException>(() => AudioCaptureThread.RunAsync(_ => throw primary,
            CancellationToken.None, () => new Lease(() => { }), () => new Lease(() => throw cleanup), _ => { }));
        Assert.Equal([primary, cleanup], actual.Flatten().InnerExceptions);
    }

    [Fact]
    public async Task BothCleanupFailuresAreRetainedAndReported()
    {
        var first = new IOException("revert");
        var second = new IOException("COM cleanup");
        var reported = new List<Exception>();
        var actual = await Assert.ThrowsAsync<AggregateException>(() => AudioCaptureThread.RunAsync(_ => { },
            CancellationToken.None, () => new Lease(() => throw second), () => new Lease(() => throw first), reported.Add));
        Assert.Equal([first, second], actual.Flatten().InnerExceptions);
        Assert.Equal([first, second], reported);
    }

    [Fact]
    public async Task CleanupObserverFailureDoesNotStrandCompletion()
    {
        var released = false;
        var actual = await Assert.ThrowsAsync<AggregateException>(() => AudioCaptureThread.RunAsync(_ => { },
            CancellationToken.None, () => new Lease(() => released = true),
            () => new Lease(() => throw new IOException("revert")),
            _ => throw new InvalidOperationException("observer")).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(released);
        Assert.Equal(2, actual.Flatten().InnerExceptions.Count);
    }

    [Fact]
    public async Task CancellationDoesNotHideRevertFailure()
    {
        using var stop = new CancellationTokenSource();
        var expected = new IOException("revert");
        var actual = await Assert.ThrowsAsync<IOException>(() => AudioCaptureThread.RunAsync(token =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
        }, stop.Token, () => new Lease(() => { }), () => new Lease(() => throw expected), _ => { }));
        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task CancellationDuringSetupStillRevertsWithoutStartingCapture()
    {
        using var stop = new CancellationTokenSource();
        var reverted = false;
        await AudioCaptureThread.RunAsync(_ => Assert.Fail(), stop.Token, () => new Lease(() => { }),
            () => { stop.Cancel(); return new Lease(() => reverted = true); }, _ => Assert.Fail());
        Assert.True(reverted);
    }

    [Fact]
    public async Task UnrelatedCancellationIsAnError()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => AudioCaptureThread.RunAsync(
            _ => throw new OperationCanceledException(), CancellationToken.None,
            () => new Lease(() => { }), () => new Lease(() => { }), _ => Assert.Fail()));
    }

    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
