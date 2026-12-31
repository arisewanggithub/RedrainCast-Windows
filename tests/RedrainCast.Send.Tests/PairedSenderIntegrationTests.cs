using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class PairedSenderIntegrationTests
{
    private static long Now() => (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));
    private static JsonObject ReceiverHello(bool diagnostics) => JsonData.Object(
        ("role", "receiver"), ("name", "fixture"), ("versions", JsonData.Value(new[] { Wire.Version })),
        ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
        ("audioOnlyVersion", 1), ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue),
        ("diagProxy", diagnostics ? DiagnosticProxyProtocol.ReceiverCapability(["session"]) : null));

    [Theory]
    [InlineData("ready")]
    [InlineData("bad-ready")]
    [InlineData("revoked")]
    [InlineData("stopped")]
    public async Task ArmedSenderNegotiatesAndRequiresReadyBeforeMedia(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        var pair = collector.ArmNextCast(owner, ["session"], ["session"], 60_000, 100);
        var source = new AudioSource();
        var cast = new SenderSession { PairedDiagnostics = collector }.RunAsync(Endpoint(listener),
            new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, stop.Token, source);
        try
        {
            using var control = await listener.AcceptTcpClientAsync(limit.Token);
            var stream = control.GetStream();
            var hello = await Wire.ReadAsync(stream, limit.Token);
            var offer = DiagnosticProxyProtocol.ParseOffer(hello.Json(), Now())!;
            Assert.Equal(pair, offer.PairId);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, ReceiverHello(true)), limit.Token);
            var request = await Wire.ReadAsync(stream, limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            Assert.Equal(offer.Session, request.Session);
            Assert.Equal(pair, request.Json().GetProperty("diagProxy").GetProperty("pairId").GetString());
            var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 2 })), ("mediaToken", new string('A', 64)),
                ("receiverOptions", ReceiverOptionProtocol.WireValue(new(false, null, 2000))),
                ("diagProxy", JsonData.Object(("version", 2), ("pairId", pair),
                    ("armGeneration", offer.ArmGeneration.ToString()), ("laneToken", new string('a', 64)),
                    ("captureId", "receiver-capture"), ("clockId", "receiver-clock"))));
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session, acceptance), limit.Token);

            using var lane = await listener.AcceptTcpClientAsync(limit.Token);
            var diagnostic = lane.GetStream();
            var laneHello = await Wire.ReadAsync(diagnostic, limit.Token);
            Assert.Equal("diagnostic", laneHello.Json().GetProperty("role").GetString());
            Assert.False(source.Started.Task.IsCompleted);
            if (scenario == "revoked")
            {
                collector.RevokeLocalConsent();
                await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
                Assert.False(listener.Pending());
                Assert.False(source.Started.Task.IsCompleted);
                return;
            }
            if (scenario == "stopped")
            {
                stop.Cancel();
                Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, limit.Token)).Type);
                await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                    JsonData.Object(("reason", "user"))), limit.Token);
                await cast.WaitAsync(limit.Token);
                Assert.False(listener.Pending());
                Assert.False(source.Started.Task.IsCompleted);
                return;
            }
            var bootstrap = JsonData.Object(("session", request.Session.ToString()), ("pairId", pair),
                ("captureId", "receiver-capture"), ("clockId", "receiver-clock"), ("complete", true), ("loss", false),
                ("stages", JsonData.Array(DiagnosticProxyProtocol.BootstrapStages.Select((stage, index) => (stage, index)),
                    item => JsonData.Object(("stage", item.stage), ("monoNs", (item.index + 1).ToString())))));
            var ready = Message.Control(MessageType.Hello, scenario == "ready" ? request.Session : request.Session + 1,
                JsonData.Object(("version", 2), ("state", "ready"), ("pairId", pair),
                    ("armGeneration", offer.ArmGeneration.ToString()), ("captureId", "receiver-capture"),
                    ("clockId", "receiver-clock"), ("bootstrap", bootstrap)));
            await Wire.WriteAsync(diagnostic, ready, limit.Token);
            if (scenario == "bad-ready")
            {
                await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
                Assert.False(listener.Pending());
                Assert.False(source.Started.Task.IsCompleted);
                Assert.Equal("setup_failed", collector.Status(owner, pair)["endReason"]!.GetValue<string>());
                return;
            }
            using var media = await listener.AcceptTcpClientAsync(limit.Token);
            var mediaHello = await Wire.ReadAsync(media.GetStream(), limit.Token);
            Assert.Equal("media", mediaHello.Json().GetProperty("role").GetString());
            Assert.Equal("covered", collector.Status(owner, pair)["state"]!.GetValue<string>());
            var beforeStop = Now();
            stop.Cancel();
            var afterStop = Now();
            Assert.InRange(TerminalDeadline(collector)!.Value,
                beforeStop + 22_000_000_000L, afterStop + 22_000_000_000L);
            Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, limit.Token)).Type);
            var claim = PairClaim(collector);
            var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = claim.Lifetime.Register(() => frozen.TrySetResult());
            await DiagnosticProxyWire.WriteAsync(diagnostic,
                JsonSerializer.SerializeToElement(ReceiverTerminal(claim)), limit.Token);
            Assert.Equal(0, await diagnostic.ReadAsync(new byte[1].AsMemory(), limit.Token));
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                JsonData.Object(("reason", "user"))), limit.Token);
            await cast.WaitAsync(limit.Token);
            await frozen.Task.WaitAsync(limit.Token);
            Assert.True(collector.Status(owner, pair)["receiverRole"]!["outcome"]!["confirmed"]!.GetValue<bool>());
        }
        finally
        {
            stop.Cancel();
            collector.RevokeLocalConsent();
            try { await cast.WaitAsync(limit.Token); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task UnsupportedReceiverFailsArmedCastWithoutStartingMedia()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        var pair = collector.ArmNextCast(owner, ["session"], ["session"], 10_000, 100);
        var source = new AudioSource();
        var cast = new SenderSession { PairedDiagnostics = collector }.RunAsync(Endpoint(listener),
            new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, limit.Token, source);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        Assert.True((await Wire.ReadAsync(stream, limit.Token)).Json().TryGetProperty("diagProxy", out _));
        var hello = ReceiverHello(false);
        hello.Remove("diagProxy");
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(limit.Token));
        Assert.IsType<ProtocolException>(error.InnerException);
        Assert.Equal("setup_failed", collector.Status(owner, pair)["endReason"]!.GetValue<string>());
        Assert.False(source.Started.Task.IsCompleted);
        Assert.False(listener.Pending());
        collector.RevokeLocalConsent();
    }

    [Fact]
    public async Task UnarmedCastOmitsPairedNegotiationAndDoesNotWaitForDiagnosticLane()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var source = new AudioSource();
        var cast = new SenderSession { PairedDiagnostics = collector }.RunAsync(Endpoint(listener),
            new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, stop.Token, source);
        using var control = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = control.GetStream();
        Assert.False((await Wire.ReadAsync(stream, limit.Token)).Json().TryGetProperty("diagProxy", out _));
        var hello = ReceiverHello(false);
        hello.Remove("diagProxy");
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, hello), limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.False(request.Json().TryGetProperty("diagProxy", out _));
        stop.Cancel();
        await cast.WaitAsync(limit.Token);
        Assert.False(source.Started.Task.IsCompleted);
        collector.RevokeLocalConsent();
    }

    [Theory]
    [InlineData(MessageType.Stop)]
    [InlineData(MessageType.SessionEnd)]
    [InlineData(MessageType.Error)]
    public async Task ValidatedPeerTerminalCapsWithoutWaitingForSenderCleanup(MessageType type)
    {
        using var fixture = new TerminalFixture();
        if (type == MessageType.SessionEnd) fixture.Media.Cancel();
        var reading = fixture.ReadControls();
        var body = type == MessageType.Error
            ? JsonData.Object(("code", "DECODER_FAILED"), ("message", "peer failure"), ("fatal", true))
            : JsonData.Object(("reason", "peer ended"));
        await fixture.Send(type, body);
        if (type == MessageType.Error)
            await Assert.ThrowsAnyAsync<IOException>(() => reading);
        else
            await reading;
        Assert.Equal(27_000_000_000L, TerminalDeadline(fixture.Collector));
        Assert.False(fixture.Claim.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public async Task ValidatedNonfatalErrorCapsWithoutRetiringSenderOrExtendingOnRepeat()
    {
        using var fixture = new TerminalFixture();
        var reading = fixture.ReadControls();
        var body = JsonData.Object(("code", "DECODER_FAILED"), ("message", "warning"), ("fatal", false));
        await fixture.Send(MessageType.Error, body);
        await fixture.PingBarrier();
        Assert.Equal(27_000_000_000L, TerminalDeadline(fixture.Collector));
        fixture.NowNs = 6_000_000_000L;
        await fixture.Send(MessageType.Error, body);
        await fixture.PingBarrier();
        Assert.Equal(27_000_000_000L, TerminalDeadline(fixture.Collector));
        Assert.False(fixture.Claim.Lifetime.IsCancellationRequested);
        fixture.Transport.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Fact]
    public async Task LocalCommittedFailureCapsButProvisionalEofDoesNot()
    {
        using var eof = new TerminalFixture();
        await eof.Monitor(Task.FromException(new MediaEofException("provisional media EOF")));
        Assert.Null(TerminalDeadline(eof.Collector));

        using var controlEof = new TerminalFixture();
        var reading = controlEof.ReadControls();
        var monitored = controlEof.Monitor(reading);
        controlEof.ClosePeer();
        await monitored;
        Assert.Null(TerminalDeadline(controlEof.Collector));

        using var failed = new TerminalFixture();
        await failed.Monitor(Task.FromException(new IOException("committed capture failure")));
        Assert.Equal(27_000_000_000L, TerminalDeadline(failed.Collector));
    }

    [Fact]
    public void TrackFailureCapsOnlyWhenAllEnabledTracksHaveFailed()
    {
        using var fixture = new TerminalFixture(withVideo: true);
        fixture.FailLane(1, new IOException("video failed"));
        Assert.Null(TerminalDeadline(fixture.Collector));
        fixture.FailLane(2, new IOException("audio failed"));
        Assert.Equal(27_000_000_000L, TerminalDeadline(fixture.Collector));
    }

    [Fact]
    public void ReorderedTerminalNotificationsKeepEarliestObservedDeadline()
    {
        using var fixture = new TerminalFixture();
        var first = fixture.CaptureTerminal();
        fixture.NowNs = 6_000_000_000L;
        var second = fixture.CaptureTerminal();
        fixture.ObserveTerminal(second);
        Assert.Equal(28_000_000_000L, TerminalDeadline(fixture.Collector));
        fixture.ObserveTerminal(first);
        Assert.Equal(27_000_000_000L, TerminalDeadline(fixture.Collector));
    }

    [Fact]
    public async Task LocalStopDuringSetupUsesSetupPhaseDeadline()
    {
        using var fixture = new TerminalFixture();
        using var stop = new CancellationTokenSource();
        fixture.Set("pairedSetupDeadlineNs", 14_000_000_000L);
        var running = fixture.Run(stop.Token);
        var request = await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        stop.Cancel();
        Assert.Equal(10_000_000_000L, TerminalDeadline(fixture.Collector));
        await running.WaitAsync(fixture.Limit.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoverySetupHonorsEarlierPairedOrNearbyDeadline(bool pairedEarlier)
    {
        using var fixture = new TerminalFixture();
        fixture.Set("pairedSetupDeadlineNs", pairedEarlier ? 6_000_000_000L : 9_000_000_000L);
        fixture.Set("setupDeadlineTimestamp", Stopwatch.GetTimestamp() +
            (pairedEarlier ? 5 * Stopwatch.Frequency : Stopwatch.Frequency));
        var running = fixture.Run(CancellationToken.None);
        Assert.Equal(MessageType.SessionRequest, (await Wire.ReadAsync(fixture.PeerStream, fixture.Limit.Token)).Type);
        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task NearbyHelloHonorsShorterPairedLease()
    {
        long now = 1_000_000_000;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var collector = new LiveDiagnosticCollector(["session"], () => Interlocked.Read(ref now));
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        collector.ArmNextCast(owner, ["session"], ["session"], 120_000, 100);
        Interlocked.Exchange(ref now, 120_000_000_000);
        var adapter = NetworkInterface.GetAllNetworkInterfaces().First(item =>
            item.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        var candidate = new ReceiverCandidate(Endpoint(listener),
            Assert.IsType<DiscoveryContext>(ReceiverDiscovery.CreateContext(adapter, AddressFamily.InterNetwork)),
            DateTimeOffset.UnixEpoch);
        using var nearby = new NearbyConnectionSetup(
            new ReceiverGroup("0123456789abcdef0123456789abcdef", "fixture", false, null, [candidate]), null);
        var source = new AudioSource();
        var cast = new SenderSession { PairedDiagnostics = collector, NearbySetup = nearby }.RunAsync(
            nearby.InitialEndpoint, new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
            null, _ => { }, limit.Token, source);
        try
        {
            using var control = await listener.AcceptTcpClientAsync(limit.Token);
            Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(control.GetStream(), limit.Token)).Type);
            await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(source.Started.Task.IsCompleted);
            Assert.False(listener.Pending());
        }
        finally
        {
            limit.Cancel();
            collector.RevokeLocalConsent();
            try { await cast.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
    }

    private static LiveDiagnosticCollector.Claim PairClaim(LiveDiagnosticCollector collector)
    {
        var pair = collector.GetType().GetField("pair", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(collector)!;
        return (LiveDiagnosticCollector.Claim)pair.GetType().GetProperty("Claim")!.GetValue(pair)!;
    }

    private static JsonObject ReceiverTerminal(LiveDiagnosticCollector.Claim claim)
    {
        var admission = JsonData.Object(("total", "0"));
        foreach (var reason in new[] { "routine_capacity", "critical_capacity", "closed_capture", "expired", "oversized_record" })
            admission[reason] = JsonData.Object(("count", "0"), ("firstMonoNs", null), ("lastMonoNs", null));
        var retention = new JsonObject();
        foreach (var reason in new[] { "routine", "critical", "oversized" })
            retention[reason] = JsonData.Object(("count", "0"), ("firstSeq", null), ("lastSeq", null), ("exactRange", false));
        return JsonData.Object(("v", 2), ("type", "ENDED"), ("pairId", claim.PairId),
            ("session", claim.Session.ToString()), ("armGeneration", claim.ArmGeneration.ToString()),
            ("captureId", "receiver-capture"), ("clockId", "receiver-clock"),
            ("reason", "receiver_retired_stop"), ("endedNs", "100"),
            ("mediaRetirement", "succeeded"), ("ownershipCleanup", "unknown"), ("tailTruncated", false),
            ("captureEnd", JsonData.Object(("atNs", "90"), ("reason", "receiver_retired_stop"),
                ("complete", true), ("truncated", false))),
            ("sourceLoss", JsonData.Object(("schema", "loss_watermarks"), ("publishedSeq", "0"),
                ("oldestRetainedSeq", "0"), ("latestRetainedSeq", "0"),
                ("admission", admission), ("retention", retention))));
    }

    private static long? TerminalDeadline(LiveDiagnosticCollector collector)
    {
        var pair = collector.GetType().GetField("pair", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(collector)!;
        return (long?)pair.GetType().GetProperty("TerminalDeadlineNs")!.GetValue(pair);
    }

    private sealed class TerminalFixture : IDisposable
    {
        private readonly Type type = typeof(SenderSession).Assembly.GetType("RedrainCast.Send.Core.RecoverySender", true)!;
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly TcpClient client = new();
        private readonly TcpClient peer;
        private readonly object sender;
        private long now = 5_000_000_000L;
        public readonly CancellationTokenSource Limit = new(TimeSpan.FromSeconds(8));
        public LiveDiagnosticCollector Collector { get; }
        public LiveDiagnosticCollector.Claim Claim { get; }
        public NetworkStream PeerStream => peer.GetStream();
        public CancellationTokenSource Media => Field<CancellationTokenSource>("media");
        public CancellationTokenSource Transport => Field<CancellationTokenSource>("transport");
        public long NowNs { set => Interlocked.Exchange(ref now, value); }

        public TerminalFixture(bool withVideo = false)
        {
            Collector = new LiveDiagnosticCollector(["session"], () => Interlocked.Read(ref now));
            Collector.EnableLocalConsent();
            var owner = Collector.AcquireCollector();
            Collector.ArmNextCast(owner, ["session"], ["session"], 120_000, 100);
            Claim = Collector.ClaimNextCast(73)!;
            listener.Start();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            peer = listener.AcceptTcpClient();
            IRecoverableVideoSource? video = withVideo ? new VideoSource() : null;
            sender = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
                [new CaptureSettings(EnableVideo: withVideo, EnableAudio: true, AudioCodec: "raw"),
                    video, new AudioSource(),
                    (Action<string>)(_ => { }), 73L, client.GetStream(), null, null]);
            Set("pairedDiagnostics", Collector);
            Set("pairedClaim", Claim);
            Set("effectiveOptions", new ReceiverOptions(false, withVideo ? 2000 : null, 2000));
        }

        public void Set(string name, object value) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sender, value);
        private T Field<T>(string name) =>
            (T)type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        private Task Call(string name, params object?[] args) =>
            (Task)type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, args)!;
        public Task ReadControls() => Call("ReadControlsAsync");
        public Task Monitor(Task work) => Call("Monitor", work, "PROTOCOL");
        public object CaptureTerminal() =>
            type.GetMethod("CapturePairedTerminal", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null)!;
        public void ObserveTerminal(object stamp) =>
            type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(method => method.Name == "ObservePairedTerminal" && method.GetParameters().Length == 1)
                .Invoke(sender, [stamp]);
        public void FailLane(uint track, Exception error) =>
            type.GetMethod("FailLane", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [track, error, "CAPTURE_FAILED"]);
        public Task Run(CancellationToken token) =>
            Call("RunAsync", new ReceiverEndpoint(IPAddress.Loopback, 1, "fixture", false), token);
        public Task Send(MessageType type, JsonObject body) =>
            Wire.WriteAsync(PeerStream, Message.Control(type, 73, body), Limit.Token).AsTask();
        public async Task PingBarrier()
        {
            await Send(MessageType.Ping, JsonData.Object(("nonce", 42)));
            Assert.Equal(MessageType.Pong, (await Wire.ReadAsync(PeerStream, Limit.Token)).Type);
        }
        public void ClosePeer() => peer.Close();
        public void Dispose()
        {
            Collector.RevokeLocalConsent();
            peer.Dispose(); client.Dispose(); listener.Stop(); Limit.Dispose();
        }
    }

    private static ReceiverEndpoint Endpoint(TcpListener listener) =>
        new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "fixture", false);

    private sealed class AudioSource : IAudioSource
    {
        private readonly Channel<AudioPacket> packets = Channel.CreateUnbounded<AudioPacket>();
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("sampleFormat", "s16le"), ("csd", JsonData.Value(Array.Empty<string>())));
        public void BeginTransmission() => Started.TrySetResult();
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var packet in packets.Reader.ReadAllAsync(token)) yield return packet;
        }
        public ValueTask DisposeAsync() { packets.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class VideoSource : IRecoverableVideoSource
    {
        public string EncoderName => "fixture";
        public int Width => 640;
        public int Height => 480;
        public bool SupportsStreamRecovery => true;
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public IAsyncEnumerable<EncodedVideo> ReadFramesAsync(CancellationToken token) =>
            throw new InvalidOperationException("Capture is not started in terminal-state tests.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
