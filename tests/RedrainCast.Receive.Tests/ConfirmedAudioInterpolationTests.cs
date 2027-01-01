using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;
using Xunit.Abstractions;

namespace RedrainCast.Receive.Tests;

public sealed class ConfirmedAudioInterpolationTests(ITestOutputHelper output)
{
    private readonly AudioClockEpoch epoch = new();
    private readonly ConfirmedAudioRegion region = new();

    private ConfirmedAudioPoint Point(long at, long pts) => new(new(pts, at, epoch), region);

    [Theory]
    [InlineData(80_000, 82_400, true)]
    [InlineData(80_000, 88_000, true)]
    [InlineData(80_001, 82_400, false)]
    public void WindowsV2AllowsCatchUpSourceAdvanceButRequiresBoundedNativeDeviceBrackets(
        long nativeGap, long sourceGap, bool valid)
    {
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[4320 * 4],
            [new(0, 4320, 1_000_000 - sourceGap / 8, 1_000_000 + sourceGap)]));
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        var left = new NativeAudioClock(480, 10_000);
        var first = mapping.NativeCurrent(left.Frames, out var firstRegion, out var firstPts, out var continuity);
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current, left,
            firstRegion, firstPts, continuity, first.ContentFrames, left.ObservedAtUs, deviceFrameTiming: true));
        var before = admission.VideoClock!.Continuity;
        var right = new NativeAudioClock(4320, left.ObservedAtUs + nativeGap);
        var bracket = mapping.CaptureDeviceBracket(left, right);
        var second = mapping.NativeCurrent(right.Frames, out var secondRegion, out var secondPts, out continuity);
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current, right,
            secondRegion, secondPts, continuity, second.ContentFrames - first.ContentFrames,
            right.ObservedAtUs, deviceFrameTiming: true, bracket: bracket));
        Assert.Equal(valid, ReferenceEquals(before, admission.VideoClock!.Continuity));
        Assert.Equal(valid, admission.VideoClock.Position(right.ObservedAtUs) is not null);
        Assert.Equal(valid, admission.TryAdmit(owner, 1_000_000, false, () => right.ObservedAtUs));
        Assert.NotNull(admission.VideoClock.Native);
        Assert.Null(admission.VideoClock.Position(right.ObservedAtUs + 100_001));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatchUpSchedulingAndConsumedUnitsCannotAdvanceDestructiveRecoveryProof(bool estimated)
    {
        var source = new AudioBlock(new byte[792 * 4],
            [new(0, 792, 1_000_000, 1_016_500, SourceUnits: 792_000_000)]);
        var stretched = new AudioBacklogStretcher(mapWaveformSupport: estimated).Process(source, 1000);
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(stretched);
        var mapping = new AudioPresentation();
        for (var start = 0; start < 720; start += 37)
            mapping.Submit(start, buffer.Pull(Math.Min(37, 720 - start)));
        var clock = new PlaybackClock();
        var prefix = mapping.Current(120, out var prefixProof);
        clock.ObserveAudio(prefix.PtsUs!.Value, prefixProof);
        var before = clock.AudioRecoveryPositionUs;
        var mixed = mapping.Current(360, out var mixedProof);
        Assert.False(mixedProof);
        clock.ObserveAudio(mixed.PtsUs!.Value, mixedProof);
        Assert.Equal(before, clock.AudioRecoveryPositionUs);
        mapping.Submit(720, new(new byte[240 * 4], [new(0, 240, 1_016_500, 1_021_500)]));
        var nominal = mapping.Current(800, out var nominalProof);
        Assert.True(nominalProof);
        clock.ObserveAudio(nominal.PtsUs!.Value, nominalProof);
        Assert.Equal(nominal.PtsUs, clock.AudioRecoveryPositionUs);
    }

    [Fact]
    public void DenseDevicePublicationsRetainAlreadyUsableSupportBracketsWithinBoundedHistory()
    {
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[9600 * 4], [new(0, 9600, 0, 200_000)]));
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        long content = 0;
        for (var stamp = 100; stamp <= 50_000; stamp += 100)
        {
            var before = admission.VideoClock?.Position(stamp);
            var native = new NativeAudioClock(stamp * 48 / 1000, stamp);
            var bracket = admission.VideoClock?.Native is { } previous
                ? mapping.CaptureDeviceBracket(previous, native) : null;
            var played = mapping.NativeCurrent(native.Frames, out var mappedRegion, out var pts, out var continuity);
            Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current, native, mappedRegion, pts,
                continuity, played.ContentFrames - content, stamp, deviceFrameTiming: true, bracket: bracket));
            content = played.ContentFrames;
            if (before is not null) Assert.Equal(before, admission.VideoClock!.Position(stamp));
            if (stamp >= 36_100)
                Assert.InRange(Assert.IsType<long>(admission.VideoClock!.Position(stamp)),
                    stamp - 36_000 - 42, stamp - 36_000);
        }
    }

    [Fact]
    public void EstimatedDeviceInterpolationResolvesOldestSupportNotConsumedIntervalSlope()
    {
        var source = new AudioBlock(new byte[792 * 4],
            [new(0, 792, 1_000_000, 1_016_500, SourceUnits: 792_000_000)]);
        var stretched = new AudioBacklogStretcher(mapWaveformSupport: true).Process(source, 1000);
        var buffer = new AudioBuffer();
        buffer.Start();
        buffer.Push(stretched);
        var mapping = new AudioPresentation(nativeTiming: true);
        for (var start = 0; start < 720; start += 37)
            mapping.Submit(start, buffer.Pull(Math.Min(37, 720 - start)));
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        var left = new NativeAudioClock(120, 2_500);
        var first = mapping.NativeCurrent(left.Frames, out var firstRegion, out var firstPts, out var firstContinuity);
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current, left, firstRegion, firstPts,
            firstContinuity, first.ContentFrames, left.ObservedAtUs, deviceFrameTiming: true));
        var right = new NativeAudioClock(480, 10_000);
        var bracket = Assert.IsType<AudioDeviceFrameBracket>(mapping.CaptureDeviceBracket(left, right));
        var second = mapping.NativeCurrent(right.Frames, out var secondRegion, out var secondPts, out var secondContinuity);
        Assert.Same(firstContinuity, secondContinuity);
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current, right, secondRegion, secondPts,
            secondContinuity, second.ContentFrames - first.ContentFrames, right.ObservedAtUs,
            deviceFrameTiming: true, bracket: bracket));
        var snapshot = Assert.IsType<AudioLedVideoClock>(admission.VideoClock);
        Assert.Equal(1_004_166, snapshot.Position(40_167));
        Assert.NotEqual(1_004_500, snapshot.Position(40_167));
        Assert.Null(snapshot.Position(46_001));
        mapping.NativeCurrent(720);
        Assert.Equal(1_004_166, snapshot.Position(40_167));
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        Assert.True(admission.TryAdmit(owner, 1_004_166, false, () => 40_167));
        Assert.False(admission.TryAdmit(owner, 1_004_167, false, () => 40_167));
        current.Retire();
        Assert.Null(snapshot.Position(40_167));
        Assert.False(admission.TryAdmit(owner, 1_004_166, false, () => 40_167));
    }

    [Fact]
    public void DeviceBracketsRejectSilenceSourceRegionChangesAndUnqualifiedNativeCadence()
    {
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[960 * 4], [new(0, 480, 0, 10_000)]));
        mapping.Submit(960, new(new byte[960 * 4], [new(0, 960, 20_000, 40_000)]));
        Assert.Null(mapping.CaptureDeviceBracket(new(240, 5_000), new(1200, 25_000)));
        Assert.Null(mapping.CaptureDeviceBracket(new(240, 5_000), new(400, 5_001)));
        Assert.Null(mapping.CaptureDeviceBracket(new(240, 5_000), new(400, 85_001)));
        var changed = new AudioPresentation(nativeTiming: true);
        changed.Submit(0, new(new byte[960 * 4],
            [new(0, 480, 0, 10_000), new(480, 480, 10_000, 20_000, SourceRegion: 1)]));
        Assert.Null(changed.CaptureDeviceBracket(new(240, 5_000), new(720, 15_000)));
        Assert.Null(changed.CaptureDeviceBracket(new(240, 5_000), new(1000, 20_000)));
    }

    [Fact]
    public void UsesOnlyTheConfirmedBracketAndRoundsDownWithoutRefreshingAuthority()
    {
        var left = Point(10_000, 1_000);
        var right = Point(13_000, 4_001);
        var latest = Point(35_000, 26_004);

        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, latest, 9_999, 35_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, latest, 13_001, 35_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, latest, 11_000, 34_999));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, left, 11_000, 35_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, Point(35_000, 4_001), 11_000, 35_000));
        Assert.Equal(1_000L, ConfirmedAudioInterpolation.Position(left, right, latest, 10_000, 35_000));
        Assert.Equal(2_000L, ConfirmedAudioInterpolation.Position(left, right, latest, 11_000, 35_000));
        Assert.Equal(4_001L, ConfirmedAudioInterpolation.Position(left, right, latest, 13_000, 110_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, latest, 13_000, 110_001));
    }

    [Fact]
    public void CannotBridgeARegionFenceOrUseARevokedOrRetiredPublication()
    {
        var left = Point(10_000, 10_000);
        var right = Point(20_000, 20_000);
        var laterRegion = Point(30_000, 30_000) with { Region = new() };
        var laterEpoch = right with { Clock = right.Clock with { Epoch = new() } };

        Assert.Null(ConfirmedAudioInterpolation.Position(left, laterRegion, laterRegion, 15_000, 30_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, laterRegion, 15_000, 30_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, laterEpoch, 15_000, 30_000));
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, null, 15_000, 30_000));
        epoch.Retire();
        Assert.Null(ConfirmedAudioInterpolation.Position(left, right, right, 15_000, 30_000));
    }

    [Fact]
    public void RepeatsRegressionsAndOverlongIntervalsCannotExtendTheBracket()
    {
        var left = Point(10_000, 10_000);
        var repeated = Point(20_000, 10_000);
        var regressed = Point(20_000, 9_999);
        var changedAtSameInstant = Point(10_000, 10_001);
        var overlong = Point(110_001, 110_001);

        foreach (var next in new[] { repeated, regressed, changedAtSameInstant, overlong })
            Assert.Null(ConfirmedAudioInterpolation.Position(left, next, next, 10_000, next.Clock.ObservedAtUs));
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("jittered")]
    [InlineData("fast-irregular")]
    public void MappedNativeReplayTradesLatencyForFewerCatchupSkips(string schedule)
    {
        int[] cadenceMs = schedule switch
        {
            "regular" => [24],
            "jittered" => [9, 31, 17, 28, 19],
            "fast-irregular" => [3, 7, 4, 23, 2],
            _ => throw new ArgumentOutOfRangeException(nameof(schedule))
        };
        var raw = Replay(cadenceMs, interpolate: false);
        var delayed = Replay(cadenceMs, interpolate: true);

        output.WriteLine($"{schedule}: raw {raw}; interpolated {delayed}");
        Assert.Equal(0, raw.Overflow);
        Assert.Equal(0, delayed.Overflow);
        Assert.True(raw.Catchup > 0);
        Assert.Equal(0, delayed.Catchup);
        Assert.Equal(120, delayed.Presented + delayed.Catchup);
        Assert.Equal(120, raw.Presented + raw.Catchup);
        Assert.InRange(delayed.AverageAgeMs, 36, 41);
        Assert.Equal(193, delayed.CoveredTicks);
        Assert.Equal(8, delayed.NoBracketHolds);
        Assert.True(delayed.PeakUpstream < ReplayUpstreamLimit);
    }

    [Fact]
    public void SlowPublicationsExposeCoverageUnderrunsAndPressureInsteadOfFallingBack()
    {
        var raw = Replay([55], interpolate: false);
        var delayed = Replay([55], interpolate: true);

        output.WriteLine($"slow: raw {raw}; interpolated {delayed}");
        Assert.InRange(delayed.CoveredTicks, 1, raw.CoveredTicks - 1);
        Assert.True(delayed.NoBracketHolds > raw.NoBracketHolds);
        Assert.True(delayed.PeakUpstream >= raw.PeakUpstream);
        Assert.True(delayed.AverageAgeMs >= 36);
        Assert.Equal(120, delayed.Presented + delayed.Catchup + delayed.Overflow);
    }

    [Fact]
    public void DelayedInterpolationDoesNotEliminateOverloadWithBoundedSlots()
    {
        var raw = Replay([9, 31, 17, 28, 19], interpolate: false, decisionMs: 45);
        var delayed = Replay([9, 31, 17, 28, 19], interpolate: true, decisionMs: 45);

        output.WriteLine($"overload: raw {raw}; delayed {delayed}");
        foreach (var result in new[] { raw, delayed })
        {
            Assert.True(result.Overflow > 0);
            Assert.True(result.Catchup > 0);
            Assert.Equal(120, result.Presented + result.Catchup + result.Overflow);
        }
    }

    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(0, -1, true)]
    [InlineData(0, 21, false)]
    [InlineData(48, 0, false)]
    public void MappingCertifiesEvenSampledOverSeams(int paddingFrames, long seamUs, bool continuous)
    {
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[(480 + paddingFrames) * 4], [new(0, 480, 0, 10_000)]));
        mapping.Submit(480 + paddingFrames, new(new byte[480 * 4], [new(0, 480, 10_000 + seamUs, 20_000 + seamUs)]));
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        long content = 0;

        Assert.Equal(AudioClockTestReason.Published, Publish(mapping, admission, current, 240, 5_000, 5_000, ref content));
        var first = Assert.IsType<AudioLedVideoClock>(admission.VideoClock);
        Assert.Equal(AudioClockTestReason.Published, Publish(mapping, admission, current,
            720 + paddingFrames, 16_000, 16_000, ref content));
        var second = Assert.IsType<AudioLedVideoClock>(admission.VideoClock);

        Assert.Equal(continuous, ReferenceEquals(first.Continuity, second.Continuity));
        Assert.Null(second.Position(36_000));
        Assert.Equal(continuous ? 5_000L : null, second.Position(41_000));
        Assert.Equal(continuous ? 15_000 + seamUs : null, second.Position(52_000));
    }

    [Fact]
    public void UnknownPollInvalidatesTheBracketWithoutRefreshingTheRawClock()
    {
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[4_800 * 4], [new(0, 4_800, 0, 100_000)]));
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        long content = 0;
        Publish(mapping, admission, current, 480, 10_000, 10_000, ref content);
        Publish(mapping, admission, current, 960, 20_000, 20_000, ref content);
        Assert.Equal(10_000, admission.VideoClock!.Position(46_000));
        var before = admission.VideoClock!.Continuity;
        Assert.Equal(AudioClockTestReason.NoNativeObservation, admission.ObserveNative(current,
            null, NativeAudioMappingRegion.NotObserved, null, null, 0, 47_000));
        Assert.Null(admission.VideoClock!.Position(47_000));
        Assert.Equal(20_000, admission.Clock!.ObservedAtUs);
        Publish(mapping, admission, current, 2_400, 50_000, 51_000, ref content);
        Assert.Null(admission.VideoClock!.Position(86_000));
        Publish(mapping, admission, current, 2_880, 60_000, 61_000, ref content);
        Assert.NotSame(before, admission.VideoClock!.Continuity);
        Assert.Null(admission.VideoClock!.Position(85_999));
        Assert.Equal(50_000, admission.VideoClock!.Position(86_000));
    }

    [Fact]
    public void JitterAndOrderedNewerArrivalsDoNotMoveOrAccelerateTheDelayedTarget()
    {
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        AudioClockTestReason Observe(long stamp, long now, long? pts = null) => admission.ObserveNative(current, new(now, stamp),
            NativeAudioMappingRegion.InsideSource, pts ?? stamp, region, 1, now);

        Assert.Equal(AudioClockTestReason.Published, Observe(10_000, 11_000));
        Assert.Equal(AudioClockTestReason.Published, Observe(24_000, 30_000));
        Assert.Null(admission.VideoClock!.Position(45_999));
        Assert.Equal(10_000, admission.VideoClock!.Position(46_000));
        Assert.Equal(15_000, admission.VideoClock!.Position(51_000));
        Assert.Equal(AudioClockTestReason.Published, Observe(51_000, 53_000));
        for (var now = 53_000; now <= 87_000; now += 1000)
            Assert.Equal(now - 36_000, admission.VideoClock!.Position(now));
        Assert.Null(admission.VideoClock!.Position(87_001));

        Assert.Equal(AudioClockTestReason.InvalidNativeProgress, Observe(48_000, 88_000, 52_000));
        Assert.Equal(51_000, admission.Clock!.ObservedAtUs);
        Assert.Null(admission.VideoClock!.Position(88_000));
        Assert.Equal(AudioClockTestReason.Published, Observe(89_000, 89_000));
        Assert.Null(admission.VideoClock!.Position(125_000));
        Assert.Equal(AudioClockTestReason.Published, Observe(98_000, 101_000));
        Assert.Equal(89_000, admission.VideoClock!.Position(125_000));
    }

    [Fact]
    public void ARepeatedPositionCannotFillABracketOrRefreshItsRawAnchor()
    {
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current,
            new(480, 10_000), NativeAudioMappingRegion.InsideSource, 10_000, region, 480, 10_000));
        Assert.Equal(AudioClockTestReason.NoNewSourceFrames, admission.ObserveNative(current,
            new(480, 14_000), NativeAudioMappingRegion.InsideSource, 10_000, region, 0, 14_000));
        Assert.Equal(10_000, admission.Clock!.ObservedAtUs);
        Assert.Null(admission.VideoClock!.Position(46_000));
    }

    [Fact]
    public void ACurrentRightAnchorDoesNotMakeAnOldLeftAnchorFresh()
    {
        var admission = new AudioVideoAdmission();
        var epoch = admission.BeginAudioEpoch();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(epoch,
            new(480, 10_000), NativeAudioMappingRegion.InsideSource, 10_000, region, 480, 10_000));
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(epoch,
            new(4_800, 100_000), NativeAudioMappingRegion.InsideSource, 100_000, region, 4_320, 100_000));
        Assert.Equal(74_000, admission.VideoClock!.Position(110_000));
        Assert.Null(admission.VideoClock!.Position(110_001));
        var samples = 0;
        Assert.False(admission.TryAdmit(owner, 74_000, false, () => 110_000 + samples++));
    }

    [Fact]
    public void AGapRevokesTheClockButKeepsTheNativeOrderingFence()
    {
        var admission = new AudioVideoAdmission();
        var epoch = admission.BeginAudioEpoch();
        var afterGap = new ConfirmedAudioRegion();
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(epoch,
            new(480, 100_000), NativeAudioMappingRegion.InsideSource, 100_000, region, 480, 100_000));
        Assert.Equal(AudioClockTestReason.NoMappedPts, admission.ObserveNative(epoch,
            new(960, 110_000), NativeAudioMappingRegion.BetweenSourceSpans, null, null, 0, 110_000));
        Assert.Equal(AudioClockTestReason.InvalidNativeProgress, admission.ObserveNative(epoch,
            new(1_440, 105_000), NativeAudioMappingRegion.InsideSource, 115_000, afterGap, 480, 115_000));
        Assert.Null(admission.VideoClock);
        Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(epoch,
            new(1_920, 120_000), NativeAudioMappingRegion.InsideSource, 120_000, afterGap, 480, 120_000));
        Assert.Null(admission.VideoClock!.Position(156_000));
    }

    [Fact]
    public void DensePublicationsDoNotEvictTheActiveBracket()
    {
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        for (var stamp = 100; stamp <= 45_000; stamp += 100)
        {
            var before = admission.VideoClock?.Position(stamp);
            Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(current, new(stamp, stamp),
                NativeAudioMappingRegion.InsideSource, stamp, region, 1, stamp));
            if (stamp >= 36_100)
            {
                Assert.Equal(stamp - 36_000, before);
                Assert.Equal(before, admission.VideoClock!.Position(stamp));
            }
        }
        Assert.Equal(14_050, admission.VideoClock!.Position(50_050));
    }

    [Fact]
    public void DelayedPublicationAtCapacityCannotRewriteAnAlreadyUsedNonlinearBracket()
    {
        var admission = new AudioVideoAdmission();
        var epoch = admission.BeginAudioEpoch();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        AudioClockTestReason PublishPoint(long stamp, long pts, long sampledNow) =>
            admission.ObserveNative(epoch, new(stamp, stamp), NativeAudioMappingRegion.InsideSource, pts, region, 1, sampledNow);
        for (var stamp = 100; stamp <= 6_300; stamp += 100)
            Assert.Equal(AudioClockTestReason.Published, PublishPoint(stamp, stamp, stamp));
        Assert.Equal(AudioClockTestReason.Published, PublishPoint(6_400, 6_500, 6_400));
        const long sampled = 36_100, decision = 42_400;
        var previous = Assert.IsType<AudioLedVideoClock>(admission.VideoClock);
        Assert.True(admission.TryAdmit(owner, 6_500, false, () => decision));

        // Model a producer sampled before the delayed target reached the last bracket, committing after it did.
        Assert.Equal(AudioClockTestReason.Published, PublishPoint(6_500, 6_540, sampled));
        Assert.NotSame(previous, admission.VideoClock);
        Assert.Equal(6_540, admission.Clock!.PtsUs);
        Assert.Equal(6_500, admission.VideoClock!.Position(decision));
        Assert.True(admission.TryAdmit(owner, 6_500, false, () => decision));
        Assert.False(admission.TryAdmit(owner, 6_501, false, () => decision + 1));
    }

    [Fact]
    public void BackToBackValidPublicationsNeverReholdAnAlreadyDuePicture()
    {
        var admission = new AudioVideoAdmission();
        var epoch = admission.BeginAudioEpoch();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        (int Stamp, int Arrival)[] publications =
        [
            (10, 12), (22, 24), (35, 36), (44, 45), (46, 52), (47, 52), (49, 52),
            (56, 56), (61, 65), (62, 65), (79, 82), (81, 84), (90, 93), (105, 106), (106, 106)
        ];
        var next = 0;
        for (var ms = 12; ms <= 130; ms++)
        {
            var now = ms * 1000L;
            var due = now - 36_000;
            while (next < publications.Length && publications[next].Arrival == ms)
            {
                var before = admission.VideoClock?.Position(now);
                var stamp = publications[next++].Stamp * 1000L;
                Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(epoch, new(stamp, stamp),
                    NativeAudioMappingRegion.InsideSource, stamp, region, 1, now));
                Assert.Equal(before, admission.VideoClock?.Position(now));
                if (before is { } alreadyDue)
                    Assert.True(admission.TryAdmit(owner, alreadyDue, false, () => now));
            }
            if (ms < 46) continue;
            Assert.Equal(due, admission.VideoClock!.Position(now));
            Assert.True(admission.TryAuthorizeCatchup(owner, due - 1, due, () => now));
            Assert.False(admission.TryAdmit(owner, due + 1, false, () => now));
        }
        Assert.Equal(publications.Length, next);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("revoked")]
    [InlineData("epoch")]
    [InlineData("gap")]
    [InlineData("unqualified")]
    public void NoBracketNeverAuthorizesCatchupOrAnOrdinaryPicture(string cause)
    {
        var admission = new AudioVideoAdmission();
        var epoch = admission.BeginAudioEpoch();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        AudioClockTestReason Observe(long stamp, ConfirmedAudioRegion mapping, long arrival) => admission.ObserveNative(epoch,
            new(stamp, stamp), NativeAudioMappingRegion.InsideSource, stamp, mapping, 1, arrival);
        Assert.Equal(AudioClockTestReason.Published, Observe(10_000, region, 10_000));
        Assert.Equal(AudioClockTestReason.Published, Observe(20_000, region, 20_000));
        long now = 50_000;
        Assert.True(admission.TryAdmit(owner, 12_000, false, () => now));
        switch (cause)
        {
            case "stale":
                now = 120_001;
                break;
            case "revoked":
                Assert.True(admission.RevokeClock(epoch));
                break;
            case "epoch":
                var retired = epoch;
                epoch = admission.BeginAudioEpoch();
                Assert.Equal(AudioClockTestReason.RetiredEpoch, admission.ObserveNative(retired,
                    new(30_000, 30_000), NativeAudioMappingRegion.InsideSource, 30_000, region, 1, now));
                Assert.Equal(AudioClockTestReason.Published, Observe(40_000, new(), now));
                break;
            case "gap":
                Assert.Equal(AudioClockTestReason.NoMappedPts, admission.ObserveNative(epoch,
                    new(30_000, 30_000), NativeAudioMappingRegion.BetweenSourceSpans, null, null, 0, now));
                Assert.Equal(AudioClockTestReason.Published, Observe(40_000, new(), now));
                break;
            case "unqualified":
                Assert.Equal(AudioClockTestReason.NoNativeObservation, admission.ObserveNative(epoch,
                    null, NativeAudioMappingRegion.NotObserved, null, null, 0, now));
                break;
        }
        Assert.False(AudioLedVideoClock.Due(12_000, false, admission.VideoClock, now));
        Assert.False(admission.TryAuthorizeCatchup(owner, 11_000, 12_000, () => now));
        Assert.False(admission.TryAdmit(owner, 12_000, false, () => now));
        Assert.True(admission.TryAdmit(owner, 12_000, true, () => now));
    }
    [Fact]
    public void OutOfBoundsPollCannotConsumeStillUnconfirmedSourceProgress()
    {
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[480 * 4], [new(0, 480, 0, 10_000)]));
        var admission = new AudioVideoAdmission();
        var current = admission.BeginAudioEpoch();
        long content = 0;

        Assert.Equal(AudioClockTestReason.Published, Publish(mapping, admission, current, 240, 5_000, 5_000, ref content));
        Assert.Equal(AudioClockTestReason.NoNewSourceFrames,
            Publish(mapping, admission, current, 481, 6_000, 6_000, ref content));
        Assert.Equal(240, content);
        Assert.Equal(AudioClockTestReason.Published, Publish(mapping, admission, current, 360, 7_500, 7_500, ref content));
        Assert.Equal(7_500, admission.Clock!.PtsUs);
        Assert.Null(admission.VideoClock!.Position(43_500));
    }

    private sealed record Frame(int Index, long PtsUs);
    private const int ReplayUpstreamLimit = 8;
    private sealed record ReplayResult(int Presented, int Catchup, int Overflow, double AverageAgeMs,
        double MaxAgeMs, double AverageAfterRawDueMs, double MaxAfterRawDueMs,
        int CoveredTicks, int OfferedWindowTicks, int NoBracketHolds, int AheadHolds, int PeakUpstream);

    private static ReplayResult Replay(int[] cadenceMs, bool interpolate, int decisionMs = 5)
    {
        const int frameCount = 120, fps = 120, offeredWindowMs = 1000;
        var frames = Enumerable.Range(0, frameCount).Select(i => new Frame(i, i * 1_000_000L / fps)).ToArray();
        var upstream = new Queue<Frame>();
        var mailbox = new VideoFrameMailbox<Frame>(() => { }, (_, _) => throw new InvalidOperationException("Unexpected retirement."));
        var mapping = new AudioPresentation(nativeTiming: true);
        var admission = new AudioVideoAdmission();
        var epoch = admission.BeginAudioEpoch();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        const int blockFrames = 12_000;
        for (var start = 0; start < 2 * AudioFormat.Rate; start += blockFrames)
            mapping.Submit(start, new(new byte[blockFrames * 4],
                [new(0, blockFrames, start * 1_000_000L / AudioFormat.Rate, (start + blockFrames) * 1_000_000L / AudioFormat.Rate)]));

        int[] arrivalJitterMs = [0, 2, 1, 3, 0];
        var rawDueAt = new long[frameCount];
        Frame? held = null;
        int nextNativeMs = 1, poll = 0, offered = 0, dueRecorded = 0, presented = 0, catchup = 0, overflow = 0;
        int coveredTicks = 0, offeredWindowTicks = 0, noBracketHolds = 0, aheadHolds = 0, peakUpstream = 0;
        long content = 0, totalAge = 0, maxAge = 0, totalAfterRawDue = 0, maxAfterRawDue = 0;
        for (var nowMs = 0; nowMs <= 1600; nowMs++)
        {
            var now = nowMs * 1000L;
            if (nowMs == nextNativeMs + (cadenceMs.Length == 1 ? 0 : arrivalJitterMs[poll % arrivalJitterMs.Length]))
            {
                var position = nextNativeMs * AudioFormat.Rate / 1000;
                if (interpolate)
                    Assert.Equal(AudioClockTestReason.Published,
                        Publish(mapping, admission, epoch, position, nextNativeMs * 1000L, now, ref content));
                else
                {
                    mapping.NativeCurrent(position, out _, out var pts);
                    Assert.True(admission.Publish(new(pts!.Value, nextNativeMs * 1000L, epoch)));
                }
                while (dueRecorded < frameCount && frames[dueRecorded].PtsUs <= admission.Clock!.PtsUs)
                    rawDueAt[dueRecorded++] = now;
                nextNativeMs += cadenceMs[poll++ % cadenceMs.Length];
            }
            if (offered < frameCount && frames[offered].PtsUs <= now)
            {
                if (upstream.Count == ReplayUpstreamLimit) overflow++;
                else
                {
                    upstream.Enqueue(frames[offered]);
                    peakUpstream = Math.Max(peakUpstream, upstream.Count);
                }
                offered++;
            }
            if (held is null && !mailbox.HasPending && upstream.TryDequeue(out var first))
                Assert.True(mailbox.Publish(first, mailbox.Revision));
            held ??= mailbox.Take();
            if (!mailbox.HasPending && upstream.TryDequeue(out var next))
                Assert.True(mailbox.Publish(next, mailbox.Revision));
            if (nowMs % decisionMs != 0) continue;

            var clock = admission.VideoClock;
            var effective = clock?.Position(now);
            if (nowMs <= offeredWindowMs)
            {
                offeredWindowTicks++;
                if (effective is not null) coveredTicks++;
            }
            if (held is null) continue;
            if (effective is not { } due)
            {
                noBracketHolds++;
                continue;
            }
            if (held.PtsUs > due)
            {
                aheadHolds++;
                continue;
            }
            if (mailbox.TakeIf(candidate => admission.TryAuthorizeCatchup(owner, held.PtsUs, candidate.PtsUs,
                () => now), out _) is { } successor)
            {
                held = successor;
                catchup++;
            }
            Assert.True(admission.TryAdmitPicture(owner, held.PtsUs, false, () => now, out var permit, out _));
            Assert.Same(clock, permit);
            Assert.True(held.PtsUs <= permit!.Raw.PtsUs);
            Assert.InRange(rawDueAt[held.Index], 1, now);
            var age = now - held.PtsUs;
            if (interpolate) Assert.True(age >= 36_000);
            totalAge += age;
            maxAge = Math.Max(maxAge, age);
            var afterRawDue = now - rawDueAt[held.Index];
            totalAfterRawDue += afterRawDue;
            maxAfterRawDue = Math.Max(maxAfterRawDue, afterRawDue);
            held = null;
            presented++;
        }
        return new(presented, catchup, overflow, totalAge / (1000.0 * presented),
            maxAge / 1000.0, totalAfterRawDue / (1000.0 * presented), maxAfterRawDue / 1000.0,
            coveredTicks, offeredWindowTicks, noBracketHolds, aheadHolds, peakUpstream);
    }

    private static AudioClockTestReason Publish(AudioPresentation mapping, AudioVideoAdmission admission, AudioClockEpoch epoch,
        long frames, long observedUs, long nowUs, ref long previousContent)
    {
        var played = mapping.NativeCurrent(frames, out var region, out var pts, out var continuity);
        var advance = played.ContentFrames - previousContent;
        previousContent = played.ContentFrames;
        return admission.ObserveNative(epoch, new(frames, observedUs), region, pts, continuity, advance, nowUs);
    }
}
