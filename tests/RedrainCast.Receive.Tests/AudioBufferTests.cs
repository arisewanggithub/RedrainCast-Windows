using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class AudioBufferTests
{
    [Fact]
    public void NativeBoundaryMappingSurvivesAnUnqualifiedBeyondLedgerObservation()
    {
        var presentation = new AudioPresentation(nativeTiming: true);
        presentation.Submit(0, new(Data(480, 0), [new(0, 480, 1_000_000, 1_010_000)]));
        presentation.NativeCurrent(480, out _, out _);
        presentation.NativeCurrent(481, out var region, out var mapped);
        Assert.Equal(NativeAudioMappingRegion.BeyondSubmitted, region);
        Assert.Null(mapped);
        presentation.NativeCurrent(480, out _, out mapped);
        Assert.Equal(1_010_000, mapped);
        presentation.Submit(480, new(Data(480, 0), []));
        presentation.NativeCurrent(481, out region, out mapped);
        Assert.Equal(NativeAudioMappingRegion.AfterLastSource, region);
        Assert.Null(mapped);
    }

    [Fact]
    public void RepeatedNativeSourceEndRetainsBoundaryMappingButNotTheFollowingGap()
    {
        var presentation = new AudioPresentation(nativeTiming: true);
        presentation.Submit(0, new(Data(960, 0), [new(0, 480, 1_000_000, 1_010_000)]));
        var first = presentation.NativeCurrent(480, out _, out var mapped);
        Assert.Equal(1_010_000, mapped);
        var repeated = presentation.NativeCurrent(480, out _, out mapped);
        Assert.Equal(first, repeated);
        Assert.Equal(1_010_000, mapped);
        Assert.Equal(480, repeated.ContentFrames);
        presentation.NativeCurrent(481, out var region, out mapped);
        Assert.Null(mapped);
        Assert.Equal(NativeAudioMappingRegion.AfterLastSource, region);
        presentation.NativeCurrent(481, out _, out mapped);
        Assert.Null(mapped);
    }

    [Fact]
    public void NativeMappingDoesNotAttachACompletedSpanToLaterUnmappedSilence()
    {
        var presentation = new AudioPresentation(nativeTiming: true);
        presentation.Submit(0, new(Data(960, 0), [new(0, 480, 1_000_000, 1_010_000)]));
        var jumped = presentation.NativeCurrent(720, out var region, out var mappedPts);
        Assert.Equal(480, jumped.ContentFrames);
        Assert.Null(mappedPts);
        Assert.Equal(NativeAudioMappingRegion.AfterLastSource, region);
        presentation.Submit(960, new(Data(480, 0), [new(0, 480, 2_000_000, 2_010_000)]));
        var capturedSilence = presentation.NativeCurrent(1200, out region, out mappedPts);
        Assert.Equal(2_005_000, mappedPts);
        Assert.Equal(2_005_000, capturedSilence.PtsUs);
        Assert.Equal(NativeAudioMappingRegion.InsideSource, region);
    }

    [Fact]
    public void NativeMappingAtTheNextPacketAnchorDoesNotInterpolateAcrossItsSourceGap()
    {
        var presentation = new AudioPresentation(nativeTiming: true);
        presentation.Submit(0, new(Data(960, 0),
            [new(0, 480, 1_000_000, 1_010_000), new(480, 480, 2_000_000, 2_010_000)]));
        presentation.NativeCurrent(480, out _, out var mappedPts);
        Assert.Equal(2_000_000, mappedPts);
    }

    [Fact]
    public void InterpolatedProgressCannotPruneOrReplaceNativePlayedSourceEvidence()
    {
        var buffer = new AudioBuffer();
        var presentation = new AudioPresentation(nativeTiming: true);
        buffer.Push(Data(480), 1_000_000, 480);
        presentation.Submit(0, buffer.Pull(960));
        Assert.Equal((480L, (long?)1_010_000), presentation.Current(960));
        Assert.Equal((240L, (long?)1_005_000), presentation.NativeCurrent(240));
        Assert.Equal((480L, (long?)1_010_000), presentation.NativeCurrent(480));
        Assert.Null(presentation.NativeCurrent(240).PtsUs);
        presentation.Submit(960, buffer.Pull(960));
        Assert.Equal((480L, (long?)1_010_000), presentation.NativeCurrent(1920));
    }

    private static byte[] Data(int frames, byte value = 1) => Enumerable.Repeat(value, frames * 4).ToArray();

    [Fact]
    public void StartupKeepsOnlyTargetPlusTenMilliseconds()
    {
        var buffer = new AudioBuffer();
        buffer.Push(Data(AudioFormat.MaximumFrames), 1_000_000, AudioFormat.MaximumFrames);
        Assert.Equal(2880, buffer.Frames);
        Assert.Equal(9120, buffer.Snapshot.Dropped);
        var block = buffer.Pull(480);
        Assert.Equal(1_190_000, block.Spans[0].FirstPtsUs);
    }

    [Fact]
    public void UnderrunProvidesSilenceWithoutDiscardingLateContent()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        var silence = buffer.Pull(960);
        Assert.Empty(silence.Spans);
        Assert.All(silence.Data, value => Assert.Equal(0, value));
        buffer.Push(Data(960, 7), 0, 960);
        var recovered = buffer.Pull(960);
        Assert.Single(recovered.Spans);
        Assert.All(recovered.Data, value => Assert.Equal(7, value));
        Assert.Equal(960, buffer.Snapshot.Silence);
        Assert.Equal(0, buffer.Snapshot.Dropped);
    }

    [Fact]
    public void OverflowShedsOnlyOldDecodedOutput()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(Data(4800, 1), 1_000_000, 4800);
        buffer.Push(Data(4800, 2), 1_100_000, 4800);
        Assert.Equal(5520, buffer.Frames);
        Assert.Equal(4080, buffer.Snapshot.Dropped);
        var block = buffer.Pull(960);
        Assert.Equal(1_085_000, block.Spans[0].FirstPtsUs);
        Assert.All(block.Data.Take(720 * 4), value => Assert.Equal(1, value));
        Assert.All(block.Data.Skip(720 * 4), value => Assert.Equal(2, value));
    }

    [Fact]
    public void SourceAudioProgressExcludesRecoverySilence()
    {
        var buffer = new AudioBuffer();
        var presentation = new AudioPresentation();
        buffer.Push(Data(480), 1_000_000, 480);
        presentation.Submit(0, buffer.Pull(960));
        Assert.Equal((240L, (long?)1_005_000), presentation.Current(240));
        Assert.Equal((480L, (long?)1_010_000), presentation.Current(960));
        presentation.Submit(960, buffer.Pull(960));
        Assert.Equal((480L, (long?)1_010_000), presentation.Current(1920));
        Assert.Equal((480L, (long?)1_010_000), presentation.Current(999999));
    }

    [Fact]
    public void OpusSourcePtsReversalsStayInFifoOrder()
    {
        var buffer = new AudioBuffer();
        var presentation = new AudioPresentation();
        buffer.Push(Data(960, 1), 1_000_000, 960);
        buffer.Push(Data(960, 2), 700_000, 960);
        presentation.Submit(0, buffer.Pull(960));
        Assert.Equal((960L, (long?)1_020_000), presentation.Current(960));
        presentation.Submit(960, buffer.Pull(960));
        Assert.Equal((1920L, (long?)720_000), presentation.Current(1920));
    }

    [Fact]
    public void DrainDoesNotKeepGeneratingSilence()
    {
        var buffer = new AudioBuffer();
        buffer.Push(Data(100), 0, 100);
        buffer.BeginDrain();
        Assert.Equal(100, buffer.Pull(960).Frames);
        Assert.Equal(0, buffer.Pull(960).Frames);
        Assert.Equal(0, buffer.Snapshot.Silence);
        Assert.Throws<ProtocolException>(() => buffer.Push(Data(1), 0, 1));
    }

    [Fact]
    public void RecurrentQuarterSecondGapsAndBurstsStayBounded()
    {
        var buffer = new AudioBuffer();
        var presentation = new AudioPresentation();
        buffer.Start();
        long position = 0;
        for (var cycle = 0; cycle < 100; cycle++)
        {
            for (var gap = 0; gap < 25; gap++)
            {
                presentation.Submit(position, buffer.Pull(480));
                position += 480;
                _ = presentation.Current(position);
            }
            for (var burst = 0; burst < 25; burst++)
                buffer.Push(Data(480), (cycle * 50L + burst) * 10_000, 480);
            Assert.InRange(buffer.Frames, 0, AudioBuffer.MaximumBufferedFrames);
            for (var output = 0; output < 25; output++)
            {
                presentation.Submit(position, buffer.Pull(480));
                position += 480;
                _ = presentation.Current(position);
            }
        }
        Assert.True(buffer.Snapshot.Silence > 0);
        Assert.Equal(0, buffer.Snapshot.Dropped);
        Assert.True(presentation.Current(position).ContentFrames > 0);
        Assert.Equal(0, buffer.Frames);
    }

    [Fact]
    public void ResamplingUsesOutputPositionsWithoutRewritingSourceTime()
    {
        var buffer = new AudioBuffer();
        var presentation = new AudioPresentation();
        buffer.Push(Data(980), 0, 960);
        presentation.Submit(0, buffer.Pull(980));
        Assert.Equal((980L, (long?)20_000), presentation.Current(980));
    }

    [Fact]
    public void CompensationHasDeadbandAndFourSecondTwoPercentLimit()
    {
        var control = new AudioRateControl();
        AudioCompensation? result = null;
        for (var index = 0; index < 50; index++)
            result = control.Observe(2400, 960, 960, 0, 0);
        Assert.Equal(new AudioCompensation(0, 0), result);
        for (var index = 0; index < 50; index++)
            result = control.Observe(5520, 960, 960, 48000, 0);
        Assert.NotNull(result);
        Assert.InRange(result.Samples, -3840, -1);
        Assert.Equal(192000, result.Distance);
    }

    [Fact]
    public void CompensationNeverAcceleratesAnAlreadyLowBuffer()
    {
        var control = new AudioRateControl();
        AudioCompensation? result = null;
        for (var index = 0; index < 50; index++)
            result = control.Observe(0, 960, 960, 48000, 0);
        Assert.NotNull(result);
        Assert.True(result.Samples >= 0);
    }

    [Fact]
    public void RecoveryRegulatorAcceptsAnIntact120MillisecondSourcePacketBeforeOutputStarts()
    {
        var buffer = new AudioBuffer();
        buffer.PreserveStartupSource(true);
        var data = Data(5760);
        buffer.Push(data, 1_000_000, 5760);
        var snapshot = buffer.Snapshot;
        Assert.Equal(5760, snapshot.Frames);
        Assert.Equal(0, snapshot.Dropped);
        Assert.True(snapshot.PreservingSource);
        var control = new AudioRateControl();
        Assert.Null(control.Observe(snapshot.Frames, 5760, 5760, snapshot.Silence, snapshot.Dropped,
            snapshot.Target, snapshot.PreservingSource));
        var block = buffer.Pull(5760);
        Assert.Equal(data, block.Data);
        var span = Assert.Single(block.Spans);
        Assert.Equal(1_000_000, span.FirstPtsUs);
        Assert.Equal(1_120_000, span.EndPtsUs);
    }

    [Fact]
    public void RegulatorPreservationUsesTheExactBoundWithoutRelaxingNormalPlayback()
    {
        var control = new AudioRateControl();
        Assert.Throws<ProtocolException>(() => control.Observe(AudioBuffer.PlayingMaximumFrames + 1, 960, 960, 0, 0));
        Assert.Null(control.Observe(AudioBuffer.MaximumBufferedFrames, 960, 960, 0, 0, preservingSource: true));
        Assert.Throws<ProtocolException>(() =>
            control.Observe(AudioBuffer.MaximumBufferedFrames + 1, 960, 960, 0, 0, preservingSource: true));
        Assert.Throws<ProtocolException>(() => control.Observe(5760, 960, 960, 0, 0));
    }

    [Fact]
    public void InvalidBlocksAndPresentationPositionsFailExplicitly()
    {
        var buffer = new AudioBuffer();
        Assert.Throws<ProtocolException>(() => buffer.Push(new byte[3], 0, 1));
        Assert.Throws<ProtocolException>(() => buffer.Push(Data(1), -1, 1));
        var presentation = new AudioPresentation();
        Assert.Throws<ProtocolException>(() => presentation.Submit(0, new(new byte[3], [])));
        Assert.Throws<ProtocolException>(() => presentation.Submit(1, new(Data(1), [])));
    }

    [Fact]
    public void AdaptiveTargetStartsLowAndGrowsOnlyOnActualUnderrun()
    {
        var buffer = new AudioBuffer();
        Assert.Equal(2400, buffer.Target);
        buffer.Start();
        buffer.Push(Data(960), 0, 960);
        _ = buffer.Pull(960);
        Assert.Equal(2400, buffer.Target);
        _ = buffer.Pull(960);
        Assert.Equal(3360, buffer.Target);
        Assert.Equal(960, buffer.Snapshot.Silence);
    }

    [Fact]
    public void PreservedRecoveryUnderrunGrowsTargetWithoutLosingFifoContent()
    {
        var buffer = new AudioBuffer();
        buffer.PreserveStartupSource(true);
        buffer.Push(Data(479, 1), 1_000_000, 479);
        buffer.Start();

        var block = buffer.Pull(960);
        Assert.All(block.Data.Take(479 * 4), value => Assert.Equal(1, value));
        Assert.All(block.Data.Skip(479 * 4), value => Assert.Equal(0, value));
        var span = Assert.Single(block.Spans);
        Assert.Equal(1_000_000, span.FirstPtsUs);
        Assert.Equal(479, span.Frames);
        Assert.Equal(3360, buffer.Target);
        Assert.Equal(481, buffer.Snapshot.Silence);
        Assert.Equal(0, buffer.Snapshot.Dropped);

        buffer.Push(Data(480, 2), 1_010_000, 480);
        var recovered = buffer.Pull(480);
        Assert.All(recovered.Data, value => Assert.Equal(2, value));
        Assert.Equal(1_010_000, Assert.Single(recovered.Spans).FirstPtsUs);
        Assert.Equal(3360, buffer.Target);
        for (var index = 0; index < 25; index++) _ = buffer.Pull(960);
        Assert.Equal(AudioBuffer.MaximumTargetFrames, buffer.Target);
        Assert.Equal(0, buffer.Snapshot.Dropped);
    }

    [Fact]
    public void PreservedStartupAndDrainDoNotGrowTargetOnShortPulls()
    {
        var buffer = new AudioBuffer();
        buffer.PreserveStartupSource(true);
        _ = buffer.Pull(960);
        Assert.Equal(AudioBuffer.TargetFrames, buffer.Target);
        buffer.Start();
        buffer.Push(Data(100), 0, 100);
        buffer.BeginDrain();
        Assert.Equal(100, buffer.Pull(960).Frames);
        Assert.Equal(0, buffer.Pull(960).Frames);
        Assert.Equal(AudioBuffer.TargetFrames, buffer.Target);
        Assert.Equal(960, buffer.Snapshot.Silence);
    }

    [Fact]
    public void AdaptiveTargetAndFifoHaveExactUpperBounds()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        for (var count = 0; count < 50; count++) _ = buffer.Pull(960);
        Assert.Equal(24000, buffer.Target);
        buffer.Push(Data(12000), 0, 12000);
        buffer.Push(Data(12000), 250_000, 12000);
        buffer.Push(Data(5280), 500_000, 5280);
        Assert.Equal(29280, buffer.Frames);
        Assert.Equal(0, buffer.Snapshot.Dropped);
        buffer.Push(Data(1), 610_000, 1);
        Assert.Equal(29280, buffer.Frames);
        Assert.Equal(1, buffer.Snapshot.Dropped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecodedFifoRetainsShortPcmSegmentsBeyondEncodedQueueEntryLimit(bool preservingSource)
    {
        const int packetFrames = 48;
        var buffer = new AudioBuffer();
        buffer.Start();
        _ = buffer.Pull(12000);
        _ = buffer.Pull(12000);
        buffer.PreserveStartupSource(preservingSource);
        using var queue = new ReceiveQueue();
        var timeline = new AudioConversionTimeline();

        for (var index = 0; index < 610; index++)
        {
            var packet = new Packet(PacketType.AudioPacket, 1, 2, 1, index * 1000L, 0,
                Data(packetFrames, (byte)(index % 2 + 1)));
            queue.Add(packet);
            var input = await queue.TakeAsync(2, default);
            timeline.Append(input.PtsUs, packetFrames);
            timeline.Submit(buffer, input.Payload, 0);
            queue.Complete(input);
        }

        Assert.Equal(29280, buffer.Frames);
        Assert.Equal(0, buffer.Snapshot.Dropped);
        buffer.BeginDrain();
        for (var index = 0; index < 610; index++)
        {
            var block = buffer.Pull(packetFrames);
            Assert.Equal(new AudioSpan(0, packetFrames, index * 1000L, (index + 1) * 1000L),
                Assert.Single(block.Spans));
            Assert.Equal(Data(packetFrames, (byte)(index % 2 + 1)), block.Data);
        }
        Assert.Equal(0, buffer.Frames);
    }

    [Fact]
    public void PreservedRecoveryAcceptsExactFifoBoundAndRejectsOneExtraFrameWithoutMutatingFifo()
    {
        var buffer = new AudioBuffer();
        buffer.PreserveStartupSource(true);
        buffer.Start();
        buffer.Push(Data(12000), 0, 12000);
        buffer.Push(Data(12000), 250_000, 12000);
        buffer.Push(Data(5280), 500_000, 5280);
        var full = buffer.Snapshot;
        Assert.Equal(29280, full.Frames);
        Assert.Equal(0, full.Dropped);

        var error = Assert.Throws<ProtocolException>(() => buffer.Push(Data(1), 610_000, 1));
        Assert.Equal("CONGESTION", error.Code);
        Assert.Equal(full, buffer.Snapshot);
    }

    [Fact]
    public void AdaptiveTargetClampsAt150ThenShrinksIn25MillisecondStepsAfterEachCooldown()
    {
        long now = 0, played = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        _ = buffer.Pull(7680);
        Assert.Equal(10080, buffer.Target);
        buffer.ObserveOutput(played);
        var batch = Data(4800);
        void Refill()
        {
            now += 100;
            buffer.Push(batch, now * 1000, 4800);
            _ = buffer.Pull(4800);
            buffer.ObserveOutput(played += 4800);
        }
        for (var index = 0; index < 300; index++) Refill();
        Assert.Equal(10080, buffer.Target);
        Refill();
        Assert.Equal(7200, buffer.Target);
        for (var index = 0; index < 299; index++) Refill();
        Assert.Equal(7200, buffer.Target);
        Refill();
        Assert.Equal(6000, buffer.Target);
        for (var index = 0; index < 1200; index++) Refill();
        Assert.Equal(2400, buffer.Target);
    }

    [Theory]
    [InlineData(22560, 19200)] // Exactly 30 ms of headroom after a 100 ms cut.
    [InlineData(22561, 20400)]
    [InlineData(23881, 21600)]
    [InlineData(25201, 22800)]
    [InlineData(26521, 24000)] // Even the smallest cut lacks headroom.
    public void HighTargetUsesLargestDecreaseWithRequiredHeadroom(int residual, int expectedTarget)
    {
        long now = 0, played = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        _ = buffer.Pull(12000);
        _ = buffer.Pull(12000);
        buffer.Push(Data(12000), 0, 12000);
        buffer.Push(Data(10000), 250_000, 10000);
        buffer.Push(Data(residual - 22000), 500_000, residual - 22000);
        buffer.ObserveOutput(played);
        var batch = Data(480);
        for (var index = 0; index < 301; index++)
        {
            now += 100;
            buffer.Push(batch, now * 1000, 480);
            _ = buffer.Pull(480);
            buffer.ObserveOutput(played += 480);
        }
        Assert.Equal(expectedTarget, buffer.Target);
        Assert.Equal(residual, buffer.Frames);
        Assert.Equal(0, buffer.Snapshot.Dropped);
    }

    [Fact]
    public void ResidualPressureRequiresFortyMillisecondsAndClippingCanGrowTo500Milliseconds()
    {
        long now = 0, played = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        buffer.ObserveOutput(0);
        buffer.Push(Data(5520), 0, 5520);
        _ = buffer.Pull(480);
        now = 10;
        buffer.ObserveOutput(played += 480);
        for (var index = 0; index < 3; index++)
        {
            now += 10;
            buffer.Push(Data(480), now * 1000, 480);
            _ = buffer.Pull(480);
            buffer.ObserveOutput(played += 480);
        }
        Assert.Equal(2400, buffer.Target);
        now += 10;
        buffer.Push(Data(480), now * 1000, 480);
        _ = buffer.Pull(480);
        buffer.ObserveOutput(played += 480);
        Assert.Equal(4800, buffer.Target);
        Assert.Equal(0, buffer.Snapshot.Dropped);
        buffer.Push(Data(12000), now * 1000, 12000);
        Assert.Equal(8160, buffer.Frames);
        _ = buffer.Pull(480);
        now += 10;
        buffer.ObserveOutput(played += 480);
        Assert.Equal(9600, buffer.Target);
        foreach (var target in new[] { 19200, 24000, 24000 })
        {
            buffer.Push(Data(12000), now * 1000, 12000);
            buffer.Push(Data(12000), now * 1000, 12000);
            _ = buffer.Pull(480);
            now += 10;
            buffer.ObserveOutput(played += 480);
            Assert.Equal(target, buffer.Target);
        }
        Assert.InRange(buffer.Frames, 0, AudioBuffer.MaximumBufferedFrames);
    }

    [Theory]
    [InlineData(4320, 2400)]
    [InlineData(4321, 4800)]
    public void ResidualPressureUsesStrictCeilingComparison(int residual, int expectedTarget)
    {
        long now = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        buffer.ObserveOutput(0);
        buffer.Push(Data(residual + 480), 0, residual + 480);
        _ = buffer.Pull(480);
        now = 10;
        buffer.ObserveOutput(480);
        now = 50;
        buffer.ObserveOutput(960);
        Assert.Equal(expectedTarget, buffer.Target);
    }

    [Fact]
    public void ClippingGrowsOnlyAfterAQualifiedRefillAndBreaksShrinkCooldown()
    {
        long now = 0, played = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        buffer.ObserveOutput(0);
        buffer.Push(Data(6000), 0, 6000);
        Assert.Equal(2400, buffer.Target);
        Assert.Equal(480, buffer.Snapshot.Dropped);
        _ = buffer.Pull(480);
        now = 10;
        buffer.ObserveOutput(played += 480);
        Assert.Equal(4800, buffer.Target);
        played += buffer.Pull(buffer.Frames).Frames;
        var batch = Data(480);
        void Refill()
        {
            now += 10;
            buffer.Push(batch, now * 1000, 480);
            _ = buffer.Pull(480);
            buffer.ObserveOutput(played += 480);
        }
        for (var index = 0; index < 2999; index++) Refill();
        Assert.Equal(4800, buffer.Target);
        now += 10;
        buffer.Push(Data(9000), now * 1000, 9000);
        _ = buffer.Pull(480);
        buffer.ObserveOutput(played += 480);
        Assert.Equal(9600, buffer.Target);

        played += buffer.Pull(buffer.Frames).Frames;
        Refill(); // 30,020 ms: the original shrink deadline.
        Assert.Equal(9600, buffer.Target);
        for (var index = 0; index < 2999; index++) Refill();
        Assert.Equal(9600, buffer.Target);
        Refill();
        Assert.Equal(7200, buffer.Target);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void FrozenStaleOrDiscontinuousRefillsCannotGrowFromPressure(bool frozen, bool stale, bool gap)
    {
        long now = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        buffer.ObserveOutput(0);
        for (var index = 0; index < 50; index++)
        {
            buffer.Push(Data(6000), now * 1000, 6000);
            _ = buffer.Pull(480);
            now += stale ? 251 : gap ? 101 : 10;
            buffer.ObserveOutput(frozen ? 0 : (index + 1) * 480);
        }
        Assert.Equal(2400, buffer.Target);
        Assert.True(buffer.Snapshot.Dropped > 0);
    }

    [Fact]
    public void MatureCooldownWaitsForCandidateHeadroomWithoutDiscardingPcm()
    {
        long now = 0, played = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.Start();
        _ = buffer.Pull(4800);
        buffer.ObserveOutput(0);
        buffer.Push(Data(8680), 0, 8680);
        _ = buffer.Pull(480);
        now = 10;
        buffer.ObserveOutput(played += 480);
        for (var index = 0; index < 3000; index++)
        {
            now += 10;
            buffer.Push(Data(480), now * 1000, 480);
            _ = buffer.Pull(480);
            buffer.ObserveOutput(played += 480);
        }
        Assert.Equal(7200, buffer.Target);
        _ = buffer.Pull(160);
        now += 10;
        buffer.ObserveOutput(played += 160);
        Assert.Equal(6000, buffer.Target);
        Assert.Equal(8040, buffer.Frames);
        Assert.Equal(0, buffer.Snapshot.Dropped);
    }

    [Fact]
    public void StartupRecoveryAndDrainDoNotAdaptFromPressure()
    {
        long now = 0;
        var buffer = new AudioBuffer(() => now);
        buffer.PreserveStartupSource(true);
        buffer.Push(Data(10000), 0, 10000);
        buffer.ObserveOutput(0);
        now = 10;
        buffer.ObserveOutput(480);
        Assert.Equal(2400, buffer.Target);
        buffer.Start();
        _ = buffer.Pull(960);
        for (var index = 2; index <= 8; index++)
        {
            now = index * 10;
            buffer.ObserveOutput(index * 480);
        }
        Assert.Equal(2400, buffer.Target);
        buffer.PreserveStartupSource(false);
        buffer.BeginDrain();
        _ = buffer.Pull(12000);
        now = 90;
        buffer.ObserveOutput(4320);
        Assert.Equal(2400, buffer.Target);
    }

    [Fact]
    public void CompensationRegulatesTheAdaptiveTargetNotTheOriginalMinimum()
    {
        var control = new AudioRateControl();
        AudioCompensation? result = null;
        for (var index = 0; index < 50; index++)
            result = control.Observe(24000, 960, 960, 0, 0, 24000);
        Assert.NotNull(result);
        Assert.InRange(result.Samples, 1, 3840);
        Assert.Equal(192000, result.Distance);
        _ = control.Observe(29280, 960, 960, 0, 0, 24000);
        Assert.Throws<ProtocolException>(() => control.Observe(29281, 960, 960, 0, 0, 24000));
        Assert.Throws<ProtocolException>(() => control.Observe(24000, 960, 960, 0, 0, 24001));
    }
}
