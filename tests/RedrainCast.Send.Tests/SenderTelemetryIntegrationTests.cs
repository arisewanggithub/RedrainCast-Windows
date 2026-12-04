using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SenderTelemetryIntegrationTests
{
    [Fact]
    public async Task StartupFailurePersistsUnsupportedReceiverWithoutErrorText()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-telemetry-");
        try
        {
            var store = new TelemetryFailureReportStore(directory.FullName);
            await using var worker = new TelemetryReportWorker(store);
            var original = new IOException("private window title and credentials must not be retained");
            var source = new Source { PreparationFailure = original };
            var error = await Assert.ThrowsAsync<IOException>(() => new SenderSession(worker).RunAsync(
                new(IPAddress.Loopback, 1, "private target", false), new(EnableAudio: false),
                source, _ => { }, default));
            Assert.Same(original, error.InnerException);
            Assert.True(source.Disposed);
            var payload = await worker.ReadAsync(Assert.Single(await worker.ListAsync()));
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Assert.True(root.GetProperty("final").GetBoolean());
            Assert.Equal((int)TelemetryLocalFailure.Startup, root.GetProperty("localFailure").GetInt32());
            Assert.False(root.GetProperty("receiverComplete").GetBoolean());
            Assert.Equal((int)TelemetryIncompleteReason.Unsupported, root.GetProperty("receiverIncompleteReasons").GetInt32());
            Assert.Equal(0, root.GetProperty("receiver").GetArrayLength());
            Assert.True(root.GetProperty("senderComplete").GetBoolean());
            Assert.True(root.GetProperty("senderCleanupSucceeded").GetBoolean());
            Assert.Equal(root.GetProperty("senderFinalSequence").GetString(),
                root.GetProperty("senderTerminalSequence").GetString());
            var finalPayload = System.Text.Encoding.UTF8.GetBytes(
                root.GetProperty("sender").EnumerateArray().Last()[1].GetRawText());
            var final = SessionTelemetryV2.Parse(finalPayload, TelemetryEndpoint.Sender, negotiated: true);
            Assert.True(final.Final);
            Assert.NotNull(final.FirstFailure);
            Assert.Equal(new long[] { 5, 0 }, final.FirstFailure.Details);
            Assert.True(final.FirstFailure.AtNs <= final.AtNs);
            Assert.DoesNotContain("private", System.Text.Encoding.UTF8.GetString(payload));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CancellationCreatesNoReportButCleanupFailureDoes()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-telemetry-");
        try
        {
            var store = new TelemetryFailureReportStore(directory.FullName);
            await using var worker = new TelemetryReportWorker(store);
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            var endpoint = new ReceiverEndpoint(IPAddress.Loopback, 1, "Test", false);
            await new SenderSession(worker).RunAsync(endpoint, new(EnableAudio: false), new Source(), _ => { }, stop.Token);
            Assert.Empty(await worker.ListAsync());
            var cleanup = new IOException("private cleanup message");
            var error = await Assert.ThrowsAsync<AggregateException>(() => new SenderSession(worker).RunAsync(
                endpoint, new(EnableAudio: false), new Source { DisposalFailure = cleanup }, _ => { }, stop.Token));
            Assert.Same(cleanup, Assert.Single(error.InnerExceptions));
            using var report = JsonDocument.Parse(await worker.ReadAsync(Assert.Single(await worker.ListAsync())));
            Assert.Equal((int)TelemetryLocalFailure.Cleanup, report.RootElement.GetProperty("localFailure").GetInt32());
            Assert.False(report.RootElement.GetProperty("senderComplete").GetBoolean());
            Assert.False(report.RootElement.GetProperty("senderCleanupSucceeded").GetBoolean());
            Assert.Equal((int)TelemetryIncompleteReason.CleanupFailed,
                report.RootElement.GetProperty("senderIncompleteReasons").GetInt32());
            await worker.ClearAsync();
            Assert.Empty(await worker.ListAsync());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CleanupFailureDoesNotReplaceEarlierStartupAnchor()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-telemetry-");
        try
        {
            await using var worker = new TelemetryReportWorker(new(directory.FullName));
            await Assert.ThrowsAsync<AggregateException>(() => new SenderSession(worker).RunAsync(
                new(IPAddress.Loopback, 1, "Test", false), new(EnableAudio: false),
                new Source { PreparationFailure = new IOException("startup"), DisposalFailure = new IOException("cleanup") },
                _ => { }, default));
            using var report = JsonDocument.Parse(await worker.ReadAsync(Assert.Single(await worker.ListAsync())));
            var root = report.RootElement;
            Assert.Equal((int)TelemetryLocalFailure.Startup, root.GetProperty("localFailure").GetInt32());
            Assert.Equal("0", root.GetProperty("senderFirstFailure")[6][1].GetString());
            Assert.False(root.GetProperty("senderCleanupSucceeded").GetBoolean());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ReportStorageOffersReceiverTelemetry()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-telemetry-");
        try
        {
            await using var worker = new TelemetryReportWorker(new(directory.FullName));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var run = new SenderSession(worker).RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false), new(EnableAudio: false),
                new Source(), _ => { }, timeout.Token);
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var hello = await Wire.ReadAsync(peer.GetStream(), timeout.Token);
            Assert.Equal(MessageType.Hello, hello.Type);
            Assert.True(SessionTelemetryV2.Negotiated(hello.Json()));
            await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Reject, 0,
                new { code = "BUSY", message = "Fixture busy" }), timeout.Token);
            await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ClosedStorageWorkerRejectsRatherThanSilentlyDroppingReports()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-telemetry-");
        try
        {
            var worker = new TelemetryReportWorker(new(directory.FullName));
            await worker.DisposeAsync();
            var intake = new ReceiverTelemetryIntake(1, false);
            intake.MarkLocalFailure(TelemetryLocalFailure.Startup, 1);
            await Assert.ThrowsAsync<IOException>(() => worker.PersistAsync(intake, 2));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BlockedReportStorageDoesNotRetainSenderOrPreventTheNextCast()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-storage-retirement-");
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TelemetryFailureReportStore(directory.FullName, () =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Storage fixture was not released.");
            return DateTime.UtcNow;
        });
        var worker = new TelemetryReportWorker(store);
        try
        {
            var sender = new SenderSession(worker);
            var endpoint = new ReceiverEndpoint(IPAddress.Loopback, 1, "Test", false);
            var first = new Source { PreparationFailure = new IOException("first startup") };
            var firstRun = Assert.ThrowsAsync<IOException>(() => sender.RunAsync(endpoint,
                new(EnableAudio: false), first, _ => { }, default));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await firstRun.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(first.Disposed);
            Assert.False(release.IsSet);

            var next = new Source { PreparationFailure = new IOException("next startup") };
            await Assert.ThrowsAsync<IOException>(() => sender.RunAsync(endpoint,
                new(EnableAudio: false), next, _ => { }, default)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(next.Disposed);
            Assert.False(release.IsSet);
        }
        finally
        {
            release.Set();
            await worker.DisposeAsync();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundReportFailureIsObservedOutsideTheSubmissionLock(bool closed)
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-storage-error-");
        try
        {
            var path = Path.Combine(directory.FullName, "not-a-directory");
            await File.WriteAllTextAsync(path, "fixture");
            var submissionGate = new object();
            var failure = new TaskCompletionSource<(Exception Error, bool Inline)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            await using var worker = new TelemetryReportWorker(new(path), error =>
                failure.TrySetResult((error, Monitor.IsEntered(submissionGate))));
            if (closed) await worker.DisposeAsync();
            var intake = new ReceiverTelemetryIntake(42, false);
            intake.MarkLocalFailure(TelemetryLocalFailure.Startup, 1);
            lock (submissionGate)
                worker.PersistInBackground(intake.FinishSnapshot(2)!);
            var observed = await failure.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsAssignableFrom<IOException>(observed.Error);
            Assert.False(observed.Inline);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task StorageWorkerKeepsNewestPendingRevisionAndDrainsBeforeDisposal()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-revisions-");
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clockCalls = 0;
        var store = new TelemetryFailureReportStore(directory.FullName, () =>
        {
            if (Interlocked.Increment(ref clockCalls) == 1)
            {
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Storage fixture was not released.");
            }
            return DateTime.UtcNow;
        });
        var worker = new TelemetryReportWorker(store);
        try
        {
            var intake = new ReceiverTelemetryIntake(42, false);
            intake.MarkLocalPressure(1);
            var initial = intake.TakePendingSnapshot(1)!;
            var window = intake.TakePendingSnapshot(1 + ReceiverTelemetryIntake.PostTriggerWindowNs)!;
            var final = intake.FinishSnapshot(2 + ReceiverTelemetryIntake.PostTriggerWindowNs)!;
            var initialWrite = worker.PersistAsync(initial);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var windowWrite = worker.PersistAsync(window);
            var finalWrite = worker.PersistAsync(final);
            Assert.Equal(TelemetryReportWriteResult.Superseded, await windowWrite);
            release.Set();
            await worker.DisposeAsync();
            Assert.Equal(TelemetryReportWriteResult.Persisted, await initialWrite);
            Assert.Equal(TelemetryReportWriteResult.Persisted, await finalWrite);
            Assert.Equal(new[] { initial.ReportId }, store.List());
            Assert.Equal(final.CopyPayload(), store.Read(initial.ReportId));
        }
        finally
        {
            release.Set();
            await worker.DisposeAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ActiveTelemetryWritesANonsealingRevisionThenUpsertsFinalAfterCleanup()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-sender-revisions-");
        try
        {
            await using var worker = new TelemetryReportWorker(new(directory.FullName));
            var intake = new ReceiverTelemetryIntake(42, true);
            var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false), true, worker);
            var pressure = new TelemetryRow(2, 8, 2, 1, 1, 10, [100, -1, 3, 8, 0]);
            telemetry.AcceptReceiver(new(MessageType.Status, 42, 0, 0, -1, 0,
                SessionTelemetryV2.Serialize(new(1, 1, false, [], [], pressure, null, 0, 0, 0, 0),
                    TelemetryEndpoint.Receiver, true)));
            var id = Assert.Single(await worker.ListAsync());
            using (var initial = JsonDocument.Parse(await worker.ReadAsync(id)))
            {
                Assert.False(initial.RootElement.GetProperty("final").GetBoolean());
                Assert.Equal(0, initial.RootElement.GetProperty("revision").GetInt32());
                Assert.False(initial.RootElement.GetProperty("senderComplete").GetBoolean());
            }
            await telemetry.FinishAsync(true);
            Assert.Equal(new[] { id }, await worker.ListAsync());
            using var final = JsonDocument.Parse(await worker.ReadAsync(id));
            Assert.True(final.RootElement.GetProperty("final").GetBoolean());
            Assert.Equal(2, final.RootElement.GetProperty("revision").GetInt32());
            Assert.False(final.RootElement.GetProperty("windowClosed").GetBoolean());
            Assert.True(final.RootElement.GetProperty("senderComplete").GetBoolean());
            Assert.False(final.RootElement.GetProperty("receiverComplete").GetBoolean());
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class Source : IRecoverableVideoSource
    {
        public Exception? PreparationFailure { get; init; }
        public Exception? DisposalFailure { get; init; }
        public bool Disposed { get; private set; }
        public bool SupportsStreamRecovery => true;
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public int Width => 640;
        public int Height => 360;
        public string EncoderName => "Fixture";
        public ValueTask PrepareAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return PreparationFailure is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
        }
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync(
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            token.ThrowIfCancellationRequested();
            yield break;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return DisposalFailure is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
        }
    }
}
