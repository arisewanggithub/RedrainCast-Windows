using System.Net;
using System.Net.Sockets;

namespace RedrainCast.Send.Core;

public enum LiveDiagnosticListenerEvent
{
    PeerRejected, PeerDisconnected, ReadDeadline, WriteDeadline, DiscoveryUnavailable,
    ConsentRevoked, EndpointFailed, Stopped
}

/// <summary>
/// Explicit loopback-only validation endpoint. No wildcard/LAN/VPN bind or app integration.
/// UDP is disabled by default and emits nothing unless the host's separate runtime-readiness
/// gate is true. The current incomplete proxy must leave that gate false.
/// Observe Completion and dispose asynchronously; callbacks contain no peer addresses or text.
/// </summary>
public sealed class LiveDiagnosticListener : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly LiveDiagnosticCollector collector;
    private readonly LiveDiagnosticCollector.ConnectionPermit permission;
    private readonly Func<long> clock;
    private readonly Action<LiveDiagnosticListenerEvent> report;
    private readonly Func<bool> discoveryReady;
    private readonly TimeProvider timeProvider;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly HashSet<TcpClient> peers = [];
    private readonly List<Task> workers = [];
    private UdpClient? discovery;
    private bool stopping;
    private int disposed;

    public IPEndPoint Endpoint { get; }
    public int? DiscoveryPort { get; }
    public Task Completion { get; }

    private LiveDiagnosticListener(LiveDiagnosticCollector collector, Func<long> clock,
        Action<LiveDiagnosticListenerEvent> report, int? discoveryPort, Func<bool>? discoveryReady,
        TimeProvider timeProvider)
    {
        this.collector = collector;
        permission = collector.CaptureConnectionPermit();
        this.clock = clock;
        this.report = report;
        this.discoveryReady = discoveryReady ?? (() => false);
        this.timeProvider = timeProvider;
        if (!collector.IsConnectionPermitted(permission)) throw new InvalidOperationException("Explicit local consent is required.");
        try
        {
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(2);
            Endpoint = (IPEndPoint)listener.LocalEndpoint;
            if (discoveryPort.HasValue)
            {
                try
                {
                    discovery = new UdpClient(AddressFamily.InterNetwork);
                    discovery.Client.Bind(new IPEndPoint(IPAddress.Loopback, discoveryPort.Value));
                    DiscoveryPort = ((IPEndPoint)discovery.Client.LocalEndPoint!).Port;
                }
                catch (SocketException)
                {
                    report(LiveDiagnosticListenerEvent.DiscoveryUnavailable);
                    discovery?.Dispose();
                    discovery = null;
                }
            }
            Completion = RunAsync();
        }
        catch
        {
            listener.Stop();
            discovery?.Dispose();
            lifetime.Dispose();
            collector.RevokeLocalConsent(permission);
            throw;
        }
    }

    /// <summary>Consent is never enabled here; the local host must explicitly enable it first.</summary>
    public static LiveDiagnosticListener StartLoopback(LiveDiagnosticCollector collector,
        Func<long> monotonicNanoseconds, Action<LiveDiagnosticListenerEvent> report,
        int? discoveryPort = null, Func<bool>? discoveryReady = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        ArgumentNullException.ThrowIfNull(report);
        if (discoveryPort is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(discoveryPort));
        return new(collector, monotonicNanoseconds, report, discoveryPort, discoveryReady,
            timeProvider ?? TimeProvider.System);
    }

    private async Task RunAsync()
    {
        try
        {
            var loops = new List<Task> { LoopAsync(AcceptAsync), LoopAsync(MonitorConsentAsync) };
            if (discovery is { } socket) loops.Add(LoopAsync(token => DiscoverAsync(socket, token)));
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        finally
        {
            StopSockets();
            Task[] active;
            lock (gate) active = workers.ToArray();
            await Task.WhenAll(active).ConfigureAwait(false);
            report(LiveDiagnosticListenerEvent.Stopped);
        }
    }

    private async Task LoopAsync(Func<CancellationToken, Task> action)
    {
        try { await action(lifetime.Token).ConfigureAwait(false); }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Expected local socket shutdown.
        }
        catch
        {
            StopSockets();
            report(LiveDiagnosticListenerEvent.EndpointFailed);
            collector.RevokeLocalConsent(permission);
            throw;
        }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (true)
        {
            var peer = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            if (!collector.IsConnectionPermitted(permission))
            {
                peer.Dispose();
                StopSockets();
                report(LiveDiagnosticListenerEvent.ConsentRevoked);
                return;
            }
            var rejected = false;
            lock (gate)
            {
                workers.RemoveAll(task => task.IsCompletedSuccessfully);
                if (stopping || workers.Count >= 2)
                {
                    peer.Dispose();
                    rejected = true;
                }
                else
                {
                    peers.Add(peer);
                    // Start at admission, not at each request or when the worker is scheduled.
                    var helloDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), timeProvider);
                    var worker = ServeAsync(peer, helloDeadline, token);
                    workers.Add(worker);
                }
            }
            if (rejected) report(LiveDiagnosticListenerEvent.PeerRejected);
        }
    }

    private async Task ServeAsync(TcpClient peer, CancellationTokenSource helloDeadline, CancellationToken token)
    {
        // Force the worker beyond the admission gate before any host callback or collector call.
        await Task.Yield();
        LiveDiagnosticControl? control = null;
        try
        {
            peer.NoDelay = true;
            peer.SendBufferSize = LiveDiagnosticControl.MaximumLineBytes;
            using var stream = peer.GetStream();
            control = new(collector, clock, permission);
            var reader = new LiveDiagnosticLineReader(stream);
            using var beforeHello = CancellationTokenSource.CreateLinkedTokenSource(token, helloDeadline.Token);
            while (!token.IsCancellationRequested)
            {
                byte[]? line;
                var requestToken = control.Ready ? token : beforeHello.Token;
                try
                {
                    line = await reader.ReadAsync(requestToken,
                        control.Ready ? TimeSpan.FromSeconds(5) : null, timeProvider).ConfigureAwait(false);
                    requestToken.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    report(LiveDiagnosticListenerEvent.ReadDeadline);
                    return;
                }
                if (line is null) return;
                if (!collector.IsConnectionPermitted(permission))
                {
                    StopSockets();
                    report(LiveDiagnosticListenerEvent.ConsentRevoked);
                    return;
                }
                var response = control.HandleAuthorized(line);
                requestToken.ThrowIfCancellationRequested();
                using (var write = CancellationTokenSource.CreateLinkedTokenSource(requestToken))
                {
                    write.CancelAfter(TimeSpan.FromSeconds(2));
                    try
                    {
                        if (!collector.TryStartWrite(response.Permit, stream, response.Payload, write.Token, out var started))
                        {
                            report(LiveDiagnosticListenerEvent.PeerRejected);
                            return;
                        }
                        await started.ConfigureAwait(false);
                        await stream.FlushAsync(write.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        report(LiveDiagnosticListenerEvent.WriteDeadline);
                        return;
                    }
                }
                if (control.Ready) helloDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (control.Closing) return;
            }
        }
        catch (FormatException) { report(LiveDiagnosticListenerEvent.PeerRejected); }
        catch (LiveDiagnosticCollector.AuthorizationException) { report(LiveDiagnosticListenerEvent.PeerRejected); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && helloDeadline.IsCancellationRequested)
        {
            report(LiveDiagnosticListenerEvent.ReadDeadline);
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
            if (!token.IsCancellationRequested) report(LiveDiagnosticListenerEvent.PeerDisconnected);
        }
        catch (Exception error) when (token.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException)
        {
            // Expected local shutdown.
        }
        catch
        {
            StopSockets();
            report(LiveDiagnosticListenerEvent.EndpointFailed);
            collector.RevokeLocalConsent(permission);
            throw;
        }
        finally
        {
            try { control?.Dispose(); }
            finally
            {
                peer.Dispose();
                helloDeadline.Dispose();
                lock (gate) peers.Remove(peer);
            }
        }
    }

    private async Task MonitorConsentAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            collector.Tick();
            if (!collector.IsConnectionPermitted(permission))
            {
                StopSockets();
                report(LiveDiagnosticListenerEvent.ConsentRevoked);
                return;
            }
        }
    }

    private async Task DiscoverAsync(UdpClient socket, CancellationToken token)
    {
        long? lastReply = null;
        while (true)
        {
            var packet = await socket.ReceiveAsync(token).ConfigureAwait(false);
            var now = clock();
            if (now < 0 || lastReply.HasValue && now < lastReply.Value)
                throw new InvalidOperationException("Diagnostic discovery clock moved backwards.");
            if (lastReply.HasValue && now - lastReply.Value < 250_000_000) continue;
            if (!collector.IsConnectionPermitted(permission) || !discoveryReady()) continue;
            var response = LiveDiagnosticDiscovery.Reply(packet.Buffer, packet.RemoteEndPoint.Address,
                IPAddress.Loopback, Endpoint.Port, runtimeReady: true);
            if (response is null || !collector.IsConnectionPermitted(permission) || !discoveryReady()) continue;
            lastReply = now;
            await socket.SendAsync(response, packet.RemoteEndPoint, token).ConfigureAwait(false);
        }
    }

    private void StopSockets()
    {
        TcpClient[] active;
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
            active = peers.ToArray();
        }
        lifetime.Cancel();
        listener.Stop();
        discovery?.Dispose();
        foreach (var peer in active) peer.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            await Completion.ConfigureAwait(false);
            return;
        }
        StopSockets();
        try
        {
            collector.RevokeLocalConsent(permission);
        }
        finally
        {
            try { await Completion.ConfigureAwait(false); }
            finally { lifetime.Dispose(); }
        }
    }
}

/// <summary>Fixed-size read buffers with pipelined-line preservation and no unbounded accumulation.</summary>
public sealed class LiveDiagnosticLineReader(Stream input)
{
    private readonly byte[] inputBuffer = new byte[4096];
    private readonly byte[] line = new byte[LiveDiagnosticControl.MaximumLineBytes];
    private int offset;
    private int available;
    private int length;

    public async ValueTask<byte[]?> ReadAsync(CancellationToken token = default,
        TimeSpan? partialLineTimeout = null, TimeProvider? timeProvider = null)
    {
        if (partialLineTimeout.HasValue && partialLineTimeout.Value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(partialLineTimeout));
        CancellationTokenSource? deadline = null;
        CancellationTokenSource? partial = null;
        try
        {
            while (true)
            {
                var readToken = partial?.Token ?? token;
                readToken.ThrowIfCancellationRequested();
                if (offset == available)
                {
                    available = await input.ReadAsync(inputBuffer, readToken).ConfigureAwait(false);
                    offset = 0;
                    readToken.ThrowIfCancellationRequested();
                    if (available == 0)
                    {
                        if (length != 0) throw new FormatException("Truncated diagnostic control line.");
                        return null;
                    }
                }
                var value = inputBuffer[offset++];
                if (value == (byte)'\n')
                {
                    var result = line.AsSpan(0, length).ToArray();
                    length = 0;
                    return result;
                }
                if (deadline is null && partialLineTimeout.HasValue)
                {
                    deadline = new CancellationTokenSource(partialLineTimeout.Value, timeProvider ?? TimeProvider.System);
                    partial = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
                }
                if (length == line.Length) throw new FormatException("Oversized diagnostic control line.");
                line[length++] = value;
            }
        }
        finally
        {
            partial?.Dispose();
            deadline?.Dispose();
        }
    }
}
