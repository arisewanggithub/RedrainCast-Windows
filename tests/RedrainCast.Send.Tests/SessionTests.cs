using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SessionTests
{
    private sealed class MediaPeers(TcpClient video, TcpClient? audio) : IDisposable
    {
        public NetworkStream Video => video.GetStream();
        public NetworkStream Audio => audio!.GetStream();
        public void Dispose() { video.Dispose(); audio?.Dispose(); }
    }

    private static async Task<MediaPeers> AcceptMedia(TcpListener listener, NetworkStream control, long session,
        CancellationToken token, bool audio = false)
    {
        var mediaToken = new string('A', 64);
        await Wire.WriteAsync(control, Message.Control(MessageType.SessionAccept, session,
            new { tracks = audio ? new[] { 1, 2 } : [1], mediaToken,
                receiverOptions = ReceiverOptionProtocol.WireValue(new(false, 2000, audio ? 2000 : null)) }), token);
        TcpClient? video = null, sound = null;
        try
        {
            for (var index = 0; index < (audio ? 2 : 1); index++)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                var hello = await Wire.ReadAsync(client.GetStream(), token);
                Assert.Equal(MessageType.Hello, hello.Type);
                Assert.Equal(session, hello.Session);
                Assert.Equal("media", StrictJson.String(hello.Json(), "role", 16));
                var channel = StrictJson.String(hello.Json(), "channel", 16);
                Assert.Contains(channel, audio ? new[] { "video", "audio" } : ["video"]);
                if (channel == "video") { Assert.Null(video); video = client; }
                else { Assert.Null(sound); sound = client; }
                Assert.Equal(mediaToken, StrictJson.String(hello.Json(), "token", 64));
                Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
                await Wire.WriteAsync(client.GetStream(), Message.Control(MessageType.Hello, session,
                    new { channel, incarnation = 1 }), token);
            }
            return new(video!, sound);
        }
        catch { video?.Dispose(); sound?.Dispose(); throw; }
    }

    private sealed class Audio : IAudioSource
    {
        public bool Started, Muted, Disposed;
        public System.Text.Json.Nodes.JsonNode Configuration => RedrainCast.Protocol.JsonData.Object(
            ("codec", "raw"), ("sampleRate", 48000), ("channels", 2),
            ("csd", RedrainCast.Protocol.JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { Started = true; Muted = true; }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            while (true)
            {
                var pts = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 /
                    System.Diagnostics.Stopwatch.Frequency);
                yield return new(new byte[1920], pts);
                await Task.Delay(10, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; Muted = false; return ValueTask.CompletedTask; }
    }

    private sealed class PendingAssociation(List<TcpClient> peers) : IDisposable
    {
        public NetworkStream Stream => peers[^1].GetStream();
        public void EndOutput() => peers[^1].Client.Shutdown(SocketShutdown.Send);
        public void Dispose() { foreach (var peer in peers) peer.Dispose(); }
    }

    private static async Task<PendingAssociation> AcceptPendingMedia(TcpListener listener, long session,
        string pendingChannel, CancellationToken token)
    {
        var peers = new List<TcpClient>();
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var peer = await listener.AcceptTcpClientAsync(token);
                peers.Add(peer);
                var hello = await Wire.ReadAsync(peer.GetStream(), token);
                Assert.Equal(session, hello.Session);
                Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
                var channel = StrictJson.String(hello.Json(), "channel", 16);
                if (channel == pendingChannel) return new(peers);
                await Wire.WriteAsync(peer.GetStream(), Message.Control(MessageType.Hello, session,
                    new { channel, incarnation = 1 }), token);
            }
            throw new InvalidOperationException("The selected media lane did not connect.");
        }
        catch { foreach (var peer in peers) peer.Dispose(); throw; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcknowledgedStopStillSurfacesSourceCleanupFailure(bool receiverStop)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var cleanupFailure = new IOException("Capture worker exited with exit code 1: fixtureCleanupFailure");
        var source = new Source { DisposalFailure = cleanupFailure };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: false), source, _ => { }, stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        Message reply;
        if (receiverStop)
        {
            await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session,
                new { reason = "receiver stopped" }), timeout.Token);
            reply = await Wire.ReadAsync(stream, timeout.Token);
            Assert.True(reply.Type is MessageType.SessionEnd or MessageType.Error);
        }
        else
        {
            stop.Cancel();
            reply = await Wire.ReadAsync(stream, timeout.Token);
            Assert.True(reply.Type is MessageType.Stop or MessageType.Error);
            if (reply.Type == MessageType.Stop)
                await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                    new { reason = "user" }), timeout.Token);
        }
        if (reply.Type == MessageType.Error)
        {
            Assert.True(StrictJson.Boolean(reply.Json(), "fatal"));
            Assert.Contains("fixtureCleanupFailure", StrictJson.String(reply.Json(), "message", 2048));
        }
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Same(cleanupFailure, error.InnerException?.InnerException);
        Assert.True(source.Disposed);
    }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LateFinalReadinessAfterStopDoesNotRetireTheAcknowledgementReader(bool audioEnabled)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stop = new CancellationTokenSource();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var source = new Source();
            var audio = audioEnabled ? new Audio() : null;
            var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
                new(EnableAudio: audioEnabled, AudioCodec: "raw"), source, _ => { }, stop.Token, audio);
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = peer.GetStream();
            var request = await Handshake(stream, timeout.Token);
            using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token, audioEnabled);
            Message configuration;
            try { configuration = await Wire.ReadAsync(media.Video, timeout.Token); }
            catch (EndOfStreamException) { await run; throw; }
            Assert.Equal(MessageType.StreamConfig, configuration.Type);
            if (audioEnabled)
                Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
            if (audioEnabled)
                await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 1, 1, -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
            stop.Cancel();
            Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, audioEnabled ? 2u : 1u, 1,
                -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session, new { reason = "user" }), timeout.Token);
            await run.WaitAsync(timeout.Token);
            Assert.True(source.Disposed);
            if (audio != null) { Assert.False(audio.Started); Assert.True(audio.Disposed); }
        }
    [Theory]
    [InlineData("video", false, false)]
    [InlineData("audio", false, false)]
    [InlineData("video", true, false)]
    [InlineData("audio", true, false)]
    [InlineData("video", false, true)]
    [InlineData("audio", false, true)]
    [InlineData("video", true, true)]
    [InlineData("audio", true, true)]
    public async Task ReceiverStopDuringMediaAssociationAcknowledgesAndRetiresCapture(
        string channel, bool rejectAttachment, bool probeControl)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source { SupportsStreamRecovery = true };
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), source, _ => { }, default, audio);
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        var request = await Handshake(stream, timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { 1, 2 }, mediaToken = new string('A', 64),
                receiverOptions = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000, AudioQueueLimitMs: 2000)) }), timeout.Token);
        using var pending = await AcceptPendingMedia(listener, request.Session, channel, timeout.Token);
        {
            if (probeControl)
            {
                await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, request.Session, new { nonce = 42 }), timeout.Token);
                Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // STOP may retire the media socket immediately; finish its rejection before requesting retirement.
            if (rejectAttachment)
                await Wire.WriteAsync(pending.Stream, Message.Control(MessageType.Reject, request.Session,
                    new { code = "SESSION_ENDED", message = "Receiver is ending this media session." }), timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session,
                new { reason = "receiver stopped during setup" }), timeout.Token);
            Message ended;
            do
            {
                ended = await Wire.ReadAsync(stream, timeout.Token);
                Assert.True(ended.Type is MessageType.Stop or MessageType.SessionEnd);
            } while (ended.Type == MessageType.Stop);
            Assert.Equal(MessageType.SessionEnd, ended.Type);
            Assert.Equal("receiver stopped during setup", StrictJson.String(ended.Json(), "reason", 1024));
            await run.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
            Assert.True(source.Disposed);
            Assert.False(audio.Started);
            Assert.False(audio.Muted);
            Assert.True(audio.Disposed);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task AssociationFailureOrLocalCancelRetiresTheAcceptedSession(
        bool reject, bool attachVideoFirst, bool endingRejection)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var audio = new Audio();
        var channel = attachVideoFirst ? "audio" : "video";
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableVideo: !attachVideoFirst, EnableAudio: attachVideoFirst, AudioCodec: "raw"),
            attachVideoFirst ? null : source, _ => { }, stop.Token, attachVideoFirst ? audio : null);
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        var request = await Handshake(stream, timeout.Token, audioOnly: attachVideoFirst);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { attachVideoFirst ? 2 : 1 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), timeout.Token);
        using var pending = await AcceptPendingMedia(listener, request.Session, channel, timeout.Token);
        {
            if (reject)
                await Wire.WriteAsync(pending.Stream, Message.Control(MessageType.Reject, request.Session,
                    new { code = endingRejection ? "SESSION_ENDED" : "PROTOCOL", message = "Synthetic attachment rejection" }), timeout.Token);
            else stop.Cancel();
            Assert.Equal(reject && !endingRejection ? MessageType.Error : MessageType.Stop,
                (await Wire.ReadAsync(stream, timeout.Token)).Type);
            if (!reject || endingRejection)
                await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                    new { reason = "accepted session retired" }), timeout.Token);
            if (reject)
            {
                var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
                Assert.Contains("Synthetic attachment rejection", error.Message);
            }
            else await run.WaitAsync(timeout.Token);
            if (attachVideoFirst) Assert.True(audio.Disposed);
            else Assert.True(source.Disposed);
        }
    }

    [Theory]
    [InlineData("video", "channel")]
    [InlineData("audio", "channel")]
    [InlineData("video", "session")]
    [InlineData("audio", "session")]
    [InlineData("video", "type")]
    [InlineData("audio", "type")]
    [InlineData("video", "rejection")]
    [InlineData("audio", "rejection")]
    [InlineData("video", "wrong-session-ended")]
    [InlineData("audio", "wrong-session-ended")]
    [InlineData("video", "eof")]
    [InlineData("audio", "eof")]
    public async Task ReceiverStopDoesNotHideGenuineAssociationFailures(string channel, string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var audio = new Audio();
        var audioOnly = channel == "audio";
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableVideo: !audioOnly, EnableAudio: audioOnly, AudioCodec: "raw"), audioOnly ? null : source,
            _ => { }, default, audioOnly ? audio : null);
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        var request = await Handshake(stream, timeout.Token, audioOnly);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { audioOnly ? 2 : 1 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), timeout.Token);
        using var pending = await AcceptPendingMedia(listener, request.Session, channel, timeout.Token);
        {
            if (failure == "eof")
            {
                pending.EndOutput();
                using var replacement = await listener.AcceptTcpClientAsync(timeout.Token);
                var hello = await Wire.ReadAsync(replacement.GetStream(), timeout.Token);
                Assert.Equal(2, StrictJson.Integer(hello.Json(), "incarnation"));
                await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session,
                    new { reason = "transport retry verified" }), timeout.Token);
                Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(stream, timeout.Token)).Type);
                await run.WaitAsync(timeout.Token);
                return;
            }
            else
            {
                var reply = failure switch
                {
                    "rejection" => Message.Control(MessageType.Reject, request.Session,
                        new { code = "PROTOCOL", message = "Unrelated attachment rejection" }),
                    "wrong-session-ended" => Message.Control(MessageType.Reject, request.Session + 1,
                        new { code = "SESSION_ENDED", message = "Another session ended" }),
                    _ => Message.Control(failure == "type" ? MessageType.Status : MessageType.Hello,
                        failure == "session" ? request.Session + 1 : request.Session,
                        new { channel = failure == "channel" ? "wrong" : channel, incarnation = 1 })
                };
                await Wire.WriteAsync(pending.Stream, reply, timeout.Token);
            }
            Assert.Equal(MessageType.Error, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            Assert.NotNull(error.InnerException);
            if (audioOnly) Assert.True(audio.Disposed);
            else Assert.True(source.Disposed);
        }
    }

    private sealed class LargeSource : IRecoverableVideoSource
    {
        public string EncoderName => "Test hardware";
        public int Width => SupportsStreamRecovery ? Source.Synthetic.GetProperty("width").GetInt32() : 640;
        public int Height => SupportsStreamRecovery ? Source.Synthetic.GetProperty("height").GetInt32() : 480;
        public bool SupportsStreamRecovery { get; init; } = true;
        public bool Disposed;
        public Func<Task>? BeforeStop { get; init; }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            var data = new byte[4 * 1024 * 1024];
            byte[] configuration = [];
            if (SupportsStreamRecovery)
            {
                var frame = Source.Synthetic.GetProperty("frames")[0];
                var key = Convert.FromBase64String(frame.GetProperty("data").GetString()!);
                configuration = Convert.FromBase64String(frame.GetProperty("configuration").GetString()!);
                key.CopyTo(data, 0);
                new byte[] { 0, 0, 0, 1, 0x0c }.CopyTo(data, key.Length);
                data.AsSpan(key.Length + 5).Fill(0xff);
            }
            else
                new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 1, 0, 0, 0, 1, 0x65, 1 }.CopyTo(data, 0);
            try
            {
                if (SupportsStreamRecovery)
                {
                    while (true)
                    {
                        var pts = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 /
                            System.Diagnostics.Stopwatch.Frequency);
                        yield return new(data, pts, configuration);
                        await Task.Delay(250, token);
                    }
                }
                else
                {
                    yield return new(data, 1000, []);
                    await Task.Delay(Timeout.Infinite, token);
                }
            }
            finally
            {
                if (BeforeStop is not null) await BeforeStop();
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Source : IRecoverableVideoSource
    {
        public static readonly JsonElement Synthetic = LoadSynthetic();
        private static JsonElement LoadSynthetic()
        {
            using var fixture = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
            return fixture.RootElement.GetProperty("generations")[0].Clone();
        }
        public string EncoderName => "Test hardware";
        public int Width => SupportsStreamRecovery ? Synthetic.GetProperty("width").GetInt32() : 640;
        public int Height => SupportsStreamRecovery ? Synthetic.GetProperty("height").GetInt32() : 480;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public bool Prepared { get; private set; }
        public bool SupportsStreamRecovery { get; init; } = true;
        public Func<CancellationToken, Task>? Preparation { get; init; }
        public Exception? DisposalFailure { get; init; }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async ValueTask PrepareAsync(CancellationToken token)
        {
            Prepared = true;
            if (Preparation is not null) await Preparation(token);
        }
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            Started = true;
            if (SupportsStreamRecovery)
            {
                var frame = Synthetic.GetProperty("frames")[0];
                var data = Convert.FromBase64String(frame.GetProperty("data").GetString()!);
                var configuration = Convert.FromBase64String(frame.GetProperty("configuration").GetString()!);
                while (true)
                {
                    var pts = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 /
                        System.Diagnostics.Stopwatch.Frequency);
                    yield return new(data, pts, configuration);
                    await Task.Delay(20, token);
                }
            }
            yield return new([0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 1, 0, 0, 0, 1, 0x65, 1], 1000, []);
            await Task.Delay(Timeout.Infinite, token);
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return DisposalFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(DisposalFailure);
        }
    }

    private static async Task<Message> Handshake(NetworkStream stream, CancellationToken token, bool audioOnly = false)
    {
        var hello = await Wire.ReadAsync(stream, token);
        Assert.Equal(MessageType.Hello, hello.Type);
        var recovery = StreamRecovery.Negotiated(hello.Json());
        var response = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Test receiver"), ("uncappedFps", true),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue),
            ("streamRecovery", recovery), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2));
        if (recovery) response["videoClockVersion"] = 1;
        if (audioOnly) response["audioOnlyVersion"] = 1;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), token);
        var request = await Wire.ReadAsync(stream, token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        return request;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData(null, true)]
    [InlineData("false", true)]
    public async Task UncappedRequiresExplicitAcknowledgementBeforeEitherRequestPath(string? capability, bool recovery)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Old receiver", false),
            new(EnableAudio: true, AudioCodec: "raw"), source, _ => { }, timeout.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        var offer = await Wire.ReadAsync(stream, timeout.Token);
        Assert.True(StrictJson.Boolean(offer.Json(), "uncappedFps"));
        var hello = RedrainCast.Protocol.JsonData.Object(("role", "receiver"),
            ("versions", RedrainCast.Protocol.JsonData.Value(new[] { 4 })), ("name", "Old receiver"),
            ("streamRecovery", recovery), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2));
        if (capability is not null) hello["uncappedFps"] = System.Text.Json.Nodes.JsonNode.Parse(capability);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), timeout.Token);
        var error = await Assert.ThrowsAsync<UncappedFpsUnavailableException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("Update the receiver or select a positive FPS cap", error.Message);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
        Assert.False(source.Started);
        Assert.False(audio.Started);
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, null)]
    [InlineData(60, false)]
    [InlineData(120, null)]
    public async Task NegotiationPreservesZeroOrPositiveCapsWithoutFallback(int fps, bool? capability)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Receiver", false),
            new(MaxFps: fps), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        Assert.True(StrictJson.Boolean((await Wire.ReadAsync(stream, timeout.Token)).Json(), "uncappedFps"));
        var hello = RedrainCast.Protocol.JsonData.Object(("role", "receiver"),
            ("versions", RedrainCast.Protocol.JsonData.Value(new[] { 4 })), ("name", "Receiver"),
            ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        if (capability is { } supported) hello["uncappedFps"] = supported;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), timeout.Token);
        var request = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.Equal(fps, StrictJson.Integer(request.Json().GetProperty("video"), "maxFps"));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
            new { code = "BUSY", message = "Bounded admission test" }), timeout.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(0, "\"true\"")]
    [InlineData(60, "\"true\"")]
    [InlineData(0, "null")]
    [InlineData(60, "null")]
    [InlineData(0, "1")]
    [InlineData(60, "0")]
    [InlineData(0, "{}")]
    [InlineData(60, "[]")]
    public async Task MalformedAcknowledgementIsRejectedEvenForCappedRequests(int fps, string capability)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Malformed receiver", false),
            new(MaxFps: fps), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        await Wire.ReadAsync(stream, timeout.Token);
        var hello = RedrainCast.Protocol.JsonData.Object(("role", "receiver"),
            ("versions", RedrainCast.Protocol.JsonData.Value(new[] { 4 })), ("name", "Malformed receiver"),
            ("streamRecovery", true), ("streamRecoveryVersion", 2),
            ("audioRecoveryCommitRevision", StreamRecovery.AudioCommitRevision), ("videoClockVersion", 1));
        hello["uncappedFps"] = System.Text.Json.Nodes.JsonNode.Parse(capability);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.IsType<ProtocolException>(error.InnerException);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationPrecedesNegotiationAndRejectionNeverStartsCapture(bool recovery)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { Preparation = token => prepared.Task.WaitAsync(token) };
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), source, _ => { }, timeout.Token, audio);
        Assert.True(source.Prepared);
        Assert.False(listener.Pending());
        Assert.False(source.Started);
        Assert.False(audio.Started);
        prepared.SetResult();
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        var hello = JsonData.Object(("role", "receiver"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Test receiver"), ("uncappedFps", true), ("streamRecovery", recovery),
            ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        if (recovery) hello["videoClockVersion"] = 1;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), timeout.Token);
        if (recovery)
        {
            var request = await Wire.ReadAsync(stream, timeout.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
                new { code = "BUSY", message = "Receiver busy" }), timeout.Token);
        }
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        if (!recovery) Assert.Contains("streamRecovery v2 acknowledgement", error.Message);
        Assert.False(source.Started);
        Assert.False(audio.Started);
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
    }

    [Fact]
    public async Task CancellingPreparationRetiresResourcesWithoutConnectingOrCapturing()
    {
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source { Preparation = token => Task.Delay(Timeout.Infinite, token) };
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), source, _ => { }, stop.Token, audio);
        Assert.True(source.Prepared);
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(listener.Pending());
        Assert.False(source.Started);
        Assert.False(audio.Started);
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
    }

    [Fact]
    public async Task FailedPreparationIsReportedAndRetiredBeforeConnecting()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source { Preparation = _ => Task.FromException(new IOException("No hardware encoder")) };
        var error = await Assert.ThrowsAsync<IOException>(() => new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false), new(), source, _ => { }, default));
        Assert.Contains("No hardware encoder", error.Message);
        Assert.False(listener.Pending());
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task ColdPreparationDoesNotConsumeTheTenSecondMediaBudget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source { Preparation = token => Task.Delay(10_100, token) };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(), source, _ => { }, timeout.Token);
        Assert.True(source.Prepared);
        Assert.False(listener.Pending());
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var request = await Handshake(control.GetStream(), timeout.Token);
        await Wire.WriteAsync(control.GetStream(), Message.Control(MessageType.Reject, request.Session,
            new { code = "BUSY", message = "Receiver busy" }), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("Receiver busy", error.Message);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData("srt")]
    [InlineData("tcp")]
    [InlineData("unknown")]
    public async Task TransportOverrideIsRejectedBeforeCaptureStarts(string kind)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(), source, _ => { }, deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var stream = peer.GetStream();
        var request = await Handshake(stream, deadline.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            new { tracks = new[] { 1 }, mediaTransport = new { kind },
                receiverOptions = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000)) }), deadline.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(deadline.Token));
        Assert.Contains("Only custom TCP", error.Message);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task CaptureWaitsForAcceptanceMediaWaitsForReadinessAndStopIsAcknowledged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(), source, _ => { }, stop.Token);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        Assert.False(source.Started);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token);
        var config = await Wire.ReadAsync(media.Video, timeout.Token);
        Assert.Equal(MessageType.StreamConfig, config.Type);
        Assert.True(source.Started);
        Assert.False(media.Video.DataAvailable);
        await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 1, 1, -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
        var frame = await Wire.ReadAsync(media.Video, timeout.Token);
        Assert.Equal(MessageType.VideoFrame, frame.Type);
        Assert.Equal(1u, frame.Flags);
        stop.Cancel();
        var terminal = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.Stop, terminal.Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session, new { reason = "user" }), timeout.Token);
        await run.WaitAsync(timeout.Token);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task BusyReceiverNeverStartsCapture()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(), source, _ => { }, default);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
            new { code = "BUSY", message = "Already playing" }), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run);
        Assert.Contains("BUSY", error.Message);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task ReceiverStopIsEchoedAndRetiresCapture()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false), new(), source, _ => { }, default);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, new { reason = "receiver user" }), timeout.Token);
        var ended = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.SessionEnd, ended.Type);
        Assert.Equal("receiver user", ended.Json().GetProperty("reason").GetString());
        await run.WaitAsync(timeout.Token);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task WrongTrackReadinessFailsWithoutSendingAnyMedia()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false), new(), source, _ => { }, default);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 1, 2, -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("readiness", error.Message);
        Assert.Equal(MessageType.Error, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task UnsupportedAudioFailsBeforeConnectingAndDisposesItsSource()
    {
        var source = new Source();
        await Assert.ThrowsAsync<NotSupportedException>(() => new SenderSession().RunAsync(
            new(IPAddress.Loopback, 1, "Test", false), new(EnableAudio: true), source, _ => { }, default));
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task EnabledTracksStartIndependentlyAndRestoreOwnedMuteAfterStop()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var video = new Source { SupportsStreamRecovery = true };
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), video, _ => { }, stop.Token, audio);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        Assert.True(request.Json().GetProperty("audio").GetProperty("enabled").GetBoolean());
        Assert.Equal("raw", request.Json().GetProperty("audio").GetProperty("codec").GetString());
        Assert.False(audio.Muted);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token, audio: true);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
        await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 1, 1, -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
        Assert.Equal(MessageType.VideoFrame, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        Assert.False(audio.Muted);
        Assert.False(media.Audio.DataAvailable);
        await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 2, 1, -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
        Assert.Equal(MessageType.AudioPacket, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
        Assert.True(audio.Muted);
        stop.Cancel();
        Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session, new { reason = "user" }), timeout.Token);
        await run.WaitAsync(timeout.Token);
        Assert.True(audio.Disposed);
        Assert.False(audio.Muted);
        Assert.True(video.Disposed);
    }

    [Fact]
    public async Task ReceiverCannotSilentlyRemoveEnabledAudio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var video = new Source { SupportsStreamRecovery = true };
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), video, _ => { }, default, audio);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session, new
        {
            tracks = new[] { 1 }, mediaToken = new string('A', 64),
            receiverOptions = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000, AudioQueueLimitMs: 2000))
        }), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("exactly the requested enabled tracks", error.Message);
        Assert.False(video.Started);
        Assert.False(audio.Started);
        Assert.True(audio.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverStopCancelsBackpressuredVideoWithoutWaitingForTheTenSecondWriterDeadline(bool pingBeforeStop)
        => await VerifyReceiverStopWithBackpressuredVideoAsync(pingBeforeStop);

    [Fact]
    public async Task RepeatedReceiverStopWithPendingPongPreservesControlFraming()
    {
        for (var iteration = 0; iteration < 32; iteration++)
            await VerifyReceiverStopWithBackpressuredVideoAsync(pingBeforeStop: true);
    }

    private static async Task VerifyReceiverStopWithBackpressuredVideoAsync(bool pingBeforeStop)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4096;
        listener.Start();
        var source = new LargeSource();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false), new(), source, _ => { }, default);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        socket.ReceiveBufferSize = 4096;
        var stream = socket.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, 1, 1, -1, 0, """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
        var header = new byte[Wire.HeaderSize];
        await media.Video.ReadExactlyAsync(header, timeout.Token);
        Assert.Equal(4u * 1024 * 1024, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (pingBeforeStop)
            await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, request.Session, new { nonce = 42 }), timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, new { reason = "receiver user" }), timeout.Token);
        Message response;
        do { response = await Wire.ReadAsync(stream, timeout.Token); }
        while (response.Type == MessageType.Pong);
        Assert.Equal(MessageType.SessionEnd, response.Type);
        await run.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task QueuedPongEchoesTheNonceWhileReaderRemainsAvailable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false), new(), source, _ => { }, default);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        foreach (var nonce in new[] { 42, 43 })
            await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, request.Session, new { nonce }), timeout.Token);
        foreach (var nonce in new[] { 42, 43 })
        {
            var pong = await Wire.ReadAsync(stream, timeout.Token);
            Assert.Equal(MessageType.Pong, pong.Type);
            Assert.Equal(nonce, pong.Json().GetProperty("nonce").GetInt32());
        }
        await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, new { reason = "receiver user" }), timeout.Token);
        Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        await run.WaitAsync(timeout.Token);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task BackpressuredVideoDoesNotBlockAudioPongOrAcknowledgedLocalStop()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4096;
        listener.Start();
        var source = new LargeSource { SupportsStreamRecovery = true };
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), source, _ => { }, stop.Token, audio);
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token, audio: true);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
        foreach (var track in new[] { 1u, 2u })
            await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, track, 1, -1, 0,
                """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
        var header = new byte[Wire.HeaderSize];
        await media.Video.ReadExactlyAsync(header, timeout.Token);
        Assert.Equal(4u * 1024 * 1024, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(MessageType.AudioPacket, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, request.Session, new { nonce = 42 }), timeout.Token);
        Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        stop.Cancel();
        Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, timeout.Token)).Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session, new { reason = "user" }), timeout.Token);
        await run.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
        Assert.False(audio.Muted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FatalPeerErrorBeforeLocalStopAcknowledgementIsNotHidden(bool backpressureAudio)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4096;
        listener.Start();
        var source = new LargeSource();
        var audio = backpressureAudio ? new ContinuousAudio(recovery: true) : null;
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: backpressureAudio, AudioCodec: "raw"), source, _ => { }, stop.Token, audio);
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token, backpressureAudio);
        try
        {
            Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
            if (audio != null)
                Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
            foreach (var track in backpressureAudio ? new[] { 1u, 2u } : [1u])
                await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, track, 1, -1, 0,
                    """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
            await (backpressureAudio ? media.Audio : media.Video).ReadExactlyAsync(new byte[Wire.HeaderSize], timeout.Token);
            stop.Cancel();
            Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Error, request.Session,
                new { code = "PROTOCOL", message = "genuine peer failure", fatal = true }), timeout.Token);
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token));
            Assert.Contains("PROTOCOL: genuine peer failure", error.Message);
            Assert.True(source.Disposed);
            if (audio != null) { Assert.True(audio.Disposed); Assert.False(audio.Muted); }
        }
        finally
        {
            stop.Cancel();
            timeout.Cancel();
            media.Dispose();
            control.Dispose();
            await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalStopKeepsPendingMediaAliveUntilPeerAcknowledges(bool backpressureAudio)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var captureStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4096;
        listener.Start();
        var source = new LargeSource
        {
            BeforeStop = async () =>
            {
                captureStopped.TrySetResult();
                await allowStop.Task.WaitAsync(timeout.Token);
            }
        };
        var audio = backpressureAudio ? new ContinuousAudio(recovery: true) : null;
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: backpressureAudio, AudioCodec: "raw"), source, _ => { }, stop.Token, audio);
        Task? drain = null;
        Task? acknowledgement = null;
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = control.GetStream();
        var request = await Handshake(stream, timeout.Token);
        using var media = await AcceptMedia(listener, stream, request.Session, timeout.Token, backpressureAudio);
        try
        {
            Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
            if (audio != null)
                Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
            foreach (var track in backpressureAudio ? new[] { 1u, 2u } : [1u])
                await Wire.WriteAsync(stream, new(MessageType.StreamReady, request.Session, track, 1, -1, 0,
                    """{"ok":true,"incarnation":1}"""u8.ToArray()), timeout.Token);
            var pending = backpressureAudio ? media.Audio : media.Video;
            var header = new byte[Wire.HeaderSize];
            await pending.ReadExactlyAsync(header, timeout.Token);
            Assert.True(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)) > 0);
            stop.Cancel();
            await captureStopped.Task.WaitAsync(timeout.Token);
            var draining = DrainToEof(pending, timeout.Token);
            drain = draining;
            // Withhold control admission: a strict peer must not see media EOF/truncation first.
            // Hold capture teardown so this check cannot consume the Stop acknowledgement deadline.
            Assert.NotSame(drain, await Task.WhenAny(drain, Task.Delay(300, timeout.Token)));
            // The peer acknowledges on its own scheduler, not after the test continuation resumes.
            acknowledgement = Task.Run(async () =>
            {
                Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, timeout.Token)).Type);
                Assert.NotSame(draining, await Task.WhenAny(draining, Task.Delay(100, timeout.Token)));
                await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                    new { reason = "user" }), timeout.Token);
            }, timeout.Token);
            allowStop.TrySetResult();
            await acknowledgement;
            await run.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            await drain.WaitAsync(timeout.Token);
            Assert.True(source.Disposed);
            if (audio != null) { Assert.True(audio.Disposed); Assert.False(audio.Muted); }
        }
        finally
        {
            allowStop.TrySetResult();
            stop.Cancel();
            timeout.Cancel();
            media.Dispose();
            control.Dispose();
            await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
            if (drain != null) await Record.ExceptionAsync(() => drain);
            if (acknowledgement != null) await Record.ExceptionAsync(() => acknowledgement);
        }
    }

    private static async Task DrainToEof(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[65536];
        while (await stream.ReadAsync(buffer, token) != 0) { }
    }

    private sealed class ContinuousAudio(bool recovery = false) : IAudioSource
    {
        public bool Muted, Disposed;
        public System.Text.Json.Nodes.JsonNode Configuration => RedrainCast.Protocol.JsonData.Object(
            ("codec", "raw"), ("sampleRate", 48000), ("channels", 2),
            ("csd", RedrainCast.Protocol.JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() => Muted = true;
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            var data = new byte[5760 * 4];
            for (long pts = 0; ; pts += 120000)
            {
                token.ThrowIfCancellationRequested();
                var timestamp = recovery ? (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 /
                    System.Diagnostics.Stopwatch.Frequency) : pts;
                yield return new(data, timestamp);
                await Task.Delay(120, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; Muted = false; return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData("video")]
    [InlineData("audio")]
    public async Task ClosingEitherMediaConnectionRetriesOnlyThatLaneAndKeepsControlLive(string channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var audio = new Audio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            new(EnableAudio: true, AudioCodec: "raw"), source, _ => { }, default, audio);
        using var control = await listener.AcceptTcpClientAsync(timeout.Token);
        var request = await Handshake(control.GetStream(), timeout.Token);
        using var media = await AcceptMedia(listener, control.GetStream(), request.Session, timeout.Token, audio: true);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Video, timeout.Token)).Type);
        Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(media.Audio, timeout.Token)).Type);
        (channel == "video" ? media.Video : media.Audio).Dispose();
        using var replacement = await listener.AcceptTcpClientAsync(timeout.Token);
        var hello = await Wire.ReadAsync(replacement.GetStream(), timeout.Token);
        Assert.Equal(channel, StrictJson.String(hello.Json(), "channel", 16));
        Assert.Equal(2, StrictJson.Integer(hello.Json(), "incarnation"));
        Assert.False(run.IsCompleted);
        await Wire.WriteAsync(control.GetStream(), Message.Control(MessageType.Ping, request.Session,
            new { nonce = 42 }), timeout.Token);
        var pong = await Wire.ReadAsync(control.GetStream(), timeout.Token);
        Assert.Equal(MessageType.Pong, pong.Type);
        Assert.Equal(42, StrictJson.Integer(pong.Json(), "nonce"));
        await Wire.WriteAsync(control.GetStream(), Message.Control(MessageType.Stop, request.Session,
            new { reason = "retry verified" }), timeout.Token);
        Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(control.GetStream(), timeout.Token)).Type);
        await run.WaitAsync(timeout.Token);
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
    }
}
