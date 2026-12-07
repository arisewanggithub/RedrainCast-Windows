using System.Net;
using System.Net.Sockets;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class MandatoryV4SessionTests
{
    private sealed class Factory(bool recovery) : IPlaybackFactory
    {
        public string Description => "Mandatory v4 test";
        public bool SupportsStreamRecovery => recovery;
        public int OpenCalls { get; private set; }
        public Playback Playback { get; } = new();
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken)
        {
            OpenCalls++;
            return ValueTask.FromResult<IPlayback>(Playback);
        }
    }

    private sealed class Playback : IPlayback
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet media, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static Packet Hello(bool offerRecovery)
    {
        var body = JsonData.Object(("role", "sender"), ("name", "Mandatory v4 test"),
            ("versions", JsonData.Value(new[] { 4 })),
            ("audioRecoveryCommitRevision", 2),
            ("receiverOptions", new ReceiverOptionCapabilities(false, true, true).WireValue));
        if (offerRecovery)
        {
            body["streamRecovery"] = true;
            body["streamRecoveryVersion"] = StreamRecovery.Version;
        }
        return Packet.Control(PacketType.Hello, 0, body);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task MissingPeerOrFactoryCapabilityRejectsBeforeOpeningPlayback(bool factoryRecovery, bool peerRecovery)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new Factory(factoryRecovery);
        await using var server = new ReceiverServer(Wire.Version, "Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(peerRecovery), timeout.Token);
        var rejection = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(rejection.Object(), "code"));
        Assert.Equal(0, factory.OpenCalls);
        Assert.False(server.IsBusy);
    }

    [Fact]
    public async Task AdvertisedCapabilityWithoutTrackRecoveryPlaybackRejectsBeforeSessionAccept()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new Factory(true);
        await using var server = new ReceiverServer(Wire.Version, "Test", factory, _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(false);
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Hello(true), timeout.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        await Wire.WriteAsync(control.GetStream(),
            Packet.Control(PacketType.SessionRequest, 9, RequestTests.Settings(false)), timeout.Token);
        var rejection = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(rejection.Object(), "code"));
        Assert.Equal(1, factory.OpenCalls);
        await factory.Playback.Disposed.Task.WaitAsync(timeout.Token);
    }
}
