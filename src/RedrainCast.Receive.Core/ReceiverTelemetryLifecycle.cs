namespace RedrainCast.Receive.Core;

/// <summary>Resource proof and control cleanup are independent; only listener destruction can force release.</summary>
internal sealed class ReceiverTelemetryRetirementFence
{
    private readonly object gate = new();
    private bool resourceRetired;
    private bool resourceFailed;
    private bool controlFinished;
    private bool cleanupFailed;
    private bool releaseClaimed;

    public bool ResourcesRetired { get { lock (gate) return resourceRetired && !resourceFailed; } }
    public bool CleanupSucceeded { get { lock (gate) return resourceRetired && !resourceFailed && !cleanupFailed; } }
    public void ResourceRetired() { lock (gate) resourceRetired = true; }
    public void ResourceFailed() { lock (gate) resourceFailed = true; }
    public void CleanupFailed() { lock (gate) cleanupFailed = true; }
    public void ControlFinished() { lock (gate) controlFinished = true; }

    public bool ClaimRelease(bool destroyingListener = false)
    {
        lock (gate)
        {
            if (releaseClaimed || !destroyingListener &&
                (!controlFinished || !resourceRetired || resourceFailed || cleanupFailed)) return false;
            releaseClaimed = true;
            return true;
        }
    }
}

/// <summary>
/// Single publication owner. The independent cadence only consumes numeric caches and
/// offers a replaceable slot; it never samples a player or waits for control/media I/O.
/// </summary>
internal sealed class ReceiverTelemetryPublication : IDisposable
{
    private readonly ReceiverTelemetryCollector collector;
    private readonly ReceiverTelemetryWriter writer;
    private readonly Action<Exception> failed;
    private readonly Func<long> clock;
    private readonly CancellationTokenSource cancellation;
    private readonly object gate = new();
    private Task publication = Task.CompletedTask;
    private bool started;
    private long lastPublicationNs;
    private int publishing;

    public ReceiverTelemetryPublication(ReceiverTelemetryCollector collector, ReceiverTelemetryWriter writer,
        Action<Exception> failed, CancellationToken lifetime, Func<long>? clock = null)
    {
        this.collector = collector;
        this.writer = writer;
        this.failed = failed;
        this.clock = clock ?? ReceiverTelemetryCollector.NowNs;
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    }

    public void Start()
    {
        lock (gate)
        {
            if (started || cancellation.IsCancellationRequested)
                throw new InvalidOperationException("Receiver telemetry publication has already started or retired.");
            started = true;
            lastPublicationNs = clock();
            publication = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(RedrainCast.Protocol.SessionTelemetryV2.IntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation.Token))
                PublishDue(clock());
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    internal bool PublishDue(long atNs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(atNs);
        if (Interlocked.CompareExchange(ref publishing, 1, 0) != 0) return false;
        try
        {
            if (cancellation.IsCancellationRequested || atNs - lastPublicationNs < 1_000_000_000) return false;
            lastPublicationNs = atNs;
            try
            {
                // Offer itself owns rejection/replacement accounting.
                return writer.Offer(collector.Publish());
            }
            catch (Exception error)
            {
                collector.PublicationUnsent();
                failed(error);
                return false;
            }
        }
        finally { Volatile.Write(ref publishing, 0); }
    }

    public Task Stop()
    {
        cancellation.Cancel();
        return Volatile.Read(ref publication);
    }

    public void Dispose()
    {
        if (!Stop().IsCompleted) throw new InvalidOperationException("Publication must retire before disposal.");
        cancellation.Dispose();
    }
}
