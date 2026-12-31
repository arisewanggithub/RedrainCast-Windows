using System.Net;
using System.Net.Sockets;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class RecoverySenderLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeAcceptanceClosesControlWithoutStopOrAcknowledgementWait(bool partialAcceptance)
    {
        await using var fixture = new Fixture();
        await fixture.HandshakeAsync();
        if (partialAcceptance)
        {
            using var bytes = new MemoryStream();
            await Wire.WriteAsync(bytes, fixture.Acceptance(), fixture.Limit.Token);
            await fixture.Control!.WriteAsync(bytes.ToArray().AsMemory(0, 7), fixture.Limit.Token);
        }
        fixture.Stop.Cancel();
        await fixture.Run.WaitAsync(TimeSpan.FromSeconds(1), fixture.Limit.Token);
        try { Assert.Equal(0, await fixture.Control!.ReadAsync(new byte[1], fixture.Limit.Token)); }
        catch (IOException) when (partialAcceptance) { }
        fixture.AssertSourceRetired(started: false);
    }

    [Theory]
    [InlineData("video", false, false)]
    [InlineData("audio", false, false)]
    [InlineData("video", true, false)]
    [InlineData("audio", true, false)]
    [InlineData("audio", false, true)]
    [InlineData("audio", true, true)]
    public async Task LocalStopDuringAssociationKeepsReaderForAcknowledgementAndCrossedStop(
        string channel, bool crossedStop, bool selected)
    {
        await using var fixture = new Fixture(selected);
        await fixture.HandshakeAsync();
        await fixture.AssociateUntilAsync(channel);
        fixture.Stop.Cancel();
        var stop = await fixture.ReadControlAsync();
        Assert.Equal(MessageType.Stop, stop.Type);
        Assert.Equal("user", StrictJson.String(stop.Json(), "reason", 1024));
        await fixture.SendControlAsync(MessageType.Ping, new { nonce = 42 });
        var pong = await fixture.ReadControlAsync();
        Assert.Equal(MessageType.Pong, pong.Type);
        Assert.Equal(42, StrictJson.Integer(pong.Json(), "nonce"));
        if (crossedStop)
        {
            await fixture.SendControlAsync(MessageType.Stop, new { reason = "receiver crossed stop" });
            var ended = await fixture.ReadControlAsync().WaitAsync(TimeSpan.FromSeconds(1), fixture.Limit.Token);
            Assert.Equal(MessageType.SessionEnd, ended.Type);
            Assert.Equal("receiver crossed stop", StrictJson.String(ended.Json(), "reason", 1024));
        }
        else
            await fixture.SendControlAsync(MessageType.SessionEnd, new { reason = "user" });
        await fixture.Run.WaitAsync(TimeSpan.FromSeconds(1), fixture.Limit.Token);
        fixture.AssertSourceRetired(started: true);
    }

    [Theory]
    [InlineData("fatal", false)]
    [InlineData("protocol", false)]
    [InlineData("eof", false)]
    [InlineData("fatal", true)]
    [InlineData("protocol", true)]
    [InlineData("eof", true)]
    public async Task ControlFailureDuringLocalStopIsNotConvertedToSuccess(string failure, bool selected)
    {
        await using var fixture = new Fixture(selected);
        await fixture.HandshakeAsync();
        await fixture.AssociateUntilAsync("audio");
        fixture.Stop.Cancel();
        Assert.Equal(MessageType.Stop, (await fixture.ReadControlAsync()).Type);
        if (failure == "fatal")
            await fixture.SendControlAsync(MessageType.Error,
                new { code = "DECODER_FAILED", message = "independent decoder failure", fatal = true });
        else if (failure == "eof")
            fixture.CloseControl();
        else
            await fixture.SendControlAsync(MessageType.Pong, new { invalid = "missing nonce" });
        var error = await Assert.ThrowsAsync<IOException>(
            () => fixture.Run.WaitAsync(TimeSpan.FromSeconds(1), fixture.Limit.Token));
        if (failure == "eof")
        {
            Assert.IsAssignableFrom<IOException>(error.InnerException);
            Assert.DoesNotContain("Recovery Stop acknowledgement failed", error.Message);
        }
        else Assert.Contains(failure == "fatal" ? "independent decoder failure" : "nonce", error.Message);
        fixture.AssertSourceRetired(started: true);
    }

    [Fact]
    public async Task FatalVideoRecoveryTimeoutStopsEntireSessionWithoutRetryOrStopExchange()
    {
        await using var fixture = new Fixture();
        await fixture.HandshakeAsync();
        await fixture.AssociateUntilAsync("audio");
        await fixture.SendControlAsync(MessageType.Error,
            new { code = "TIMEOUT", message = "Video recovery exceeded its original ten-second deadline", fatal = true });
        var error = await Assert.ThrowsAsync<IOException>(
            () => fixture.Run.WaitAsync(TimeSpan.FromSeconds(2), fixture.Limit.Token));
        Assert.Contains("TIMEOUT: Video recovery exceeded its original ten-second deadline", error.Message);
        fixture.AssertSourceRetired(started: true);
        Assert.True(fixture.Audio.Disposed);
        Assert.Equal(0, await fixture.Control!.ReadAsync(new byte[1], fixture.Limit.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedVideoStartupFailureWithHealthyAudioIsFatalAndRetainsEncoderCause(bool wrapped)
    {
        await using var fixture = new Fixture(selected: true);
        await fixture.HandshakeAsync();
        await fixture.AssociateUntilAsync("audio");
        await fixture.Audio.Entered.Task.WaitAsync(fixture.Limit.Token);
        var cause = new VideoSyncEncoderException("Missing native output timestamp.");
        Exception failure = wrapped ? new IOException("Worker failed.", cause) : cause;

        fixture.FailVideo(failure);

        var fatal = await fixture.ReadControlAsync().WaitAsync(TimeSpan.FromSeconds(2), fixture.Limit.Token);
        Assert.Equal(MessageType.Error, fatal.Type);
        Assert.Equal("CAPTURE_FAILED", StrictJson.String(fatal.Json(), "code", 80));
        Assert.True(StrictJson.Boolean(fatal.Json(), "fatal"));
        Assert.Equal(failure.Message, StrictJson.String(fatal.Json(), "message", 2048));
        var error = await Assert.ThrowsAsync<IOException>(
            () => fixture.Run.WaitAsync(TimeSpan.FromSeconds(2), fixture.Limit.Token));
        Assert.True(VideoSyncEncoderException.Contains(error));
        Assert.Contains(failure.Message, error.Message);
        fixture.AssertSourceRetired(started: true);
        Assert.True(fixture.Audio.Disposed);
        Assert.False(fixture.Stop.IsCancellationRequested);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public readonly CancellationTokenSource Limit = new(TimeSpan.FromSeconds(8));
        public readonly CancellationTokenSource Stop = new();
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> peers = [];
        private readonly Source source = new();
        public readonly Audio Audio = new();
        private readonly bool selected;
        private long session;
        public Task Run { get; }
        public NetworkStream? Control { get; private set; }

        public Fixture(bool selected = false)
        {
            this.selected = selected;
            listener.Start();
            Run = new SenderSession().RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Recovery test", false),
                new(EnableAudio: true, AudioCodec: "raw", SyncVideoToAudio: selected),
                source, _ => { }, Stop.Token, Audio);
        }

        public async Task HandshakeAsync()
        {
            var client = await listener.AcceptTcpClientAsync(Limit.Token);
            peers.Add(client);
            Control = client.GetStream();
            Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(Control, Limit.Token)).Type);
            var acknowledgement = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
                ("name", "Test receiver"), ("uncappedFps", true), ("streamRecovery", true),
                ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
                ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
            if (selected) acknowledgement["windowsEstimatedAudioLedPresentationVersion"] = 1;
            await Wire.WriteAsync(Control, Message.Control(MessageType.Hello, 0, acknowledgement), Limit.Token);
            var request = await ReadControlAsync();
            Assert.Equal(MessageType.SessionRequest, request.Type);
            session = request.Session;
        }

        public Message Acceptance() => Message.Control(MessageType.SessionAccept, session,
            new { tracks = new[] { 1, 2 }, mediaToken = new string('A', 64),
                receiverOptions = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000, AudioQueueLimitMs: 2000)) });
        public void CloseControl() => peers[0].Close();
        public void FailVideo(Exception error)
        {
            source.DisposalFailure = new IOException("Secondary video shutdown failure.");
            source.Failure.TrySetResult(error);
        }
        public Task<Message> ReadControlAsync() => Wire.ReadAsync(Control!, Limit.Token).AsTask();
        public Task SendControlAsync(MessageType type, object payload) =>
            Wire.WriteAsync(Control!, Message.Control(type, session, payload), Limit.Token).AsTask();

        public async Task AssociateUntilAsync(string pendingChannel)
        {
            await Wire.WriteAsync(Control!, Acceptance(), Limit.Token);
            var channels = new HashSet<string>();
            for (var index = 0; index < 2; index++)
            {
                var client = await listener.AcceptTcpClientAsync(Limit.Token);
                peers.Add(client);
                var hello = await Wire.ReadAsync(client.GetStream(), Limit.Token);
                Assert.Equal(MessageType.Hello, hello.Type);
                var channel = StrictJson.String(hello.Json(), "channel", 16);
                Assert.Contains(channel, new[] { "video", "audio" });
                Assert.True(channels.Add(channel));
                Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
                if (channel == pendingChannel)
                {
                    await source.Entered.Task.WaitAsync(Limit.Token);
                    return;
                }
                await Wire.WriteAsync(client.GetStream(), Message.Control(MessageType.Hello, session,
                    new { channel, incarnation = 1 }), Limit.Token);
            }
        }

        public void AssertSourceRetired(bool started)
        {
            Assert.Equal(started, source.Started);
            Assert.True(source.Disposed);
        }

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            foreach (var peer in peers) peer.Dispose();
            listener.Stop();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (IOException) { }
            finally { Stop.Dispose(); Limit.Dispose(); }
        }
    }

    private sealed class Source : IRecoverableVideoSource, IWindowsSenderTimingSource
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<Exception?> Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? DisposalFailure;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public string EncoderName => "Test recovery source";
        public int Width => 640;
        public int Height => 360;
        public bool SupportsStreamRecovery => true;
        public void EnableWindowsEstimatedTiming() { }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Started = true;
            Entered.TrySetResult();
            if (await Failure.Task.WaitAsync(token) is { } failure) throw failure;
            yield break;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return DisposalFailure is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
        }
    }

    private sealed class Audio : IAudioSource, IWindowsSenderTimingSource
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public void EnableWindowsEstimatedTiming() { }
        public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(("codec", "raw"),
            ("sampleRate", 48000), ("channels", 2), ("sampleFormat", "s16le"),
            ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Entered.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(token);
            yield break;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
