using System.Net;
using System.Net.Sockets;
using System.Text;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class ReceiverDiscoveryTests
{
    private static readonly DiscoveryContext Healthy = new("healthy", 7);
    private static readonly DiscoveryContext Failing = new("failing", 8);
    private static readonly byte[] Offer = Encoding.UTF8.GetBytes(
        """{"protocol":"screencopy","version":4,"name":"Receiver","port":50000,"state":"available","instanceId":"0123456789abcdef0123456789abcdef","addresses":["192.0.2.1"]}""");

    [Fact]
    public async Task InitiallyUnavailableFamilyRetriesWhileOtherFamilyRemainsActive()
    {
        var unavailable = new FakeSockets { FailOpens = 1 };
        var healthy = new FakeSockets();
        using var first = new ReceiverDiscovery.Listener(AddressFamily.InterNetwork, unavailable.Open);
        using var second = new ReceiverDiscovery.Listener(AddressFamily.InterNetworkV6, healthy.Open);
        var warnings = new List<string>();
        Assert.False(first.TryOpen(warnings.Add));
        Assert.True(second.TryOpen(warnings.Add));
        await second.Reconcile([Healthy], false, false, warnings.Add, CancellationToken.None);
        var healthyPending = second.Pending;

        await first.Reconcile([Failing], true, false, warnings.Add, CancellationToken.None);
        Assert.Null(first.Pending);
        Assert.Empty(unavailable.Opened);
        await first.Reconcile([Failing], false, true, warnings.Add, CancellationToken.None);

        Assert.Single(unavailable.Opened);
        Assert.NotNull(first.Pending);
        Assert.True(first.Contexts.ContainsKey(8));
        Assert.Same(healthyPending, second.Pending);
        Assert.False(healthy.Opened[0].Disposed);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task FailedReopenRetiresOldContextsAndRetriesWithoutStoppingOtherFamily()
    {
        var sockets = new FakeSockets();
        var healthy = new FakeSockets();
        using var listener = new ReceiverDiscovery.Listener(AddressFamily.InterNetwork, sockets.Open);
        using var other = new ReceiverDiscovery.Listener(AddressFamily.InterNetworkV6, healthy.Open);
        var warnings = new List<string>();
        var socketWarnings = new List<string>();
        await listener.Reconcile([Healthy], false, false, warnings.Add, CancellationToken.None);
        await other.Reconcile([Failing], false, false, warnings.Add, CancellationToken.None);
        var oldContext = listener.Contexts[7];
        var oldPending = listener.Pending;
        var otherPending = other.Pending;
        sockets.FailOpens = 1;

        await listener.Reconcile([Healthy, Failing], false, false, warnings.Add, CancellationToken.None, socketWarnings.Add);

        Assert.True(sockets.Opened[0].Disposed);
        Assert.True(oldPending!.IsCanceled);
        Assert.Null(listener.Pending);
        Assert.Empty(listener.Contexts);
        Assert.Same(otherPending, other.Pending);
        Assert.False(healthy.Opened[0].Disposed);
        await listener.Reconcile([Healthy, Failing], false, false, warnings.Add, CancellationToken.None);
        Assert.Single(sockets.Opened);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            listener.Reconcile([Healthy, Failing], false, true, warnings.Add, canceled.Token));
        Assert.Null(listener.Pending);
        await listener.Reconcile([Healthy, Failing], false, true, warnings.Add, CancellationToken.None);

        Assert.Equal(2, sockets.Opened.Count);
        Assert.NotNull(listener.Pending);
        Assert.NotEqual(oldContext.Generation, listener.Contexts[7].Generation);
        Assert.True(listener.Contexts.ContainsKey(8));
        Assert.Empty(warnings);
        Assert.Single(socketWarnings);
    }

    [Fact]
    public async Task FailedMembershipRetriesWithoutDiscardingHealthyCompletedReceive()
    {
        var sockets = new FakeSockets { FailIndex = 8 };
        using var listener = new ReceiverDiscovery.Listener(AddressFamily.InterNetwork, sockets.Open);
        var warnings = new List<string>();
        await listener.Reconcile([Healthy, Failing], false, false, warnings.Add, CancellationToken.None);
        var socket = Assert.Single(sockets.Opened);
        var pending = listener.Pending;
        var healthyContext = listener.Contexts[7];
        Assert.False(listener.Contexts.ContainsKey(8));
        socket.Complete(Offer);

        await listener.Reconcile([Healthy, Failing], false, false, warnings.Add, CancellationToken.None);
        await listener.Reconcile([Healthy, Failing], false, true, warnings.Add, CancellationToken.None);

        Assert.Same(socket, Assert.Single(sockets.Opened));
        Assert.Same(pending, listener.Pending);
        Assert.True(pending!.IsCompletedSuccessfully);
        Assert.Equal(2, socket.Attempts.Count(index => index == 8));
        Assert.Equal(2, warnings.Count);
        Assert.Equal(healthyContext, listener.Contexts[7]);
        var directory = new ReceiverDirectory();
        directory.UpdateContexts(listener.Contexts.Values);
        Assert.True(ReceiverDiscovery.ObserveDatagram(directory, listener.Buffer.AsSpan(0, Offer.Length),
            new(IPAddress.Parse("192.0.2.1"), 40000), ReceiverDiscovery.IPv4Group,
            listener.Contexts[7], DateTimeOffset.UtcNow, ingressInterfaceIndex: 7));
        Assert.Equal(healthyContext, Assert.Single(Assert.Single(directory.Snapshot(DateTimeOffset.UtcNow)).Endpoints).Context);
    }

    [Fact]
    public async Task SuccessfulRetryReplacesSocketAndActivatesRecoveredInterface()
    {
        var sockets = new FakeSockets { FailIndex = 8 };
        using var listener = new ReceiverDiscovery.Listener(AddressFamily.InterNetwork, sockets.Open);
        await listener.Reconcile([Healthy, Failing], false, false, _ => { }, CancellationToken.None);
        var firstSocket = Assert.Single(sockets.Opened);
        var firstPending = listener.Pending;
        var healthyContext = listener.Contexts[7];
        firstSocket.Complete(Offer);
        sockets.FailIndex = null;

        await listener.Reconcile([Healthy, Failing], false, true, _ => { }, CancellationToken.None);

        Assert.Equal(2, sockets.Opened.Count);
        Assert.True(firstSocket.Disposed);
        Assert.NotSame(firstPending, listener.Pending);
        Assert.Equal(healthyContext, listener.Contexts[7]);
        Assert.True(listener.Contexts.ContainsKey(8));
        var directory = new ReceiverDirectory();
        directory.UpdateContexts(listener.Contexts.Values);
        sockets.Opened[1].Complete(Offer);
        Assert.True(ReceiverDiscovery.ObserveDatagram(directory, listener.Buffer.AsSpan(0, Offer.Length),
            new(IPAddress.Parse("192.0.2.1"), 40000), ReceiverDiscovery.IPv4Group,
            listener.Contexts[8], DateTimeOffset.UtcNow, ingressInterfaceIndex: 8));
        Assert.Equal(8, Assert.Single(Assert.Single(directory.Snapshot(DateTimeOffset.UtcNow)).Endpoints).Context.InterfaceIndex);
    }

    [Fact]
    public async Task TopologyInvalidationStillReplacesSocketAndCancellationStopsReconcile()
    {
        var sockets = new FakeSockets { FailIndex = 8 };
        using var listener = new ReceiverDiscovery.Listener(AddressFamily.InterNetwork, sockets.Open);
        await listener.Reconcile([Healthy, Failing], false, false, _ => { }, CancellationToken.None);
        var firstContext = listener.Contexts[7];
        var firstPending = listener.Pending;

        await listener.Reconcile([Healthy, Failing], true, false, _ => { }, CancellationToken.None);

        Assert.True(firstPending!.IsCanceled);
        Assert.True(sockets.Opened[0].Disposed);
        Assert.NotEqual(firstContext.Generation, listener.Contexts[7].Generation);
        Assert.False(listener.Contexts.ContainsKey(8));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            listener.Reconcile([Healthy, Failing], false, true, _ => { }, canceled.Token));
        Assert.Equal(2, sockets.Opened.Count);
    }

    [Fact]
    public async Task PreviouslyJoinedInterfaceGetsNewGenerationAfterJoinFailureAndRecovery()
    {
        var sockets = new FakeSockets();
        using var listener = new ReceiverDiscovery.Listener(AddressFamily.InterNetwork, sockets.Open);
        await listener.Reconcile([Healthy, Failing], false, false, _ => { }, CancellationToken.None);
        var directory = new ReceiverDirectory();
        directory.UpdateContexts(listener.Contexts.Values);
        Assert.True(ReceiverDiscovery.ObserveDatagram(directory, Offer,
            new(IPAddress.Parse("192.0.2.1"), 40000), ReceiverDiscovery.IPv4Group,
            listener.Contexts[7], DateTimeOffset.UtcNow, ingressInterfaceIndex: 7));
        var oldCandidate = Assert.Single(Assert.Single(directory.Snapshot(DateTimeOffset.UtcNow)).Endpoints);

        sockets.FailIndex = 7;
        var changed = Failing with { NetworkId = "changed" };
        await listener.Reconcile([Healthy, changed], false, false, _ => { }, CancellationToken.None);
        directory.UpdateContexts(listener.Contexts.Values);
        Assert.False(listener.Contexts.ContainsKey(7));
        Assert.Empty(directory.Snapshot(DateTimeOffset.UtcNow));
        sockets.FailIndex = null;
        await listener.Reconcile([Healthy, changed], false, true, _ => { }, CancellationToken.None);
        directory.UpdateContexts(listener.Contexts.Values);
        Assert.True(ReceiverDiscovery.ObserveDatagram(directory, Offer,
            new(IPAddress.Parse("192.0.2.1"), 40000), ReceiverDiscovery.IPv4Group,
            listener.Contexts[7], DateTimeOffset.UtcNow, ingressInterfaceIndex: 7));
        Assert.False(oldCandidate.Matches(Assert.Single(Assert.Single(directory.Snapshot(DateTimeOffset.UtcNow)).Endpoints)));
    }

    private sealed class FakeSockets
    {
        public int? FailIndex { get; set; }
        public int FailOpens { get; set; }
        public List<FakeSocket> Opened { get; } = [];

        public ReceiverDiscovery.IDiscoverySocket Open()
        {
            if (FailOpens > 0)
            {
                --FailOpens;
                throw new SocketException((int)SocketError.NetworkDown);
            }
            var socket = new FakeSocket(this);
            Opened.Add(socket);
            return socket;
        }
    }

    private sealed class FakeSocket(FakeSockets owner) : ReceiverDiscovery.IDiscoverySocket
    {
        private readonly TaskCompletionSource<SocketReceiveMessageFromResult> pending =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? buffer;
        public List<int> Attempts { get; } = [];
        public bool Disposed { get; private set; }

        public Task<SocketReceiveMessageFromResult> Receive(byte[] buffer, CancellationToken token)
        {
            this.buffer = buffer;
            token.Register(() => pending.TrySetCanceled(token));
            return pending.Task;
        }

        public void Join(int index)
        {
            Attempts.Add(index);
            if (owner.FailIndex == index) throw new SocketException((int)SocketError.NetworkDown);
        }

        public void Complete(byte[] datagram)
        {
            datagram.CopyTo(buffer!, 0);
            pending.SetResult(default);
        }

        public void Dispose() => Disposed = true;
    }
}
