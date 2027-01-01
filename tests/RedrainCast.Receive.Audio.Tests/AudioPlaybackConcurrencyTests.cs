using System.Text;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace RedrainCast.Receive.Audio.Tests;

public sealed class AudioPlaybackConcurrencyTests
{
    [Theory]
    [InlineData(false, false, true, 300)]
    [InlineData(false, false, false, 0)]
    [InlineData(true, false, true, 0)]
    [InlineData(true, true, true, 0)]
    public async Task Q5WorkerEnablesIndependentButRejectsUnqualifiedEstimatedCadence(
        bool audioLed, bool windowsProfile, bool nativeAvailable, int expectedRate)
    {
        long now = 1000;
        AudioRegulator.BufferClock = () => Interlocked.Read(ref now);
        try
        {
            await using var playback = new AudioPlayback("raw", () => Interlocked.Read(ref now) * 1000,
                estimatedAudioLed: audioLed, windowsEstimatedAudioLed: windowsProfile)
            { Q5NowMs = () => Interlocked.Read(ref now) };
            await playback.ConfigureAsync(Configuration(), default);
            var output = WasapiOutput.Instances[^1];
            await playback.PresentAsync(Pcm(1_000_000), default);
            await Written(output);
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            var buffer = AudioRegulator.Instances[^1].Buffer;
            buffer.PreserveStartupSource(true);
            await playback.PresentAsync(Pcm(1_050_000, frames: 12000), default);
            buffer.PreserveStartupSource(false);
            for (var step = 1; step <= 7; step++)
            {
                Interlocked.Exchange(ref now, 1000 + step * 20);
                output.NativeClock = nativeAvailable ? new(Math.Max(0, output.Written - 480), now * 1000) : null;
                output.Consume(240);
                await Written(output);
                await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            }
            Assert.Equal(expectedRate, playback.Statistics!.RequestedQ5ExtraRate);
            Assert.Equal(0, buffer.Snapshot.Silence);
            playback.SuspendForRecovery();
            Assert.Null(playback.Statistics);
        }
        finally { AudioRegulator.BufferClock = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Q5WorkerEnablesEstimatedWithDeviceBracketAndClearsBeforeUnusableSourceConversion(bool windowsProfile)
    {
        long now = 1000;
        AudioRegulator.BufferClock = () => Interlocked.Read(ref now);
        try
        {
            await using var playback = new AudioPlayback("raw", () => Interlocked.Read(ref now) * 1000,
                estimatedAudioLed: true, windowsEstimatedAudioLed: windowsProfile)
            { Q5NowMs = () => Interlocked.Read(ref now) };
            await playback.ConfigureAsync(Configuration(), default);
            var output = WasapiOutput.Instances[^1];
            await playback.PresentAsync(Pcm(1_000_000), default);
            await Written(output);
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            var buffer = AudioRegulator.Instances[^1].Buffer;
            buffer.PreserveStartupSource(true);
            await playback.PresentAsync(Pcm(1_050_000, frames: 12000), default);
            await playback.PresentAsync(Pcm(1_300_000, frames: 12000), default);
            buffer.PreserveStartupSource(false);
            for (var step = 1; step <= 16; step++)
            {
                Interlocked.Exchange(ref now, 1000 + step * 10);
                output.NativeClock = new(output.Written, now * 1000);
                output.Consume();
                await Written(output);
                await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            }
            Assert.InRange(playback.Statistics!.RequestedQ5ExtraRate, 300, 1000);
            Assert.NotNull(playback.PresentationAdmission.VideoClock!.Position(now * 1000));
            AudioDecoder.Instances[^1].SourceTimingUsable = false;
            await playback.PresentAsync(Pcm(1_550_000, frames: 480), default);
            Assert.Equal(0, buffer.Regulation.ExtraRate);
            Assert.Equal(0, playback.Statistics!.RequestedQ5ExtraRate);
            Assert.Null(playback.PlayedSourceClock);
            playback.SuspendForRecovery();
            Assert.Null(playback.Statistics);
        }
        finally { AudioRegulator.BufferClock = null; }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task FinalPictureAdmissionOrdersAgainstRealPlaybackRetirementWithoutNativeQueries(
        bool retirementFirst, bool windowsProfile)
    {
        long now = 10_000;
        await using var playback = new AudioPlayback("raw", () => Volatile.Read(ref now), estimatedAudioLed: true,
            windowsEstimatedAudioLed: windowsProfile);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        output.NativeClock = new(480, 10_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var clock = Assert.IsType<PlayedAudioClock>(playback.PlayedSourceClock);
        var owner = new object();
        Assert.True(playback.PresentationAdmission.BeginVideoOwner(owner));
        Assert.False(playback.PresentationAdmission.TryAdmit(owner, 1_000_000, false, () => 46_000));
        Volatile.Write(ref now, 20_000);
        output.NativeClock = new(960, 20_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        output.ReadingPosition = () => throw new InvalidOperationException("Video queried the audio device.");
        if (retirementFirst) playback.FencePresentationClock();
        var admitted = playback.PresentationAdmission.TryAdmit(owner, 1_000_000, false, () => 46_000);
        Assert.Equal(!retirementFirst, admitted);
        playback.FencePresentationClock();
        Assert.False(playback.PresentationAdmission.TryAdmit(owner, 1_000_001, false, () => 10_000));
        Assert.False(playback.PresentationAdmission.Publish(clock));
        output.ReadingPosition = null;
    }

    [Fact]
    public async Task IndependentPlaybackDoesNotPublishAnAdmissionClockFromValidNativePositions()
    {
        await using var playback = new AudioPlayback("raw", () => 20_000);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        for (var sample = 1; sample <= 2; sample++)
        {
            output.NativeClock = new(sample * 480, sample * 10_000);
            output.Consume();
            await Written(output);
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        }
        Assert.Null(playback.PresentationAdmission.VideoClock);
        Assert.True(playback.CachedPosition.ContentFrames > 0);
    }

    [Fact]
    public async Task NativeJumpPastSourceIntoInsertedSilenceCannotPublishANewSourceClock()
    {
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        for (var index = 0; index < 5; index++)
        {
            output.Consume();
            await Written(output);
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        }
        output.NativeClock = new(2640, 10_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Null(playback.PlayedSourceClock);
        Assert.Null(playback.PresentationAdmission.Clock);
    }

    [Fact]
    public async Task RepeatedNativeEndDoesNotRevokeOrRefreshBeforeActualAdvanceIntoSilence()
    {
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        long boundary = 0;
        for (var index = 1; index <= 5; index++)
        {
            boundary = output.Written;
            output.NativeClock = new(boundary, index * 10_000);
            output.Consume();
            await Written(output);
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        }
        var previous = Assert.IsType<PlayedAudioClock>(playback.PlayedSourceClock);
        output.NativeClock = new(boundary, 60_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Same(previous, playback.PlayedSourceClock);
        Assert.Equal(50_000, previous.ObservedAtUs);
        Assert.False(AudioLedVideoTiming.Usable(previous, 150_001));
        output.NativeClock = new(boundary + 1, 70_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Null(playback.PlayedSourceClock);
        Assert.True(previous.Epoch.Active);
    }

    [Fact]
    public async Task TerminalAudioLossCannotBeClearedByReconfigurationOrHealthyNativeProgress()
    {
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        output.NativeClock = new(480, 10_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var clock = Assert.IsType<PlayedAudioClock>(playback.PlayedSourceClock);
        playback.MarkAudioLost();
        Assert.False(clock.Epoch.Active);
        Assert.Null(playback.PlayedSourceClock);
        Assert.True(playback.AudioLost);

        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        var replacement = WasapiOutput.Instances[^1];
        await playback.PresentAsync(new(PacketType.AudioPacket, 1, 2, 2, 2_000_000, 0,
            new byte[AudioBuffer.TargetFrames * 4]), default);
        await Written(replacement);
        await replacement.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        replacement.NativeClock = new(480, 20_000);
        replacement.Consume();
        await Written(replacement);
        await replacement.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.False(Worker(playback).IsFaulted);
        Assert.False(playback.SourceTimingUsable);
        Assert.Null(playback.PlayedSourceClock);
        Assert.Null(playback.PresentationAdmission.Clock);
        Assert.True(playback.AudioLost);
    }

    [Theory]
    [InlineData(NativeClockTestIssue.MissingTimestamp, NativeClockTestIssue.StaleTimestamp)]
    [InlineData(NativeClockTestIssue.StaleTimestamp, NativeClockTestIssue.MissingTimestamp)]
    [InlineData(NativeClockTestIssue.None, NativeClockTestIssue.StaleTimestamp)]
    public async Task InterleavedHealthPollKeepsNativeClockAndQualificationPaired(
        NativeClockTestIssue usedIssue, NativeClockTestIssue nextIssue)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true, clockTestDiagnostics: diagnostics);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var usedClock = usedIssue == NativeClockTestIssue.None ? new NativeAudioClock(480, 10_000) : null;
        long? usedAge = usedIssue == NativeClockTestIssue.MissingTimestamp ? null :
            usedIssue == NativeClockTestIssue.StaleTimestamp ? 100_001 : 0;
        output.NativeSnapshot = new(usedClock, new(usedClock, usedIssue, usedAge, 0));
        output.NativeSnapshotRead = () =>
        {
            output.NativeSnapshotRead = null;
            output.NativeSnapshot = new(null, new(null, nextIssue,
                nextIssue == NativeClockTestIssue.MissingTimestamp ? null : 100_001, 101));
        };
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        diagnostics.SampleEvidence(force: true);
        Assert.True(diagnostics.TryRead(out var observation));
        var evidence = Assert.IsType<ClockTestEvidence>(observation!.Evidence);
        var audio = Assert.IsType<AudioClockTestEvidence>(evidence.Audio);
        Assert.True(audio.NativeSampleMatches);
        Assert.Equal(usedIssue, audio.NativeIssues);
        Assert.Equal(usedAge, audio.NativeAgeUs);
        Assert.Equal(0, audio.NativeProgressGapMs);
        Assert.Equal(0, Assert.Single(evidence.NativeCounts, counter => counter.Reason == nextIssue.ToString()).Count);
        Assert.Null(output.NativeSnapshotRead);
    }

    [Fact]
    public async Task FreshNativeAdvanceIntoInsertedSilenceRevokesClockWithoutRetiringEpochAndCanResume()
    {
        long now = 0;
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var playback = new AudioPlayback("raw", () => Volatile.Read(ref now),
            estimatedAudioLed: true, clockTestDiagnostics: diagnostics);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        PlayedAudioClock? lastContent = null;
        for (var index = 1; index <= 6; index++)
        {
            var native = new NativeAudioClock(output.Written, index * 10_000);
            Volatile.Write(ref now, native.ObservedAtUs);
            output.NativeClock = native;
            output.ClockTestObservation = new(native, NativeClockTestIssue.None, 0, 0);
            output.Consume();
            await Written(output);
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            if (index == 5) lastContent = playback.PlayedSourceClock;
        }
        Assert.NotNull(lastContent);
        Assert.Null(playback.PlayedSourceClock);
        Assert.Null(playback.PresentationAdmission.Clock);
        Assert.True(lastContent.Epoch.Active);
        Assert.False(playback.AudioLost);
        var owner = new object();
        Assert.True(playback.PresentationAdmission.BeginVideoOwner(owner));
        Assert.False(playback.PresentationAdmission.TryAdmit(owner, lastContent.PtsUs, false, () => 60_000));
        diagnostics.SampleEvidence(force: true);
        Assert.True(diagnostics.TryRead(out var observation));
        var audio = Assert.IsType<AudioClockTestEvidence>(observation!.Evidence!.Audio);
        Assert.Equal(AudioClockTestReason.NoMappedPts, audio.Reason);
        Assert.Equal(NativeAudioMappingRegion.AfterLastSource, audio.Region);
        Assert.Equal(NativeClockTestIssue.None, audio.NativeIssues);
        Assert.Equal(0, audio.NativeAgeUs);
        Assert.Equal(480, audio.NativeAdvanceFrames);
        Assert.Equal(0, audio.ContentAdvanceFrames);
        Assert.True(audio.EpochActive);
        diagnostics.ObserveVideo(1_000_000, false, playback.PlayedSourceClock, 60_000);
        diagnostics.SampleEvidence(force: true);
        Assert.True(diagnostics.TryRead(out observation));
        Assert.Equal(VideoClockTestReason.NoPublication, observation!.Evidence!.Video!.Reason);
        await playback.PresentAsync(Pcm(2_000_000), default);
        Volatile.Write(ref now, 70_000);
        output.NativeClock = new(output.Written, 70_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Null(playback.PlayedSourceClock);
        Volatile.Write(ref now, 80_000);
        output.NativeClock = new(output.Written, 80_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var resumed = Assert.IsType<PlayedAudioClock>(playback.PlayedSourceClock);
        Assert.Same(lastContent.Epoch, resumed.Epoch);
        Assert.Equal(2_010_000, resumed.PtsUs);
        Assert.False(playback.PresentationAdmission.TryAdmit(owner, 2_000_000, false, () => 116_000));
        Volatile.Write(ref now, 90_000);
        output.NativeClock = new(output.Written, 90_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.True(playback.PresentationAdmission.TryAdmit(owner, 2_000_000, false, () => 116_000));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("regressed")]
    [InlineData("beyond-submitted")]
    public async Task UnknownOrUnqualifiedNativeMappingDoesNotEagerlyRevokeAClock(string observation)
    {
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        output.NativeClock = new(480, 10_000);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var previous = Assert.IsType<PlayedAudioClock>(playback.PlayedSourceClock);
        output.NativeClock = observation switch
        {
            "missing" => null,
            "regressed" => new(240, 10_001),
            _ => new(1_000_000, 10_001)
        };
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Same(previous, playback.PlayedSourceClock);
        Assert.Same(previous, playback.PresentationAdmission.Clock);
        Assert.True(previous.Epoch.Active);
        Assert.False(AudioLedVideoTiming.Usable(previous, 110_001));
    }

    [Fact]
    public async Task NativePositionOneFrameBeyondWorkerSubmissionCannotPublishBoundaryAuthority()
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true, clockTestDiagnostics: diagnostics);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(480L, output.Written);
        var native = new NativeAudioClock(481, 10_000);
        output.NativeSnapshot = new(native, new(native, NativeClockTestIssue.None, 0, 0));

        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        Assert.Null(playback.PlayedSourceClock);
        Assert.Null(playback.PresentationAdmission.Clock);
        diagnostics.SampleEvidence(force: true);
        Assert.True(diagnostics.TryRead(out var observation));
        var audio = Assert.IsType<AudioClockTestEvidence>(observation!.Evidence!.Audio);
        Assert.Equal(NativeAudioMappingRegion.BeyondSubmitted, audio.Region);
        Assert.True(audio.NativeSampleMatches);
        Assert.Equal(NativeClockTestIssue.None, audio.NativeIssues);
        Assert.True(audio.EpochActive);
        Assert.False(playback.AudioLost);
    }

    [Fact]
    public async Task ManualSyncPublishesOnlyNativePlayedSourceAndRetiresItsOwner()
    {
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Null(playback.PlayedSourceClock);
        output.NativeClock = new(480, 123_456);
        output.Consume();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var clock = Assert.IsType<PlayedAudioClock>(playback.PlayedSourceClock);
        Assert.Equal(1_010_000, clock.PtsUs);
        Assert.Equal(123_456, clock.ObservedAtUs);
        Assert.True(clock.Epoch.Active);
        playback.SuspendForRecovery();
        Assert.False(clock.Epoch.Active);
        Assert.Null(playback.PlayedSourceClock);
        await playback.RetireRecoveryAsync();
        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        Assert.Null(playback.PlayedSourceClock);
    }

    [Fact]
    public async Task ConsumptionProgressAndInsertedSilenceCannotRefreshManualClock()
    {
        await using var playback = new AudioPlayback("raw", estimatedAudioLed: true);
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000, 480), default);
        AudioRegulator.Instances[^1].Buffer.BeginDrain();
        output.Wake();
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        output.Consume();
        await Worker(playback).WaitAsync(Deadline);
        Assert.Null(playback.PlayedSourceClock);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PcmClippingAdaptsOnlyAfterSuccessfulNativeRefill(bool accepted)
    {
        long now = 0;
        await using var playback = new AudioPlayback("raw");
        AudioRegulator.BufferClock = () => Interlocked.Read(ref now);
        try { await playback.ConfigureAsync(Configuration(), default); }
        finally { AudioRegulator.BufferClock = null; }
        var output = WasapiOutput.Instances[^1];
        var buffer = AudioRegulator.Instances[^1].Buffer;
        await playback.PresentAsync(Pcm(), default);
        Assert.Equal(480, await Written(output));
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Interlocked.Exchange(ref now, 10);
        await playback.PresentAsync(Pcm(50_000, 6000), default);
        Assert.Equal(2400, buffer.Target);
        Assert.True(buffer.Snapshot.Dropped > 0);
        if (!accepted) output.WriteResult = 0;
        output.Consume();
        Assert.Equal(accepted ? 480 : 0, await Written(output));
        if (accepted)
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        else
        {
            await Assert.ThrowsAsync<IOException>(() => Worker(playback).WaitAsync(Deadline));
            await playback.RetireRecoveryAsync();
        }
        Assert.Equal(accepted ? 4800 : 2400, buffer.Target);
        Assert.Equal(0, buffer.Snapshot.Silence);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(10_000_000L)]
    public async Task RecoveryOutputNeitherTrimsToNorWaitsForVideoClock(long videoPts)
    {
        var clock = new PlaybackClock(() => 0, audioExpected: true);
        clock.AnchorVideo(videoPts);
        await using var playback = new AudioPlayback("raw", clock);
        clock.BeginAudioRecovery();
        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        playback.SetRecoveryCutoff(1_000_000);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        Assert.Equal(480, await Written(output));
        await output.Waiting.Task.WaitAsync(Deadline);
        Assert.Equal(1_000_000, playback.FirstRecoverySourcePtsUs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UnsuccessfulNativeOutputDoesNotPublishDecodedContent(int result)
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        output.WriteResult = result;
        await playback.PresentAsync(Pcm(1_000_000), default);
        Assert.Equal(result, await Written(output));
        await Assert.ThrowsAsync<IOException>(() => Worker(playback).WaitAsync(Deadline));
        Assert.Equal(result, output.Written);
        Assert.Equal(0, playback.CachedPosition.ContentFrames);
        Assert.Null(playback.Statistics);
        Assert.Null(playback.FirstRecoverySourcePtsUs);
        await playback.RetireRecoveryAsync();
    }

    [Fact]
    public async Task NativeStartFailureDoesNotPublishSuccessfullyWrittenDecodedContent()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var failure = new IOException("native start failed");
        output.StartFailure = failure;
        await playback.PresentAsync(Pcm(1_000_000), default);
        Assert.Equal(480, await Written(output));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => Worker(playback).WaitAsync(Deadline)));
        Assert.False(output.Started);
        Assert.Null(playback.FirstRecoverySourcePtsUs);
        await playback.RetireRecoveryAsync();
    }

    [Fact]
    public async Task DecodedDigitalSilenceCountsAsContent()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(1_000_000), default);
        Assert.Equal(480, await Written(output));
        await output.Waiting.Task.WaitAsync(Deadline);
        Assert.Equal(1_000_000, playback.FirstRecoverySourcePtsUs);
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static Packet Configuration(uint generation = 1) => new(PacketType.StreamConfig, 1, 2, generation, 0, 0,
        Encoding.UTF8.GetBytes("""{"codec":"raw","sampleRate":48000,"channels":2,"sampleFormat":"s16le","csd":[]}"""));
    private static Packet Pcm(long pts = 0, int frames = AudioBuffer.TargetFrames) =>
        new(PacketType.AudioPacket, 1, 2, 1, pts, 0, new byte[frames * 4]);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<int> Written(WasapiOutput output) =>
        await output.Writes.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
    private static Task Worker(AudioPlayback playback) => (Task)typeof(AudioPlayback)
        .GetField("outputTask", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(playback)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOutputCanRecoverOnlyAfterSuccessfulNativeCleanup(bool positionFailure)
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var oldOutput = WasapiOutput.Instances[^1];
        var oldDecoder = AudioDecoder.Instances[^1];
        var oldRegulator = AudioRegulator.Instances[^1];
        var worker = Worker(playback);
        var failure = new IOException("old output failed");
        await playback.PresentAsync(Pcm(), default);
        await Written(oldOutput);
        await oldOutput.Waiting.Task.WaitAsync(Deadline);
        if (positionFailure) oldOutput.ReadingPosition = () => throw failure;
        else oldOutput.Writing = () => throw failure;
        oldOutput.Consume();
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => worker.WaitAsync(Deadline)));
        var reported = Assert.Throws<ProtocolException>(playback.CheckHealth);
        Assert.Contains(failure.Message, reported.Message);

        await playback.RetireRecoveryAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(1, oldOutput.Disposals);
        Assert.Equal(1, oldDecoder.Disposals);
        Assert.Equal(1, oldRegulator.Disposals);
        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        var replacement = WasapiOutput.Instances[^1];
        Assert.NotSame(oldOutput, replacement);
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(replacement);
        await replacement.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(1_000_000, playback.FirstRecoverySourcePtsUs);
        Assert.Null(playback.PresentedRecoverySourcePtsUs);
        replacement.Consume();
        await Written(replacement);
        await replacement.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(1_000_000, playback.PresentedRecoverySourcePtsUs);
        Assert.Equal(0, oldOutput.WritesAfterDispose);
    }

    [Fact]
    public async Task RecoveryRetirementJoinsBlockedWorkerBeforeDisposingAnyNativeOwner()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        var entered = Signal();
        var release = Signal();
        output.BeforePadding = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        output.Consume();
        Task? retirement = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            retirement = playback.RetireRecoveryAsync().AsTask();
            Assert.False(retirement.IsCompleted);
            Assert.Equal(0, output.Disposals);
            Assert.Equal(0, decoder.Disposals);
            Assert.Equal(0, regulator.Disposals);
        }
        finally
        {
            release.TrySetResult();
            if (retirement is not null) await retirement.WaitAsync(Deadline);
        }
        Assert.Equal(1, output.Disposals);
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, regulator.Disposals);
    }

    [Fact]
    public async Task StopSessionReturnsDuringBlockedWriteAndRetirementWaitsForItsOwner()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var entered = Signal();
        var release = Signal();
        output.Writing = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        await playback.PresentAsync(Pcm(), default);
        Task? retirement = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await Task.Run(playback.StopSession).WaitAsync(TimeSpan.FromMilliseconds(100));
            retirement = Task.Run(async () => await playback.DisposeAsync());
            Assert.False(retirement.IsCompleted);
            Assert.Equal(0, output.Disposals);
        }
        finally
        {
            release.TrySetResult();
            if (retirement is not null) await retirement.WaitAsync(Deadline);
            else await playback.DisposeAsync().AsTask().WaitAsync(Deadline);
        }
        Assert.False(output.Started);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(0, output.WritesAfterDispose);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryNativeDisposeFailureRemainsStickyAfterWorkerFault(bool decoderFailure)
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        var worker = Worker(playback);
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waiting.Task.WaitAsync(Deadline);
        output.Writing = () => throw new IOException("old playback fault");
        output.Consume();
        await Assert.ThrowsAsync<IOException>(() => worker.WaitAsync(Deadline));
        var failure = new IOException("native dispose failed");
        if (decoderFailure) decoder.DisposalFailure = failure;
        else output.DisposalFailure = failure;
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.RetireRecoveryAsync().AsTask()));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.RetireRecoveryAsync().AsTask()));
        var outputs = WasapiOutput.Instances.Count;
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() =>
            playback.ConfigureAsync(Configuration(2), default, midstream: true).AsTask()));
        Assert.Equal(outputs, WasapiOutput.Instances.Count);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.DisposeAsync().AsTask()));
        Assert.Equal(1, output.Disposals);
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, regulator.Disposals);
    }

    [Fact]
    public async Task RecoveryReportsNewWorkerNativeStopFailureNotOldPlaybackFault()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waiting.Task.WaitAsync(Deadline);
        var failure = new IOException("native stop failed");
        output.StopFailure = failure;
        output.ReadingPosition = () => { playback.SuspendForRecovery(); throw new IOException("old playback fault"); };
        output.Consume();
        await output.Stopped.Task.WaitAsync(Deadline);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.RetireRecoveryAsync().AsTask()));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.DisposeAsync().AsTask()));
        Assert.Equal(1, output.Disposals);
        Assert.Equal(1, AudioDecoder.Instances[^1].Disposals);
        Assert.Equal(1, AudioRegulator.Instances[^1].Disposals);
    }

    [Fact]
    public async Task NormalSessionDisposeStillReportsOldOutputWorkerFailure()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var worker = Worker(playback);
        var failure = new IOException("output failed");
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waiting.Task.WaitAsync(Deadline);
        output.Writing = () => throw failure;
        output.Consume();
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => worker.WaitAsync(Deadline)));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => playback.DisposeAsync().AsTask()));
        Assert.Equal(1, output.Disposals);
    }

    [Fact]
    public async Task CachedStatisticsRemainReadableDuringNativeWriteAndClearOnReplacement()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var cached = Assert.IsType<AudioStatistics>(playback.Statistics);
        Assert.Equal(480u, cached.DevicePaddingFrames);
        Assert.Equal(0, playback.FirstRecoverySourcePtsUs);
        Assert.Null(playback.PresentedRecoverySourcePtsUs);
        var entered = Signal();
        var release = Signal();
        output.Writing = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        output.Consume();
        try
        {
            await entered.Task.WaitAsync(Deadline);
            Assert.Same(cached, await Task.Run(() => playback.Statistics).WaitAsync(Deadline));
        }
        finally
        {
            output.Writing = null;
            release.TrySetResult();
        }
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(480, playback.Statistics!.DevicePlayedFrames);
        Assert.Equal(0, playback.PresentedRecoverySourcePtsUs);
        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        Assert.Null(playback.Statistics);
        Assert.Null(playback.PresentedRecoverySourcePtsUs);
        await playback.PresentAsync(Pcm(1_000_000), default);
        var replacement = WasapiOutput.Instances[^1];
        await Written(replacement);
        await replacement.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(0, playback.Statistics!.DevicePlayedFrames);
        Assert.Null(playback.PresentedRecoverySourcePtsUs);
        await playback.DisposeAsync();
        Assert.Null(playback.Statistics);
        Assert.Null(playback.PresentedRecoverySourcePtsUs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedDiagnosticsDoNotBlockAudioAndRetirementJoinsTheirOwners(bool regulatorDiagnostics)
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var entered = Signal();
        var release = Signal();
        Action pause = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        if (regulatorDiagnostics) regulator.ReadingDiagnostics = pause;
        else output.ReadingDiagnostics = pause;
        var diagnostic = Task.Run(() => playback.Diagnostics);
        Task? retirement = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await Task.Run(async () => await playback.PresentAsync(Pcm(50_000, 480), default)).WaitAsync(Deadline);
            output.Consume();
            Assert.Equal(480, await Written(output));
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            retirement = playback.DisposeAsync().AsTask();
            await output.WaitCanceled.Task.WaitAsync(Deadline);
            Assert.False(retirement.IsCompleted);
            Assert.Equal(0, output.Disposals);
            Assert.Equal(0, regulator.Disposals);
        }
        finally
        {
            release.TrySetResult();
            var report = await diagnostic.WaitAsync(Deadline);
            Assert.Contains("regulator; output", report);
            if (retirement is null) await playback.DisposeAsync();
            else await retirement.WaitAsync(Deadline);
        }
        Assert.Equal(1, output.Disposals);
        Assert.Equal(1, regulator.Disposals);
        Assert.Equal(0, output.DiagnosticsAfterDispose);
        Assert.Equal(0, regulator.DiagnosticsAfterDispose);
        Assert.Equal(0, output.WritesAfterDispose);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticFailureReleasesTheRetirementLease(bool regulatorDiagnostics)
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        Action fail = () => throw new IOException("diagnostic failed");
        if (regulatorDiagnostics) regulator.ReadingDiagnostics = fail;
        else output.ReadingDiagnostics = fail;
        var error = await Assert.ThrowsAsync<IOException>(() => Task.Run(() => playback.Diagnostics).WaitAsync(Deadline));
        Assert.Equal("diagnostic failed", error.Message);
        await playback.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(1, regulator.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedHealthDoesNotBlockProducerOrRefillAndRetirementJoinsIt(bool trackRecovery)
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var entered = Signal();
        var release = Signal();
        output.CheckingHealth = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        var health = Task.Run(playback.CheckHealth);
        Task? retirement = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await Task.Run(async () => await playback.PresentAsync(Pcm(50_000, 480), default)).WaitAsync(Deadline);
            output.Consume();
            Assert.Equal(480, await Written(output));
            await output.Waits.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            retirement = trackRecovery ? playback.RetireRecoveryAsync().AsTask() : playback.DisposeAsync().AsTask();
            await output.WaitCanceled.Task.WaitAsync(Deadline);
            Assert.False(retirement.IsCompleted);
            Assert.Equal(0, output.Disposals);
        }
        finally
        {
            release.TrySetResult();
            await health.WaitAsync(Deadline);
            if (retirement is null) await playback.DisposeAsync();
            else await retirement.WaitAsync(Deadline);
            if (trackRecovery) await playback.DisposeAsync();
        }
        Assert.Equal(1, output.Disposals);
        Assert.Equal(0, output.HealthAfterDispose);
        Assert.Equal(0, output.WritesAfterDispose);
    }

    [Fact]
    public async Task FailedHealthIsReportedAndReplacementWaitsForItsNativeLease()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var entered = Signal();
        var release = Signal();
        output.CheckingHealth = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        output.HealthFailure = new IOException("Endpoint changed.");
        var health = Task.Run(playback.CheckHealth);
        Task? replacement = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            replacement = playback.ConfigureAsync(Configuration(2), default, midstream: true).AsTask();
            Assert.False(replacement.IsCompleted);
            Assert.Equal(0, output.Disposals);
        }
        finally { release.TrySetResult(); }
        var failure = await Assert.ThrowsAsync<ProtocolException>(() => health.WaitAsync(Deadline));
        Assert.Contains("Endpoint changed", failure.Message);
        if (replacement is not null) await replacement.WaitAsync(Deadline);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(0, output.HealthAfterDispose);
        Assert.NotSame(output, WasapiOutput.Instances[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedPcmRefillsAndPositionReadsWhileNativeProducerIsPaused(bool resampling)
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        Assert.Equal(480, await Written(output));
        await output.Waiting.Task.WaitAsync(Deadline);
        var entered = Signal();
        var release = Signal();
        Action pause = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        if (resampling) AudioRegulator.Instances[^1].Converting = pause;
        else AudioDecoder.Instances[^1].Decoding = pause;
        var producer = Task.Run(async () => await playback.PresentAsync(Pcm(50_000, 480), default));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            output.Consume();
            Assert.Equal(480, await Written(output));
            var position = await Task.Run(() => playback.Position).WaitAsync(Deadline);
            Assert.Equal(480, position.ContentFrames);
            Assert.Equal(10_000, position.PtsUs);
            Assert.False(producer.IsCompleted);
            Assert.NotNull(playback.Statistics);
        }
        finally { release.TrySetResult(); await producer.WaitAsync(Deadline); }
    }

    [Fact]
    public async Task CachedSourceProgressRemainsReadableWhileNativePositionReadIsPaused()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        output.Consume();
        await Written(output);
        var cached = playback.CachedPosition;
        Assert.Equal(480, cached.ContentFrames);
        var entered = Signal();
        var release = Signal();
        output.ReadingPosition = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        output.Consume();
        try
        {
            await entered.Task.WaitAsync(Deadline);
            Assert.Equal(cached, await Task.Run(() => playback.CachedPosition).WaitAsync(Deadline));
        }
        finally
        {
            output.ReadingPosition = null;
            release.TrySetResult();
            playback.StopSession();
        }
    }

    [Fact]
    public async Task CancellationDuringDecodeDoesNotPublishAndDisposesExactlyOnce()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        var entered = Signal();
        var release = Signal();
        decoder.Decoding = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        using var stop = new CancellationTokenSource();
        var producer = Task.Run(async () => await playback.PresentAsync(Pcm(), stop.Token));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            stop.Cancel();
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => producer.WaitAsync(Deadline));
        Assert.Equal(0, regulator.Buffer.Frames);
        await playback.DisposeAsync();
        await playback.DisposeAsync();
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, regulator.Disposals);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(0, output.WritesAfterDispose);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await playback.ConfigureAsync(Configuration(), default));
    }

    [Fact]
    public async Task RetirementCancelsPulledBlockBeforeItCanWrite()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        var entered = Signal();
        var release = Signal();
        output.BeforePadding = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        output.Consume();
        await entered.Task.WaitAsync(Deadline);
        var retirement = playback.DisposeAsync().AsTask();
        try
        {
            Assert.False(retirement.IsCompleted);
            Assert.Equal((0L, (long?)null), playback.Position);
        }
        finally { release.TrySetResult(); }
        await retirement.WaitAsync(Deadline);
        Assert.Equal(480, output.Written);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(0, output.WritesAfterDispose);
    }

    [Fact]
    public async Task MidstreamResetRetiresOldWorkerBeforeNewGenerationStarts()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var oldOutput = WasapiOutput.Instances[^1];
        var oldDecoder = AudioDecoder.Instances[^1];
        var oldRegulator = AudioRegulator.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(oldOutput);
        await playback.ConfigureAsync(Configuration(2), default, midstream: true);
        Assert.Equal(1, oldOutput.Disposals);
        Assert.Equal(1, oldDecoder.Disposals);
        Assert.Equal(1, oldRegulator.Disposals);
        Assert.Equal(0, oldRegulator.Drains);
        var current = WasapiOutput.Instances[^1];
        Assert.NotSame(oldOutput, current);
        await playback.PresentAsync(Pcm(1_000_000), default);
        await Written(current);
        current.Consume();
        await Written(current);
        Assert.Equal(1_010_000, playback.Position.PtsUs);
        Assert.Equal(480, oldOutput.Written);
    }

    [Fact]
    public async Task StartupWakeCoalescingKeepsTargetAndDeviceEventsRefillQueuedPcm()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        for (var index = 0; index < 4; index++)
            await playback.PresentAsync(Pcm(index * 10_000, 480), default);
        Assert.False(output.Started);
        await playback.PresentAsync(Pcm(40_000, 480), default);
        for (var index = 0; index < 5; index++)
        {
            Assert.Equal(480, await Written(output));
            output.Consume();
        }
        Assert.True(output.Started);
        Assert.Equal(2_400, playback.Position.ContentFrames);
        Assert.Equal(50_000, playback.Position.PtsUs);
    }

    [Fact]
    public async Task SuspendStopsQueuedOutputWithoutWaitingForDecode()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        var entered = Signal();
        var release = Signal();
        AudioDecoder.Instances[^1].Decoding = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        var producer = Task.Run(async () => await playback.PresentAsync(Pcm(50_000), default));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            playback.SuspendForRecovery();
            output.Consume();
            await output.Stopped.Task.WaitAsync(Deadline);
            Assert.Equal(480, output.Written);
        }
        finally { release.TrySetResult(); await producer.WaitAsync(Deadline); }
    }

    [Fact]
    public async Task NormalResetDrainsPartialStartupBlockBeforeDisposingOldGeneration()
    {
        await using var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var oldOutput = WasapiOutput.Instances[^1];
        var oldDecoder = AudioDecoder.Instances[^1];
        var oldRegulator = AudioRegulator.Instances[^1];
        await playback.PresentAsync(Pcm(frames: 240), default);
        var reset = playback.ConfigureAsync(Configuration(2), default).AsTask();
        Assert.Equal(240, await Written(oldOutput));
        Assert.False(reset.IsCompleted);
        oldOutput.Consume();
        await reset.WaitAsync(Deadline);
        Assert.Equal(240, oldOutput.Written);
        Assert.Equal(1, oldOutput.Drains);
        Assert.Equal(1, oldRegulator.Drains);
        Assert.Equal(1, oldOutput.Disposals);
        Assert.Equal(1, oldDecoder.Disposals);
        Assert.Equal(1, oldRegulator.Disposals);
        Assert.Equal((0L, (long?)null), playback.Position);
    }

    [Fact]
    public async Task CancellationDuringConfigurationReleasesUnpublishedNativeResourcesOnce()
    {
        await using var playback = new AudioPlayback("raw");
        var output = WasapiOutput.Instances[^1];
        using var stop = new CancellationTokenSource();
        AudioRegulator.Creating = stop.Cancel;
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await playback.ConfigureAsync(Configuration(), stop.Token));
        }
        finally { AudioRegulator.Creating = null; }
        Assert.Equal(1, AudioDecoder.Instances[^1].Disposals);
        Assert.Equal(1, AudioRegulator.Instances[^1].Disposals);
        Assert.Equal(0, output.Disposals);
        Assert.Equal((0L, (long?)null), playback.Position);
        await playback.DisposeAsync();
        Assert.Equal(1, output.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementWaitsForNativeOwnerWithoutStarvingExistingPcm(bool resampling)
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        var entered = Signal();
        var release = Signal();
        Action pause = () => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
        if (resampling) regulator.Converting = pause;
        else decoder.Decoding = pause;
        var producer = Task.Run(async () => await playback.PresentAsync(Pcm(50_000, 480), default));
        Task? retirement = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            output.Consume();
            Assert.Equal(480, await Written(output));
            Assert.False(producer.IsCompleted);
            var stopping = Signal();
            retirement = Task.Run(async () =>
            {
                playback.StopSession();
                stopping.TrySetResult();
                await playback.DisposeAsync();
            });
            await stopping.Task.WaitAsync(Deadline);
            output.Consume();
            await output.Stopped.Task.WaitAsync(Deadline);
            Assert.False(retirement.IsCompleted);
            Assert.Equal(0, output.Disposals);
            Assert.Equal(0, decoder.Disposals);
            Assert.Equal(0, regulator.Disposals);
        }
        finally
        {
            release.TrySetResult();
            await producer.WaitAsync(Deadline);
            if (retirement is not null) await retirement.WaitAsync(Deadline);
            else await playback.DisposeAsync();
        }
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, regulator.Disposals);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(960, output.Written);
        Assert.Equal(0, output.WritesAfterDispose);
    }

    [Fact]
    public async Task DevicePositionFailureDuringRetirementStillReleasesEveryOwner()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        await playback.PresentAsync(Pcm(), default);
        await Written(output);
        await output.Waiting.Task.WaitAsync(Deadline);
        output.ReadingPosition = () => throw new IOException("Device lost.");
        await Assert.ThrowsAsync<IOException>(async () => await playback.DisposeAsync());
        await playback.DisposeAsync();
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, regulator.Disposals);
        Assert.Equal(1, output.Disposals);
    }

    [Fact]
    public async Task CancelledDrainSerializesConcurrentDisposeWithoutPublishingReplacement()
    {
        var playback = new AudioPlayback("raw");
        await playback.ConfigureAsync(Configuration(), default);
        var output = WasapiOutput.Instances[^1];
        var decoder = AudioDecoder.Instances[^1];
        var regulator = AudioRegulator.Instances[^1];
        var decoderCount = AudioDecoder.Instances.Count;
        await playback.PresentAsync(Pcm(frames: 240), default);
        using var stop = new CancellationTokenSource();
        var reset = playback.ConfigureAsync(Configuration(2), stop.Token).AsTask();
        await Written(output);
        var disposal = playback.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reset.WaitAsync(Deadline));
        await disposal.WaitAsync(Deadline);
        Assert.Equal(decoderCount, AudioDecoder.Instances.Count);
        Assert.Equal(1, decoder.Disposals);
        Assert.Equal(1, regulator.Disposals);
        Assert.Equal(1, output.Disposals);
        Assert.Equal(0, output.WritesAfterDispose);
    }
}
