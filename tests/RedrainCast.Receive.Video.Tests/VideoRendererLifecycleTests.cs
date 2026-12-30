using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Video.Tests;

public sealed class VideoRendererLifecycleTests
{
    [Fact]
    public void VideoRetirementFencesEvenProtectedFinalAdmissionUnderTheOldOwner()
    {
        var admission = new AudioVideoAdmission();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("presentationAdmission").SetValue(playback, admission);
        Assert.True(admission.TryAdmit(owner, 1_000_000, true, () => 10_000));
        playback.FenceVideoAdmission();
        Assert.False(admission.TryAdmit(owner, 1_000_000, true, () => 10_000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HealthyFrameAheadKeepsFollowingOnlyAfterOrdinaryPresentation(bool finalAdmission)
    {
        var (playback, admission, owner) = DiagnosticPlayback(null);
        var frame = HoldOrdinaryFrame(playback, owner, 1_000_001);
        var clock = Assert.IsType<PlayedAudioClock>(admission.Clock);
        Assert.False(AllowAudioLedFrame(playback, frame, finalAdmission));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(playback.IsVideoWaitingForAudio);

        Assert.True(admission.TryAdmitPicture(owner, 1_000_000, false, () => 10_000, out var permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        Assert.False(AllowAudioLedFrame(playback, frame, finalAdmission));
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        Assert.True(playback.IsVideoWaitingForAudio);

        Assert.True(admission.Publish(clock with { PtsUs = 1_000_001 }));
        Assert.True(AllowAudioLedFrame(playback, frame, finalAdmission));
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        Assert.False(playback.IsVideoWaitingForAudio);
    }

    [Theory]
    [InlineData(false, "revoked")]
    [InlineData(true, "revoked")]
    [InlineData(false, "expired")]
    [InlineData(true, "expired")]
    [InlineData(false, "future")]
    [InlineData(true, "future")]
    [InlineData(false, "audio-owner")]
    [InlineData(true, "audio-owner")]
    [InlineData(false, "video-owner")]
    [InlineData(true, "video-owner")]
    public void UnhealthyHoldClearsFollowingBeforeFreshClockCanResume(bool finalAdmission, string invalidation)
    {
        var now = 10_000L;
        var (playback, admission, owner) = DiagnosticPlayback(null, () => now);
        var clock = Assert.IsType<PlayedAudioClock>(admission.Clock);
        Assert.True(admission.TryAdmitPicture(owner, 1_000_000, false, () => now, out var permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        var frame = HoldOrdinaryFrame(playback, owner, 1_000_001);

        switch (invalidation)
        {
            case "revoked": Assert.True(admission.RevokeClock(clock.Epoch)); break;
            case "expired": now += AudioLedVideoTiming.MaximumAgeUs + 1; break;
            case "future": Assert.True(admission.Publish(clock with { ObservedAtUs = now + 1 })); break;
            case "audio-owner":
                clock = clock with { Epoch = admission.BeginAudioEpoch() };
                Assert.True(admission.Publish(clock));
                break;
            case "video-owner": Assert.True(admission.BeginVideoOwner(new object())); break;
        }

        Assert.False(AllowAudioLedFrame(playback, frame, finalAdmission));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(admission.Publish(clock with { ObservedAtUs = now }));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
    }

    [Fact]
    public void FinalAdmissionExpiryClearsFollowingWithoutGrantingThePicture()
    {
        var now = 10_000L;
        var sample = 0;
        var expireDuringAdmission = false;
        var (playback, admission, owner) = DiagnosticPlayback(null, () =>
        {
            if (expireDuringAdmission && ++sample == 2) now += AudioLedVideoTiming.MaximumAgeUs + 1;
            return now;
        });
        var clock = Assert.IsType<PlayedAudioClock>(admission.Clock);
        Assert.True(admission.TryAdmitPicture(owner, 900_000, false, () => 10_000, out var permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        var frame = HoldOrdinaryFrame(playback, owner, 1_000_000);
        Assert.True(AllowAudioLedFrame(playback, frame, finalAdmission: false));
        expireDuringAdmission = true;
        Assert.False(AllowAudioLedFrame(playback, frame, finalAdmission: true));
        expireDuringAdmission = false;
        Assert.True(admission.Publish(clock with { ObservedAtUs = now }));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
    }

    [Fact]
    public void MappedInterpolationControlsRenderChecksAdmissionAndFollowingAcrossASampledOverGap()
    {
        long now = 10_000, content = 0;
        Action? atClockDecision = null;
        var (playback, admission, owner) = DiagnosticPlayback(null, () =>
        {
            atClockDecision?.Invoke();
            return now;
        });
        var epoch = admission.BeginAudioEpoch();
        var mapping = new AudioPresentation(nativeTiming: true);
        mapping.Submit(0, new(new byte[1920 * 4], [new(0, 1440, 1_000_000, 1_030_000)]));
        mapping.Submit(1920, new(new byte[1440 * 4], [new(0, 1440, 1_040_000, 1_070_000)]));
        var held = HoldOrdinaryFrame(playback, owner, 1_020_000);
        var successor = HoldOrdinaryFrame(playback, owner, 1_020_001);
        Field("heldFrame").SetValue(playback, held);
        var mailboxType = Field("mailbox").FieldType;
        var release = typeof(VideoPlayback).GetMethod("ReleasePending", Private)!
            .CreateDelegate(mailboxType.GetConstructors()[0].GetParameters()[1].ParameterType, playback);
        var mailbox = Activator.CreateInstance(mailboxType, [(Action)(() => { }), release, null])!;
        Field("mailbox").SetValue(playback, mailbox);
        var publishVideo = mailboxType.GetMethod("Publish")!;
        Assert.True((bool)publishVideo.Invoke(mailbox, [successor, 0L])!);
        var catchup = typeof(VideoPlayback).GetMethod("TakeAudioLedSuccessor", Private)!;
        object? TakeSuccessor() => catchup.Invoke(playback, [held, 0L]);
        void Publish(long frames, long at)
        {
            var played = mapping.NativeCurrent(frames, out var region, out var pts, out var continuity);
            Assert.Equal(AudioClockTestReason.Published, admission.ObserveNative(epoch,
                new(frames, at), region, pts, continuity, played.ContentFrames - content, now));
            content = played.ContentFrames;
        }

        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: true));
        Assert.True(admission.TryAdmit(owner, 9_000_000, true, () => now));
        Publish(480, 10_000);
        Assert.False(admission.TryAdmit(owner, 1_010_000, false, () => now));

        now = 32_000;
        Publish(1440, 30_000);
        Assert.Equal(1_030_000, admission.Clock!.PtsUs);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        now = 50_000;
        Assert.True(admission.TryAdmitPicture(owner, 1_010_000, false, () => now, out var permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        Assert.Null(TakeSuccessor());
        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: false));
        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: true));
        Assert.True(playback.IsVideoWaitingForAudio);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);

        now = 56_000;
        Assert.Null(TakeSuccessor());
        Assert.True(AllowAudioLedFrame(playback, held, finalAdmission: false));
        Assert.True(AllowAudioLedFrame(playback, held, finalAdmission: true));
        Assert.False(playback.IsVideoWaitingForAudio);
        now = 56_001;
        Assert.Same(successor, TakeSuccessor());

        now = 60_000;
        Publish(2400, 50_000);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: true));
        now = 65_000;
        Publish(2880, 60_000);
        now = 86_000;
        Assert.True(admission.TryAdmitPicture(owner, 1_050_000, false, () => now, out permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);

        now = 87_000;
        Assert.True((bool)publishVideo.Invoke(mailbox, [successor, 0L])!);
        atClockDecision = () =>
        {
            atClockDecision = null;
            Assert.True(admission.RevokeClock(epoch));
        };
        Assert.Null(TakeSuccessor());
        Assert.True((bool)mailboxType.GetProperty("HasPending")!.GetValue(mailbox)!);
        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: true));
        Publish(3120, 65_000);
        now = 101_000;
        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: true));
        Publish(3360, 70_000);
        Assert.True(AllowAudioLedFrame(playback, held, finalAdmission: true));
        now = 170_001;
        Assert.False(AllowAudioLedFrame(playback, held, finalAdmission: true));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
    }

    private static object HoldOrdinaryFrame(VideoPlayback playback, object owner, long pts)
    {
        var frameType = typeof(VideoPlayback).GetNestedType("VideoFrame", BindingFlags.NonPublic)!;
        var frame = RuntimeHelpers.GetUninitializedObject(frameType);
        frameType.GetField("<PtsUs>k__BackingField", Private)!.SetValue(frame, pts);
        frameType.GetField("<AdmissionOwner>k__BackingField", Private)!.SetValue(frame, owner);
        Field("heldFrame").SetValue(playback, frame);
        return frame;
    }

    private static bool AllowAudioLedFrame(VideoPlayback playback, object frame, bool finalAdmission)
    {
        var method = finalAdmission ? "TryAdmitAudioLedFrame" : "IsAudioLedFrameDue";
        object?[] arguments = finalAdmission ? [frame, null] : [frame];
        var allowed = (bool)typeof(VideoPlayback).GetMethod(method, Private)!.Invoke(playback, arguments)!;
        if (finalAdmission && !allowed) Assert.Null(arguments[1]);
        return allowed;
    }

    [Fact]
    public void ReplacementAudioCannotInheritFollowingUntilOrdinaryPresentationUnderItsAdmittedOwner()
    {
        var admission = new AudioVideoAdmission();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        var first = new PlayedAudioClock(1_000_000, 10_000, admission.BeginAudioEpoch());
        Assert.True(admission.Publish(first));
        var audio = (AudioPlayback)RuntimeHelpers.GetUninitializedObject(typeof(AudioPlayback));
        typeof(AudioPlayback).GetField("sourceTimingUsable", Private)!.SetValue(audio, 1);
        typeof(AudioPlayback).GetField("<PresentationAdmission>k__BackingField", Private)!.SetValue(audio, admission);
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("audio").SetValue(playback, audio);
        Field("estimatedAudioLed").SetValue(playback, true);
        Field("presentationAdmission").SetValue(playback, admission);
        Field("videoTimeline").SetValue(playback, Activator.CreateInstance(Field("videoTimeline").FieldType,
            new object[] { (Func<long>)(() => 10_000) }));
        Assert.True(admission.TryAdmitPicture(owner, 1_000_000, false, () => 10_000, out var previousAdmission, out _));
        PresentedAudioOwner(playback, owner, previousAdmission);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        var next = new PlayedAudioClock(1_100_000, 10_000, admission.BeginAudioEpoch());
        Assert.True(admission.Publish(next));
        PresentedAudioOwner(playback, owner, previousAdmission);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(admission.TryAdmitPicture(owner, 9_000_000, true, () => 10_000, out var protectedPermit, out _));
        Assert.Null(protectedPermit);
        PresentedAudioOwner(playback, owner, protectedPermit, protectedPicture: true);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(admission.TryAdmitPicture(owner, 1_000_000, false, () => 10_000, out var admitted, out _));
        Assert.Same(next.Epoch, admitted!.Raw.Epoch);
        PresentedAudioOwner(playback, owner, admitted);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        Assert.True(admission.RevokeClock(next.Epoch));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(admission.Publish(next));
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        admission.FenceVideo();
        PresentedAudioOwner(playback, owner, admitted);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        var replacementOwner = new object();
        Assert.True(admission.BeginVideoOwner(replacementOwner));
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(admission.TryAdmitPicture(replacementOwner, 1_000_000, false, () => 10_000, out admitted, out _));
        PresentedAudioOwner(playback, replacementOwner, admitted);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
    }

    private static void PresentedAudioOwner(VideoPlayback playback, object owner, AudioLedVideoClock? permit,
        bool protectedPicture = false) =>
        typeof(VideoPlayback).GetMethod("RecordAudioLedPresentation", Private)!.Invoke(
            playback, [owner, permit, protectedPicture]);

    [Theory]
    [InlineData(true, true, VideoClockStatus.AudioLost)]
    [InlineData(true, false, VideoClockStatus.WaitingForAudio)]
    [InlineData(false, true, VideoClockStatus.Independent)]
    [InlineData(false, false, VideoClockStatus.Independent)]
    public void TerminalPeerLossIsDistinctFromRecoverableRetirementAndPreservesIndependentStatus(
        bool estimated, bool terminal, VideoClockStatus expected)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        var (playback, admission, owner) = DiagnosticPlayback(diagnostics);
        Field("estimatedAudioLed").SetValue(playback, estimated);
        Assert.True(admission.TryAdmitPicture(owner, 900_000, false, () => 10_000, out var permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        Assert.Equal(estimated ? VideoClockStatus.FollowingAudio : VideoClockStatus.Independent, playback.VideoClock);
        diagnostics.ObserveClock(playback.VideoClock);
        while (diagnostics.TryRead(out _)) { }

        if (terminal) ((IStreamRecoveryPlayback)playback).MarkAudioLost();
        else playback.FenceAudioPresentation();
        var audio = Assert.IsType<AudioPlayback>(Field("audio").GetValue(playback));
        Assert.Equal(terminal, audio.AudioLost);
        Assert.Null(audio.PlayedSourceClock);
        Assert.Equal(expected, playback.VideoClock);
        Assert.True(admission.IsCurrentVideoOwner(owner));
        Assert.False(admission.TryAdmit(owner, 900_000, false, () => 10_000));
        Assert.True(admission.TryAdmit(owner, 900_000, true, () => 10_000));
        diagnostics.ObserveClock(playback.VideoClock);
        Assert.Equal(estimated, diagnostics.TryRead(out var observation));
        if (estimated) Assert.Equal(expected, observation!.ClockState);
    }

    [Theory]
    [InlineData(VideoClockProtocol.EstimatedProfile)]
    [InlineData(VideoClockProtocol.WindowsEstimatedProfile)]
    public void SuccessfulOrdinaryPresentationBetweenWaitingSamplesStillQualifiesDiagnostic(string profile)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        var (playback, admission, owner) = DiagnosticPlayback(diagnostics);
        diagnostics.ObserveClock(playback.VideoClock);
        Assert.True(admission.TryAdmitPicture(owner, 900_000, false, () => 10_000, out var permit, out _));
        PresentedAudioOwner(playback, owner, permit);
        Assert.Equal(VideoClockStatus.FollowingAudio, playback.VideoClock);
        Field("followingAudio").SetValue(playback, null);
        diagnostics.ObserveClock(playback.VideoClock);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.True(diagnostics.AudioLedPresentationObserved);
        Assert.True(ReceiverClockTestDiagnostics.Passed(null, 1, 1, profile,
            diagnostics.AudioLedPresentationObserved, diagnostics.Dropped));
        Assert.True(diagnostics.TryRead(out var item));
        Assert.Equal(VideoClockStatus.WaitingForAudio, item!.ClockState);
        Assert.True(diagnostics.TryRead(out item));
        Assert.Equal(ReceiverClockTestEventKind.AudioLedPresentation, item!.Kind);
        Assert.Null(item.ClockState);
        Assert.False(diagnostics.TryRead(out _));
    }

    [Theory]
    [InlineData("protected")]
    [InlineData("unadmitted")]
    [InlineData("retired-audio")]
    [InlineData("retired-video")]
    [InlineData("independent")]
    [InlineData("stopped")]
    public void DiagnosticPresentationRejectsBypassMissingAdmissionAndRetiredOwnership(string condition)
    {
        var diagnostics = new ReceiverClockTestDiagnostics();
        var (playback, admission, owner) = DiagnosticPlayback(diagnostics);
        var protectedPicture = condition == "protected";
        var accepted = admission.TryAdmitPicture(owner, condition == "unadmitted" ? 1_000_001 : 900_000,
            protectedPicture, () => 10_000, out var permit, out _);
        Assert.Equal(condition != "unadmitted", accepted);
        if (condition == "retired-audio")
            Assert.True(admission.Publish(new(1_100_000, 10_000, admission.BeginAudioEpoch())));
        else if (condition == "retired-video")
        {
            admission.FenceVideo();
            Assert.True(admission.BeginVideoOwner(new object()));
        }
        else if (condition == "independent") Field("estimatedAudioLed").SetValue(playback, false);
        else if (condition == "stopped") admission.Stop();
        PresentedAudioOwner(playback, owner, permit, protectedPicture);
        Assert.False(diagnostics.AudioLedPresentationObserved);
        Assert.False(diagnostics.TryRead(out _));
    }

    private static (VideoPlayback Playback, AudioVideoAdmission Admission, object Owner)
        DiagnosticPlayback(ReceiverClockTestDiagnostics? diagnostics, Func<long>? now = null)
    {
        var admission = new AudioVideoAdmission();
        var owner = new object();
        Assert.True(admission.BeginVideoOwner(owner));
        var clock = new PlayedAudioClock(1_000_000, 10_000, admission.BeginAudioEpoch());
        Assert.True(admission.Publish(clock));
        var audio = (AudioPlayback)RuntimeHelpers.GetUninitializedObject(typeof(AudioPlayback));
        typeof(AudioPlayback).GetField("sourceTimingUsable", Private)!.SetValue(audio, 1);
        typeof(AudioPlayback).GetField("<PresentationAdmission>k__BackingField", Private)!.SetValue(audio, admission);
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("audio").SetValue(playback, audio);
        Field("estimatedAudioLed").SetValue(playback, true);
        Field("presentationAdmission").SetValue(playback, admission);
        Field("clockTestDiagnostics").SetValue(playback, diagnostics);
        Field("videoTimeline").SetValue(playback, Activator.CreateInstance(Field("videoTimeline").FieldType,
            new object[] { now ?? (() => 10_000) }));
        return (playback, admission, owner);
    }

    [Fact]
    public void HeldProtectedPictureDoesNotMislabelOcclusionBackpressureAsAnAudioWait()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("estimatedAudioLed").SetValue(playback, true);
        Assert.Equal(VideoClockStatus.WaitingForAudio, playback.VideoClock);
        Assert.False(playback.IsVideoWaitingForAudio);
        Field("videoTimeline").SetValue(playback, Activator.CreateInstance(Field("videoTimeline").FieldType,
            new object[] { (Func<long>)(() => 10_000) }));
        var frameType = typeof(VideoPlayback).GetNestedType("VideoFrame", BindingFlags.NonPublic)!;
        var held = RuntimeHelpers.GetUninitializedObject(frameType);
        frameType.GetField("<Protected>k__BackingField", Private)!.SetValue(held, true);
        Field("heldFrame").SetValue(playback, held);
        Assert.False(playback.IsVideoWaitingForAudio);
        frameType.GetField("<Protected>k__BackingField", Private)!.SetValue(held, false);
        Assert.True(playback.IsVideoWaitingForAudio);
    }

    [Theory]
    [InlineData(true, false, 1_000_000, true, false)]
    [InlineData(true, false, 1_000_001, true, true)]
    [InlineData(true, true, 9_000_000, true, false)]
    [InlineData(false, false, 9_000_000, true, false)]
    [InlineData(true, false, 1_000_000, false, true)]
    [InlineData(true, true, 9_000_000, false, false)]
    public void HeldPressureUsesActualDueStateBeforeAnyFollowingAudio(
        bool estimated, bool protectedPicture, long pts, bool mapped, bool waiting)
    {
        var admission = new AudioVideoAdmission();
        if (mapped)
            Assert.True(admission.Publish(new(1_000_000, 10_000, admission.BeginAudioEpoch())));
        var audio = (AudioPlayback)RuntimeHelpers.GetUninitializedObject(typeof(AudioPlayback));
        typeof(AudioPlayback).GetField("sourceTimingUsable", Private)!.SetValue(audio, 1);
        typeof(AudioPlayback).GetField("<PresentationAdmission>k__BackingField", Private)!.SetValue(audio, admission);
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("audio").SetValue(playback, audio);
        Field("estimatedAudioLed").SetValue(playback, estimated);
        Field("videoTimeline").SetValue(playback, Activator.CreateInstance(Field("videoTimeline").FieldType,
            new object[] { (Func<long>)(() => 10_000) }));
        var frameType = typeof(VideoPlayback).GetNestedType("VideoFrame", BindingFlags.NonPublic)!;
        var held = RuntimeHelpers.GetUninitializedObject(frameType);
        frameType.GetField("<PtsUs>k__BackingField", Private)!.SetValue(held, pts);
        frameType.GetField("<Protected>k__BackingField", Private)!.SetValue(held, protectedPicture);
        Field("heldFrame").SetValue(playback, held);
        Assert.Equal(estimated ? VideoClockStatus.WaitingForAudio : VideoClockStatus.Independent, playback.VideoClock);
        Assert.Equal(waiting, playback.IsVideoWaitingForAudio);
    }

    [Fact]
    public async Task RetiredManualDecoderCannotReceiveDependentPacketsBeforeFreshConfiguration()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("estimatedAudioLed").SetValue(playback, true);
        playback.FenceVideoAdmission();
        await playback.PresentAsync(new(PacketType.VideoFrame, 1, 1, 1, 1000, 0, [1]), default);
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(VideoPlayback).GetField(name, Private)!;
    private static Task Invoke(VideoPlayback playback, string method, params object[] arguments) =>
        (Task)typeof(VideoPlayback).GetMethod(method, Private)!.Invoke(playback, arguments)!;

    private static VideoPlayback Playback(Task task, Exception failure, bool reported = true)
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("decoderGate").SetValue(playback, new object());
        Field("renderLifecycleGate").SetValue(playback, new object());
        Field("renderCancellation").SetValue(playback, new CancellationTokenSource());
        Field("renderTask").SetValue(playback, task);
        Field("renderFailure").SetValue(playback, failure);
        if (reported)
            Assert.Same(failure, Assert.Throws<IOException>(() => playback.CheckTrackHealth(1)).InnerException);
        return playback;
    }

    [Fact]
    public async Task RecoveryReplacesFailedWorkerAndClearsReportedFailure()
    {
        var failure = new IOException("render failed");
        var playback = Playback(Task.FromException(failure), failure);
        var replacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        await Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None,
            (Func<Task>)(() => { starts++; return replacement.Task; }));
        Assert.Equal(1, starts);
        Assert.Same(replacement.Task, Field("renderTask").GetValue(playback));
        playback.CheckTrackHealth(1);
    }

    [Fact]
    public async Task RecoveryWaitsForFaultedWorkerToFinishBeforeStartingReplacement()
    {
        var failure = new IOException("render failed");
        var old = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playback = Playback(old.Task, failure);
        var starts = 0;
        var recovery = Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None,
            (Func<Task>)(() => { starts++; return Task.CompletedTask; }));
        Assert.False(recovery.IsCompleted);
        Assert.Equal(0, starts);
        old.SetException(failure);
        await recovery;
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task ResizeFailureRemainsLatchedAndPreventsRendererRestart()
    {
        var render = new IOException("render");
        var resize = new IOException("resize");
        var playback = Playback(Task.FromException(render), render);
        Field("resizeFailure").SetValue(playback, resize);
        var starts = 0;
        var error = await Assert.ThrowsAsync<ProtocolException>(() =>
            Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None,
                (Func<Task>)(() => { starts++; return Task.CompletedTask; })));
        Assert.Equal("INTERNAL", error.Code);
        Assert.Same(resize, error.Data["DisplayFailure"]);
        Assert.Equal(0, starts);
        Assert.Same(render, Field("renderFailure").GetValue(playback));
    }

    [Fact]
    public void DisplayFailureIsTerminalForTrackHealthButKeepsLegacyHealthCause()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        var failure = new IOException("display removed");
        playback.FailDisplay(failure);
        Assert.Same(failure, Assert.Throws<IOException>(() => playback.CheckHealth()).InnerException);
        var terminal = Assert.Throws<ProtocolException>(() => playback.CheckTrackHealth(1));
        Assert.Equal("INTERNAL", terminal.Code);
        Assert.Same(failure, terminal.Data["DisplayFailure"]);
        var recoveryType = typeof(PlaybackClock).Assembly.GetType("RedrainCast.Receive.Core.RecoveryPlayback")!;
        var classifier = recoveryType.GetMethod("IsNativeFailure", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.False((bool)classifier.Invoke(null, [terminal])!);
    }

    [Fact]
    public async Task DisplayFailureStopsRecoveryBeforeDecoderReconstruction()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("decoderGate").SetValue(playback, new object());
        Field("renderGate").SetValue(playback, new object());
        Field("renderLifecycleGate").SetValue(playback, new object());
        Field("renderCancellation").SetValue(playback, new CancellationTokenSource());
        Field("decoderRetired").SetValue(playback, true);
        var mailboxType = Field("mailbox").FieldType;
        var mailbox = typeof(VideoRendererLifecycleTests).GetMethod(nameof(Mailbox), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(mailboxType.GenericTypeArguments).Invoke(null, [mailboxType])!;
        Field("mailbox").SetValue(playback, mailbox);
        var failure = new IOException("display removed");
        playback.FailDisplay(failure);
        var packet = new Packet(PacketType.StreamConfig, 1, 1, 2, -1, 0, []);

        var error = await Assert.ThrowsAsync<ProtocolException>(() =>
            playback.ConfigureRecoveryTrackAsync(packet, true, CancellationToken.None).AsTask());
        Assert.Equal("INTERNAL", error.Code);
        Assert.Same(failure, error.Data["DisplayFailure"]);
        Assert.Equal(0L, mailboxType.GetProperty("Revision")!.GetValue(mailbox));
        Assert.True((bool)Field("decoderRetired").GetValue(playback)!);
    }

    [Fact]
    public async Task DisplayFailureIsTerminalOnConfigurationAndVideoPresentation()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("expectedFormat").SetValue(playback, HdrVideoFormat.Sdr);
        var failure = new IOException("display removed");
        playback.FailDisplay(failure);
        var configuration = new Packet(PacketType.StreamConfig, 1, 1, 1, -1, 0,
            Encoding.UTF8.GetBytes("{\"csd\":[]}"));
        var frame = new Packet(PacketType.VideoFrame, 1, 1, 1, 0, 0, []);
        var configureError = await Assert.ThrowsAsync<ProtocolException>(() =>
            playback.ConfigureAsync(configuration, CancellationToken.None).AsTask());
        var presentError = await Assert.ThrowsAsync<ProtocolException>(() =>
            playback.PresentAsync(frame, CancellationToken.None).AsTask());
        Assert.Equal("INTERNAL", configureError.Code);
        Assert.Equal("INTERNAL", presentError.Code);
        Assert.Same(failure, configureError.Data["DisplayFailure"]);
        Assert.Same(failure, presentError.Data["DisplayFailure"]);
    }

    [Fact]
    public void ResizeExceptionIsLatchedAsTerminalTrackFailure()
    {
        var playback = (VideoPlayback)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayback));
        Field("presenter").SetValue(playback, RuntimeHelpers.GetUninitializedObject(typeof(GpuPresenter)));
        playback.Resize(100, 100, 1, 1);
        var error = Assert.Throws<ProtocolException>(() => playback.CheckTrackHealth(1));
        Assert.Equal("INTERNAL", error.Code);
        Assert.IsType<NullReferenceException>(error.Data["DisplayFailure"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalDisplayFaultReportsRenderFaultWithoutMaskingCleanup(bool cleanupFailed)
    {
        var failure = new IOException("render");
        var cleanup = new IOException("worker cleanup");
        Exception workerFailure = cleanupFailed ? new AggregateException(failure, cleanup) : failure;
        var playback = Playback(Task.FromException(workerFailure), workerFailure, reported: false);
        if (cleanupFailed) Field("renderInfrastructureFailure").SetValue(playback, cleanup);
        var display = new IOException("display");
        playback.FailDisplay(display);
        var error = Assert.Throws<ProtocolException>(() => playback.CheckTrackHealth(1));
        Assert.Same(display, error.Data["DisplayFailure"]);
        Assert.Same(workerFailure, error.Data["RenderFailure"]);
        Assert.Contains("GPU renderer also failed", error.Message);
        var observe = Invoke(playback, "ObserveRenderTaskAsync", Field("renderTask").GetValue(playback)!, true);
        if (cleanupFailed) Assert.Same(workerFailure, await Assert.ThrowsAsync<AggregateException>(() => observe));
        else await observe;
    }

    [Fact]
    public async Task FailedWorkerStartPreservesOriginalHealthAndRetirementEvidence()
    {
        var render = new IOException("render");
        var startFailure = new IOException("worker start");
        var playback = Playback(Task.FromException(render), render);
        Assert.Same(startFailure, await Assert.ThrowsAsync<IOException>(() =>
            Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None,
                (Func<Task>)(() => throw startFailure))));
        Assert.Same(render, Assert.Throws<IOException>(() => playback.CheckTrackHealth(1)).InnerException);
        await Invoke(playback, "ObserveRenderTaskAsync", Field("renderTask").GetValue(playback)!, true);
    }

    [Fact]
    public async Task ReportedRenderFaultDoesNotBecomeRetirementFailure()
    {
        var failure = new IOException("render failed");
        var playback = Playback(Task.FromException(failure), failure);
        await Invoke(playback, "ObserveRenderTaskAsync", Field("renderTask").GetValue(playback)!, true);
    }

    [Fact]
    public async Task UnreportedRenderFaultStillSurfacesOnDisposal()
    {
        var failure = new IOException("render failed");
        var playback = Playback(Task.FromException(failure), failure, reported: false);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() =>
            Invoke(playback, "ObserveRenderTaskAsync", Field("renderTask").GetValue(playback)!, true)));
    }

    [Fact]
    public async Task RecoveryReportsUnobservedRenderFaultBeforeReplacingWorker()
    {
        var failure = new IOException("render failed");
        var playback = Playback(Task.FromException(failure), failure, reported: false);
        var starts = 0;
        Func<Task> start = () => { starts++; return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<IOException>(() =>
            Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None, start));
        Assert.Same(failure, error.InnerException);
        Assert.Equal(0, starts);
        await Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None, start);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task CleanupFailurePreventsRestartAndRemainsRetirementFailure()
    {
        var render = new IOException("render failed");
        var cleanup = new IOException("scheduling cleanup failed");
        var combined = new AggregateException(render, cleanup);
        var playback = Playback(Task.FromException(combined), combined);
        Field("renderInfrastructureFailure").SetValue(playback, cleanup);
        var starts = 0;
        Assert.Same(combined, await Assert.ThrowsAsync<AggregateException>(() =>
            Invoke(playback, "RestartFailedRendererAsync", CancellationToken.None,
                (Func<Task>)(() => { starts++; return Task.CompletedTask; }))));
        Assert.Equal(0, starts);
        Assert.Same(combined, await Assert.ThrowsAsync<AggregateException>(() =>
            Invoke(playback, "ObserveRenderTaskAsync", Field("renderTask").GetValue(playback)!, true)));
    }

    [Fact]
    public async Task TrackRetirementReleasesDecoderButPropagatesWorkerCleanupFailure()
    {
        var render = new IOException("render");
        var cleanup = new IOException("worker cleanup");
        var combined = new AggregateException(render, cleanup);
        var playback = Playback(Task.FromException(combined), combined);
        Field("renderInfrastructureFailure").SetValue(playback, cleanup);
        Field("renderGate").SetValue(playback, new object());
        var decoder = (HardwareDecoder)RuntimeHelpers.GetUninitializedObject(typeof(HardwareDecoder));
        typeof(HardwareDecoder).GetField("disposed", Private)!.SetValue(decoder, true);
        Field("decoder").SetValue(playback, decoder);
        var mailboxType = Field("mailbox").FieldType;
        Field("mailbox").SetValue(playback, typeof(VideoRendererLifecycleTests)
            .GetMethod(nameof(Mailbox), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(mailboxType.GenericTypeArguments).Invoke(null, [mailboxType])!);

        Assert.Same(combined, await Assert.ThrowsAsync<AggregateException>(() =>
            playback.RetireRecoveryTrackAsync(1).AsTask()));
        Assert.True((bool)Field("decoderRetired").GetValue(playback)!);
    }

    [Fact]
    public async Task RecoveryDoesNotStartWorkerAfterCancellation()
    {
        var failure = new IOException("render failed");
        var playback = Playback(Task.FromException(failure), failure);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var starts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Invoke(playback, "RestartFailedRendererAsync", cancellation.Token,
                (Func<Task>)(() => { starts++; return Task.CompletedTask; })));
        Assert.Equal(0, starts);
        Assert.Same(failure, Assert.Throws<IOException>(() => playback.CheckTrackHealth(1)).InnerException);
    }

    [Fact]
    public void WorkerSeparatelyReportsSetupAndCleanupFailures()
    {
        var render = new IOException("render");
        var cleanup = new IOException("cleanup");
        Exception? infrastructure = null;
        Assert.Throws<AggregateException>(() => VideoRenderWorker.Run(() => throw render, () => throw cleanup,
            CancellationToken.None, _ => { }, _ => { }, () => new Disposable(),
            error => infrastructure = error));
        Assert.Same(cleanup, infrastructure);
        infrastructure = null;
        var setup = new IOException("setup");
        Assert.Same(setup, Assert.Throws<IOException>(() => VideoRenderWorker.Run(() => { }, () => { },
            CancellationToken.None, _ => { }, _ => { }, () => throw setup,
            error => infrastructure = error)));
        Assert.Same(setup, infrastructure);
        var revert = new IOException("revert");
        infrastructure = null;
        Assert.Same(revert, Assert.Throws<IOException>(() => VideoRenderWorker.Run(() => { }, () => { },
            CancellationToken.None, _ => { }, _ => { }, () => new Disposable(() => throw revert),
            error => infrastructure = error)));
        Assert.Same(revert, infrastructure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalSeparatesReportedRenderFaultFromCleanupFailures(bool cleanupFailed)
    {
        var render = new IOException("render failed");
        var cleanup = new IOException("worker cleanup failed");
        Exception workerFailure = cleanupFailed ? new AggregateException(render, cleanup) : render;
        var playback = Playback(Task.FromException(workerFailure), workerFailure);
        if (cleanupFailed) Field("renderInfrastructureFailure").SetValue(playback, cleanup);
        Field("renderGate").SetValue(playback, new object());
        Field("renderWake").SetValue(playback, new AutoResetEvent(false));
        Field("awake").SetValue(playback, new PlaybackAwake(() => throw new InvalidOperationException()));
        Field("detach").SetValue(playback, (Func<ValueTask>)(() => ValueTask.CompletedTask));
        Field("decoderRetired").SetValue(playback, true);
        Field("presenter").SetValue(playback, RuntimeHelpers.GetUninitializedObject(typeof(GpuPresenter)));
        var telemetry = new Telemetry();
        playback.AttachTelemetry(telemetry);
        var traceType = Field("trace").FieldType;
        Field("trace").SetValue(playback, Activator.CreateInstance(traceType,
            (Func<string, ValueTask>)(_ => ValueTask.CompletedTask)));
        var mailboxType = Field("mailbox").FieldType;
        var mailbox = typeof(VideoRendererLifecycleTests).GetMethod(nameof(Mailbox), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(mailboxType.GenericTypeArguments).Invoke(null, [mailboxType])!;
        Field("mailbox").SetValue(playback, mailbox);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => playback.DisposeAsync().AsTask());
        var failures = error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [error];
        Assert.Contains(failures, failure => failure is NullReferenceException);
        if (cleanupFailed)
        {
            Assert.Contains(render, failures);
            Assert.Contains(cleanup, failures);
            Assert.Equal([ReceiverTelemetryRetirementResource.Player, ReceiverTelemetryRetirementResource.Output], telemetry.Failures);
        }
        else
        {
            Assert.DoesNotContain(render, failures);
            Assert.Equal([ReceiverTelemetryRetirementResource.Output], telemetry.Failures);
        }
    }

    private static object Mailbox<T>(Type type) where T : class =>
        Activator.CreateInstance(type, (Action)(() => { }), (Action<T, string>)((_, _) => { }), null)!;
    private sealed class Disposable(Action? dispose = null) : IDisposable
    {
        public void Dispose() => dispose?.Invoke();
    }
    private sealed class Telemetry : IReceiverMediaTelemetrySink
    {
        public readonly List<ReceiverTelemetryRetirementResource> Failures = [];
        public bool QueueMutation(ReceiverTelemetryQueueMutation mutation) => true;
        public bool Checkpoint(ReceiverTelemetryCheckpoint checkpoint) => true;
        public bool FreezeCausal(uint generation, uint triggerTrack, long atNs) => true;
        public bool RecoveryOperation(uint track, uint generation, long operationId,
            ReceiverTelemetryRecoveryPoint point, ReceiverTelemetryOperationOutcome outcome, long atNs) => true;
        public void ResourceRetirementFailed(uint track, uint generation, long atNs,
            ReceiverTelemetryRetirementResource resource = ReceiverTelemetryRetirementResource.Player) => Failures.Add(resource);
    }
}
