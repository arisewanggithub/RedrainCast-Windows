using System.Net;
using System.Reflection;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class PairedSenderSetupLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationTerminalIsObservedBeforeStoppingAndSourceCleanup(bool localStop)
    {
        long now = 1_000_000_000;
        var collector = new LiveDiagnosticCollector(["session"], () => now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        collector.ArmNextCast(owner, ["session"], ["session"], 120_000, 100);
        using var stop = new CancellationTokenSource();
        var source = new PreparationSource();
        var stopping = new TaskCompletionSource<(bool Committed, long? Deadline)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new SenderSession { PairedDiagnostics = collector }.RunAsync(
            new ReceiverEndpoint(IPAddress.Loopback, 1, "fixture", false),
            new(EnableAudio: false), source, state =>
            {
                if (state != "Stopping") return;
                stopping.TrySetResult((PairField<bool>(collector, "SenderTerminalCommitted"),
                    PairField<long?>(collector, "TerminalDeadlineNs")));
                now = 2_000_000_000;
            }, stop.Token);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await source.Preparing.Task.WaitAsync(limit.Token);
            if (localStop) stop.Cancel();
            else source.Prepared.TrySetException(new IOException("Preparation failed."));
            var observed = await stopping.Task.WaitAsync(limit.Token);
            Assert.True(observed.Committed);
            Assert.Equal(23_000_000_000, observed.Deadline);
        }
        finally
        {
            stop.Cancel();
            source.Prepared.TrySetCanceled();
        }
        try
        {
            if (localStop) await run.WaitAsync(limit.Token);
            else await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
            Assert.True(source.Disposed);
            Assert.Equal(23_000_000_000, PairField<long?>(collector, "TerminalDeadlineNs"));
        }
        finally { collector.RevokeLocalConsent(); }
    }

    [Fact]
    public void SetupBoundAndHandoffCannotReapplyOldOwnerAfterDelegation()
    {
        long now = 0;
        var collector = new LiveDiagnosticCollector(["session"], () => now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        collector.ArmNextCast(owner, ["session"], ["session"], 120_000, 100);
        var claim = collector.ClaimNextCast(73)!;
        var lifecycle = NewLifecycle(collector, claim);
        try
        {
            Call(lifecycle, "SetPhaseDeadline", 10_000_000_000L);
            Call(lifecycle, "Handoff");
            now = 1_000_000_000;
            Call(lifecycle, "ObserveTerminal");
            Call(lifecycle, "ObserveFailure", new IOException("Retired setup owner."));
            Assert.False(PairField<bool>(collector, "SenderTerminalCommitted"));
            Assert.Null(PairField<long?>(collector, "TerminalDeadlineNs"));
            collector.ObserveSenderTerminal(claim, now);
            Assert.Equal(23_000_000_000, PairField<long?>(collector, "TerminalDeadlineNs"));
        }
        finally { collector.RevokeLocalConsent(); }
    }

    [Fact]
    public void EofDoesNotCommitAndRepeatedFailureCannotRenewSetupDeadline()
    {
        long now = 0;
        var collector = new LiveDiagnosticCollector(["session"], () => now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        collector.ArmNextCast(owner, ["session"], ["session"], 120_000, 100);
        var claim = collector.ClaimNextCast(73)!;
        var lifecycle = NewLifecycle(collector, claim);
        try
        {
            Call(lifecycle, "SetPhaseDeadline", 10_000_000_000L);
            Call(lifecycle, "ObserveFailure", new EndOfStreamException());
            Call(lifecycle, "ObserveFailure", new IOException("Sender failed.", new EndOfStreamException()));
            var mediaEof = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.MediaEofException")!;
            Call(lifecycle, "ObserveFailure", Activator.CreateInstance(mediaEof, "Media EOF.")!);
            Assert.False(PairField<bool>(collector, "SenderTerminalCommitted"));
            now = 1_000_000_000;
            Call(lifecycle, "ObserveFailure", new IOException("Setup failed."));
            Assert.Equal(10_000_000_000, PairField<long?>(collector, "TerminalDeadlineNs"));
            now = 2_000_000_000;
            Call(lifecycle, "ObserveTerminal");
            Assert.Equal(10_000_000_000, PairField<long?>(collector, "TerminalDeadlineNs"));
        }
        finally { collector.RevokeLocalConsent(); }
    }

    private static object NewLifecycle(LiveDiagnosticCollector collector, LiveDiagnosticCollector.Claim claim) =>
        Activator.CreateInstance(typeof(SenderSession).GetNestedType("PairedSetupLifecycle",
            BindingFlags.NonPublic)!, collector, claim)!;

    private static void Call(object lifecycle, string method, params object[] args) =>
        lifecycle.GetType().GetMethod(method)!.Invoke(lifecycle, args);

    private static T PairField<T>(LiveDiagnosticCollector collector, string property)
    {
        var pair = typeof(LiveDiagnosticCollector).GetField("pair",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(collector)!;
        return (T)pair.GetType().GetProperty(property)!.GetValue(pair)!;
    }

    private sealed class PreparationSource : IRecoverableVideoSource
    {
        public readonly TaskCompletionSource Preparing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public string EncoderName => "fixture";
        public int Width => 640;
        public int Height => 480;
        public bool SupportsStreamRecovery => true;
        public async ValueTask PrepareAsync(CancellationToken token)
        {
            Preparing.TrySetResult();
            await Prepared.Task.WaitAsync(token);
        }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public IAsyncEnumerable<EncodedVideo> ReadFramesAsync(CancellationToken token) =>
            throw new InvalidOperationException("Capture must not start during setup.");
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
