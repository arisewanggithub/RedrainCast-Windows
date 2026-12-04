using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class MandatoryV4SessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedVideoSourceIsRejectedBeforePreparationOrConnection(bool implementsRecovery)
    {
        Source source = implementsRecovery ? new RecoverySource(false) : new Source();

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => new SenderSession().RunAsync(
            new(IPAddress.Loopback, 0, "Synthetic", false), new(), source, _ => { }, default));

        Assert.Contains("recovery-capable video source", error.Message);
        Assert.False(source.Prepared);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverWithoutRecoveryIsRejectedBeforeSessionRequest(bool explicitDisabled)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new RecoverySource(true);
        var cast = new SenderSession().RunAsync(Endpoint(listener), new(), source, _ => { }, limit.Token);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        var offer = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(4, Assert.Single(offer.Json().GetProperty("versions").EnumerateArray()).GetInt32());
        var hello = Hello();
        if (explicitDisabled) hello["streamRecovery"] = false;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);

        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));

        Assert.Contains("streamRecovery v2 acknowledgement", error.Message);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], limit.Token));
        Assert.False(listener.Pending());
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SupportedSessionDelegatesToIncarnatedRecoveryLane(bool ipv6, bool clock)
    {
        if (ipv6 && !Socket.OSSupportsIPv6) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var address = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        using var listener = new TcpListener(address, 0);
        listener.Start();
        var source = new RecoverySource(true);
        var cast = new SenderSession().RunAsync(new(address, ((IPEndPoint)listener.LocalEndpoint).Port,
            "Synthetic", false), new(), source, _ => { }, limit.Token);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        await Wire.ReadAsync(stream, limit.Token);
        var hello = Hello();
        if (!clock) hello.Remove("videoClockVersion");
        hello["streamRecovery"] = true;
        hello["streamRecoveryVersion"] = StreamRecovery.Version;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.False(request.Json().TryGetProperty("videoClock", out _));
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { 1 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), limit.Token);
        using var video = await listener.AcceptTcpClientAsync(limit.Token);
        var laneHello = await Wire.ReadAsync(video.GetStream(), limit.Token);
        Assert.Equal(MessageType.Hello, laneHello.Type);
        Assert.Equal(request.Session, laneHello.Session);
        Assert.Equal("media", StrictJson.String(laneHello.Json(), "role", 16));
        Assert.Equal("video", StrictJson.String(laneHello.Json(), "channel", 16));
        Assert.Equal(1, StrictJson.Integer(laneHello.Json(), "incarnation"));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session,
            new { reason = "fixture complete" }), limit.Token);
        Message ended;
        do { ended = await Wire.ReadAsync(stream, limit.Token); }
        while (ended.Type is MessageType.Ping or MessageType.Pong);
        Assert.Equal(MessageType.SessionEnd, ended.Type);
        await cast.WaitAsync(limit.Token);
        Assert.True(source.Disposed);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task DualTrackRequiresIndependentClockAcknowledgement()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new RecoverySource(true);
        var cast = new SenderSession().RunAsync(Endpoint(listener), new(EnableAudio: true), source,
            _ => { }, limit.Token, new Audio());
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        await Wire.ReadAsync(stream, limit.Token);
        var hello = Hello();
        hello.Remove("videoClockVersion");
        hello["streamRecovery"] = true;
        hello["streamRecoveryVersion"] = StreamRecovery.Version;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.Contains("videoClock", error.Message);
        Assert.False(listener.Pending());
    }

    private sealed class Audio : IAudioSource
    {
        public System.Text.Json.Nodes.JsonNode Configuration => throw new NotSupportedException();
        public void BeginTransmission() => throw new NotSupportedException();
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AllEnabledLanesFailWithActualErrorRatherThanNormalStop()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new RecoverySource(true, fail: true);
        var cast = new SenderSession().RunAsync(Endpoint(listener), new(), source, _ => { }, limit.Token);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        await Wire.ReadAsync(stream, limit.Token);
        var hello = Hello();
        hello["streamRecovery"] = true;
        hello["streamRecoveryVersion"] = StreamRecovery.Version;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { 1 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), limit.Token);
        var failure = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(MessageType.Error, failure.Type);
        Assert.True(StrictJson.Boolean(failure.Json(), "fatal"));
        Assert.Contains("capture fixture failure", StrictJson.String(failure.Json(), "message", 2048));
        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.Contains("capture fixture failure", error.ToString());
        Assert.True(source.Disposed);
        Assert.Equal(1, source.Disposals);
    }

    private static ReceiverEndpoint Endpoint(TcpListener listener) =>
        new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic", false);

    private static System.Text.Json.Nodes.JsonObject Hello() =>
        JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Synthetic"), ("uncappedFps", true), ("videoClockVersion", 1), ("audioRecoveryCommitRevision", 1),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));

    [Fact]
    public async Task PublicDefaultOffersOnlyV4WithoutProbingOrFallback()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var cast = new SenderSession().RunAsync(
            Endpoint(listener), new(), new RecoverySource(true), _ => { }, limit.Token);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var offer = await Wire.ReadAsync(control.GetStream(), limit.Token);
        Assert.Equal(4, Assert.Single(offer.Json().GetProperty("versions").EnumerateArray()).GetInt32());
        await Wire.WriteAsync(control.GetStream(), Message.Control(MessageType.Reject, 0,
            new { code = "BUSY", message = "fixture complete" }), limit.Token);
        await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.False(listener.Pending());
    }

    private class Source(bool fail = false) : IVideoSource
    {
        public bool Prepared { get; private set; }
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public int Disposals { get; private set; }
        public string EncoderName => "Synthetic";
        public int Width => 640;
        public int Height => 360;
        public ValueTask PrepareAsync(CancellationToken token) { Prepared = true; return ValueTask.CompletedTask; }
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync(
            [EnumeratorCancellation] CancellationToken token)
        {
            Started = true;
            if (fail) throw new IOException("capture fixture failure");
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            yield break;
        }
        public ValueTask DisposeAsync() { Disposals++; Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class RecoverySource(bool supported, bool fail = false) : Source(fail), IRecoverableVideoSource
    {
        public bool SupportsStreamRecovery => supported;
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
    }
}
