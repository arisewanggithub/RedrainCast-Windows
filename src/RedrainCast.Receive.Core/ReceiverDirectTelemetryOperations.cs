namespace RedrainCast.Receive.Core;

/// <summary>Joins actual observation operations, independently of cancellation of their callers.</summary>
internal sealed class ReceiverDirectTelemetryOperations(Action? failed = null)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int active;
    private int failure;
    private bool sealedAdmission;

    public bool Failed => Volatile.Read(ref failure) != 0;
    public Task Completion => completion.Task;

    public void Fail()
    {
        Interlocked.Exchange(ref failure, 1);
        failed?.Invoke();
    }

    public Operation? Begin()
    {
        lock (gate)
        {
            if (sealedAdmission)
            {
                Fail();
                return null;
            }
            active++;
            return new(this);
        }
    }

    public Task Track(Func<Task> start)
    {
        var operation = Begin();
        var task = RunAsync(start, operation);
        _ = task.ContinueWith(static completed => { _ = completed.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private async Task RunAsync(Func<Task> start, Operation? operation)
    {
        using (operation)
        {
            try { await start(); }
            catch
            {
                Fail();
                throw;
            }
        }
    }

    public Task SealAndJoinAsync()
    {
        lock (gate)
        {
            sealedAdmission = true;
            if (active == 0) completion.TrySetResult();
            return completion.Task;
        }
    }

    public async Task SealAfterAsync(params Task[] producers)
    {
        try { await Task.WhenAll(producers); }
        catch { Fail(); }
        await SealAndJoinAsync();
    }

    internal sealed class Operation(ReceiverDirectTelemetryOperations owner) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (owner.gate)
            {
                owner.active--;
                if (owner.sealedAdmission && owner.active == 0) owner.completion.TrySetResult();
            }
        }
    }
}
