using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverTelemetryTransactionTests
{
    private static byte[] Periodic(long sequence = 1) => SessionTelemetryV2.Serialize(
        new(sequence, 100, false, [], [], null, null, 0, 0, 0, 0), TelemetryEndpoint.Receiver, true);

    private static ReceiverTelemetryFinal Final() => new(SessionTelemetryV2.Serialize(
        new(1, 100, true, [], [], null, null, 0, 0, 0, 0), TelemetryEndpoint.Receiver, true), 1, true, null);

    [Fact]
    public void OrdinaryQueueLimitsIncludeHeaderAndReleaseCreditsIdempotently()
    {
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None);
        var admissions = Enumerable.Range(0, 64).Select(_ => writer.AdmitOrdinary(4096)).ToArray();
        try
        {
            Assert.Equal((64, 256 * 1024), writer.OrdinaryAdmission);
            var error = Assert.Throws<ProtocolException>(() => writer.AdmitOrdinary(40));
            Assert.Equal("CONGESTION", error.Code);
            admissions[0].Dispose();
            admissions[0].Dispose();
            Assert.Equal((63, 63 * 4096), writer.OrdinaryAdmission);
            using var replacement = writer.AdmitOrdinary(4096);
            Assert.Equal((64, 256 * 1024), writer.OrdinaryAdmission);
        }
        finally { foreach (var admission in admissions) admission.Dispose(); }
        Assert.Equal((0, 0), writer.OrdinaryAdmission);
    }

    [Fact]
    public void ByteLimitRejectsSingleOversizeAndDoesNotConsumeAdmission()
    {
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None);
        Assert.Throws<ProtocolException>(() => writer.AdmitOrdinary(256 * 1024 + 1));
        Assert.Equal((0, 0), writer.OrdinaryAdmission);
        using var maximum = writer.AdmitOrdinary(256 * 1024);
        Assert.Throws<ProtocolException>(() => writer.AdmitOrdinary(40));
        Assert.Equal((1, 256 * 1024), writer.OrdinaryAdmission);
    }

    [Fact]
    public async Task OrdinaryInFlightIsOutsideThe64Message256KiBWaitingQueue()
    {
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None);
        using var inFlight = writer.AdmitOrdinary(256 * 1024);
        await writer.WaitAsync(CancellationToken.None, inFlight);
        Assert.Equal((0, 0), writer.OrdinaryAdmission);
        var queued = Enumerable.Range(0, 64).Select(_ => writer.AdmitOrdinary(4096)).ToArray();
        try
        {
            Assert.Equal((64, 256 * 1024), writer.OrdinaryAdmission);
            Assert.Throws<ProtocolException>(() => writer.AdmitOrdinary(40));
            inFlight.Dispose();
            Assert.Equal((64, 256 * 1024), writer.OrdinaryAdmission);
        }
        finally
        {
            foreach (var admission in queued) admission.Dispose();
            writer.Release();
        }
        Assert.Equal((0, 0), writer.OrdinaryAdmission);
    }

    [Fact]
    public async Task TelemetryPendingAndInFlightSlotsDoNotConsumeFullOrdinaryQueue()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unsent = 0;
        var writes = 0;
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            writes++;
            started.TrySetResult();
            return finished.Task;
        }, _ => { }, () => { }, () => unsent++, CancellationToken.None);
        Assert.True(writer.Offer(Periodic()));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Enumerable.Range(0, 64).Select(_ => writer.AdmitOrdinary(4096)).ToArray();
        try
        {
            Assert.True(writer.Offer(Periodic(2)));
            Assert.True(writer.Offer(Periodic(3)));
            Assert.Equal((64, 256 * 1024), writer.OrdinaryAdmission);
            Assert.Equal(1, writes);
            Assert.Equal(1, unsent);
            var quiesced = writer.Quiesce();
            Assert.False(quiesced.IsCompleted);
            Assert.Equal(2, unsent);
            finished.TrySetResult();
            await quiesced.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, writes);
        }
        finally
        {
            foreach (var admission in queued) admission.Dispose();
            finished.TrySetResult();
            await writer.Quiesce();
        }
    }

    [Fact]
    public async Task ReservedTerminalBypassesOrdinaryQuotaButNotFrameSerialization()
    {
        var finalWritten = false;
        var terminalWritten = false;
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            finalWritten = true;
            return Task.CompletedTask;
        }, _ => { }, () => { }, () => { }, CancellationToken.None);
        var admissions = Enumerable.Range(0, 64).Select(_ => writer.AdmitOrdinary(40)).ToArray();
        try
        {
            Assert.Throws<ProtocolException>(() => writer.AdmitOrdinary(40));
            await writer.WaitAsync(CancellationToken.None);
            var transaction = writer.WriteTerminalAsync(Final(), (_, _) =>
            {
                terminalWritten = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.False(finalWritten);
            Assert.False(terminalWritten);
            Assert.False(transaction.IsCompleted);
            writer.Release();
            var reference = await transaction.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(finalWritten);
            Assert.True(terminalWritten);
            Assert.Equal(1, reference.FinalSequence);
            Assert.Equal((64, 2560), writer.OrdinaryAdmission);
        }
        finally { foreach (var admission in admissions) admission.Dispose(); }
    }

    [Fact]
    public async Task ReservedWaiterPrecedesAlreadyQueuedOrdinaryControl()
    {
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None);
        await writer.WaitAsync(CancellationToken.None);
        var ordinary = writer.WaitAsync(CancellationToken.None);
        var reserved = writer.WaitReservedAsync(CancellationToken.None);
        writer.Release();
        await reserved.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(ordinary.IsCompleted);
        writer.Release();
        await ordinary.WaitAsync(TimeSpan.FromSeconds(5));
        writer.Release();
    }

    [Fact]
    public async Task PreparationReservationBlocksOrdinaryButDoesNotOwnTheFrameLock()
    {
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None);
        var preparation = writer.ReserveTerminal();
        try
        {
            var ordinary = writer.WaitAsync(CancellationToken.None);
            Assert.False(ordinary.IsCompleted);
            await writer.WaitReservedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            writer.Release();
            Assert.False(ordinary.IsCompleted);
            preparation.Dispose();
            await ordinary.WaitAsync(TimeSpan.FromSeconds(5));
            writer.Release();
        }
        finally { preparation.Dispose(); }
    }

    [Fact]
    public async Task QueuedCancellationReleasesAdmissionOnlyWhenItsOwnerFinishes()
    {
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None);
        await writer.WaitAsync(CancellationToken.None);
        var credit = writer.AdmitOrdinary(100);
        try
        {
            using var cancelled = new CancellationTokenSource();
            var queued = writer.WaitAsync(cancelled.Token);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            Assert.Equal((1, 100), writer.OrdinaryAdmission);
            credit.Dispose();
            Assert.Equal((0, 0), writer.OrdinaryAdmission);
        }
        finally
        {
            credit.Dispose();
            writer.Release();
        }
    }

    [Fact]
    public async Task LegacyControlRetainsSharedSemaphoreWaitAndReleaseBehavior()
    {
        using var shared = new SemaphoreSlim(1, 1);
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => { }, CancellationToken.None, shared);
        await shared.WaitAsync();
        var queued = writer.WaitLegacyAsync(CancellationToken.None);
        Assert.False(queued.IsCompleted);
        shared.Release();
        await queued.WaitAsync(TimeSpan.FromSeconds(5));
        writer.Release();
        Assert.Equal(1, shared.CurrentCount);
    }

    [Fact]
    public async Task ScheduledButUnstartedPeriodicIsDiscardedWithoutWaitingForItsWorker()
    {
        Func<Task>? worker = null;
        var writes = 0;
        var unsent = 0;
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        }, _ => { }, () => { }, () => unsent++, CancellationToken.None, schedule: action =>
        {
            worker = action;
        });
        Assert.True(writer.Offer(Periodic()));
        Assert.NotNull(worker);
        var ordinary = writer.WaitAsync(CancellationToken.None);
        Assert.True(ordinary.IsCompletedSuccessfully);
        Assert.Equal(1, unsent);
        Assert.Equal(0, writes);
        writer.Release();
        await worker();
        await writer.Quiesce();
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task RejectedWorkerSchedulingDoesNotLeakTheFrameReservation()
    {
        var unsent = 0;
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.CompletedTask, _ => { }, () => { },
            () => unsent++, CancellationToken.None, schedule: _ => throw new InvalidOperationException("scheduler rejected"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => writer.Offer(Periodic())));
        Assert.Equal(1, unsent);
        await writer.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        writer.Release();
        await writer.Quiesce();
    }

    [Fact]
    public async Task FinalAdmissionCancellationEmitsWriteSkippedWithinOriginalTransaction()
    {
        var finalWritten = false;
        var terminalWritten = false;
        var aborted = false;
        var unsent = 0;
        using var cancelledFinal = new CancellationTokenSource();
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            finalWritten = true;
            return Task.CompletedTask;
        }, _ => { }, () => aborted = true, () => unsent++, CancellationToken.None);
        await writer.WaitAsync(CancellationToken.None);
        var transaction = writer.WriteTerminalAsync(Final(), (reference, _) =>
        {
            Assert.Null(reference.FinalSequence);
            Assert.Equal(TelemetryFinalSkipReason.WriteSkipped, reference.FinalSkipReason);
            Assert.True(reference.CleanupSucceeded);
            terminalWritten = true;
            return Task.CompletedTask;
        }, CancellationToken.None, cancelledFinal.Token);
        cancelledFinal.Cancel();
        writer.Release();
        var actual = await transaction.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(actual.FinalSequence);
        Assert.Equal(TelemetryFinalSkipReason.WriteSkipped, actual.FinalSkipReason);
        Assert.False(finalWritten);
        Assert.True(terminalWritten);
        Assert.False(aborted);
        Assert.Equal(1, unsent);
    }

    [Fact]
    public async Task ExpiredWholeTransactionRecordsUnstartedSkipButCannotClaimTerminalDelivery()
    {
        var writes = 0;
        var aborted = false;
        using var expired = new CancellationTokenSource();
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        }, _ => { }, () => aborted = true, () => { }, CancellationToken.None);
        expired.Cancel();
        var error = await Assert.ThrowsAsync<ReceiverTelemetryFinalWriteSkippedException>(() =>
            writer.WriteTerminalAsync(Final(), (_, _) =>
            {
                writes++;
                return Task.CompletedTask;
            }, expired.Token));
        Assert.Null(error.Terminal.FinalSequence);
        Assert.Equal(TelemetryFinalSkipReason.WriteSkipped, error.Terminal.FinalSkipReason);
        Assert.Equal(0, writes);
        Assert.True(aborted);
    }

    [Fact]
    public async Task StartedPartialFinalFailureAbortsAndDoesNotAppendTerminalOrLaterControl()
    {
        var terminalWritten = false;
        var aborted = false;
        using var writer = new ReceiverTelemetryWriter((_, _) => Task.FromException(new IOException("partial frame")),
            _ => { }, () => aborted = true, () => { }, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteTerminalAsync(Final(), (_, _) =>
        {
            terminalWritten = true;
            return Task.CompletedTask;
        }, CancellationToken.None));
        Assert.True(aborted);
        Assert.False(terminalWritten);
        await Assert.ThrowsAsync<IOException>(() => writer.WaitReservedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task PartialOrdinaryFrameFailureAlsoPreventsFinalAndTerminalAppend()
    {
        var writes = 0;
        var aborted = false;
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        }, _ => { }, () => aborted = true, () => { }, CancellationToken.None);
        await writer.WaitAsync(CancellationToken.None);
        writer.FailStartedFrame();
        writer.Release();
        await Assert.ThrowsAsync<IOException>(() => writer.WriteTerminalAsync(Final(), (_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        }, CancellationToken.None));
        Assert.True(aborted);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task StartedFinalTimeoutNeverUsesSkipFallbackOrAppendsTerminal()
    {
        var terminalWritten = false;
        var aborted = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            started.TrySetResult();
            return pending.Task;
        }, _ => { }, () => aborted = true, () => { }, CancellationToken.None);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var transaction = writer.WriteTerminalAsync(Final(), (_, _) =>
        {
            terminalWritten = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction);
        Assert.IsNotType<ReceiverTelemetryFinalWriteSkippedException>(failure);
        Assert.True(aborted);
        Assert.False(terminalWritten);
        Assert.InRange(watch.Elapsed.TotalMilliseconds, 500, 2000);
        pending.TrySetResult();
    }
}
