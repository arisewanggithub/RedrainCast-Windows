using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverClockTestDiagnosticsTests
{
    [Fact]
    public void IsolatedExecutableUsesPresentationLatchWithoutReplacingSampledTimeline()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "ReceiveClockSelfTest.cs.txt"));
        Assert.Contains("selectedProfile, observations.AudioLedPresentationObserved, observations.Dropped", source);
        Assert.DoesNotContain("selectedProfile, followed", source);
        Assert.Contains("(\"followingObserved\", followed)", source);
        Assert.Contains("(\"followingPresentationObserved\", observations.AudioLedPresentationObserved)", source);
        Assert.Contains("observations.ObserveClock(state)", source);
    }

    [Theory]
    [InlineData(VideoClockProtocol.EstimatedProfile)]
    [InlineData(VideoClockProtocol.WindowsEstimatedProfile)]
    public void AudioLedDiagnosticCannotInferPresentationFromSampledStatusOrDecision(string profile)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        diagnostics.ObserveClock(VideoClockStatus.FollowingAudio);
        var clock = new PlayedAudioClock(1_000_000, 10_000, new AudioClockEpoch());
        diagnostics.ObserveVideo(900_000, false, clock, 10_000);
        diagnostics.ObserveVideo(900_000, true, clock, 10_000);
        Assert.False(diagnostics.AudioLedPresentationObserved);
        Assert.False(ReceiverClockTestDiagnostics.Passed(null, 1, 1, profile,
            diagnostics.AudioLedPresentationObserved, diagnostics.Dropped));
        Assert.True(ReceiverClockTestDiagnostics.Passed(null, 1, 1, profile, true, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PresentationLatchIsBoundedAndCannotHideAnEventDrop(bool overflow)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        var admission = new AudioVideoAdmission();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        var epoch = admission.BeginAudioEpoch();
        Assert.True(admission.Publish(new(1_000_000, 10_000, epoch)));
        Assert.True(admission.TryAdmit(owner, 900_000, false, () => 10_000, out var actual));
        var admitted = Assert.IsType<AudioClockEpoch>(actual);
        if (overflow)
            for (var index = 0; index < ReceiverClockTestDiagnostics.Capacity; index++)
                diagnostics.LaneAdmitted(1, index + 1);
        for (var index = 0; index < 1000; index++)
            diagnostics.ObserveAudioLedPresentation(admission, owner, admitted);
        Assert.True(diagnostics.AudioLedPresentationObserved);
        Assert.Equal(overflow ? 1 : 0, diagnostics.Dropped);
        Assert.Equal(!overflow, ReceiverClockTestDiagnostics.Passed(null, 1, 1,
            VideoClockProtocol.WindowsEstimatedProfile, diagnostics.AudioLedPresentationObserved, diagnostics.Dropped));
        if (!overflow)
        {
            Assert.True(diagnostics.TryRead(out var item));
            Assert.Equal(ReceiverClockTestEventKind.AudioLedPresentation, item!.Kind);
            Assert.Null(item.ClockState);
            Assert.False(diagnostics.TryRead(out _));
        }
    }

    [Fact]
    public void PresentationObservationOrdersAgainstRetirementWithoutErasingHistoricalSuccess()
    {
        var admission = new AudioVideoAdmission();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        var epoch = admission.BeginAudioEpoch();
        Assert.True(admission.Publish(new(1_000_000, 10_000, epoch)));
        Assert.True(admission.TryAdmit(owner, 900_000, false, () => 10_000, out var actual));
        var admitted = Assert.IsType<AudioClockEpoch>(actual);
        var timely = new ReceiverClockTestDiagnostics();
        timely.ObserveAudioLedPresentation(admission, owner, admitted);
        epoch.Retire();
        var stale = new ReceiverClockTestDiagnostics();
        stale.ObserveAudioLedPresentation(admission, owner, admitted);
        Assert.True(timely.AudioLedPresentationObserved);
        Assert.False(stale.AudioLedPresentationObserved);
        Assert.False(stale.TryRead(out _));
    }

    [Fact]
    public void IndependentDiagnosticKeepsExistingProofAndRunIntegrityRequirements()
    {
        Assert.True(ReceiverClockTestDiagnostics.Passed(null, 1, 1, "independent", false, 0));
        Assert.False(ReceiverClockTestDiagnostics.Passed(null, 1, 0, "independent", false, 0));
        Assert.False(ReceiverClockTestDiagnostics.Passed(null, 2, 1, "independent", false, 0));
        Assert.False(ReceiverClockTestDiagnostics.Passed("IOException", 1, 1, "independent", false, 0));
        Assert.False(ReceiverClockTestDiagnostics.Passed(null, 1, 1, "independent", false, 1));
    }

    [Theory]
    [InlineData(0UL, 10000000UL, 0, NativeClockTestIssue.MissingTimestamp)]
    [InlineData(10000001UL, 10000000UL, 0, NativeClockTestIssue.FutureTimestamp)]
    [InlineData(9000000UL, 10000000UL, 100, NativeClockTestIssue.None)]
    [InlineData(8999999UL, 10000000UL, 0, NativeClockTestIssue.StaleTimestamp)]
    [InlineData(10000000UL, 10000000UL, 101, NativeClockTestIssue.PositionStalled)]
    public void NativeQualificationEvidencePreservesExistingBoundaries(ulong timestamp, ulong now, long gap, NativeClockTestIssue issue) =>
        Assert.Equal(issue, ReceiverClockTestDiagnostics.NativeIssues(timestamp, now, gap));

    [Fact]
    public void FreshFrameAheadIsNotAStaleOrMissingClockAndEvidenceIsRateLimited()
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        var clock = new PlayedAudioClock(1_000_000, 10_000, new AudioClockEpoch());
        for (var index = 0; index < 1000; index++)
            diagnostics.ObserveVideo(1_000_001, false, clock, 10_000);
        Assert.False(diagnostics.TryRead(out _));
        diagnostics.SampleEvidence();
        diagnostics.SampleEvidence();
        Assert.True(diagnostics.TryRead(out var item));
        var evidence = Assert.IsType<ClockTestEvidence>(item!.Evidence);
        Assert.Equal(VideoClockTestReason.FrameAhead, evidence.Video!.Reason);
        Assert.Equal(0, evidence.Video.PublishedAgeUs);
        Assert.Equal(1, evidence.Video.VideoLeadUs);
        Assert.Equal(1000, Assert.Single(evidence.VideoCounts, row => row.Reason == "FrameAhead").Count);
        Assert.False(diagnostics.TryRead(out _));
        diagnostics.ObserveVideo(0, false, clock, 110_001);
        diagnostics.ObserveClock(VideoClockStatus.WaitingForAudio);
        Assert.True(diagnostics.TryRead(out item));
        Assert.Equal(VideoClockTestReason.StaleObservation, item!.Evidence!.Video!.Reason);
        Assert.Equal(100_001, item.Evidence.Video.PublishedAgeUs);
    }

    [Fact]
    public void DiagnosticMappingSeparatesContentFromSilenceAndPreservesProductionResult()
    {
        var normal = new AudioPresentation(nativeTiming: true);
        var diagnostic = new AudioPresentation(nativeTiming: true);
        var buffer = new AudioBuffer();
        buffer.Push(new byte[480 * 4], 1_000_000, 480);
        var block = buffer.Pull(960);
        normal.Submit(0, block);
        diagnostic.Submit(0, block);
        foreach (var (position, expected) in new[]
        {
            (0L, NativeAudioMappingRegion.AtSourceStart),
            (240L, NativeAudioMappingRegion.InsideSource),
            (480L, NativeAudioMappingRegion.AfterLastSource),
            (960L, NativeAudioMappingRegion.AfterLastSource),
            (961L, NativeAudioMappingRegion.BeyondSubmitted),
            (240L, NativeAudioMappingRegion.PositionRegressed)
        })
        {
            Assert.Equal(normal.NativeCurrent(position), diagnostic.NativeCurrent(position, out var region));
            Assert.Equal(expected, region);
        }
    }

    [Fact]
    public void DiagnosticMappingDistinguishesBeforeFirstSourceAndBetweenSourceSpans()
    {
        var presentation = new AudioPresentation(nativeTiming: true);
        presentation.NativeCurrent(0, out var region);
        Assert.Equal(NativeAudioMappingRegion.NoSourceSpans, region);
        var silence = new AudioBlock(new byte[480 * 4], []);
        var source = new AudioBlock(new byte[480 * 4], [new(0, 480, 1_000_000, 1_010_000)]);
        presentation.Submit(0, silence);
        presentation.Submit(480, source);
        presentation.Submit(960, silence);
        presentation.Submit(1440, new(new byte[480 * 4], [new(0, 480, 1_010_000, 1_020_000)]));
        var before = presentation.NativeCurrent(240, out region);
        Assert.Equal(NativeAudioMappingRegion.BeforeFirstSource, region);
        Assert.Null(before.PtsUs);
        var gap = presentation.NativeCurrent(1200, out region);
        Assert.Equal(NativeAudioMappingRegion.BetweenSourceSpans, region);
        Assert.Equal(480, gap.ContentFrames);
    }

    [Fact]
    public void RacedNativeSnapshotCannotAttributeAnotherPollsQualification()
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        var used = new NativeAudioClock(480, 10_000);
        var otherPoll = new NativeClockTestObservation(new(960, 10_001), NativeClockTestIssue.None, 0, 0);
        diagnostics.ObserveAudio(AudioClockTestReason.NoNewSourceFrames, NativeAudioMappingRegion.AfterLastSource,
            new(used, otherPoll), null, 10_001, 480, 0, true);
        diagnostics.SampleEvidence(force: true);
        Assert.True(diagnostics.TryRead(out var item));
        Assert.False(item!.Evidence!.Audio!.NativeSampleMatches);
        Assert.Null(item.Evidence.Audio.NativeIssues);
        Assert.Null(item.Evidence.Audio.NativeAgeUs);
        Assert.All(item.Evidence.NativeCounts, counter => Assert.Equal(0, counter.Count));
    }

    [Fact]
    public void NullClockWithoutPairedPollEvidenceCannotClaimQualificationMatch()
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        diagnostics.ObserveAudio(AudioClockTestReason.NoNativeObservation, NativeAudioMappingRegion.NotObserved,
            new(null), null, 10_001, null, 0, true);
        diagnostics.SampleEvidence(force: true);
        Assert.True(diagnostics.TryRead(out var item));
        Assert.Null(item!.Evidence!.Audio!.NativeSampleMatches);
        Assert.Null(item.Evidence.Audio.NativeIssues);
        Assert.All(item.Evidence.NativeCounts, counter => Assert.Equal(0, counter.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NegotiatedProjectionSeparatesSelectedProfileFromCapabilityRevisions(bool estimated)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        diagnostics.Negotiated(new("h264", "raw", 60, "auto",
            IndependentVideoClock: !estimated, EstimatedAudioLed: estimated), true, estimated, true);
        Assert.True(diagnostics.TryRead(out var item));
        Assert.NotNull(item);
        Assert.Equal(estimated ? VideoClockProtocol.EstimatedProfile : "independent", item.Profile);
        Assert.Equal(1, item.SelectedVersion);
        Assert.Equal(1, item.VideoClockVersion);
        Assert.Equal(estimated ? 2 : (int?)null, item.EstimatedVersion);
        Assert.Equal(2, item.RecoveryVersion);
        Assert.Null(item.Generation);
        Assert.Null(item.Incarnation);
    }

    [Fact]
    public void SamplingRecordsStateChangesAndMakesOverflowExplicitWithoutBlocking()
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        diagnostics.ObserveClock(VideoClockStatus.WaitingForAudio);
        diagnostics.ObserveClock(VideoClockStatus.WaitingForAudio);
        diagnostics.ObserveClock(VideoClockStatus.FollowingAudio);
        diagnostics.ObserveClock(VideoClockStatus.AudioLost);
        foreach (var expected in new[] { VideoClockStatus.WaitingForAudio, VideoClockStatus.FollowingAudio, VideoClockStatus.AudioLost })
        {
            Assert.True(diagnostics.TryRead(out var item));
            Assert.Equal(expected, Assert.IsType<ReceiverClockTestEvent>(item).ClockState);
        }
        for (var index = 0; index <= ReceiverClockTestDiagnostics.Capacity; index++)
            diagnostics.LaneAdmitted(2, index + 1);
        Assert.Equal(1, diagnostics.Dropped);
    }

    [Fact]
    public void InjectedAuthorityLossResumeKeepsVideoOffersActiveWithoutTransportRecoveryOrMute()
    {
        var epoch = new AudioClockEpoch();
        var clock = new PlayedAudioClock(1_000_000, 10_000, epoch);
        var offered = 0;
        var admitted = 0;
        void Offer(long pts, PlayedAudioClock? snapshot, long now)
        {
            offered++;
            if (AudioLedVideoTiming.Due(pts, false, snapshot, now)) admitted++;
        }
        Offer(900_000, clock, 10_000);
        Assert.Equal(1, admitted);
        epoch.Retire(); // Inject authority loss only: no socket, audio mute, or track restart.
        foreach (var pts in new[] { 910_000L, 920_000L, 930_000L })
            Offer(pts, clock, 10_001);
        Assert.Equal(4, offered);
        Assert.Equal(1, admitted);
        Assert.True(AudioLedVideoTiming.Due(9_000_000, true, null, 10_001));
        // A protected due result is not COMPLETE evidence; that has separate writer tests.
        var replacement = new PlayedAudioClock(1_100_000, 10_002, new AudioClockEpoch());
        Offer(940_000, replacement, 10_002);
        Offer(950_000, clock, 10_002);
        Assert.Equal(6, offered);
        Assert.Equal(2, admitted);
        Assert.False(epoch.Active);
        Assert.True(replacement.Epoch.Active);
        Offer(960_000, replacement, 110_003);
        Assert.Equal(2, admitted); // Freshness still applies after resumption.
    }
}
