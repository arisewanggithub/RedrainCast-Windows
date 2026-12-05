namespace RedrainCast.Send.Core;

public enum TelemetryReportWriteResult { Persisted, Superseded }

public sealed class TelemetryReportWorker : IAsyncDisposable
{
    private sealed record RevisionWork(TelemetryReportSnapshot Snapshot,
        TaskCompletionSource<TelemetryReportWriteResult> Completion);
    private readonly object gate = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private Action? pending;
    private RevisionWork? revision;
    private bool closed;
    private readonly TelemetryFailureReportStore store;
    private readonly Action<Exception>? reportFailure;
    private readonly Task worker;

    public TelemetryReportWorker(TelemetryFailureReportStore store, Action<Exception>? reportFailure = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.reportFailure = reportFailure;
        worker = Task.Run(async () =>
        {
            while (true)
            {
                await wake.WaitAsync();
                while (true)
                {
                    Action? work;
                    lock (gate)
                    {
                        if (revision is { } next)
                        {
                            revision = null;
                            work = () =>
                            {
                                try
                                {
                                    store.Persist(next.Snapshot);
                                    next.Completion.SetResult(TelemetryReportWriteResult.Persisted);
                                }
                                catch (Exception error) { next.Completion.SetException(error); }
                            };
                        }
                        else { work = pending; pending = null; }
                        if (work is null && closed) return;
                    }
                    if (work is null) break;
                    work();
                }
            }
        });
    }

    public void PersistInBackground(TelemetryReportSnapshot snapshot) =>
        _ = ObservePersistenceAsync(PersistAsync(snapshot));

    private async Task ObservePersistenceAsync(Task<TelemetryReportWriteResult> write)
    {
        // Even immediate queue failures must notify outside the submitting intake lock.
        try { await write.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Automatic telemetry report could not be saved: {0}", error);
            try { reportFailure?.Invoke(error); }
            catch (Exception notificationError)
            {
                System.Diagnostics.Trace.TraceError("Telemetry storage failure notification failed: {0}", notificationError);
            }
        }
    }

    public async Task<Guid?> PersistAsync(ReceiverTelemetryIntake intake, long nowNs)
    {
        ArgumentNullException.ThrowIfNull(intake);
        lock (gate)
            if (closed) throw new IOException("Telemetry storage worker is closed.");
        var snapshot = intake.FinishSnapshot(nowNs);
        if (snapshot is null) return await Submit<Guid?>(() => null);
        await PersistAsync(snapshot);
        return snapshot.ReportId;
    }

    public Task<TelemetryReportWriteResult> PersistAsync(TelemetryReportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var completion = new TaskCompletionSource<TelemetryReportWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (closed)
                completion.SetException(new IOException("Telemetry storage worker is closed."));
            else if (revision is { } previous &&
                (previous.Snapshot.ReportId != snapshot.ReportId || previous.Snapshot.Revision >= snapshot.Revision))
                completion.SetException(new IOException("Telemetry storage worker cannot replace a pending report with an unrelated or older revision."));
            else
            {
                revision?.Completion.SetResult(TelemetryReportWriteResult.Superseded);
                revision = new(snapshot, completion);
                Wake();
            }
        }
        return completion.Task;
    }

    public Task<IReadOnlyList<Guid>> ListAsync() => Submit(store.List);
    public Task<byte[]> ReadAsync(Guid id) => Submit(() => store.Read(id));
    public Task ClearAsync() => Submit(() => { store.Clear(); return true; });

    private Task<T> Submit<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (closed || pending is not null)
                completion.SetException(new IOException("Telemetry storage worker is closed or its bounded queue is full."));
            else
            {
                pending = () =>
                {
                    try { completion.SetResult(action()); }
                    catch (Exception error) { completion.SetException(error); }
                };
                Wake();
            }
        }
        return completion.Task;
    }

    private void Wake()
    {
        if (wake.CurrentCount == 0) wake.Release();
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (!closed) { closed = true; Wake(); }
        }
        await worker;
        wake.Dispose();
    }
}
