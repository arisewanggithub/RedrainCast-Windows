using RedrainCast.Protocol;

namespace RedrainCast.Receive.Core;

/// <summary>
/// A separate replaceable telemetry slot sharing the existing control-frame lock.
/// Ordinary control waiters always precede pending telemetry; started frames are not preempted.
/// </summary>
internal sealed class ReceiverTelemetryWriter : IDisposable
{
    private readonly SemaphoreSlim writer;
    private readonly bool ownsWriter;
    private readonly object gate = new();
    private readonly Func<byte[], CancellationToken, Task> write;
    private readonly Action<Exception> failed;
    private readonly Action abort;
    private readonly Action unsent;
    private readonly CancellationToken lifetime;
    private byte[]? pending;
    private Task flight = Task.CompletedTask;
    private sealed class PeriodicWrite(byte[] payload)
    {
        public byte[] Payload { get; } = payload;
        public bool Started;
        public bool Abandoned;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private PeriodicWrite? periodic;
    private TaskCompletionSource changed = NewSignal();
    private readonly Action<Func<Task>> schedule;
    private int ordinaryWaiters;
    private int reservedWaiters;
    private int admittedMessages;
    private int admittedBytes;
    internal const int MaximumOrdinaryMessages = 64;
    internal const int MaximumOrdinaryBytes = 256 * 1024;
    private bool quiesced;
    private bool broken;
    private bool disposed;

    public ReceiverTelemetryWriter(Func<byte[], CancellationToken, Task> write,
        Action<Exception> failed, Action abort, Action unsent, CancellationToken lifetime,
        SemaphoreSlim? sharedWriter = null, Action<Func<Task>>? schedule = null)
    {
        writer = sharedWriter ?? new SemaphoreSlim(1, 1);
        ownsWriter = sharedWriter is null;
        this.write = write;
        this.failed = failed;
        this.abort = abort;
        this.unsent = unsent;
        this.lifetime = lifetime;
        this.schedule = schedule ?? (action => { _ = Task.Run(action); });
    }

    internal (int Messages, int Bytes) OrdinaryAdmission
    {
        get { lock (gate) return (admittedMessages, admittedBytes); }
    }

    public Admission AdmitOrdinary(int frameBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameBytes, 40);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (broken) throw new IOException("Control writer is unusable.");
            if (admittedMessages >= MaximumOrdinaryMessages || frameBytes > MaximumOrdinaryBytes - admittedBytes)
                throw new ProtocolException("Receiver ordinary control queue exceeds 64 messages or 256 KiB.", "CONGESTION");
            admittedMessages++;
            admittedBytes += frameBytes;
            return new Admission(this, frameBytes);
        }
    }

    internal sealed class Admission(ReceiverTelemetryWriter owner, int bytes) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            lock (owner.gate)
            {
                owner.admittedMessages--;
                owner.admittedBytes -= bytes;
            }
        }
    }

    public Task WaitAsync(CancellationToken token, Admission? admission = null) =>
        AcquireAsync(token, reserved: false, admission);
    public Task WaitReservedAsync(CancellationToken token) => AcquireAsync(token, reserved: true);

    public async Task WaitLegacyAsync(CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ordinaryWaiters++;
        }
        try
        {
            await writer.WaitAsync(token);
            lock (gate)
            {
                if (!broken) return;
                writer.Release();
                throw new IOException("Control writer is unusable.");
            }
        }
        finally
        {
            lock (gate)
            {
                ordinaryWaiters--;
                SignalChanged();
                StartPending();
            }
        }
    }

    public IDisposable ReserveTerminal()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (broken) throw new IOException("Control writer is unusable.");
            reservedWaiters++;
            _ = Quiesce();
            return new TerminalReservation(this);
        }
    }

    private sealed class TerminalReservation(ReceiverTelemetryWriter owner) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            lock (owner.gate)
            {
                owner.reservedWaiters--;
                owner.SignalChanged();
                owner.StartPending();
            }
        }
    }

    private async Task AcquireAsync(CancellationToken token, bool reserved, Admission? admission = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (reserved) reservedWaiters++;
            else ordinaryWaiters++;
            AbandonUnstartedPeriodic();
        }
        try
        {
            while (true)
            {
                Task available;
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (broken) throw new IOException("Control writer is unusable.");
                    if ((reserved || reservedWaiters == 0) && writer.Wait(0))
                    {
                        admission?.Dispose();
                        return;
                    }
                    available = changed.Task;
                }
                await available.WaitAsync(token);
            }
        }
        finally
        {
            lock (gate)
            {
                if (reserved) reservedWaiters--;
                else ordinaryWaiters--;
                SignalChanged();
                StartPending();
            }
        }
    }

    public void Release()
    {
        lock (gate)
        {
            writer.Release();
            SignalChanged();
            StartPending();
        }
    }

    public void FailStartedFrame()
    {
        lock (gate)
        {
            broken = true;
            if (pending is not null) { pending = null; unsent(); }
            SignalChanged();
        }
        abort();
    }

    public bool Offer(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length > SessionTelemetryV2.MaximumBatchBytes)
            throw new ArgumentException("Telemetry publication exceeds 8192 bytes.", nameof(payload));
        var copy = (byte[])payload.Clone();
        var parsed = SessionTelemetryV2.Parse(copy, TelemetryEndpoint.Receiver, true);
        if (parsed.Final) throw new ArgumentException("Final telemetry cannot use the periodic slot.", nameof(payload));
        lock (gate)
        {
            if (quiesced || broken || disposed || lifetime.IsCancellationRequested)
            {
                unsent();
                return false;
            }
            if (pending is not null) unsent();
            pending = copy;
            StartPending();
            return true;
        }
    }

    public Task Quiesce()
    {
        lock (gate)
        {
            quiesced = true;
            if (pending is not null)
            {
                pending = null;
                unsent();
            }
            AbandonUnstartedPeriodic();
            return flight;
        }
    }

    private void StartPending()
    {
        if (pending is null || ordinaryWaiters != 0 || reservedWaiters != 0 ||
            quiesced || broken || disposed || !writer.Wait(0)) return;
        var payload = pending;
        pending = null;
        var item = new PeriodicWrite(payload);
        periodic = item;
        flight = item.Finished.Task;
        // Scheduling and actual frame start are distinct; priority control can abandon this reservation.
        try { schedule(() => WritePeriodicAsync(item)); }
        catch
        {
            AbandonUnstartedPeriodic();
            throw;
        }
    }

    private void AbandonUnstartedPeriodic()
    {
        if (periodic is not { Started: false, Abandoned: false } item) return;
        item.Abandoned = true;
        periodic = null;
        unsent();
        writer.Release();
        item.Finished.TrySetResult();
        SignalChanged();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void SignalChanged()
    {
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
    }

    private async Task WritePeriodicAsync(PeriodicWrite item)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Task sending;
            lock (gate)
            {
                if (item.Abandoned) return;
                timeout.Token.ThrowIfCancellationRequested();
                item.Started = true;
            }
            sending = write(item.Payload, timeout.Token);
            await sending.WaitAsync(timeout.Token);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                broken = true;
                unsent();
                if (pending is not null) { pending = null; unsent(); }
            }
            // The frame may be partial. No terminal may follow it on this transport.
            abort();
            failed(error);
        }
        finally
        {
            lock (gate)
            {
                if (!item.Abandoned)
                {
                    periodic = null;
                    writer.Release();
                    SignalChanged();
                    StartPending();
                }
                item.Finished.TrySetResult();
            }
        }
    }

    public async Task<TelemetryTerminal> WriteTerminalAsync(ReceiverTelemetryFinal final,
        Func<TelemetryTerminal, CancellationToken, Task> terminal, CancellationToken teardown,
        CancellationToken finalAdmissionCancellation = default)
    {
        var finalPayload = final.Payload is { } source ? (byte[])source.Clone() : null;
        if (finalPayload is { } payload)
        {
            var parsed = SessionTelemetryV2.Parse(payload, TelemetryEndpoint.Receiver, true);
            if (!parsed.Final || parsed.Sequence != final.Sequence || final.SkipReason is not null)
                throw new ArgumentException("Final payload and terminal reference disagree.", nameof(final));
        }
        else if (final.Sequence is not null || final.SkipReason is null)
            throw new ArgumentException("Skipped final requires a typed reason and no sequence.", nameof(final));
        return await WriteTerminalTransactionAsync(finalPayload,
            new(final.Sequence, final.CleanupSucceeded, final.SkipReason), terminal, teardown, finalAdmissionCancellation);
    }

    public Task WriteTerminalReferenceAsync(TelemetryTerminal reference,
        Func<TelemetryTerminal, CancellationToken, Task> terminal, CancellationToken teardown)
    {
        if (reference.CleanupSucceeded is null || reference.FinalSequence is <= 0 ||
            reference.FinalSequence is not null && reference.FinalSkipReason is not null)
            throw new ArgumentException("Invalid terminal telemetry reference.", nameof(reference));
        return WriteTerminalTransactionAsync(null, reference, terminal, teardown, default);
    }

    private async Task<TelemetryTerminal> WriteTerminalTransactionAsync(byte[]? finalPayload, TelemetryTerminal reference,
        Func<TelemetryTerminal, CancellationToken, Task> terminal, CancellationToken teardown,
        CancellationToken finalAdmissionCancellation)
    {
        using var reservation = ReserveTerminal();
        using var transaction = CancellationTokenSource.CreateLinkedTokenSource(teardown, lifetime);
        transaction.CancelAfter(TimeSpan.FromMilliseconds(750));
        var acquired = false;
        var started = false;
        try
        {
            var retiringPeriodic = Quiesce();
            using var finalAdmission = CancellationTokenSource.CreateLinkedTokenSource(
                transaction.Token, finalAdmissionCancellation);
            if (finalPayload is not null)
            {
                try
                {
                    await retiringPeriodic.WaitAsync(finalAdmission.Token);
                    await WaitReservedAsync(finalAdmission.Token);
                    acquired = true;
                }
                catch (OperationCanceledException) when (!transaction.IsCancellationRequested &&
                    finalAdmissionCancellation.IsCancellationRequested)
                {
                    unsent();
                    reference = new(null, reference.CleanupSucceeded, TelemetryFinalSkipReason.WriteSkipped);
                    finalPayload = null;
                }
            }
            if (!acquired)
            {
                await retiringPeriodic.WaitAsync(transaction.Token);
                await WaitReservedAsync(transaction.Token);
            }
            acquired = true;
            lock (gate)
                if (broken) throw new IOException("Telemetry control writer is unusable.");
            if (finalPayload is not null && finalAdmissionCancellation.IsCancellationRequested)
            {
                unsent();
                reference = new(null, reference.CleanupSucceeded, TelemetryFinalSkipReason.WriteSkipped);
                finalPayload = null;
            }
            if (finalPayload is not null)
            {
                transaction.Token.ThrowIfCancellationRequested();
                started = true;
                await write(finalPayload, transaction.Token).WaitAsync(transaction.Token);
            }
            transaction.Token.ThrowIfCancellationRequested();
            await terminal(reference, transaction.Token)
                .WaitAsync(transaction.Token);
            return reference;
        }
        catch (OperationCanceledException error) when (!started && finalPayload is not null)
        {
            unsent();
            lock (gate) broken = true;
            abort();
            // At an expired transaction deadline there is no allowance to send another frame.
            // Preserve the typed skipped outcome without claiming terminal delivery.
            throw new ReceiverTelemetryFinalWriteSkippedException(reference.CleanupSucceeded, error);
        }
        catch
        {
            lock (gate) broken = true;
            abort();
            throw;
        }
        finally { if (acquired) Release(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (!flight.IsCompleted || ordinaryWaiters != 0 || reservedWaiters != 0 ||
                admittedMessages != 0 || writer.CurrentCount != 1)
                throw new InvalidOperationException("Control writer must retire before disposal.");
            disposed = true;
            quiesced = true;
            if (pending is not null) { pending = null; unsent(); }
            if (ownsWriter) writer.Dispose();
        }
    }
}

internal sealed class ReceiverTelemetryFinalWriteSkippedException(bool? cleanupSucceeded, OperationCanceledException error)
    : OperationCanceledException("Final telemetry did not start before the terminal transaction deadline.", error)
{
    public TelemetryTerminal Terminal { get; } = new(null, cleanupSucceeded, TelemetryFinalSkipReason.WriteSkipped);
}

/// <summary>
/// Seals only after resource retirement is proven. Preparation and transmission budgets
/// are slices of the caller's anchored teardown deadline, never extensions to it.
/// </summary>
internal sealed record ReceiverTelemetryFinal(byte[]? Payload, long? Sequence, bool CleanupSucceeded,
    TelemetryFinalSkipReason? SkipReason)
{
    public static async Task<ReceiverTelemetryFinal> PrepareAsync(ReceiverTelemetryCollector collector,
        bool resourcesRetired, bool cleanupSucceeded, CancellationToken teardown, Action<Exception> failed,
        Action<ReceiverTelemetryPreparationTimeout> preparationTimeout, Task? publicationStopped = null)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var phase = (int)ReceiverTelemetryPreparationPhase.NotStarted;
        var quiesced = collector.Quiesce();
        if (!resourcesRetired)
            return new(null, null, false, TelemetryFinalSkipReason.Unavailable);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(teardown);
        preparation.CancelAfter(TimeSpan.FromMilliseconds(250));
        var token = preparation.Token;
        try
        {
            Volatile.Write(ref phase, (int)ReceiverTelemetryPreparationPhase.Queued);
            var result = await Task.Run(async () =>
            {
                Volatile.Write(ref phase, (int)ReceiverTelemetryPreparationPhase.Quiescing);
                if (publicationStopped is not null) await publicationStopped.WaitAsync(token);
                await quiesced.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                Volatile.Write(ref phase, (int)ReceiverTelemetryPreparationPhase.Publishing);
                var payload = collector.Publish(final: true);
                Volatile.Write(ref phase, (int)ReceiverTelemetryPreparationPhase.Validating);
                var batch = SessionTelemetryV2.Parse(payload, TelemetryEndpoint.Receiver, true);
                token.ThrowIfCancellationRequested();
                Volatile.Write(ref phase, (int)ReceiverTelemetryPreparationPhase.Complete);
                return new ReceiverTelemetryFinal(payload, batch.Sequence, cleanupSucceeded, null);
            }, token).WaitAsync(token);
            return result;
        }
        catch (OperationCanceledException) when (preparation.IsCancellationRequested)
        {
            preparationTimeout(new((ReceiverTelemetryPreparationPhase)Volatile.Read(ref phase),
                System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).Ticks * 100, collector.ActiveProducers));
            return new(null, null, cleanupSucceeded, TelemetryFinalSkipReason.PreparationTimeout);
        }
        catch (Exception error)
        {
            failed(error);
            return new(null, null, cleanupSucceeded, TelemetryFinalSkipReason.PreparationFailed);
        }
    }

    internal enum ReceiverTelemetryPreparationPhase { NotStarted, Queued, Quiescing, Publishing, Validating, Complete }

    internal sealed record ReceiverTelemetryPreparationTimeout(ReceiverTelemetryPreparationPhase Phase,
        long ElapsedNs, int ActiveProducers)
    {
        public string Diagnostic => $"TELEMETRY_FINAL_PREPARATION_TIMEOUT phase={Phase switch
        {
            ReceiverTelemetryPreparationPhase.NotStarted => "NOT_STARTED",
            ReceiverTelemetryPreparationPhase.Queued => "QUEUED",
            ReceiverTelemetryPreparationPhase.Quiescing => "QUIESCING",
            ReceiverTelemetryPreparationPhase.Publishing => "PUBLISHING",
            ReceiverTelemetryPreparationPhase.Validating => "VALIDATING",
            ReceiverTelemetryPreparationPhase.Complete => "COMPLETE",
            _ => throw new InvalidOperationException("Invalid telemetry preparation phase.")
        }} elapsedNs={ElapsedNs} activeProducers={ActiveProducers}";
    }
}
