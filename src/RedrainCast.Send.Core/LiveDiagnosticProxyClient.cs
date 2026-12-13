using System.Net.Sockets;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public enum LiveDiagnosticProxyEvent { Ready, SetupFailed, ReceiverEnded, ReceiverLost }

/// <summary>
/// Separate sender-owned socket to the receiver's existing cast endpoint. The host must
/// negotiate the offer/request on control first and await this READY before starting media.
/// The socket uses the cast endpoint's address family and optional setup binding.
/// No automatic capability advertisement or reconnection is installed.
/// </summary>
public sealed class LiveDiagnosticProxyClient : IAsyncDisposable
{
    private readonly LiveDiagnosticCollector collector;
    private readonly LiveDiagnosticCollector.Claim claim;
    private readonly TcpClient transport;
    private readonly CancellationTokenSource lifetime;
    private readonly Action<LiveDiagnosticProxyEvent> report;
    private int disposed;

    public Task Completion { get; private set; } = Task.CompletedTask;

    private LiveDiagnosticProxyClient(LiveDiagnosticCollector collector, LiveDiagnosticCollector.Claim claim,
        Action<LiveDiagnosticProxyEvent> report, CancellationToken cancellationToken, AddressFamily family)
    {
        this.collector = collector;
        this.claim = claim;
        this.report = report;
        transport = new(family);
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(claim.Lifetime, cancellationToken);
    }

    public static async Task<LiveDiagnosticProxyClient> ConnectAsync(LiveDiagnosticCollector collector,
        LiveDiagnosticCollector.Claim claim, ReceiverEndpoint receiver, Message acceptance,
        long setupDeadlineNs, Func<long> monotonicNanoseconds, Action<LiveDiagnosticProxyEvent> report,
        CancellationToken cancellationToken = default, CancellationToken setupCancellationToken = default,
        Action<Socket>? configureSocket = null)
    {
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        ArgumentNullException.ThrowIfNull(report);
        var client = new LiveDiagnosticProxyClient(collector, claim, report, cancellationToken,
            receiver.Address.AddressFamily);
        try
        {
            var now = monotonicNanoseconds();
            if (now < 0 || setupDeadlineNs <= now || claim.ExpiresNs <= now)
                throw new FormatException("Expired diagnostic setup.");
            var remaining = Math.Min(setupDeadlineNs, claim.ExpiresNs) - now;
            if (remaining < 1_000_000 ||
                acceptance.Type != MessageType.SessionAccept || acceptance.Session != claim.Session ||
                acceptance.Track != 0 || acceptance.Generation != 0 || acceptance.PtsUs != -1 || acceptance.Flags != 0)
                throw new FormatException("Invalid diagnostic acceptance or expired setup.");
            _ = collector.AcceptReceiver(claim, acceptance.Json());
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(client.lifetime.Token, setupCancellationToken);
            now = monotonicNanoseconds();
            remaining = Math.Min(setupDeadlineNs, claim.ExpiresNs) - now;
            if (now < 0 || remaining < 1_000_000) throw new FormatException("Expired diagnostic setup.");
            setup.CancelAfter(TimeSpan.FromTicks(remaining / 100));
            client.transport.NoDelay = true;
            configureSocket?.Invoke(client.transport.Client);
            await client.transport.ConnectAsync(receiver.Address, receiver.Port, setup.Token).ConfigureAwait(false);
            var stream = client.transport.GetStream();
            await collector.StartLaneHelloWrite(claim, hello =>
            {
                setup.Token.ThrowIfCancellationRequested();
                return Wire.WriteAsync(stream, hello, setup.Token);
            }).ConfigureAwait(false);
            var ready = await Wire.ReadAsync(stream, setup.Token).ConfigureAwait(false);
            setup.Token.ThrowIfCancellationRequested();
            collector.CommitReady(claim, ready, setupDeadlineNs);
            client.lifetime.Token.ThrowIfCancellationRequested();
            client.report(LiveDiagnosticProxyEvent.Ready);
            client.Completion = client.ReadAsync(stream);
            return client;
        }
        catch
        {
            client.transport.Dispose();
            client.lifetime.Dispose();
            collector.AbortSetup(claim);
            collector.CloseReceiverLane(claim);
            report(LiveDiagnosticProxyEvent.SetupFailed);
            throw;
        }
    }

    private async Task ReadAsync(Stream stream)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var received = await DiagnosticProxyWire.ReadAsync(stream, lifetime.Token).ConfigureAwait(false);
                if (received is null) break;
                collector.AcceptReceiverFrame(claim, received);
                collector.Drain(claim);
                if (received.Value.GetProperty("type").GetString() == "ENDED")
                    break;
            }
        }
        catch (Exception error) when (error is FormatException or IOException or SocketException)
        {
            // Closure and any loss notification are classified atomically by the collector.
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Claim revocation/freeze has already closed the intake conservatively.
        }
        finally
        {
            transport.Dispose();
            switch (collector.ReceiverLaneClosed(claim))
            {
                case LiveDiagnosticLaneClosure.TerminalCommitted:
                    report(LiveDiagnosticProxyEvent.ReceiverEnded);
                    break;
                case LiveDiagnosticLaneClosure.UnexpectedUnconfirmed:
                    report(LiveDiagnosticProxyEvent.ReceiverLost);
                    break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            lifetime.Cancel();
            transport.Dispose();
            try { await Completion.ConfigureAwait(false); }
            finally { lifetime.Dispose(); }
        }
        else await Completion.ConfigureAwait(false);
    }
}
