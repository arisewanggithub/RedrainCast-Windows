using System.Runtime.ExceptionServices;
using RedrainCast.Media;

namespace RedrainCast.Receive.Media;

internal static class VideoRenderWorker
{
    // Called synchronously by the existing long-running render task, never by its caller.
    internal static void Run(Action render, Action stopPlayback, CancellationToken token,
        Action<Exception> failed, Action<string> diagnostic, Func<IDisposable>? register = null,
        Action<Exception>? infrastructureFailed = null)
    {
        IDisposable? scheduling = null;
        Exception? failure = null;
        Exception? infrastructureFailure = null;
        var initializing = true;
        try
        {
            token.ThrowIfCancellationRequested();
            scheduling = register is null
                ? new MediaThreadScheduling(MediaThreadTask.Playback, diagnostic)
                : register();
            token.ThrowIfCancellationRequested();
            initializing = false;
            render();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            failure = error;
            if (initializing) RecordInfrastructure(error);
        }
        finally
        {
            try { stopPlayback(); }
            catch (Exception error) { Record(error); RecordInfrastructure(error); }
            try { scheduling?.Dispose(); }
            catch (Exception error) { Record(error); RecordInfrastructure(error); }
        }
        if (failure is not null)
        {
            if (infrastructureFailure is not null) infrastructureFailed?.Invoke(infrastructureFailure);
            failed(failure);
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        void Record(Exception error) =>
            failure = failure is null ? error : new AggregateException(failure, error);
        void RecordInfrastructure(Exception error) =>
            infrastructureFailure = infrastructureFailure is null ? error : new AggregateException(infrastructureFailure, error);
    }
}
