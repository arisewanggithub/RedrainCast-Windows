using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Tests;

public sealed class TeardownTests
{
    private sealed class Source : IRecoverableVideoSource
    {
        private readonly JsonDocument fixture = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
        public readonly TaskCompletionSource Fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource DisposalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task BeforeDispose { get; init; } = Task.CompletedTask;
        public bool Disposed;
        public bool SupportsStreamRecovery => true;
        public string EncoderName => "Synthetic teardown test source";
        private JsonElement Generation => fixture.RootElement.GetProperty("generations")[0];
        public int Width => Generation.GetProperty("width").GetInt32();
        public int Height => Generation.GetProperty("height").GetInt32();
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            var frame = Generation.GetProperty("frames")[0];
            yield return new(Convert.FromBase64String(frame.GetProperty("data").GetString()!),
                (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency),
                Convert.FromBase64String(frame.GetProperty("configuration").GetString()!));
            await Fail.Task.WaitAsync(token);
            throw new IOException("Original capture failure");
        }
        public async ValueTask DisposeAsync()
        {
            DisposalStarted.TrySetResult();
            await BeforeDispose;
            Disposed = true;
            fixture.Dispose();
        }
    }

    private sealed class Peer : IDisposable
    {
        public readonly TcpClient Control, Video;
        public readonly long Session;
        public NetworkStream Stream => Control.GetStream();
        private Peer(TcpClient control, TcpClient video, long session) =>
            (Control, Video, Session) = (control, video, session);

        public static async Task<Peer> Connect(TcpListener listener, CancellationToken token)
        {
            var control = await listener.AcceptTcpClientAsync(token);
            var stream = control.GetStream();
            var hello = await Wire.ReadAsync(stream, token);
            Assert.Equal(MessageType.Hello, hello.Type);
            Assert.True(StrictJson.Boolean(hello.Json(), "uncappedFps"));
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0,
                new { role = "receiver", versions = new[] { 4 }, name = "Test", uncappedFps = true,
                    streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 2, videoClockVersion = 1,
                    receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue }), token);
            var request = await Wire.ReadAsync(stream, token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            Assert.Equal(0, request.Json().GetProperty("video").GetProperty("maxFps").GetInt32());
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
                new { tracks = new[] { 1 }, mediaToken = new string('A', 64),
                    videoClock = new { version = 1, mode = "independent" },
                    receiverOptions = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000)) }), token);
            var video = await listener.AcceptTcpClientAsync(token);
            await Attach(video, "video");
            Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(video.GetStream(), token)).Type);
            await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 1, 1, -1, 0,
                """{"ok":true,"incarnation":1}"""u8.ToArray()), token);
            return new(control, video, request.Session);

            async Task Attach(TcpClient socket, string channel)
            {
                var attach = await Wire.ReadAsync(socket.GetStream(), token);
                Assert.Equal(MessageType.Hello, attach.Type);
                var incarnation = attach.Json().GetProperty("incarnation").GetInt32();
                await Wire.WriteAsync(socket.GetStream(), Message.Control(MessageType.Hello, request.Session,
                    new { channel, incarnation }), token);
            }
        }

        public void Eof() => Video.Client.Shutdown(SocketShutdown.Send);
        public Task Error(string code, string message, bool fatal, CancellationToken token, long? session = null) =>
            Wire.WriteAsync(Stream, Message.Control(MessageType.Error, session ?? Session, new { code, message, fatal }), token).AsTask();
        public void Dispose() { Video.Dispose(); Control.Dispose(); }
    }

    [Theory]
    [InlineData("Exact bounded receiver failure")]
    [InlineData("First receiver line\r\nSecond\tline\nFinal")]
    public async Task MediaEofPreservesFatalErrorArriving350MsLater(string detail)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(MaxSize: source.Width), source, _ => { }, default);
        using var peer = await Peer.Connect(listener, timeout.Token);
        var watch = Stopwatch.StartNew();
        peer.Eof();
        await Task.Delay(350, timeout.Token);
        Assert.False(run.IsCompleted);
        await peer.Error("DECODER_FAILED", detail, true, timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains($"DECODER_FAILED: {detail}", error.Message);
        Exception original = error;
        while (original.InnerException is { } inner) original = inner;
        Assert.Equal($"DECODER_FAILED: {detail}", original.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("wrong-session")]
    [InlineData("oversized")]
    [InlineData("wrong-type")]
    public async Task MalformedControlRemainsFatalDuringMediaLaneReattachment(string invalid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { BeforeDispose = cleanup.Task };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(MaxSize: source.Width), source, _ => { }, default);
        try
        {
            using var peer = await Peer.Connect(listener, timeout.Token);
            peer.Eof();
            using var replacement = await listener.AcceptTcpClientAsync(timeout.Token);
            var attach = await Wire.ReadAsync(replacement.GetStream(), timeout.Token);
            Assert.Equal(2, attach.Json().GetProperty("incarnation").GetInt32());
            var stoppedAt = Stopwatch.GetTimestamp();
            await Task.Delay(350, timeout.Token);
            try
            {
                if (invalid == "wrong-type")
                    await Wire.WriteAsync(peer.Stream, Message.Control(MessageType.Error, peer.Session,
                        new { code = "DECODER_FAILED", message = "Do not replace", fatal = "true" }), timeout.Token);
                else
                    await peer.Error(invalid == "unknown" ? "UNRECOGNIZED" : "DECODER_FAILED",
                        invalid == "oversized" ? new string('x', 2049) : "Do not replace", true,
                        timeout.Token, invalid == "wrong-session" ? peer.Session + 1 : null);
            }
            catch (IOException) when (invalid == "wrong-session")
            {
                // Rejection can close the socket before the fake peer's write completes.
                // The exact terminal protocol failure is still required below.
            }
            Message terminal;
            do
            {
                terminal = await Wire.ReadAsync(peer.Stream, timeout.Token);
                Assert.True(terminal.Type is MessageType.Ping or MessageType.Error);
                Assert.Equal(peer.Session, terminal.Session);
            } while (terminal.Type == MessageType.Ping);
            var elapsed = Stopwatch.GetElapsedTime(stoppedAt);
            Assert.Equal(MessageType.Error, terminal.Type);
            Assert.Equal(peer.Session, terminal.Session);
            Assert.True(terminal.Json().GetProperty("fatal").GetBoolean());
            Assert.True(elapsed < TimeSpan.FromSeconds(3), $"Terminal error took {elapsed} after EOF observation.");
            // Terminal framing must not wait for blocked capture cleanup.
            await source.DisposalStarted.Task.WaitAsync(timeout.Token);
            Assert.False(run.IsCompleted);
        }
        finally { cleanup.TrySetResult(); }
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains(invalid switch
        {
            "unknown" => "Unknown receiver error code.",
            "wrong-session" => "Recovery control session changed.",
            "oversized" => "message is too long.",
            "wrong-type" => "Missing or invalid fatal.",
            _ => throw new InvalidOperationException(invalid)
        }, error.Message);
        Exception original = error;
        while (original.InnerException is { } inner) original = inner;
        Assert.IsType<ProtocolException>(original);
        Assert.DoesNotContain("Do not replace", error.Message);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task NonfatalWarningAndRemoteStopDuringMediaReattachmentKeepControlFraming()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(MaxSize: source.Width), source, _ => { }, default);
        using var peer = await Peer.Connect(listener, timeout.Token);
        peer.Eof();
        using var replacement = await listener.AcceptTcpClientAsync(timeout.Token);
        Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(replacement.GetStream(), timeout.Token)).Type);
        await peer.Error("DECODER_FAILED", "Nonfatal warning", false, timeout.Token);
        await Wire.WriteAsync(peer.Stream, Message.Control(MessageType.Ping, peer.Session, new { nonce = 42 }), timeout.Token);
        await Wire.WriteAsync(peer.Stream, Message.Control(MessageType.Stop, peer.Session, new { reason = "normal remote stop" }), timeout.Token);
        Message response;
        do
        {
            response = await Wire.ReadAsync(peer.Stream, timeout.Token);
            Assert.True(response.Type is MessageType.Pong or MessageType.SessionEnd);
        } while (response.Type != MessageType.SessionEnd);
        await run.WaitAsync(timeout.Token);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task CaptureFailurePrecedesAndSurvivesLatePeerFatal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(MaxSize: source.Width), source, _ => { }, default);
        using var peer = await Peer.Connect(listener, timeout.Token);
        source.Fail.TrySetResult();
        var response = await Wire.ReadAsync(peer.Stream, timeout.Token);
        Assert.Equal(MessageType.Error, response.Type);
        Assert.Contains("Original capture failure", response.Json().GetProperty("message").GetString());
        await Task.Delay(350, timeout.Token);
        try { await peer.Error("DECODER_FAILED", "Late receiver failure", true, timeout.Token); }
        catch (IOException) { }
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("Original capture failure", error.Message);
        Assert.DoesNotContain("Late receiver", error.Message);
    }

    [Fact]
    public async Task SilentMediaReattachmentCannotExtendItsTenSecondAttempt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(MaxSize: source.Width), source, _ => { }, default);
        using var peer = await Peer.Connect(listener, timeout.Token);
        var watch = Stopwatch.StartNew();
        peer.Eof();
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.InRange(watch.Elapsed.TotalSeconds, 8, 13);
    }
}
