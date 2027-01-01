using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class AudioQ5CatchUpTests
{
    private static AudioBlock Mapped(int start, int frames, long region = 0, long? units = null)
    {
        var data = new byte[frames * 4];
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data.AsSpan());
        for (var frame = 0; frame < frames; frame++)
            samples[frame * 2] = samples[frame * 2 + 1] =
                (short)(12000 * Math.Sin((start + frame) * 2 * Math.PI * 1000 / AudioFormat.Rate));
        return new(data, [new(0, frames, 1_000_000 + start * 1_000_000L / AudioFormat.Rate,
            1_000_000 + (start + frames) * 1_000_000L / AudioFormat.Rate,
            SourceUnits: units ?? frames * 1_000_000L, SourceRegion: region)]);
    }

    [Fact]
    public void EstimatedSupportMatchesWaveformBranchesAndConservesUnitsAcrossNativeSplits()
    {
        const long originalUnits = 795_123_457;
        var source = Mapped(0, 792, units: originalUnits);
        var output = new AudioBacklogStretcher(mapWaveformSupport: true).Process(source, 1000);
        Assert.Equal(AudioQ5Splice.Compress(source, 72).Data, output.Data);
        var mixed = Assert.Single(output.Spans, span => span.MixedSource is not null);
        Assert.Equal(1_000_000 + (mixed.Offset + 239) * 1_000_000L / AudioFormat.Rate,
            mixed.MixedSource!.Position(239));
        Assert.Equal(1_000_000 + (mixed.Offset + 240 + 72) * 1_000_000L / AudioFormat.Rate,
            mixed.MixedSource.Position(240));
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(output);
        var presentation = new AudioPresentation(nativeTiming: true);
        long accepted = 0;
        for (var start = 0; start < output.Frames; start += 37)
        {
            var block = buffer.Pull(Math.Min(37, output.Frames - start));
            accepted += block.Spans.Sum(span => span.SourceUnits!.Value);
            presentation.Submit(start, block);
        }
        Assert.Equal(originalUnits, accepted);
        Assert.Equal(0, buffer.BufferedSourceUnits);
        Assert.Equal(originalUnits / 1_000_000, presentation.NativeCurrent(output.Frames).ContentFrames);
    }

    [Fact]
    public void UpstreamStretcherRealizesTenPercentWithoutNativeRateChangesOrPendingReplay()
    {
        var stretcher = new AudioBacklogStretcher();
        var output = stretcher.Process(Mapped(0, 792), 1000);
        Assert.Equal(720, output.Frames);
        Assert.Equal(792_000_000, output.Spans.Sum(span => span.SourceUnits!.Value));
        Assert.Equal(0, stretcher.PendingSourceUnits);
        Assert.Empty(stretcher.Drain().Spans);
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(output.Data);
        var crossings = 0;
        for (var i = 1; i < output.Frames; i++)
            if (samples[(i - 1) * 2] <= 0 && samples[i * 2] > 0) crossings++;
        Assert.InRange(crossings, 14, 16);
        var presentation = new AudioPresentation();
        presentation.Submit(0, output);
        Assert.Equal((792L, (long?)1_016_500), presentation.Current(720));
    }

    [Fact]
    public void PacketWindowsCarryFractionalSkipAndConserveFractionalOriginalSourceUnits()
    {
        const int total = 7440;
        const long originalUnits = 7_455_123_456;
        var stretcher = new AudioBacklogStretcher();
        long emittedUnits = 0;
        var outputFrames = 0;
        for (var start = 0; start < total; start += 120)
        {
            var count = Math.Min(120, total - start);
            var units = originalUnits * (start + count) / total - originalUnits * start / total;
            var output = stretcher.Process(Mapped(start, count, units: units), 333);
            outputFrames += output.Frames;
            emittedUnits += output.Spans.Sum(span => span.SourceUnits!.Value);
            Assert.InRange(stretcher.PendingFrames, 0, AudioBacklogStretcher.MaximumPendingFrames - 1);
        }
        Assert.Equal(7200, outputFrames);
        Assert.Equal(1, stretcher.PendingFrames);
        Assert.Equal(originalUnits, emittedUnits + stretcher.PendingSourceUnits);
        var tail = stretcher.Drain();
        Assert.Equal(1, tail.Frames);
        Assert.Equal(originalUnits, emittedUnits + tail.Spans.Sum(span => span.SourceUnits!.Value));
        Assert.Equal(Mapped(total - 1, 1).Data, tail.Data);
        Assert.Empty(stretcher.Drain().Data);
    }

    [Fact]
    public void RateReductionProcessesRetainedPrefixAndDrainsOnlyUnrepresentedTailInOrder()
    {
        var stretcher = new AudioBacklogStretcher();
        Assert.Empty(stretcher.Process(Mapped(0, 789), 1000).Data);
        var output = stretcher.Process(Mapped(789, 3), 300);
        Assert.Equal(720, output.Frames);
        Assert.Equal(741_000_000, output.Spans.Sum(span => span.SourceUnits!.Value));
        var tail = stretcher.Drain();
        Assert.Equal(51, tail.Frames);
        Assert.Equal(Mapped(741, 51).Data, tail.Data);
        Assert.Equal(51_000_000, tail.Spans.Sum(span => span.SourceUnits!.Value));
        Assert.Equal(output.Spans[^1].EndPtsUs, tail.Spans[0].FirstPtsUs);
        Assert.Equal(720, stretcher.Process(Mapped(792, 792), 1000).Frames);
    }

    [Fact]
    public void SourceTransitionDiscardsOnlyPendingOriginalSourceAndRejectsStaleRegionCommands()
    {
        var stretcher = new AudioBacklogStretcher();
        Assert.Empty(stretcher.Process(Mapped(0, 200), 1000).Data);
        Assert.Throws<ProtocolException>(() => stretcher.Process(Mapped(1000, 792, 1), 1000));
        Assert.Equal((200, 200_000_000L), stretcher.Discard());
        Assert.Equal(720, stretcher.Process(Mapped(1000, 792, 1), 1000).Frames);
        Assert.Equal((0, 0L), stretcher.Discard());
        var buffer = new AudioBuffer();
        Assert.True(buffer.SetCatchUp(300, null, buffer.SourceRegion));
        var oldRegion = buffer.SourceRegion;
        buffer.BeginSourceRegion();
        Assert.False(buffer.SetCatchUp(300, null, oldRegion));
        Assert.Equal(0, buffer.Regulation.ExtraRate);
    }

    [Fact]
    public void OrdinaryNativePullPreservesFractionalUnitsAcrossPartialBlocksAndTrim()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(Mapped(0, 3, units: 1_000_001));
        var presentation = new AudioPresentation();
        long acceptedUnits = 0;
        for (var frame = 0; frame < 3; frame++)
        {
            var block = buffer.Pull(1);
            acceptedUnits += block.Spans[0].SourceUnits!.Value;
            presentation.Submit(frame, block);
        }
        Assert.Equal(1_000_001, acceptedUnits);
        Assert.Equal(0, buffer.BufferedSourceUnits);
        Assert.Equal(1, presentation.Current(3).ContentFrames);
        buffer.Push(Mapped(3, 6000, units: 6_000_000_001));
        Assert.Equal(6_000_000_001, buffer.BufferedSourceUnits + buffer.DroppedSourceUnits);
    }

    [Fact]
    public void PendingUpstreamTailReservesExistingBudgetAndCannotBeOvertakenByGeneratedSilence()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(Mapped(0, 4800));
        buffer.SetUpstreamPending(200, AudioBacklogStretcher.MaximumPendingFrames);
        Assert.Equal(4728, buffer.Frames);
        Assert.Equal(72_000_000, buffer.DroppedSourceUnits);
        buffer.SetCatchUp(300, null);
        var output = buffer.Pull(5000);
        Assert.Equal(4728, output.Frames);
        Assert.Equal(0, buffer.Snapshot.Silence);
        Assert.Equal(0, buffer.Regulation.ExtraRate);
        Assert.Empty(buffer.Pull(480).Data);
        buffer.DrainUpstream(Mapped(4800, 200));
        Assert.Equal(Mapped(4800, 200).Data, buffer.Pull(200).Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TailTransferDoesNotDoubleChargeReservationOnCancellationOrGenerationDrain(bool generationDrain)
    {
        const int queued = 4728, retained = 500;
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(Mapped(0, queued));
        var stretcher = new AudioBacklogStretcher();
        Assert.Empty(stretcher.Process(Mapped(queued, retained), 1000).Data);
        buffer.SetUpstreamPending(stretcher.PendingFrames, AudioBacklogStretcher.MaximumPendingFrames);
        buffer.SetCatchUp(300, null);
        buffer.SetCatchUp(0, null);
        buffer.DrainUpstream(stretcher.Drain());
        if (generationDrain) buffer.BeginDrain();
        Assert.Equal(0, buffer.UpstreamPendingFrames);
        Assert.Equal(0, buffer.DroppedSourceUnits);
        Assert.Equal((queued + retained) * 1_000_000L, buffer.BufferedSourceUnits);
        var output = buffer.Pull(queued + retained);
        Assert.Equal(Mapped(0, queued + retained).Data, output.Data);
        Assert.Equal((queued + retained) * 1_000_000L, output.Spans.Sum(span => span.SourceUnits!.Value));
        Assert.Equal(0, buffer.BufferedSourceUnits);
        Assert.Equal(0, buffer.Snapshot.Silence);
    }

    [Fact]
    public void ProducerRecheckUsesFreshSourceEvidenceInsteadOfAnUnreadBufferGuarantee()
    {
        var observation = new AudioQ5ReserveObservation(1440, 960, new(480, 1000), 1000, 1050, 960);
        Assert.True(AudioQ5OutputEvidence.HasFreshSource(observation, 1051));
        Assert.True(AudioQ5OutputEvidence.HasFreshSource(
            observation with { Native = new(1440, 1000), PaddingFrames = 0 }, 1051));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(observation with { CapacityFrames = 0 }, 1051));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(observation with { PaddingFrames = 961 }, 1051));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(observation with { SilenceEndFrames = 481 }, 1051));
    }

    [Fact]
    public void SourceRegionSurvivesResamplerDelayAndUnrepresentedSourceIsCountedSeparately()
    {
        var timeline = new AudioConversionTimeline();
        var buffer = new AudioBuffer();
        timeline.Append(1_000_000, 100, 0);
        timeline.Append(2_000_000, 100, 1);
        timeline.Submit(buffer, new byte[100 * 4], 100, block => block);
        timeline.Submit(buffer, new byte[100 * 4], 0, block => block);
        var block = buffer.Pull(200);
        Assert.Equal(new long[] { 0, 1 }, block.Spans.Select(span => span.SourceRegion));
        Assert.Equal(200_000_000, block.Spans.Sum(span => span.SourceUnits!.Value));
        var tiny = new AudioConversionTimeline();
        tiny.Append(1_000_000, 1);
        tiny.Append(2_000_000, 1);
        tiny.Submit(buffer, new byte[4], 0, input => input);
        Assert.Equal(1, tiny.UnrepresentedSourceFrames);
        Assert.Equal(1_000_000, buffer.BufferedSourceUnits);
    }

    [Fact]
    public void PostWriteSourceEvidenceRejectsStaleCallsAndFutureOrUnmappedNativeSamples()
    {
        var fresh = new AudioQ5ReserveObservation(1440, 960, new(480, 1000), 1000, 1050, 960);
        Assert.True(AudioQ5OutputEvidence.HasFreshSource(fresh, 1051));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(fresh, 101001));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(fresh, 1049));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(fresh with { ReadCompletedAtUs = 999 }, 1051));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(fresh with { Native = new(480, 1051) }, 1051));
        Assert.False(AudioQ5OutputEvidence.HasFreshSource(fresh with { Native = new(1441, 1000) }, 1051));
    }

    [Fact]
    public void PracticalQ5CushionCanEnterWithLessThanTenMillisecondsUnreadNativeSource()
    {
        var control = new AudioQ5CatchUp();
        for (var at = 0; at <= 200; at += 20)
            control.Observe(at, 8640, true, at, at * 48, at, at * 48 + 96, 0, 1056);
        Assert.Equal(300, control.ExtraRate);
        Assert.True(control.CanApply(200, 200, 9600, 200, 9696, 0, 1056));
    }

    [Fact]
    public void NativeHeadBeyondAcceptedSourceCannotEnableCatchUp()
    {
        var control = new AudioQ5CatchUp();
        for (var at = 0; at <= 200; at += 20)
        {
            var native = at * 48;
            control.Observe(at, 8640, true, at, native, at, Math.Max(0, native - 1), 0, 960);
        }
        Assert.Equal(0, control.ExtraRate);
        Assert.False(control.CanApply(200, 200, 9600, 200, 9599, 0, 960));
    }

    private static void Observe(AudioQ5CatchUp control, long at, int residual = 8640,
        bool active = true, bool nativeAvailable = true, long silenceEnd = 0, long? input = null,
        long? head = null, int reserve = 960) =>
        control.Observe(at, residual, active, input ?? at, nativeAvailable ? head ?? at * 48 : null, at,
            at * 48 + reserve, silenceEnd, 960);

    [Fact]
    public void EntryRequiresQualifiedResidualForOneHundredMillisecondsAndSlewsWithinBounds()
    {
        var control = new AudioQ5CatchUp();
        Observe(control, 0);
        Observe(control, 20);
        Observe(control, 119);
        Assert.Equal(0, control.ExtraRate);
        Observe(control, 120);
        Assert.Equal(300, control.ExtraRate);
        for (var at = 140; at <= 600; at += 20) Observe(control, at, 24000);
        Assert.Equal(1000, control.ExtraRate);
        Observe(control, 620, 7200);
        Assert.Equal(960, control.ExtraRate);
        for (var at = 640; at <= 1100; at += 20) Observe(control, at, 8000);
        Assert.Equal(0, control.ExtraRate);
    }

    [Fact]
    public void SubThresholdResidualAndRefillsWithoutNewNativeProgressCannotEnter()
    {
        foreach (var stalled in new[] { false, true })
        {
            var control = new AudioQ5CatchUp();
            for (var at = 0; at <= 200; at += 20)
                Observe(control, at, residual: stalled ? 8640 : 8639, head: stalled ? 0 : at * 48);
            Assert.Equal(0, control.ExtraRate);
        }
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 100000)]
    public void InactiveMissingNativeAndOldSilenceCannotQualify(
        bool active, bool nativeAvailable, long silenceEnd)
    {
        var control = new AudioQ5CatchUp();
        for (var at = 0; at <= 400; at += 20)
            Observe(control, at, active: active, nativeAvailable: nativeAvailable, silenceEnd: silenceEnd);
        Assert.Equal(0, control.ExtraRate);
    }

    [Fact]
    public void InputStallNativeStallRegressionAndObservationGapClearEvidence()
    {
        foreach (var failure in new[] { "input", "head", "regression", "gap" })
        {
            var control = new AudioQ5CatchUp();
            for (var at = 0; at <= 120; at += 20) Observe(control, at);
            Assert.Equal(300, control.ExtraRate);
            if (failure == "gap") Observe(control, 221);
            else for (var at = 140; at <= 440; at += 20)
                Observe(control, at, input: failure == "input" ? 120 : at,
                    head: failure == "head" ? 5760 : failure == "regression" ? 0 : at * 48);
            Assert.Equal(0, control.ExtraRate);
            control.Reset();
            Assert.False(control.CanApply(440, 440, 21120, 440, 22080, 0, 960));
        }
    }

    [Fact]
    public void SpliceConsumesSourceWithoutDropsOrSilenceAndPreservesToneAndPresentationEndpoints()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        var data = new byte[792 * 4];
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data.AsSpan());
        for (var frame = 0; frame < 792; frame++)
            samples[frame * 2] = samples[frame * 2 + 1] =
                (short)(12000 * Math.Sin(frame * 2 * Math.PI * 1000 / 48000));
        buffer.Push(data, 1_000_000, 792);
        var compressed = buffer.Pull(720, 1000);
        Assert.Equal(720, compressed.Frames);
        Assert.Equal(0, buffer.Frames);
        Assert.Equal(0, buffer.Snapshot.Dropped);
        Assert.Equal(0, buffer.Snapshot.Silence);
        Assert.Equal(792, compressed.Spans[0].SourceFrames);
        var output = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(compressed.Data);
        var crossings = 0;
        for (var i = 1; i < 720; i++) if (output[(i - 1) * 2] <= 0 && output[i * 2] > 0) crossings++;
        Assert.InRange(crossings, 14, 16);
        var presentation = new AudioPresentation();
        presentation.Submit(0, compressed);
        Assert.Equal((396L, (long?)1_008_250), presentation.Current(360));
        Assert.Equal((792L, (long?)1_016_500), presentation.Current(720));
    }

    [Fact]
    public void SourceGapRecoveryAndShortNativeWindowsKeepNominalPcm()
    {
        foreach (var condition in new[] { "gap", "recovery", "short" })
        {
            var buffer = new AudioBuffer();
            buffer.Start();
            if (condition == "recovery") buffer.PreserveStartupSource(true);
            buffer.Push(new byte[400 * 4], 1_000_000, 400);
            buffer.Push(new byte[400 * 4], condition == "gap" ? 2_000_000 : 1_008_333, 400);
            var requested = condition == "short" ? 120 : 720;
            var block = buffer.Pull(requested, 1000);
            Assert.Equal(requested, block.Frames);
            Assert.Equal(800 - requested, buffer.Frames);
            Assert.All(block.Spans, span => Assert.Null(span.SourceFrames));
        }
    }

    [Fact]
    public void SpliceAccountsOriginalSourceCountRatherThanAlreadyResampledFrameCount()
    {
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(new byte[792 * 4], 1_000_000, 800);
        var block = buffer.Pull(720, 1000);
        Assert.Equal(800, block.Spans[0].SourceFrames);
        var presentation = new AudioPresentation();
        presentation.Submit(0, block);
        Assert.Equal((800L, (long?)1_016_666), presentation.Current(720));
    }

    [Fact]
    public void SettledCatchUpCapsSlowdownWithoutChangingRetentionTarget()
    {
        var control = new AudioQ5CatchUp();
        for (var at = 0; at <= 120; at += 20)
            control.Observe(at, 8640, true, at, at * 48, at, at * 48 + 960, 0, 960, 12000);
        for (var at = 140; at <= 300; at += 20)
            control.Observe(at, 7200, true, at, at * 48, at, at * 48 + 960, 0, 960, 12000);
        Assert.Equal(0, control.ExtraRate);
        Assert.Equal(7200, control.SlowdownCap);
        var rateControl = new AudioRateControl();
        rateControl.Rebase(7200);
        AudioCompensation? adjustment = null;
        for (var i = 0; i < 50; i++)
            adjustment = rateControl.Observe(7200, 960, 960, 0, 0, 12000, targetCapFrames: control.SlowdownCap);
        Assert.NotNull(adjustment);
        Assert.True(adjustment.Samples <= 0);
        control.Observe(320, 7200, true, 320, 15360, 320, 16320, 0, 960, 24000);
        Assert.Null(control.SlowdownCap);
    }
}
