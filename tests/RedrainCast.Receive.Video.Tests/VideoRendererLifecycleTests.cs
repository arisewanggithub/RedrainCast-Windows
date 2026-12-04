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
