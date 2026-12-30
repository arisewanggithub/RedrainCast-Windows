using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace RedrainCast.Send.Core;

public sealed class CaptureWorkerFailure
{
    private Exception? resource;
    private Exception? observer;
    private VideoSyncEncoderException? sync;
    public Exception? Resource => Volatile.Read(ref resource);
    public bool HasFailure => Resource is not null || Volatile.Read(ref sync) is not null ||
        Volatile.Read(ref observer) is not null;

    public void RecordResource(Exception error) => Interlocked.CompareExchange(ref resource, error, null);

    public bool RecordReason(string line)
    {
        if (CaptureWorkerHandshake.ReadFailureReason(line) is not { } error) return false;
        Interlocked.CompareExchange(ref sync, error, null);
        return true;
    }

    public void ObserveDiagnostic(string line, bool typedWorker, Action observe)
    {
        if (typedWorker) RecordReason(line);
        if (Volatile.Read(ref observer) is not null) return;
        try { observe(); }
        catch (Exception error) { Interlocked.CompareExchange(ref observer, error, null); }
    }

    public static Exception ObserveCaptureFailure(Exception error, Action observe)
    {
        try { observe(); }
        catch (Exception observer) { return new AggregateException(error, observer); }
        return error;
    }

    public Exception Resolve(Exception error)
    {
        var observedResource = Resource;
        var primary = observedResource is null || ContainsReference(error, observedResource)
            ? error : new AggregateException(observedResource, error);
        if (Volatile.Read(ref observer) is { } observedObserver && !ContainsReference(primary, observedObserver))
            primary = new AggregateException(primary, observedObserver);
        var observedSync = Volatile.Read(ref sync);
        return observedSync is null || VideoSyncEncoderException.Contains(primary)
            ? primary : new AggregateException(observedSync, primary);
    }

    public Exception ResolveCleanup(Exception? primary, Exception cleanup)
    {
        return ResolveRetirement(primary, cleanup)!;
    }

    public Exception? ResolveRetirement(Exception? primary, Exception? cleanup)
    {
        var combined = cleanup is null ? primary : CombineFailures(primary, cleanup);
        if (combined is not null) return Resolve(combined);
        var observed = (Exception?)Volatile.Read(ref sync) ?? Volatile.Read(ref observer);
        return observed is null ? null : Resolve(observed);
    }

    private static bool ContainsReference(Exception error, Exception cause) =>
        ReferenceEquals(error, cause) ||
        error is AggregateException aggregate && aggregate.InnerExceptions.Any(entry => ContainsReference(entry, cause)) ||
        error.InnerException is { } inner && ContainsReference(inner, cause);

    public async Task<Exception> AfterRetirementAsync(Exception error, Task diagnostics)
    {
        try { await diagnostics.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException timeout)
        {
            return new IOException("Capture worker failure diagnostics did not close within two seconds.",
                new AggregateException(error, timeout));
        }
        catch (Exception observer) { return new AggregateException(error, observer); }
        return error;
    }

    public static async Task RunWithRetirementAsync(Func<Task> work, Func<ValueTask> retire, Action<string> report)
    {
        Exception? failure = null;
        try { await work(); }
        catch (Exception error)
        {
            failure = error;
            try
            {
                if (CaptureWorkerHandshake.FailureReason(error) is { } reason) report(reason);
            }
            catch (Exception observer) { failure = new AggregateException(error, observer); }
        }
        try { await retire(); }
        catch (Exception cleanup) { failure = CombineFailures(failure, cleanup); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static Exception CombineFailures(Exception? primary, Exception error)
    {
        if (primary is null || ContainsReference(error, primary)) return error;
        if (ContainsReference(primary, error)) return primary;
        if (error is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
        {
            foreach (var cause in aggregate.InnerExceptions)
                primary = CombineFailures(primary, cause);
            return primary;
        }
        return new AggregateException(primary, error);
    }

    public static void CompleteCapture(ChannelWriter<bool> signals, Exception? failure)
    {
        signals.TryComplete(failure);
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public static async Task<Exception?> FinishCaptureAsync(Exception? primary, Task completion, params Action[] diagnostics)
    {
        var failure = primary;
        try { await completion; }
        catch (Exception error)
        {
            if (completion.Exception is { } completed)
            {
                foreach (var cause in completed.Flatten().InnerExceptions)
                    failure = CombineFailures(failure, cause);
            }
            else failure = CombineFailures(failure, error);
        }
        foreach (var diagnostic in diagnostics)
        {
            try { diagnostic(); }
            catch (Exception error) { failure = CombineFailures(failure, error); }
        }
        return failure;
    }
}
