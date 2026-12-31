using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Receive.Media;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class VideoFrameMailboxTests
{
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void PlaybackNotificationsDoNotUseTheAwaitedTraceUiSink()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "VideoPlayback.cs.txt"));
        Assert.Contains("trace = new VideoFrameTrace(status)", source);
        Assert.DoesNotContain("await status(", source);
        Assert.Contains("diagnosticStatus(\"Playing:", source);
        var host = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "VideoHost.cs.txt"));
        Assert.Contains("detail => PostDiagnosticStatus(", host);
        var post = Block(host, "private ValueTask PostDiagnosticStatus(");
        Assert.Contains("dispatcher.TryEnqueue", post);
        Assert.DoesNotContain("TaskCompletionSource", post);
        Assert.DoesNotContain("GetAwaiter", post);
        Assert.DoesNotContain("await ", post);
        Assert.Contains("Interlocked.Increment(ref omittedDiagnosticStatuses)", post);
    }

    [Fact]
    public void CatchupPreservesEarlyDecodedFuturePicturesAcrossLateRenderWakeups()
    {
        var timeline = new VideoPresentationTimeline(() => 0);
        timeline.Anchor(0);
        var mailbox = Create();
        var held = new Frame();
        var presented = 0;
        for (var index = 0; index < 120; index++)
        {
            var observedAt = index * 16_667L + 5_000;
            var future = new Frame { PtsUs = (index + 1) * 16_667L };
            mailbox.Publish(future, mailbox.Revision);
            Assert.True(timeline.IsPast(held.PtsUs, observedAt));
            Assert.Null(mailbox.TakeIf(
                candidate => timeline.IsPast(candidate.PtsUs, observedAt), out _));
            Assert.Equal(0, future.Releases);
            held.Release("presented");
            presented++;
            held = Assert.IsType<Frame>(mailbox.Take());
        }
        Assert.Equal(120, presented);
        held.Release("disposed");
    }

    [Fact]
    public void CatchupCanConsumeAnAlreadyDueReplacement()
    {
        var timeline = new VideoPresentationTimeline(() => 0);
        timeline.Anchor(0);
        var mailbox = Create();
        var frame = new Frame { PtsUs = 16_667 };
        mailbox.Publish(frame, mailbox.Revision);
        Assert.Same(frame, mailbox.TakeIf(
            candidate => timeline.IsPast(candidate.PtsUs, 20_000), out _));
        frame.Release("presented");
    }

    [Fact]
    public void ConditionalTakeInspectsOutsideLockAndCannotConsumeAReplacedCandidate()
    {
        var mailbox = Create();
        var candidate = new Frame();
        var replacement = new Frame();
        mailbox.Publish(candidate, mailbox.Revision);
        var taken = mailbox.TakeIf(_ =>
        {
            Task.Run(() => mailbox.Publish(replacement, mailbox.Revision))
                .WaitAsync(timeout).GetAwaiter().GetResult();
            return true;
        }, out _);
        Assert.Null(taken);
        Assert.Equal("pending_replaced", candidate.Reason);
        Assert.Same(replacement, mailbox.Take());
        replacement.Release("presented");
    }

    [Fact]
    public async Task PacedPublicationRetainsPendingPictureUntilRendererTakesIt()
    {
        var mailbox = Create();
        var future = new Frame();
        var following = new Frame();
        Assert.True(await mailbox.PublishAsync(future, mailbox.Revision, default));
        var publication = mailbox.PublishAsync(following, mailbox.Revision, default).AsTask();
        Assert.False(publication.IsCompleted);
        Assert.Equal(0, future.Releases);
        Assert.Same(future, mailbox.Take());
        future.Release("presented");
        Assert.True(await publication.WaitAsync(timeout));
        Assert.Same(following, mailbox.Take());
        following.Release("presented");
        Assert.All(new[] { future, following }, frame => Assert.Equal(1, frame.Releases));
    }

    [Fact]
    public async Task OcclusionUnblocksPublicationAndCoalescesWithoutRetiringHeldRecoveryPicture()
    {
        var mailbox = Create();
        var frames = Enumerable.Range(0, 120).Select(index => new Frame { PtsUs = index * 16_667L }).ToArray();
        var revision = mailbox.Revision;
        Assert.True(await mailbox.PublishAsync(frames[0], revision, default));
        var heldRecoveryPicture = mailbox.Take();
        Assert.True(await mailbox.PublishAsync(frames[1], revision, default));
        var waiting = mailbox.PublishAsync(frames[2], revision, default).AsTask();
        Assert.False(waiting.IsCompleted);

        mailbox.SetCoalescing(true);
        Assert.True(await waiting.WaitAsync(timeout));
        foreach (var frame in frames[3..])
        {
            var publication = mailbox.PublishAsync(frame, revision, default);
            Assert.True(publication.IsCompletedSuccessfully);
            Assert.True(await publication);
        }

        Assert.Equal(0, frames[0].Releases);
        Assert.Same(frames[^1], mailbox.Take());
        Assert.All(frames[1..^1], frame => Assert.Equal("presentation_suspended", frame.Reason));
        Assert.Same(frames[0], heldRecoveryPicture);
        frames[0].Release("presented");
        frames[^1].Release("presented");
        Assert.All(frames, frame => Assert.Equal(1, frame.Releases));
    }

    [Fact]
    public async Task ManualProtectedOcclusionUnblocksOnlyDueOrdinaryPublicationWithoutReplacingProof()
    {
        var mailbox = Create();
        var epoch = new AudioClockEpoch();
        var clock = new PlayedAudioClock(2_000_000, 10_000, epoch);
        bool DueOrdinary(Frame frame) =>
            !frame.Protected && AudioLedVideoTiming.Due(frame.PtsUs, false, clock, 10_000);
        var heldProof = new Frame { Protected = true };
        var first = new Frame { PtsUs = 1_000_000 };
        var second = new Frame { PtsUs = 1_016_667 };
        var revision = mailbox.Revision;
        Assert.True(await mailbox.PublishAsync(heldProof, revision, default));
        Assert.Same(heldProof, mailbox.Take());
        Assert.True(await mailbox.PublishAsync(first, revision, default));
        var blocked = mailbox.PublishAsync(second, revision, default).AsTask();
        Assert.False(blocked.IsCompleted); // The prior selected/occluded branch never enabled coalescing.

        mailbox.SetCoalescing(true, (pending, incoming) => DueOrdinary(pending) && DueOrdinary(incoming));
        Assert.True(await blocked.WaitAsync(timeout));
        Assert.Equal("decoded_catchup", first.Reason);
        var latest = second;
        for (var index = 2; index < 60; index++)
        {
            var next = new Frame { PtsUs = 1_000_000 + index * 16_667L };
            var publication = mailbox.PublishAsync(next, revision, default);
            Assert.True(publication.IsCompletedSuccessfully);
            Assert.True(await publication);
            Assert.Equal("decoded_catchup", latest.Reason);
            latest = next;
        }
        Assert.Equal(0, heldProof.Releases);
        Assert.Same(latest, mailbox.Take());
        latest.Release("presented");
        heldProof.Release("presented");
    }

    [Theory]
    [InlineData(2_000_001, 2_000_002, false, false, 10_000)]
    [InlineData(1_000_000, 2_000_001, false, false, 10_000)]
    [InlineData(1_000_000, 1_016_667, true, false, 10_000)]
    [InlineData(1_000_000, 1_016_667, false, true, 10_000)]
    [InlineData(1_000_000, 1_016_667, false, false, 110_001)]
    public async Task ManualOcclusionCannotCoalesceFutureProtectedOrStaleClockPictures(
        long pendingPts, long incomingPts, bool protectedPending, bool protectedIncoming, long nowUs)
    {
        var mailbox = Create();
        var clock = new PlayedAudioClock(2_000_000, 10_000, new AudioClockEpoch());
        mailbox.SetCoalescing(true, (left, right) =>
            !left.Protected && !right.Protected &&
            AudioLedVideoTiming.Due(Math.Max(left.PtsUs, right.PtsUs), false, clock, nowUs));
        var pending = new Frame { PtsUs = pendingPts, Protected = protectedPending };
        var incoming = new Frame { PtsUs = incomingPts, Protected = protectedIncoming };
        var revision = mailbox.Revision;
        Assert.True(await mailbox.PublishAsync(pending, revision, default));
        var blocked = mailbox.PublishAsync(incoming, revision, default).AsTask();
        Assert.False(blocked.IsCompleted);
        Assert.Equal(0, pending.Releases);
        Assert.Same(pending, mailbox.Take());
        pending.Release("presented");
        Assert.True(await blocked.WaitAsync(timeout));
        Assert.Same(incoming, mailbox.Take());
        incoming.Release("presented");
    }

    [Fact]
    public async Task ProtectedOccludedRenderRechecksDuePublicationWhenCachedAudioAdvances()
    {
        var mailbox = Create();
        var clock = new PlayedAudioClock(1_000_000, 10_000, new AudioClockEpoch());
        bool DueOrdinary(Frame frame) =>
            !frame.Protected && AudioLedVideoTiming.Due(frame.PtsUs, false, clock, 10_000);
        Func<Frame, Frame, bool> eligible = (left, right) => DueOrdinary(left) && DueOrdinary(right);
        mailbox.SetCoalescing(true, eligible);
        var pending = new Frame { PtsUs = 1_010_000 };
        var incoming = new Frame { PtsUs = 1_020_000 };
        var revision = mailbox.Revision;
        Assert.True(await mailbox.PublishAsync(pending, revision, default));
        var blocked = mailbox.PublishAsync(incoming, revision, default).AsTask();
        Assert.False(blocked.IsCompleted);
        clock = clock with { PtsUs = 1_020_000 };
        mailbox.SetCoalescing(true, eligible);
        Assert.True(await blocked.WaitAsync(timeout));
        Assert.Equal("decoded_catchup", pending.Reason);
        Assert.Same(incoming, mailbox.Take());
        incoming.Release("presented");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PresentationResumeOrRecoveryResetRestoresPacedPublication(bool reset)
    {
        var mailbox = Create();
        mailbox.SetCoalescing(true);
        if (reset) mailbox.Reset("recovery_reset");
        else mailbox.SetCoalescing(false);
        var pending = new Frame();
        var following = new Frame();
        Assert.True(await mailbox.PublishAsync(pending, mailbox.Revision, default));
        var publication = mailbox.PublishAsync(following, mailbox.Revision, default).AsTask();
        Assert.False(publication.IsCompleted);
        Assert.Equal(0, pending.Releases);
        Assert.Same(pending, mailbox.Take());
        pending.Release("presented");
        Assert.True(await publication.WaitAsync(timeout));
        Assert.Same(following, mailbox.Take());
        following.Release("presented");
    }

    [Fact]
    public async Task OcclusionCoalescingReleasesSurfacesOutsideMailboxLock()
    {
        VideoFrameMailbox<Frame>? mailbox = null;
        mailbox = new(() => { }, (frame, reason) =>
        {
            _ = Task.Run(() => mailbox!.HasPending).WaitAsync(timeout).GetAwaiter().GetResult();
            frame.Release(reason);
        });
        mailbox.SetCoalescing(true);
        var first = new Frame();
        var latest = new Frame();
        Assert.True(await mailbox.PublishAsync(first, mailbox.Revision, default));
        Assert.True(await mailbox.PublishAsync(latest, mailbox.Revision, default));
        Assert.Equal("presentation_suspended", first.Reason);
        mailbox.Reset("disposed", close: true);
        Assert.Equal(1, latest.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PacedPublicationRetiresWaitingOwnershipOnResetOrCancellation(bool cancel)
    {
        var mailbox = Create();
        var pending = new Frame();
        var waiting = new Frame();
        var revision = mailbox.Revision;
        Assert.True(await mailbox.PublishAsync(pending, revision, default));
        using var stop = new CancellationTokenSource();
        var publication = mailbox.PublishAsync(waiting, revision, stop.Token).AsTask();
        Assert.False(publication.IsCompleted);
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication.WaitAsync(timeout));
        }
        else
        {
            mailbox.Reset("recovery_reset");
            Assert.False(await publication.WaitAsync(timeout));
        }
        mailbox.Reset("disposed", close: true);
        Assert.Equal(1, pending.Releases);
        Assert.Equal(1, waiting.Releases);
    }

    [Fact]
    public async Task RendererConsumesWhileProducerIsBusyDecodingNextPacket()
    {
        using var wake = new AutoResetEvent(false);
        using var decoding = new ManualResetEventSlim();
        using var finishDecode = new ManualResetEventSlim();
        var decoderGate = new object();
        var mailbox = Create(() => wake.Set());
        var frame = new Frame();
        var producer = Task.Run(() =>
        {
            lock (decoderGate) mailbox.Publish(frame, mailbox.Revision);
            lock (decoderGate)
            {
                decoding.Set();
                Assert.True(finishDecode.Wait(timeout));
            }
        });
        try
        {
            Assert.True(decoding.Wait(timeout));
            var renderer = Task.Run(() =>
            {
                Assert.True(wake.WaitOne(timeout));
                Assert.Same(frame, mailbox.Take());
                Assert.False(finishDecode.IsSet);
                frame.Release("presented");
            });
            await renderer.WaitAsync(timeout);
        }
        finally
        {
            finishDecode.Set();
            await producer.WaitAsync(timeout);
        }
        Assert.Equal(1, frame.Releases);
    }

    [Fact]
    public void BurstKeepsOnlyLatestAndCoalescesWakeWithoutGrowingQueue()
    {
        var wakes = 0;
        var mailbox = Create(() => wakes++);
        var frames = Enumerable.Range(0, 100).Select(_ => new Frame()).ToArray();
        foreach (var frame in frames) Assert.True(mailbox.Publish(frame, mailbox.Revision));
        Assert.Equal(1, wakes);
        Assert.All(frames[..^1], frame => Assert.Equal("pending_replaced", frame.Reason));
        Assert.Same(frames[^1], mailbox.Take());
        Assert.Null(mailbox.Take());
        frames[^1].Release("presented");
        Assert.All(frames, frame => Assert.Equal(1, frame.Releases));
        var next = new Frame();
        mailbox.Publish(next, mailbox.Revision);
        Assert.Equal(2, wakes);
        mailbox.Reset("disposed", close: true);
        Assert.Equal(1, next.Releases);
    }

    [Fact]
    public async Task NotificationAndReplacementReleaseRunOutsideMailboxLock()
    {
        VideoFrameMailbox<Frame>? mailbox = null;
        var notifications = 0;
        mailbox = new VideoFrameMailbox<Frame>(() =>
        {
            Assert.True(Task.Run(() => mailbox!.HasPending).WaitAsync(timeout).GetAwaiter().GetResult());
            notifications++;
        }, (frame, reason) =>
        {
            Assert.True(Task.Run(() => mailbox!.HasPending).WaitAsync(timeout).GetAwaiter().GetResult());
            frame.Release(reason);
        });
        var first = new Frame();
        var second = new Frame();
        await Task.Run(() =>
        {
            mailbox.Publish(first, mailbox.Revision);
            mailbox.Publish(second, mailbox.Revision);
        }).WaitAsync(timeout);
        Assert.Equal(1, notifications);
        Assert.Equal(1, first.Releases);
        Assert.Same(second, mailbox.Take());
        second.Release("presented");
    }

    [Fact]
    public void BusyPresentationReturnsOwnershipWithoutReplacingNewerFrame()
    {
        var mailbox = Create();
        var busy = new Frame();
        mailbox.Publish(busy, mailbox.Revision);
        Assert.Same(busy, mailbox.Take());
        mailbox.Return(busy, mailbox.Revision);
        Assert.Equal(0, busy.Releases);
        Assert.Same(busy, mailbox.Take());
        var latest = new Frame();
        mailbox.Publish(latest, mailbox.Revision);
        mailbox.Return(busy, mailbox.Revision);
        Assert.Equal("pending_replaced", busy.Reason);
        Assert.Same(latest, mailbox.Take());
        latest.Release("presented");
        Assert.Equal(1, busy.Releases);
        Assert.Equal(1, latest.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetOrCancellationRetiresPendingAndRejectsLateDecodeAndReturn(bool cancel)
    {
        using var decoded = new ManualResetEventSlim();
        using var publish = new ManualResetEventSlim();
        var mailbox = Create();
        var revision = mailbox.Revision;
        var inflight = new Frame();
        mailbox.Publish(inflight, revision);
        Assert.Same(inflight, mailbox.Take());
        var pending = new Frame();
        mailbox.Publish(pending, revision);
        var late = new Frame();
        var producer = Task.Run(() =>
        {
            decoded.Set();
            Assert.True(publish.Wait(timeout));
            Assert.False(mailbox.Publish(late, revision));
        });
        try
        {
            Assert.True(decoded.Wait(timeout));
            mailbox.Reset(cancel ? "disposed" : "configuration_reset", close: cancel);
            Assert.Equal(0, inflight.Releases); // The renderer, not reset, owns this reference.
            mailbox.Return(inflight, revision);
        }
        finally
        {
            publish.Set();
            await producer.WaitAsync(timeout);
        }
        Assert.False(mailbox.HasPending);
        Assert.All(new[] { pending, inflight, late }, frame => Assert.Equal(1, frame.Releases));
        var next = new Frame();
        Assert.Equal(!cancel, mailbox.Publish(next, mailbox.Revision));
        mailbox.Reset("disposed", close: true);
        Assert.Equal(1, next.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRedrawRetainsDisplayedOwnershipAndRequestWhileNewFrameCanPublish(bool throws)
    {
        var mailbox = Create();
        var requests = new PresentationRequestState();
        var displayed = new Frame();
        mailbox.Publish(displayed, mailbox.Revision);
        Assert.Same(displayed, mailbox.Take());
        Assert.True(requests.TryRender(HdrVideoFormat.Sdr, _ => true));
        requests.SetViewport(1280, 720, 1, 1);
        var newer = new Frame();
        bool Redraw() => requests.TryRender(HdrVideoFormat.Sdr, _ =>
        {
            mailbox.Publish(newer, mailbox.Revision);
            if (throws) throw new IOException("redraw failure");
            return false;
        });
        if (throws) Assert.Throws<IOException>(() => Redraw());
        else Assert.False(Redraw());
        Assert.True(requests.HasPending);
        Assert.Equal(0, displayed.Releases);
        Assert.Same(newer, mailbox.Take());
        Assert.True(requests.TryRender(HdrVideoFormat.Sdr, _ => true));
        displayed.Release("replaced_displayed");
        newer.Release("disposed");
        Assert.All(new[] { displayed, newer }, frame => Assert.Equal(1, frame.Releases));
    }

    [Fact]
    public void HeldFuturePictureServicesRetainedRedrawWithoutAdmittingOrReplayingTheHeldPicture()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "VideoPlayback.cs.txt"));
        foreach (var marker in new[] { "if (!IsAudioLedFrameDue(frame))", "else if (deadline > observedAt)" })
        {
            var waiting = Block(source, marker);
            Assert.Contains("ServicePendingRedraw();", waiting);
            Assert.True(waiting.IndexOf("ServicePendingRedraw();", StringComparison.Ordinal) <
                waiting.IndexOf("continue;", StringComparison.Ordinal));
        }
        var redraw = Block(source, "private void ServicePendingRedraw()");
        Assert.Contains("presenter.Redraw(lastFrame.Surface)", redraw);
        Assert.DoesNotContain("PresentAdmitted", redraw);
        Assert.DoesNotContain("heldFrame", redraw);
        Assert.DoesNotContain("presentedRecoveryKey", redraw);
        Assert.DoesNotContain("presentedFrame", redraw);
        Assert.DoesNotContain("RecordAudioLedPresentation", redraw);
        var declined = Block(source, "if (!presented)");
        Assert.Contains("continue;", declined);
        Assert.DoesNotContain("RecordAudioLedPresentation", declined);
        Assert.True(source.IndexOf("RecordAudioLedPresentation(frame.AdmissionOwner, admittedClock, frame.Protected);",
            StringComparison.Ordinal) > source.IndexOf(declined, StringComparison.Ordinal) + declined.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedViewportOrHdrRedrawPreservesHeldFutureOwnership(bool hdrChange)
    {
        var mailbox = Create();
        var displayed = new Frame { PtsUs = 900_000, Protected = true };
        var held = new Frame { PtsUs = 1_000_001 };
        var clock = new PlayedAudioClock(1_000_000, 10_000, new AudioClockEpoch());
        mailbox.Publish(displayed, mailbox.Revision);
        Assert.Same(displayed, mailbox.Take());
        mailbox.Publish(held, mailbox.Revision);
        Assert.Same(held, mailbox.Take());
        Assert.False(AudioLedVideoTiming.Due(held.PtsUs, held.Protected, clock, 10_000));
        var requests = new PresentationRequestState();
        var format = new HdrVideoFormat(true);
        Assert.True(requests.TryRender(format, _ => true));
        if (hdrChange) requests.SetDisplayPolicy(HdrDisplayPolicy.FromMonitor(true, 250));
        else requests.SetViewport(1280, 720, 1, 1);
        Assert.True(requests.HasPending);
        Assert.True(requests.TryRender(format, request =>
        {
            if (hdrChange) Assert.True(request.Display.NativeHdr);
            else Assert.Equal((1280, 720), (request.Width, request.Height));
            Assert.Equal(0, held.Releases);
            Assert.False(mailbox.HasPending);
            return true;
        }));
        Assert.False(requests.HasPending);
        Assert.Equal(0, displayed.Releases);
        Assert.Equal(0, held.Releases);
        mailbox.Return(held, mailbox.Revision);
        Assert.Same(held, mailbox.Take());
        displayed.Release("disposed");
        held.Release("disposed");
    }

    [Fact]
    public void ProductionRendererDoesNotAcquireDecoderGateOrUseTryEnterFallback()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "VideoPlayback.cs.txt"));
        var render = source[source.IndexOf("private void RenderFrames()", StringComparison.Ordinal)..
            source.IndexOf("public async ValueTask DisposeAsync()", StringComparison.Ordinal)];
        Assert.DoesNotContain("decoderGate", render);
        Assert.DoesNotContain("TryEnter", render);
        Assert.Contains("lock (renderGate)", render);
        Assert.Contains("heldFrame = mailbox.Take(out heldRevision)", render);
        Assert.Contains("heldFrame is { Protected: false }", render);
        Assert.Contains("replacements < 8", render);
        Assert.Contains("mailbox.TakeIf(", render);
        Assert.Contains("TakeAudioLedSuccessor(obsolete, out var nextRevision)", render);
        Assert.Contains("candidate => videoTimeline.IsPast(candidate.PtsUs, observedAt)", render);
        Assert.Contains("else if (deadline > observedAt)", render);
        Assert.Contains("presenter.Present(frame.Surface)", render);
        Assert.Contains("mailbox.SetCoalescing(presenter.IsOccluded && (!estimatedAudioLed || frame.Protected)", render);
        Assert.Contains("estimatedAudioLed ? CanCoalesceAudioLed : null", render);
        Assert.Contains("presenter.Redraw(lastFrame.Surface)", render);
        Assert.Contains("WaitForRender(token, delay, hasWork && !occluded && !videoSuspended && !sessionStopped &&", render);
        Assert.Contains("presenter.WaitForRender(renderWake, token.WaitHandle, delay, readinessEligible,", render);
        Assert.Contains("wake == 2 ? \"readiness\"", render);
        Assert.DoesNotContain("trace.ReadinessActive\n                ? Wait", render);
        Assert.Contains("trace.ReadinessStage(\"render_gate_wait\"", render);
        Assert.Contains("trace.ReadinessStage(\"mailbox_take\"", render);
        var wait = render[render.IndexOf("private int WaitForRender(", StringComparison.Ordinal)..];
        var traceCall = wait.IndexOf("trace.ReadinessStage(\"render_wait\"", StringComparison.Ordinal);
        Assert.True(traceCall > 0);
        Assert.InRange(wait.IndexOf("if (trace.ReadinessActive)", StringComparison.Ordinal), 0, traceCall - 1);
        var lockedRender = Block(render, "lock (renderGate)");
        Assert.DoesNotContain("audio?.Position", render);
        Assert.DoesNotContain("clock.VideoPresented", render);
        Assert.DoesNotContain("status(", lockedRender);
        Assert.DoesNotContain("diagnosticStatus(", lockedRender);
        Assert.Contains("sample.Revision == mailbox.Revision", render);
        var present = source[source.IndexOf("public async ValueTask PresentAsync", StringComparison.Ordinal)..
            source.IndexOf("private void RenderLoop()", StringComparison.Ordinal)];
        Assert.DoesNotContain("presenter.Present", present);
        Assert.Contains("mailbox.PublishAsync(", present);
        Assert.Contains("clock.AnchorVideo(media.PtsUs)", present);
        Assert.DoesNotContain("clock.CurrentUs", present);
        Assert.Contains("videoTimeline.Anchor(media.PtsUs)", present);
        Assert.True(present.IndexOf("videoTimeline.Anchor(media.PtsUs)", StringComparison.Ordinal) <
            present.IndexOf("decoder.Decode(media)", StringComparison.Ordinal));
    }

    private static string Block(string source, string marker)
    {
        var begin = source.IndexOf('{', source.IndexOf(marker, StringComparison.Ordinal));
        var depth = 1;
        for (var index = begin + 1; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            if (source[index] == '}' && --depth == 0) return source[begin..(index + 1)];
        }
        throw new InvalidOperationException("Unclosed source block.");
    }

    private static VideoFrameMailbox<Frame> Create(Action? notify = null) =>
        new(notify ?? (() => { }), (frame, reason) => frame.Release(reason));

    private sealed class Frame
    {
        public long PtsUs { get; init; }
        public bool Protected { get; init; }
        public int Releases { get; private set; }
        public string? Reason { get; private set; }
        public void Release(string reason)
        {
            Assert.Equal(0, Releases);
            Releases++;
            Reason = reason;
        }
    }
}
