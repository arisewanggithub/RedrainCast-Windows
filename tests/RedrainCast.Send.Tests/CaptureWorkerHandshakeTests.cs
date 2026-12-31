using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class CaptureWorkerHandshakeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTypedSyncEncoderFailuresProduceTheBoundedWorkerReason(bool wrapped)
    {
        var cause = new VideoSyncEncoderException("Output timestamp did not identify a submitted picture.");
        Exception error = wrapped ? new IOException("Worker wrapper", new AggregateException(cause)) : cause;
        var reason = Assert.IsType<string>(CaptureWorkerHandshake.FailureReason(error));
        Assert.Equal(CaptureWorkerHandshake.VideoSyncFailureReason, reason);
        Assert.True(reason.Length < 128);
        Assert.IsType<VideoSyncEncoderException>(CaptureWorkerHandshake.ReadFailureReason(reason));
        Assert.Null(CaptureWorkerHandshake.FailureReason(new IOException("The selected source closed.")));
        Assert.Null(CaptureWorkerHandshake.FailureReason(new IOException("Private-memory guard exceeded.")));
        Assert.Null(CaptureWorkerHandshake.FailureReason(new TimeoutException("Capture stopped producing video.")));
        Assert.Null(CaptureWorkerHandshake.ReadFailureReason(reason + " untrusted detail"));
        Assert.Null(CaptureWorkerHandshake.ReadFailureReason("Capture worker failed: timestamp"));
    }

    [Fact]
    public void WorkerFailuresUseExplicitReasonRatherThanBlanketSelectedModeClassification()
    {
        var worker = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "WorkerVideoSource.cs.txt"));
        var process = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "ProcessVideoSource.cs.txt"));
        var child = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "CaptureWorker.cs.txt"));
        Assert.DoesNotContain("protected override IOException Failure", worker);
        Assert.Contains("workerFailure.ObserveDiagnostic(line, RequiresStartCommand", process);
        Assert.Contains("throw await WorkerFailureAsync(error)", process);
        Assert.Contains("CaptureWorkerHandshake.FailureReason(error)", child);
        Assert.Contains("CaptureWorkerFailure.RunWithRetirementAsync", child);
        Assert.DoesNotContain("VideoSyncEncoderException", worker);
    }

    [Fact]
    public async Task TypedMarkerAfterWatchdogCancellationSurvivesNaturalDiagnosticRetirement()
    {
        var failures = new CaptureWorkerFailure();
        var watchdog = new TimeoutException("Capture watchdog fired before native retirement.");
        failures.RecordResource(watchdog);
        var diagnostics = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledRead = new OperationCanceledException("Watchdog canceled the packet read.");
        var retirement = failures.AfterRetirementAsync(canceledRead, diagnostics.Task);

        Assert.True(failures.RecordReason(CaptureWorkerHandshake.VideoSyncFailureReason));
        diagnostics.TrySetResult();
        var resolved = Assert.IsType<AggregateException>(failures.Resolve(await retirement));

        Assert.True(VideoSyncEncoderException.Contains(resolved));
        Assert.Contains(watchdog, resolved.Flatten().InnerExceptions);
        Assert.Contains(canceledRead, resolved.Flatten().InnerExceptions);
        Assert.Same(watchdog, failures.Resource);
    }

    [Fact]
    public async Task WorkerReportsTypedPrimaryBeforeCleanupAndAggregatesBothFailures()
    {
        var order = new List<string>();
        var primary = new VideoSyncEncoderException("Native output identity failed.");
        var cleanup = new IOException("Hardware encoder cleanup failed.");
        var result = await Assert.ThrowsAsync<AggregateException>(() =>
            CaptureWorkerFailure.RunWithRetirementAsync(
                () => { order.Add("primary"); return Task.FromException(primary); },
                () => { order.Add("cleanup"); return ValueTask.FromException(cleanup); },
                reason => order.Add(reason)));

        Assert.Equal(new[] { "primary", CaptureWorkerHandshake.VideoSyncFailureReason, "cleanup" }, order);
        Assert.Same(primary, result.InnerExceptions[0]);
        Assert.Same(cleanup, result.InnerExceptions[1]);
        Assert.True(VideoSyncEncoderException.Contains(result));
    }

    [Fact]
    public async Task LateMarkerAndFaultedStderrCannotMaskEofOrCleanup()
    {
        var failures = new CaptureWorkerFailure();
        var eof = new EndOfStreamException("Worker packet pipe closed.");
        var observer = new IOException("Diagnostic observer failed.");
        var readerFailure = new IOException("Diagnostic pipe reader failed.");
        var cleanup = new IOException("Shutdown diagnostic drain failed.");
        failures.ObserveDiagnostic(CaptureWorkerHandshake.VideoSyncFailureReason, true, () => throw observer);

        var retired = await failures.AfterRetirementAsync(eof, Task.FromException(readerFailure));
        var result = Assert.IsType<AggregateException>(failures.ResolveCleanup(failures.Resolve(retired), cleanup));

        Assert.True(VideoSyncEncoderException.Contains(result));
        var causes = result.Flatten().InnerExceptions;
        Assert.Contains(eof, causes);
        Assert.Contains(observer, causes);
        Assert.Contains(readerFailure, causes);
        Assert.Contains(cleanup, causes);
    }

    [Fact]
    public async Task EarlierOrdinaryDiagnosticObserverFailureDoesNotPreventLaterMarkerOrEof()
    {
        var failures = new CaptureWorkerFailure();
        var observer = new IOException("Observer failed on an ordinary bootstrap line.");
        failures.ObserveDiagnostic("Capture worker bootstrap: source opened.", true, () => throw observer);
        var laterCallbacks = 0;
        failures.ObserveDiagnostic(CaptureWorkerHandshake.VideoSyncFailureReason, true, () => laterCallbacks++);
        var eof = new EndOfStreamException("Worker naturally reached EOF after its reason.");

        var retired = await failures.AfterRetirementAsync(eof, Task.CompletedTask);
        var result = Assert.IsType<AggregateException>(failures.ResolveRetirement(retired, null));

        Assert.True(VideoSyncEncoderException.Contains(result));
        Assert.Contains(observer, result.Flatten().InnerExceptions);
        Assert.Contains(eof, result.Flatten().InnerExceptions);
        Assert.Equal(0, laterCallbacks);
        Assert.Same(result, failures.ResolveRetirement(result, null));
    }

    [Fact]
    public async Task TypedCaptureChannelPrimarySurvivesReporterAndBothFinalDiagnosticFailures()
    {
        var primary = new VideoSyncEncoderException("Capture channel output identity failed.");
        var reporter = new IOException("Memory/progress reporter failed.");
        var videoObserver = new IOException("Final video diagnostic failed.");
        var memoryObserver = new IOException("Final memory diagnostic failed.");
        var finalObservers = 0;
        var result = Assert.IsType<AggregateException>(await CaptureWorkerFailure.FinishCaptureAsync(primary,
            Task.WhenAll(Task.CompletedTask, Task.FromException(reporter)),
            () => { finalObservers++; throw videoObserver; },
            () => { finalObservers++; throw memoryObserver; }));

        Assert.True(VideoSyncEncoderException.Contains(result));
        var causes = result.Flatten().InnerExceptions;
        Assert.Contains(primary, causes);
        Assert.Contains(reporter, causes);
        Assert.Contains(videoObserver, causes);
        Assert.Contains(memoryObserver, causes);
        Assert.Equal(2, finalObservers);
        Assert.Same(primary, await CaptureWorkerFailure.FinishCaptureAsync(primary, Task.CompletedTask));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReporterCancellationCannotHideLaterCaptureWorkerFailure(bool typed)
    {
        using var stop = new CancellationTokenSource();
        var signals = Channel.CreateUnbounded<bool>();
        var releaseReporter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception captureFailure = typed
            ? new VideoSyncEncoderException("Capture timestamp validation failed after reporter cancellation.")
            : new IOException("Capture source closed after reporter cancellation.");
        var reporterFailure = new IOException("Memory/progress reporter failed.");
        async Task CaptureAsync()
        {
            await releaseCapture.Task;
            CaptureWorkerFailure.CompleteCapture(signals.Writer, captureFailure);
        }
        async Task ReportAsync()
        {
            await releaseReporter.Task;
            stop.Cancel();
            throw reporterFailure;
        }
        var capture = CaptureAsync();
        var reporter = ReportAsync();
        await using var notifications = signals.Reader.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        var read = notifications.MoveNextAsync().AsTask();
        releaseReporter.SetResult();
        var canceledRead = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.False(capture.IsCompleted);

        var retirement = CaptureWorkerFailure.FinishCaptureAsync(canceledRead, Task.WhenAll(capture, reporter));
        Assert.False(retirement.IsCompleted);
        releaseCapture.SetResult();
        var result = Assert.IsType<AggregateException>(await retirement);
        var causes = result.Flatten().InnerExceptions;
        Assert.Equal(typed, VideoSyncEncoderException.Contains(result));
        Assert.Single(causes, error => ReferenceEquals(error, captureFailure));
        Assert.Single(causes, error => ReferenceEquals(error, reporterFailure));
        Assert.Single(causes, error => ReferenceEquals(error, canceledRead));
    }

    [Fact]
    public async Task CaptureWorkerJoinDeduplicatesChannelFailureAndPreservesNormalStop()
    {
        var captureFailure = new VideoSyncEncoderException("Channel and worker share the same capture failure.");
        Assert.Same(captureFailure, await CaptureWorkerFailure.FinishCaptureAsync(captureFailure,
            Task.FromException(captureFailure)));
        var retired = await Assert.ThrowsAsync<VideoSyncEncoderException>(() =>
            CaptureWorkerFailure.RunWithRetirementAsync(() => Task.FromException(captureFailure),
                () => ValueTask.FromException(captureFailure), _ => { }));
        Assert.Same(captureFailure, retired);
        var observer = new IOException("Capture failure observer also failed.");
        var workerFailure = new AggregateException(captureFailure, observer);
        var readFailure = new OperationCanceledException("Reporter canceled the channel first.");
        var reconciled = Assert.IsType<AggregateException>(await CaptureWorkerFailure.FinishCaptureAsync(readFailure,
            Task.FromException(workerFailure)));
        var disposed = await Assert.ThrowsAsync<AggregateException>(() =>
            CaptureWorkerFailure.RunWithRetirementAsync(() => Task.FromException(reconciled),
                () => ValueTask.FromException(workerFailure), _ => { }));
        Assert.Same(reconciled, disposed);
        Assert.Single(disposed.Flatten().InnerExceptions, error => ReferenceEquals(error, captureFailure));
        Assert.Single(disposed.Flatten().InnerExceptions, error => ReferenceEquals(error, observer));

        using var stop = new CancellationTokenSource();
        var signals = Channel.CreateUnbounded<bool>();
        await using var notifications = signals.Reader.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        var read = notifications.MoveNextAsync().AsTask();
        stop.Cancel();
        var canceledRead = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        CaptureWorkerFailure.CompleteCapture(signals.Writer, null);
        Assert.Same(canceledRead, await CaptureWorkerFailure.FinishCaptureAsync(canceledRead, Task.CompletedTask));
        Assert.Null(await CaptureWorkerFailure.FinishCaptureAsync(null, Task.CompletedTask));
    }

    [Fact]
    public async Task LateMarkerDuringSuccessfulForcedRetirementReconcilesGenericPrimaryWithoutDuplicatingCauses()
    {
        var failures = new CaptureWorkerFailure();
        var watchdog = new TimeoutException("Watchdog canceled the initial read.");
        failures.RecordResource(watchdog);
        var initial = failures.Resolve(new OperationCanceledException("Read canceled before marker."));
        Assert.False(VideoSyncEncoderException.Contains(initial));
        var retired = await Assert.ThrowsAsync<AggregateException>(() =>
            CaptureWorkerFailure.RunWithRetirementAsync(() => Task.FromException(initial),
                () =>
                {
                    Assert.True(failures.RecordReason(CaptureWorkerHandshake.VideoSyncFailureReason));
                    return ValueTask.CompletedTask;
                }, _ => throw new InvalidOperationException("Initial generic failure must not emit a typed reason.")));

        var final = Assert.IsType<AggregateException>(failures.ResolveRetirement(retired, null));

        Assert.True(VideoSyncEncoderException.Contains(final));
        Assert.Single(final.Flatten().InnerExceptions, error => ReferenceEquals(error, watchdog));
        Assert.Same(final, failures.ResolveRetirement(final, null));
        var normal = new CaptureWorkerFailure();
        var stop = new OperationCanceledException("Normal user stop.");
        Assert.Same(stop, normal.ResolveRetirement(stop, null));
        Assert.Null(normal.ResolveRetirement(null, null));
    }

    [Theory]
    [InlineData("Capture source closed.")]
    [InlineData("CONGESTION: video consumer is not keeping up.")]
    public async Task OrdinaryCaptureAndQueueFailuresRemainUntypedThroughWorkerRetirement(string detail)
    {
        var primary = new IOException(detail);
        var reports = new List<string>();
        var observed = 0;
        var classified = CaptureWorkerFailure.ObserveCaptureFailure(primary, () => observed++);
        var result = await Assert.ThrowsAsync<IOException>(() =>
            CaptureWorkerFailure.RunWithRetirementAsync(() => Task.FromException(classified),
                () => ValueTask.CompletedTask, reports.Add));
        Assert.Same(primary, result);
        Assert.False(VideoSyncEncoderException.Contains(result));
        Assert.Equal(1, observed);
        Assert.Empty(reports);
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "WindowsVideoSource.cs.txt"));
        Assert.DoesNotContain("WGC capture/encoder could not preserve selected-sync video", source);
        Assert.Contains("CaptureWorkerFailure.ObserveCaptureFailure(error", source);
    }

    [Fact]
    public void PreparationRequiresExplicitOptInBeforeAnySourceInitialization()
    {
        string[] metadata = ["1", "window", "{}", "640", "360", "123", "456"];
        Assert.Throws<ProtocolException>(() => CaptureWorkerHandshake.MetadataArguments(metadata));
        Assert.Throws<ProtocolException>(() => CaptureWorkerHandshake.MetadataArguments(["wrong", .. metadata]));
        Assert.Throws<ProtocolException>(() => CaptureWorkerHandshake.MetadataArguments(["--prepare", .. metadata]));
        Assert.Equal(metadata, CaptureWorkerHandshake.MetadataArguments([CaptureWorkerHandshake.PreparationArgument, .. metadata]));
    }

    [Theory]
    [InlineData(640, false)]
    [InlineData(1280, true)]
    public async Task ReadyContainsOnlyMetadataAndLeavesInitialCsdForAfterStart(int proposedWidth, bool original)
    {
        using var stream = new MemoryStream();
        await CaptureWorkerHandshake.WriteReadyAsync(stream, 640, 360, "h264", default);
        Assert.Equal(16, stream.Length);
        await new PacketPipeWriter(stream, 640, 360).WriteAsync(new([4, 5], 12345, [1, 2, 3]), default);
        stream.Position = 0;
        var (width, height) = await CaptureWorkerHandshake.ReadReadyAsync(stream, proposedWidth, 360, "h264", default,
            allowDifferentDimensions: original);
        Assert.Equal((640, 360), (width, height));
        Assert.Equal(16, stream.Position);
        var reader = new FfmpegPacketReader(stream, width, height);
        await reader.InitializeAsync(default);
        var frame = await reader.ReadAsync(default);
        Assert.Equal(12345, frame.PtsUs);
        Assert.Equal(new byte[] { 1, 2, 3 }, frame.Configuration);
        Assert.Equal(new byte[] { 4, 5 }, frame.Data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WrongRevisionOrRasterFailsBeforeStart(bool revision)
    {
        using var stream = new MemoryStream();
        await CaptureWorkerHandshake.WriteReadyAsync(stream, 640, 360, "h264", default);
        if (revision) stream.GetBuffer()[3] = (byte)'1';
        stream.Position = 0;
        await Assert.ThrowsAsync<ProtocolException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream, revision ? 640 : 638, 360, "h264", default));
    }

    [Theory]
    [InlineData(639, "h264")]
    [InlineData(3842, "h264")]
    [InlineData(640, "h265")]
    public async Task OriginalReadyCannotChangeCodecOrUseAnInvalidRaster(int width, string codec)
    {
        using var stream = new MemoryStream();
        await CaptureWorkerHandshake.WriteReadyAsync(stream, 640, 360, codec, default);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(stream.GetBuffer().AsSpan(4), width);
        stream.Position = 0;
        await Assert.ThrowsAsync<ProtocolException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream, 1280, 720, "h264", default, allowDifferentDimensions: true));
    }

    [Fact]
    public async Task TruncatedReadyCannotBeMistakenForSuccessfulPreparation()
    {
        using var stream = new MemoryStream("RCW2"u8.ToArray());
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream, 640, 360, "h264", default));
    }

    [Fact]
    public async Task CancellationPreventsReady()
    {
        using var stream = new MemoryStream();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream, 640, 360, "h264", stop.Token));
    }

    [Theory]
    [InlineData(639, 360)]
    [InlineData(640, 0)]
    public async Task InvalidMetadataCannotAdvertiseReadiness(int width, int height)
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<ProtocolException>(() =>
            CaptureWorkerHandshake.WriteReadyAsync(stream, width, height, "h264", default));
        Assert.Equal(0, stream.Length);
    }

    [Theory]
    [InlineData("h265")]
    [InlineData("av1")]
    public async Task ChangedCodecIsRejectedBeforeStart(string codec)
    {
        using var stream = new MemoryStream();
        await CaptureWorkerHandshake.WriteReadyAsync(stream, 640, 360, codec, default);
        stream.Position = 0;
        await Assert.ThrowsAsync<ProtocolException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream, 640, 360, "h264", default));
    }

    [Theory]
    [InlineData("RCW1")]
    [InlineData("RCF1")]
    public async Task OldHelperIsRejectedFromItsPrefixWithoutWaitingForMoreBytes(string prefix)
    {
        using var stream = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(prefix));
        await Assert.ThrowsAsync<ProtocolException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream, 640, 360, "h264", default));
        Assert.Equal(4, stream.Position);
    }

    [Fact]
    public async Task UnknownCodecProducesNoReadyHeader()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<ProtocolException>(() =>
            CaptureWorkerHandshake.WriteReadyAsync(stream, 640, 360, "unknown", default));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public async Task MissingReadyTimesOutWhileTheWorkerPipeRemainsOpen()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var stream = await listener.AcceptTcpClientAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CaptureWorkerHandshake.ReadReadyAsync(stream.GetStream(), 640, 360, "h264", deadline.Token));
        Assert.True(peer.Connected);
    }
}
