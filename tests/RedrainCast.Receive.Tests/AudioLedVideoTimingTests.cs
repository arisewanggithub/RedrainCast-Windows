using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class AudioLedVideoTimingTests
{
    private static (AudioVideoAdmission Admission, object Owner, PlayedAudioClock Clock) FinalBoundary()
    {
        var admission = new AudioVideoAdmission();
        var owner = new object();
        admission.BeginVideoOwner(owner);
        var epoch = admission.BeginAudioEpoch();
        var clock = new PlayedAudioClock(1_000_000, 10_000, epoch);
        Assert.True(admission.Publish(clock));
        return (admission, owner, clock);
    }

    [Fact]
    public void RetirementAfterQueueDueCheckWinsAtFinalPresentationAdmission()
    {
        var (admission, owner, clock) = FinalBoundary();
        Assert.True(AudioLedVideoTiming.Due(900_000, false, clock, 10_000));
        clock.Epoch.Retire();
        Assert.False(admission.TryAdmit(owner, 900_000, false, () => 10_000));
        Assert.False(admission.Publish(clock));
        Assert.Null(admission.Clock);
    }

    [Fact]
    public void RetirementDuringFinalDecisionPreventsThePresentationTransaction()
    {
        var (admission, owner, clock) = FinalBoundary();
        Assert.False(admission.TryAdmit(owner, 900_000, false, () =>
        {
            clock.Epoch.Retire();
            return 10_000;
        }));
    }

    [Fact]
    public void ConfirmedGapRevokesFinalAdmissionWithoutRetiringEpochAndAllowsNativeResume()
    {
        var (admission, owner, clock) = FinalBoundary();
        Assert.False(admission.TryAdmit(owner, 900_000, false, () =>
        {
            Assert.True(admission.RevokeClock(clock.Epoch));
            return 10_000;
        }));
        Assert.True(clock.Epoch.Active);
        Assert.Null(admission.Clock);
        Assert.True(admission.TryAdmit(owner, 9_000_000, true, () => 10_000));
        Assert.True(admission.Publish(clock with { ObservedAtUs = 10_001 }));
        Assert.True(admission.TryAdmit(owner, 900_001, false, () => 10_001));
        Assert.True(admission.RevokeClock(clock.Epoch));
        Assert.False(admission.TryAdmit(owner, 900_002, false, () => 10_001));
        Assert.True(clock.Epoch.Active);
    }

    [Fact]
    public void StaleGapObservationCannotRevokeOrRepublishUnderANewerEpoch()
    {
        var (admission, owner, old) = FinalBoundary();
        var next = new PlayedAudioClock(1_100_000, 10_001, admission.BeginAudioEpoch());
        Assert.True(admission.Publish(next));
        Assert.False(admission.RevokeClock(old.Epoch));
        Assert.False(admission.Publish(old));
        Assert.Same(next, admission.Clock);
        Assert.True(admission.TryAdmit(owner, 1_000_000, false, () => 10_001));
    }

    [Fact]
    public void PresentationFirstFinishesOnlyItsAlreadyAdmittedPicture()
    {
        var (admission, owner, clock) = FinalBoundary();
        var submissions = 0;
        if (admission.TryAdmit(owner, 900_000, false, () => 10_000))
        {
            clock.Epoch.Retire();
            submissions++;
        }
        Assert.Equal(1, submissions);
        Assert.False(admission.TryAdmit(owner, 900_001, false, () => 10_000));
        var replacement = admission.BeginAudioEpoch();
        Assert.False(admission.Publish(clock));
        Assert.False(admission.TryAdmit(owner, 900_001, false, () => 10_000));
        Assert.True(admission.Publish(new(1_000_000, 10_001, replacement)));
        Assert.True(admission.TryAdmit(owner, 900_001, false, () => 10_001));
    }

    [Fact]
    public void FreshnessIsRecheckedAtFinalBoundaryAndOnEveryRetry()
    {
        var (admission, owner, clock) = FinalBoundary();
        Assert.True(AudioLedVideoTiming.Due(900_000, false, clock, 110_000));
        Assert.False(admission.TryAdmit(owner, 900_000, false, () => 110_001));
        var decisions = 0;
        Assert.False(admission.TryAdmit(owner, 900_000, false, () =>
        {
            decisions++;
            if (decisions == 1)
            {
                Assert.True(admission.Publish(clock with { PtsUs = 1_000_001 }));
                return 110_000;
            }
            return 110_001;
        }));
        Assert.Equal(2, decisions);
    }

    [Fact]
    public void UnchangedSnapshotExpiringAcrossTheOwnerCasCannotAuthorizeSubmission()
    {
        var (admission, owner, clock) = FinalBoundary();
        var samples = 0;
        Assert.False(admission.TryAdmit(owner, 900_000, false,
            () => ++samples == 1 ? 110_000 : 110_001));
        Assert.Equal(2, samples);
        Assert.Same(clock, admission.Clock);
        Assert.True(clock.Epoch.Active);
    }

    [Fact]
    public void RetirementAfterOwnerCasDoesNotRevokeAdmittedFirstAtTheFinalAgeSample()
    {
        var (admission, owner, clock) = FinalBoundary();
        var samples = 0;
        Assert.True(admission.TryAdmit(owner, 900_000, false, () =>
        {
            if (++samples == 2)
            {
                clock.Epoch.Retire();
                admission.FenceVideo();
            }
            return 10_000;
        }));
        Assert.Equal(2, samples);
        Assert.False(admission.TryAdmit(owner, 900_001, false, () => 10_000));
    }

    [Fact]
    public void ReplacedSnapshotCannotAuthorizeFromAnEarlierDueResult()
    {
        var (admission, owner, clock) = FinalBoundary();
        Assert.False(admission.TryAdmit(owner, 900_000, false, () =>
        {
            Assert.True(admission.Publish(clock with { PtsUs = 800_000 }));
            return 10_000;
        }));
    }

    [Fact]
    public void ProtectedBypassStillRequiresTheCurrentVideoAndLiveSessionOwner()
    {
        var (admission, owner, clock) = FinalBoundary();
        clock.Epoch.Retire();
        Assert.False(admission.TryAdmit(owner, 9_000_000, false, () => 10_000));
        Assert.True(admission.TryAdmit(owner, 9_000_000, true, () => 10_000));
        admission.FenceVideo();
        Assert.False(admission.TryAdmit(owner, 9_000_000, true, () => 10_000));
        var replacement = new object();
        admission.BeginVideoOwner(replacement);
        Assert.False(admission.TryAdmit(owner, 9_000_000, true, () => 10_000));
        Assert.True(admission.TryAdmit(replacement, 9_000_000, true, () => 10_000));
        admission.Stop();
        admission.BeginVideoOwner(owner);
        Assert.False(admission.TryAdmit(owner, 9_000_000, true, () => 10_000));
    }

    [Fact]
    public void RetiredConfigurationCannotInstallNewAuthorityAfterItsPublicationFence()
    {
        var (admission, owner, _) = FinalBoundary();
        var configuringAudio = admission.AudioRevision;
        var configuringVideo = admission.FenceVideo();
        admission.FenceAudio();
        admission.FenceVideo();
        var staleAudio = admission.BeginAudioEpoch(configuringAudio);
        Assert.False(staleAudio.Active);
        Assert.False(admission.Publish(new(1_000_000, 10_000, staleAudio)));
        Assert.False(admission.BeginVideoOwner(owner, configuringVideo));
        Assert.False(admission.TryAdmit(owner, 900_000, true, () => 10_000));
    }

    [Theory]
    [InlineData(998666, 64, 1000000)]
    [InlineData(956000, 1024, 977333)]
    [InlineData(993500, 312, 1000000)]
    public void SignedFloorPrimingDoesNotDiscardTheFirstRealSourceSample(long pts, int trimmed, long outputPts)
    {
        var format = new AudioFormat("aac", 2, [], 0, 0, 1024, true, 1_000_000, 2112);
        var result = format.TrimEstimatedPriming(pts, 1024);
        Assert.Equal(trimmed, result.Frames);
        Assert.Equal(outputPts, result.PtsUs);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("opus")]
    [InlineData("aac")]
    public void AndroidEstimatedSelectionRequiresExactMutualCapability(string codec)
    {
        var root = JsonSerializer.SerializeToNode(RequestTests.Settings(audioCodec: codec))!.AsObject();
        root["videoClock"] = VideoClockProtocol.EstimatedSelection;
        var json = JsonSerializer.SerializeToElement(root);
        var request = CastRequest.Parse(json, ReceiverOptionCapabilities.Implemented,
            independentVideoClock: true, estimatedAudioLed: true);
        Assert.True(request.EstimatedAudioLed);
        Assert.False(request.IndependentVideoClock);
        var error = Assert.Throws<ProtocolException>(() => CastRequest.Parse(json,
            ReceiverOptionCapabilities.Implemented, independentVideoClock: true));
        Assert.Equal("UNSUPPORTED_CONFIG", error.Code);
        root["videoClock"]!["sourceTiming"] = "windows-qpc";
        Assert.Throws<ProtocolException>(() => CastRequest.Parse(JsonSerializer.SerializeToElement(root),
            ReceiverOptionCapabilities.Implemented, independentVideoClock: true, estimatedAudioLed: true));
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("2", true)]
    [InlineData("3", false)]
    public void CapabilityRevisionIsNotAutomaticallyDowngraded(string version, bool supported)
    {
        using var document = JsonDocument.Parse($$"""{"estimatedAudioLedPresentationVersion":{{version}}}""");
        Assert.Equal(supported, VideoClockProtocol.EstimatedCapability(document.RootElement));
    }

    [Theory]
    [InlineData("2.0")]
    [InlineData("2e0")]
    [InlineData("\"2\"")]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("2147483648")]
    public void CapabilityRejectsMalformedRevision(string version)
    {
        using var document = JsonDocument.Parse($$"""{"estimatedAudioLedPresentationVersion":{{version}}}""");
        Assert.Throws<FormatException>(() => VideoClockProtocol.EstimatedCapability(document.RootElement));
    }

    [Fact]
    public void AudioClockNeverFallsBackForSkewOrStalenessAndProtectedProofRemainsIndependent()
    {
        var epoch = new AudioClockEpoch();
        var clock = new PlayedAudioClock(1_000_000, 10_000, epoch);
        Assert.True(AudioLedVideoTiming.Due(900_000, false, clock, 10_000));
        Assert.False(AudioLedVideoTiming.Due(1_000_001, false, clock, 10_000));
        Assert.True(AudioLedVideoTiming.Due(1_000_000, false, clock, 110_000));
        Assert.False(AudioLedVideoTiming.Due(0, false, clock, 110_001));
        Assert.False(AudioLedVideoTiming.Due(0, false, clock, 9_999));
        Assert.False(AudioLedVideoTiming.Due(0, false, null, 10_000));
        Assert.True(AudioLedVideoTiming.Due(9_000_000, true, null, 10_000));
        epoch.Retire();
        Assert.False(AudioLedVideoTiming.Due(0, false, clock, 10_000));
        Assert.True(AudioLedVideoTiming.Due(9_000_000, true, clock, 10_000));
    }

    [Theory]
    [InlineData("aac", false)]
    [InlineData("aac", true)]
    [InlineData("opus", false)]
    public void CodedMappingCanBeWithdrawnAndAacPrimingIsNeverInvented(string codec, bool priming)
    {
        var root = JsonSerializer.SerializeToNode(QueueAndTrackTests.Configuration(2, codec: codec).Object())!.AsObject();
        var unmapped = AudioFormat.Parse(JsonSerializer.SerializeToElement(root), codec, true);
        Assert.Null(unmapped.EstimatedSourcePcmOriginUs);
        root["estimatedSourcePcmOriginUs"] = "1000000";
        if (priming) root["sourcePrimingFrames"] = 2112;
        var format = AudioFormat.Parse(JsonSerializer.SerializeToElement(root), codec, true);
        Assert.Equal(1_000_000, format.EstimatedSourcePcmOriginUs);
        Assert.Equal(priming ? 2112 : (int?)null, format.SourcePrimingFrames);
        Assert.Throws<ProtocolException>(() => AudioFormat.Parse(JsonSerializer.SerializeToElement(root), codec));
        root["sourceClockQualified"] = true;
        Assert.Throws<ProtocolException>(() => AudioFormat.Parse(JsonSerializer.SerializeToElement(root), codec, true));
    }

    [Fact]
    public void RawUsesPacketPtsWithoutAnInventedPcmOrigin()
    {
        var root = JsonSerializer.SerializeToNode(QueueAndTrackTests.Configuration(2).Object())!.AsObject();
        Assert.True(AudioFormat.Parse(JsonSerializer.SerializeToElement(root), "raw", true).EstimatedAudioLed);
        root["estimatedSourcePcmOriginUs"] = "1000000";
        Assert.Throws<ProtocolException>(() => AudioFormat.Parse(JsonSerializer.SerializeToElement(root), "raw", true));
    }
}
