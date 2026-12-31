using System.Reflection;
using System.Text;
using RedrainCast.Send.Core;
using RedrainCast.Send.Media;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class ProcessVideoSourceOwnershipTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PreStartDisposalOwnsLateDiagnosticDrainAndReconciliation(bool marker, bool observerFault)
    {
        const string bootstrap = "Capture worker bootstrap: retiring before START.";
        var observer = new IOException("Retirement diagnostic observer failed.");
        var source = new PreparedSource(line =>
        {
            if (observerFault && line == bootstrap) throw observer;
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task DrainAsync()
        {
            await release.Task;
            var lines = bootstrap + "\n" + (marker ? CaptureWorkerHandshake.VideoSyncFailureReason + "\n" : "");
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(lines));
            using var stderr = new StreamReader(stream);
            var reading = typeof(ProcessVideoSource).GetMethod("ReadStderrAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(source, [stderr]);
            await Assert.IsAssignableFrom<Task>(reading);
        }
        typeof(ProcessVideoSource).GetField("stderrTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(source, DrainAsync());

        var retiring = source.DisposeAsync().AsTask();
        Assert.Same(retiring, source.DisposeAsync().AsTask());
        Assert.False(retiring.IsCompleted);
        Assert.False(source.StartCommandSent);
        release.SetResult();
        var error = await Record.ExceptionAsync(() => retiring.WaitAsync(TimeSpan.FromSeconds(5)));
        if (!marker && !observerFault)
        {
            Assert.Null(error);
            await source.DisposeAsync();
            return;
        }

        var failure = Assert.IsAssignableFrom<Exception>(error);
        Assert.Equal(marker, VideoSyncEncoderException.Contains(failure));
        IEnumerable<Exception> causes = failure is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions : [failure];
        if (marker) Assert.Single(causes, cause => cause is VideoSyncEncoderException);
        if (observerFault) Assert.Single(causes, cause => ReferenceEquals(cause, observer));
        var repeated = await Record.ExceptionAsync(() => source.DisposeAsync().AsTask());
        Assert.Same(failure, repeated);
        var state = Assert.IsType<CaptureWorkerFailure>(typeof(ProcessVideoSource)
            .GetField("workerFailure", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source));
        Assert.Same(failure, state.ResolveRetirement(failure, failure));
    }

    [Fact]
    public async Task ConflictingEnumeratorCannotRetireTheActiveOwner()
    {
        var source = new BlockedSource();
        await using var owner = source.ReadFramesAsync(default).GetAsyncEnumerator();
        var moving = Task.Run(async () => await owner.MoveNextAsync());
        try
        {
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var conflict = source.ReadFramesAsync(default).GetAsyncEnumerator();
            await Assert.ThrowsAsync<InvalidOperationException>(() => conflict.MoveNextAsync().AsTask());

            var lifetime = (CancellationTokenSource)typeof(ProcessVideoSource)
                .GetField("lifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!;
            Assert.False(lifetime.IsCancellationRequested);
            Assert.False(moving.IsCompleted);
        }
        finally { source.Release.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(() => moving.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class BlockedSource : ProcessVideoSource
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override string Kind => "Synthetic capture owner";
        protected override IEnumerable<string> Arguments() => [];

        public BlockedSource() : base(typeof(object).Assembly.Location, 640, 360, "h264", "Synthetic", _ => { }) { }

        protected override void ValidateSource()
        {
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            throw new IOException("Injected pre-start failure; no child process is launched.");
        }
    }

    private sealed class PreparedSource(Action<string> diagnostic) : ProcessVideoSource(
        typeof(object).Assembly.Location, 640, 360, "h264", "Synthetic", diagnostic)
    {
        protected override string Kind => "Synthetic prepared worker";
        protected override bool RequiresStartCommand => true;
        protected override bool ForwardDiagnostics => true;
        protected override IEnumerable<string> Arguments() => [];
    }
}
