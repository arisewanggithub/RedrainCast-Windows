using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;

namespace RedrainCast.Send.Core;

public sealed class NearbyConnectionSetup : IDisposable
{
    private readonly ReceiverEndpoint[] endpoints;
    private readonly DiscoveryContext[] contexts;
    private readonly ReceiverCandidate[] candidates;
    private readonly ReceiverDirectory? directory;
    private readonly string instanceId;
    private readonly object gate = new();
    private readonly CancellationTokenSource networkChanged = new();
    private bool disposed;
    internal CancellationToken NetworkChanged => networkChanged.Token;

    public NearbyConnectionSetup(ReceiverGroup group, ReceiverCandidate? candidate, ReceiverDirectory? directory = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.Busy) throw new InvalidOperationException("The selected receiver is busy.");
        var candidates = candidate is null ? group.Endpoints.ToArray() :
            [group.Endpoints.FirstOrDefault(item => item.Matches(candidate)) ??
                throw new InvalidOperationException("The selected receiver address is no longer available.")];
        if (candidates.Length == 0) throw new InvalidOperationException("The selected receiver has no available addresses.");
        contexts = candidates.Select(item => item.Context).ToArray();
        endpoints = candidates.Select(item => item.Endpoint with
        {
            Address = item.Endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPAddress(item.Endpoint.Address.GetAddressBytes(), item.Endpoint.Address.ScopeId)
                : new IPAddress(item.Endpoint.Address.GetAddressBytes()),
            InstanceId = group.InstanceId,
            Name = group.Name,
            Busy = false
        }).ToArray();
        this.candidates = candidates.Select((item, index) => item with { Endpoint = endpoints[index] }).ToArray();
        this.directory = directory;
        instanceId = group.InstanceId;
        NetworkChange.NetworkAddressChanged += AddressChanged;
        NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
    }

    public ReceiverEndpoint InitialEndpoint => endpoints[0];

    public void ThrowIfNetworkChanged()
    {
        if (networkChanged.IsCancellationRequested)
            throw new IOException("The Nearby network changed after the receiver was selected. Select the receiver again.");
    }

    public void ThrowIfUnavailable()
    {
        if (directory is not null && !candidates.Any(IsCurrentAvailable))
            throw new InvalidOperationException("The selected Nearby receiver is no longer available or its address is ambiguous. Select the receiver again.");
    }

    private bool IsCurrentAvailable(ReceiverCandidate candidate) =>
        directory is null || directory.IsCurrentAvailable(instanceId, candidate);

    private void AddressChanged(object? sender, EventArgs args) => InvalidateNetwork();
    private void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => InvalidateNetwork();

    internal void InvalidateNetwork()
    {
        lock (gate)
        {
            // Discovery also retires interface generations on network-change notifications.
            if (!disposed) networkChanged.Cancel();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
            networkChanged.Dispose();
        }
    }

    internal async Task<(TcpClient Client, ReceiverEndpoint Endpoint, NearbyNetworkBinding? Network)> ConnectAsync(CancellationToken token,
        Func<TcpClient, ReceiverEndpoint, CancellationToken, ValueTask>? connect = null,
        Func<DiscoveryContext, AddressFamily, NearbyNetworkBinding>? networkFactory = null)
    {
        ThrowIfNetworkChanged();
        using var snapshotLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, NetworkChanged);
        for (var index = 0; index < endpoints.Length; index++)
        {
            var endpoint = endpoints[index];
            token.ThrowIfCancellationRequested();
            ThrowIfNetworkChanged();
            if (!IsCurrentAvailable(candidates[index])) continue;
            var client = new TcpClient(endpoint.Address.AddressFamily) { NoDelay = true };
            NearbyNetworkBinding? network = null;
            var tcpConnected = false;
            try
            {
                if (connect is null || networkFactory is not null)
                {
                    network = (networkFactory ?? NearbyNetworkBinding.Capture)(contexts[index], endpoint.Address.AddressFamily);
                    network.Configure(client.Client);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(snapshotLifetime.Token, network.Lost);
                    if (connect is null) await client.ConnectAsync(endpoint.Address, endpoint.Port, attempt.Token);
                    else await connect(client, endpoint, attempt.Token);
                    tcpConnected = true;
                    network.Lost.ThrowIfCancellationRequested();
                    network.CompleteConnection(client.Client);
                }
                else
                {
                    await connect(client, endpoint, snapshotLifetime.Token);
                    tcpConnected = true;
                }
                token.ThrowIfCancellationRequested();
                ThrowIfNetworkChanged();
                if (!IsCurrentAvailable(candidates[index]))
                    throw new InvalidOperationException("The selected Nearby receiver changed during connection setup. Select the receiver again.");
                return (client, endpoint, network);
            }
            catch (Exception error) when (error is SocketException or IOException)
            {
                client.Dispose();
                var networkLost = network?.Lost.IsCancellationRequested == true;
                network?.Dispose();
                token.ThrowIfCancellationRequested();
                ThrowIfNetworkChanged();
                if (networkLost) throw new IOException("The selected Nearby network was lost during connection setup.", error);
                if (tcpConnected || index == endpoints.Length - 1) throw;
            }
            catch (Exception error)
            {
                client.Dispose();
                var networkLost = network?.Lost.IsCancellationRequested == true;
                network?.Dispose();
                ThrowIfNetworkChanged();
                if (networkLost && !token.IsCancellationRequested)
                    throw new IOException("The selected Nearby network was lost during connection setup.", error);
                throw;
            }
        }
        throw new InvalidOperationException("The selected Nearby receiver is no longer available or its address is ambiguous. Select the receiver again.");
    }
}
