using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class HdrNegotiationTests
{
    private sealed class Source : IHdrVideoSource, IRecoverableVideoSource, IWindowsSenderTimingSource
    {
        public string EncoderName => "HDR fixture";
        public int Width => 16;
        public int Height => 16;
        public bool NativeHdrEligible { get; init; } = true;
        public Task? PreparationDelay { get; init; }
        public Func<CancellationToken, Task>? Preparation { get; init; }
        public TaskCompletionSource PreparationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreparationRetired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CaptureStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ConfigureCalls, PrepareCalls;
        public bool SupportsStreamRecovery { get; init; } = true;
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public HdrVideoFormat ColorFormat { get; private set; } = HdrVideoFormat.Sdr;
        public bool Configured, Prepared, Started, Disposed, TimingEnabled;
        public void EnableWindowsEstimatedTiming()
        {
            Assert.False(Prepared);
            TimingEnabled = true;
        }
        public ValueTask ConfigureHdrAsync(bool enabled, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.False(Prepared);
            Assert.Equal(1, ++ConfigureCalls);
            Configured = true;
            ColorFormat = enabled ? new(true, new(1000, 50, 1000, 400)) : HdrVideoFormat.Sdr;
            return ValueTask.CompletedTask;
        }
        public async ValueTask PrepareAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.True(Configured);
            Assert.Equal(1, ++PrepareCalls);
            Prepared = true;
            PreparationStarted.TrySetResult();
            try
            {
                if (PreparationDelay is not null) await PreparationDelay.WaitAsync(token);
                if (Preparation is not null) await Preparation(token);
            }
            finally { PreparationRetired.TrySetResult(); }
        }
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            Started = true;
            CaptureStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            yield break;
        }
        public ValueTask DisposeAsync()
        {
            if (Prepared) Assert.True(PreparationRetired.Task.IsCompleted);
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static JsonObject Hello() => JsonData.Object(("role", "receiver"),
        ("versions", JsonData.Value(new[] { 4 })), ("name", "Fixture peer"),
        ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1),
        ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));

    private sealed class UnstartedSelectedAudio : IAudioSource, IWindowsSenderTimingSource
    {
        public bool TimingEnabled, Disposed;
        public JsonNode Configuration => throw new InvalidOperationException("Preparation must not start audio capture.");
        public void EnableWindowsEstimatedTiming() => TimingEnabled = true;
        public void BeginTransmission() => throw new InvalidOperationException("Preparation must not mute audio.");
        public IAsyncEnumerable<AudioPacket> ReadPacketsAsync(CancellationToken token) =>
            throw new InvalidOperationException("Preparation must not start audio capture.");
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData("av1", false, true, true, VideoClockProtocol.WindowsAv1Sdr, false, true)]
    [InlineData("av1", false, false, false, null, false, false)]
    [InlineData("av1", false, false, false, VideoClockProtocol.WindowsHevcHdr10, false, false)]
    [InlineData("h265", true, true, false, VideoClockProtocol.WindowsHevcHdr10, true, true)]
    [InlineData("h265", true, false, true, VideoClockProtocol.WindowsHevcHdr10, true, true)]
    [InlineData("h265", true, true, true, null, true, false)]
    [InlineData("h265", true, true, true, VideoClockProtocol.WindowsAv1Sdr, true, false)]
    [InlineData("h265", true, false, false, null, false, true)]
    [InlineData("h265", false, true, true, null, false, true)]
    [InlineData("h264", false, true, true, null, false, true)]
    public async Task SelectedAutoChoosesColorOnceAndRequiresExactCombinationBeforePreparation(
        string codec, bool nativeEligible, bool nativeReceiver, bool receiverMapping, string? acknowledged,
        bool expectedHdr, bool mayPrepare)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var notices = new List<string>();
        var source = new Source
        {
            NativeHdrEligible = nativeEligible,
            Preparation = _ =>
            {
                Assert.Contains(notices, notice => notice.StartsWith("Selected sync AUTO:", StringComparison.Ordinal));
                return Task.CompletedTask;
            }
        };
        var audio = new UnstartedSelectedAudio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Selected combination fixture", false,
            Capabilities: new(true, true, true)),
            new(MaxFps: 60, VideoCodec: codec, EnableAudio: true, AudioCodec: "raw", SyncVideoToAudio: true),
            source, notices.Add, limit.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        var offer = await Wire.ReadAsync(stream, limit.Token);
        Assert.All(VideoClockProtocol.WindowsCombinations.Names, feature =>
            Assert.True(OptionalFeatureProtocol.Capabilities(offer.Json()).Supports(feature)));
        Assert.False(source.Configured);
        Assert.False(source.Prepared);
        var response = Hello();
        response["windowsEstimatedAudioLedPresentationVersion"] = 1;
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, nativeReceiver, receiverMapping).WireValue;
        if (acknowledged is not null)
            response["optionalFeatures"] = new OptionalFeatureCapabilities(acknowledged).WireValue;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), limit.Token);
        if (mayPrepare)
        {
            var request = await Wire.ReadAsync(stream, limit.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            Assert.Equal(expectedHdr, HdrVideoProtocol.Format(request.Json()).Hdr10);
            Assert.Equal(codec, request.Json().GetProperty("video").GetProperty("codec").GetString());
            Assert.True(VideoClockProtocol.IsWindowsSelection(request.Json()));
            await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
                JsonData.Object(("code", "BUSY"), ("message", "Fixture complete"))), limit.Token);
        }
        var failure = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        Assert.Equal(!mayPrepare, VideoSyncNegotiationException.Contains(failure));
        Assert.Equal(mayPrepare ? 1 : 0, source.ConfigureCalls);
        Assert.Equal(mayPrepare ? 1 : 0, source.PrepareCalls);
        Assert.Equal(mayPrepare, source.TimingEnabled);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData("av1", false, false, true)]
    [InlineData("h265", true, false, true)]
    [InlineData("h265", true, true, false)]
    public async Task MissingSessionCombinationOrColorAcceptanceStopsBeforeCaptureStart(
        string codec, bool hdr, bool combinationAck, bool colorAck)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source { NativeHdrEligible = hdr };
        var audio = new UnstartedSelectedAudio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Acceptance fixture", false),
            new(MaxFps: 60, VideoCodec: codec, EnableAudio: true, AudioCodec: "raw", SyncVideoToAudio: true),
            source, _ => { }, limit.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        var response = Hello();
        response["windowsEstimatedAudioLedPresentationVersion"] = 1;
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true).WireValue;
        response["optionalFeatures"] = VideoClockProtocol.WindowsCombinations.WireValue;
        await ReplyHello(stream, response, limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1, 2 })),
            ("mediaToken", new string('A', 64)),
            ("receiverOptions", ReceiverOptionProtocol.WireValue(new(false, 2000, 2000))));
        if (combinationAck) acceptance["optionalFeatures"] = VideoClockProtocol.WindowsCombinations.WireValue;
        if (colorAck) HdrVideoProtocol.AddFormat(acceptance, source.ColorFormat);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session, acceptance), limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        Assert.Contains(combinationAck ? "color format" : "exact", error.Message);
        Assert.Equal(1, source.ConfigureCalls);
        Assert.Equal(1, source.PrepareCalls);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
        Assert.True(audio.Disposed);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task SelectedLegacyHdrHelloChoosesSenderToneMappingWithoutReconnecting()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var audio = new UnstartedSelectedAudio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Baseline Windows timing fixture", false,
            Capabilities: new(true, true, true)),
            new(MaxFps: 60, VideoCodec: "h265", EnableAudio: true, AudioCodec: "raw", SyncVideoToAudio: true),
            source, _ => { }, limit.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        var response = Hello();
        response["windowsEstimatedAudioLedPresentationVersion"] = 1;
        await ReplyHello(stream, response, limit.Token);
        var request = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.False(HdrVideoProtocol.Format(request.Json()).Hdr10);
        Assert.Equal(1, source.ConfigureCalls);
        Assert.Equal(1, source.PrepareCalls);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
            JsonData.Object(("code", "BUSY"), ("message", "Fixture complete"))), limit.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        Assert.False(source.Started);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task SelectedNativePreparationFailureNeverRetriesAsSdr()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source
        {
            Preparation = _ => Task.FromException(new VideoSyncEncoderException("Synthetic Main10 preparation failure."))
        };
        var audio = new UnstartedSelectedAudio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "No fallback fixture", false),
            new(MaxFps: 60, VideoCodec: "h265", EnableAudio: true, AudioCodec: "raw", SyncVideoToAudio: true),
            source, _ => { }, limit.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var response = Hello();
        response["windowsEstimatedAudioLedPresentationVersion"] = 1;
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true).WireValue;
        response["optionalFeatures"] = VideoClockProtocol.WindowsCombinations.WireValue;
        await ReplyHello(peer.GetStream(), response, limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        Assert.True(VideoSyncEncoderException.Contains(error));
        Assert.True(source.ColorFormat.Hdr10);
        Assert.Equal(1, source.ConfigureCalls);
        Assert.Equal(1, source.PrepareCalls);
        Assert.False(source.Started);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectedDirectSdrColdPreparationUsesOnlyAcknowledgedExtendedSetup(bool extendedAck)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var elapsed = new Stopwatch();
        var preparationCompleted = 0;
        var source = new Source
        {
            NativeHdrEligible = false,
            Preparation = async token =>
            {
                elapsed.Start();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(12), token);
                    Interlocked.Exchange(ref preparationCompleted, 1);
                }
                finally { elapsed.Stop(); }
            }
        };
        var audio = new UnstartedSelectedAudio();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Synthetic preparation fixture", false),
            new(MaxFps: 60, EnableAudio: true, AudioCodec: "raw", SyncVideoToAudio: true),
            source, _ => { }, stop.Token, audio);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        try
        {
            var offer = await Wire.ReadAsync(stream, limit.Token);
            Assert.Equal(1, offer.Json().GetProperty("hdrVideoVersion").GetInt32());
            Assert.True(VideoClockProtocol.WindowsEstimatedCapability(offer.Json()));
            Assert.False(source.Prepared);
            Assert.False(source.TimingEnabled);
            Assert.False(audio.TimingEnabled);
            var response = Hello();
            response["windowsEstimatedAudioLedPresentationVersion"] = 1;
            if (extendedAck) response["receiveCapabilities"] = HdrReceiverCapabilities.None.WireValue;
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), limit.Token);
            await source.PreparationStarted.Task.WaitAsync(limit.Token);
            Assert.True(source.TimingEnabled);
            Assert.True(audio.TimingEnabled);
            if (extendedAck)
            {
                var request = await Wire.ReadAsync(stream, limit.Token);
                Assert.Equal(MessageType.SessionRequest, request.Type);
                Assert.True(elapsed.Elapsed > TimeSpan.FromSeconds(10));
                Assert.Equal(1, Volatile.Read(ref preparationCompleted));
                Assert.Equal(VideoClockProtocol.WindowsEstimatedProfile,
                    request.Json().GetProperty("videoClock").GetProperty("sourceTiming").GetString());
                await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
                    JsonData.Object(("code", "BUSY"), ("message", "Fixture preparation complete"))), limit.Token);
                var failure = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
                Assert.Contains("Fixture preparation complete", failure.Message);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
                Assert.Contains("10 seconds", failure.ToString());
                Assert.Equal(0, Volatile.Read(ref preparationCompleted));
                await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(stream, limit.Token).AsTask());
            }
            Assert.False(source.Started);
            Assert.True(source.PreparationRetired.Task.IsCompletedSuccessfully);
            Assert.True(source.Disposed);
            Assert.True(audio.Disposed);
            Assert.False(listener.Pending());
        }
        finally
        {
            stop.Cancel();
            try { await run.WaitAsync(limit.Token); } catch (IOException) { }
        }
    }

    private static async Task ReplyHello(NetworkStream stream, JsonObject response, CancellationToken token)
    {
        var hello = await Wire.ReadAsync(stream, token);
        Assert.Equal(MessageType.Hello, hello.Type);
        Assert.Equal(0, hello.Session);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), token);
    }

    [Fact]
    public async Task NonHdrEligibleSourcesRetainPreparationBeforeConnecting()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { NativeHdrEligible = false, PreparationDelay = prepared.Task };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "HDR peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, timeout.Token);
        Assert.True(source.Configured);
        Assert.True(source.Prepared);
        Assert.False(listener.Pending());
        prepared.SetResult();
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        await Wire.ReadAsync(stream, timeout.Token);
        var response = Hello();
        response["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true, true).WireValue;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), timeout.Token);
        var request = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(HdrVideoFormat.Sdr, HdrVideoProtocol.Format(request.Json()));
        await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
            JsonData.Object(("code", "BUSY"), ("message", "Fixture rejection"))), timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.True(source.Disposed);
        Assert.False(source.Started);
    }

    [Theory]
    [InlineData(false, false, false, 60)]
    [InlineData(true, false, true, 60)]
    [InlineData(false, true, true, 60)]
    [InlineData(false, false, false, 0)]
    [InlineData(true, false, true, 0)]
    [InlineData(false, true, true, 0)]
    public async Task HdrModeIsChosenFromHelloBeforePreparingCapture(bool native, bool conversion, bool expectedHdr, int fps)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var notices = new List<string>();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "HDR peer", false),
            new(MaxFps: fps, VideoCodec: "h265"), source, notices.Add, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        var hello = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(1, hello.Json().GetProperty("hdrVideoVersion").GetInt32());
        Assert.True(StrictJson.Boolean(hello.Json(), "uncappedFps"));
        Assert.False(source.Prepared);
        var response = Hello();
        response["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, native, conversion).WireValue;
        response["uncappedFps"] = true;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), timeout.Token);
        var request = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.Equal(fps, request.Json().GetProperty("video").GetProperty("maxFps").GetInt32());
        Assert.Equal(expectedHdr, HdrVideoProtocol.Format(request.Json()).Hdr10);
        Assert.Equal(source.ColorFormat, HdrVideoProtocol.Format(request.Json()));
        Assert.True(source.Prepared);
        Assert.False(source.Started);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, request.Session,
            JsonData.Object(("code", "BUSY"), ("message", "Fixture rejection"))), timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.True(source.Disposed);
        Assert.False(source.Started);
    }

    [Fact]
    public async Task LegacyHelloKeepsSdrEvenWhenDiscoveryAdvertisedHdr()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Legacy peer", false,
            Capabilities: new(true, true, true)), new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        await Wire.ReadAsync(stream, timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0,
            Hello()), timeout.Token);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(stream, timeout.Token).AsTask());
        using var finalPeer = await listener.AcceptTcpClientAsync(timeout.Token);
        var finalStream = finalPeer.GetStream();
        await ReplyHello(finalStream, Hello(), timeout.Token);
        var request = await Wire.ReadAsync(finalStream, timeout.Token);
        Assert.Equal(HdrVideoFormat.Sdr, HdrVideoProtocol.Format(request.Json()));
        await Wire.WriteAsync(finalStream, Message.Control(MessageType.Reject, request.Session,
            JsonData.Object(("code", "BUSY"), ("message", "Fixture rejection"))), timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwelveSecondPreparationRespectsLegacyTenSecondSetupAndModernExtendedSetup(bool modern)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var elapsed = new Stopwatch();
        var source = new Source
        {
            Preparation = async token =>
            {
                elapsed.Start();
                var minimumPreparation = TimeSpan.FromSeconds(12);
                while (elapsed.Elapsed < minimumPreparation)
                {
                    var remaining = minimumPreparation - elapsed.Elapsed;
                    await Task.Delay(remaining > TimeSpan.FromMilliseconds(1)
                        ? remaining : TimeSpan.FromMilliseconds(1), token);
                }
                elapsed.Stop();
            }
        };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Manual peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, stop.Token);
        using var preflight = await listener.AcceptTcpClientAsync(timeout.Token);
        using var firstSetup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        firstSetup.CancelAfter(TimeSpan.FromSeconds(modern ? 45 : 10));
        var response = Hello();
        if (modern) response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true, true).WireValue;
        await ReplyHello(preflight.GetStream(), response, firstSetup.Token);
        TcpClient? reconnect = null;
        try
        {
            NetworkStream stream;
            using var finalSetup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            if (modern)
            {
                stream = preflight.GetStream();
                await source.PreparationStarted.Task.WaitAsync(timeout.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(2100), timeout.Token);
                await Wire.WriteAsync(stream, Message.Control(MessageType.Ping, 0, new { nonce = -7 }), timeout.Token);
                var pong = await Wire.ReadAsync(stream, timeout.Token);
                Assert.Equal(MessageType.Pong, pong.Type);
                Assert.Equal(0, pong.Session);
                Assert.Equal(-7, StrictJson.Integer(pong.Json(), "nonce"));
                Assert.False(source.PreparationRetired.Task.IsCompleted);
            }
            else
            {
                // A real legacy peer expires the whole initial setup at ten seconds, not just each read.
                // Closing without any SESSION_REQUEST is required before twelve-second preparation finishes.
                await Assert.ThrowsAsync<EndOfStreamException>(() =>
                    Wire.ReadAsync(preflight.GetStream(), firstSetup.Token).AsTask());
                await source.PreparationStarted.Task.WaitAsync(timeout.Token);
                Assert.False(source.PreparationRetired.Task.IsCompleted);
                Assert.False(source.Started);
                reconnect = await listener.AcceptTcpClientAsync(timeout.Token);
                finalSetup.CancelAfter(TimeSpan.FromSeconds(10));
                stream = reconnect.GetStream();
                await ReplyHello(stream, Hello(), finalSetup.Token);
            }
            var request = await Wire.ReadAsync(stream, modern ? firstSetup.Token : finalSetup.Token);
            Assert.Equal(MessageType.SessionRequest, request.Type);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(12), $"Actual preparation was {elapsed.Elapsed}.");
            Assert.Equal(modern, HdrVideoProtocol.Format(request.Json()).Hdr10);
            if (!modern) Assert.False(request.Json().TryGetProperty("videoColor", out _));
            Assert.False(source.Started);
            var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1 })), ("mediaToken", new string('A', 64)));
            acceptance["receiverOptions"] = ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000));
            if (modern) HdrVideoProtocol.AddFormat(acceptance, source.ColorFormat);
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session, acceptance), timeout.Token);
            using var video = await AcceptMedia("video");
            await source.CaptureStarted.Task.WaitAsync(timeout.Token);
            stop.Cancel();
            Assert.Equal(MessageType.Stop, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                new { reason = "user" }), timeout.Token);
            await run.WaitAsync(timeout.Token);
            Assert.False(listener.Pending());
            Assert.True(source.Disposed);
            Assert.Equal(1, source.ConfigureCalls);
            Assert.Equal(1, source.PrepareCalls);

            async Task<TcpClient> AcceptMedia(string channel)
            {
                var media = await listener.AcceptTcpClientAsync(timeout.Token);
                try
                {
                    var hello = await Wire.ReadAsync(media.GetStream(), timeout.Token);
                    Assert.Equal("media", hello.Json().GetProperty("role").GetString());
                    Assert.Equal(request.Session, hello.Session);
                    Assert.Equal(channel, hello.Json().GetProperty("channel").GetString());
                    await Wire.WriteAsync(media.GetStream(), Message.Control(MessageType.Hello, request.Session,
                        new { channel, incarnation = 1 }), timeout.Token);
                    return media;
                }
                catch { media.Dispose(); throw; }
            }
        }
        finally
        {
            stop.Cancel();
            reconnect?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedLegacyPreparationClosesPreflightAndRetiresResourcesWithoutReconnecting(bool fail)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { Preparation = token => preparation.Task.WaitAsync(token) };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Legacy peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await ReplyHello(peer.GetStream(), Hello(), timeout.Token);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(peer.GetStream(), timeout.Token).AsTask());
        await source.PreparationStarted.Task.WaitAsync(timeout.Token);
        if (fail)
        {
            preparation.SetException(new IOException("Fixture preparation failed"));
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            Assert.Contains("Fixture preparation failed", error.Message);
        }
        else
        {
            stop.Cancel();
            await run.WaitAsync(timeout.Token);
        }
        Assert.True(source.PreparationRetired.Task.IsCompletedSuccessfully);
        Assert.True(source.Disposed);
        Assert.False(source.Started);
        Assert.False(listener.Pending());
        Assert.Equal(1, source.ConfigureCalls);
        Assert.Equal(1, source.PrepareCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyPreflightRenegotiatesRecoveryAndOptionsWithoutUpgradingPreparedSdr(bool finalRecovery, bool finalHdr)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source { SupportsStreamRecovery = true };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Manual peer", false),
            new(MaxFps: 60, VideoCodec: "h265", ShowPlaybackStatistics: true), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var response = Hello();
        response["streamRecovery"] = !finalRecovery;
        response["streamRecoveryVersion"] = 2;
        response["receiverOptions"] = new ReceiverOptionCapabilities(!finalRecovery, true, true).WireValue;
        await ReplyHello(peer.GetStream(), response, timeout.Token);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(peer.GetStream(), timeout.Token).AsTask());
        using var finalPeer = await listener.AcceptTcpClientAsync(timeout.Token);
        response = Hello();
        response["streamRecovery"] = finalRecovery;
        response["streamRecoveryVersion"] = 2;
        response["receiverOptions"] = new ReceiverOptionCapabilities(finalRecovery, true, true).WireValue;
        if (finalHdr) response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true, true).WireValue;
        await ReplyHello(finalPeer.GetStream(), response, timeout.Token);
        if (!finalRecovery)
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            Assert.Contains("streamRecovery v2 acknowledgement", failure.Message);
            Assert.True(source.Disposed);
            Assert.False(source.Started);
            Assert.Equal(0, await finalPeer.GetStream().ReadAsync(new byte[1], timeout.Token));
            return;
        }
        var request = await Wire.ReadAsync(finalPeer.GetStream(), timeout.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.Equal(HdrVideoFormat.Sdr, HdrVideoProtocol.Format(request.Json()));
        Assert.True(request.Json().TryGetProperty("receiverOptions", out _));
        Assert.Equal(2000, request.Json().GetProperty("receiverOptions").GetProperty("videoQueueLimitMs").GetInt32());
        if (finalRecovery) Assert.True(request.Json().GetProperty("receiverOptions").GetProperty("playbackStats").GetBoolean());
        await Wire.WriteAsync(finalPeer.GetStream(), Message.Control(MessageType.Reject, request.Session,
            new { code = "BUSY", message = "Final rejection" }), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Equal(finalRecovery, error.Message.Contains("Receiver rejected recovery session", StringComparison.Ordinal));
        Assert.True(source.Disposed);
        Assert.False(source.Started);
        Assert.Equal(1, source.ConfigureCalls);
        Assert.Equal(1, source.PrepareCalls);
    }

    [Fact]
    public async Task UnknownHdrCapabilityRevisionUsesLegacyPreflightInsteadOfExtendedSetup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { PreparationDelay = prepared.Task };
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Future peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var response = Hello();
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true, true).WireValue;
        response["receiveCapabilities"]!["version"] = 2;
        await ReplyHello(peer.GetStream(), response, timeout.Token);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(peer.GetStream(), timeout.Token).AsTask());
        await source.PreparationStarted.Task.WaitAsync(timeout.Token);
        Assert.False(listener.Pending());
        prepared.SetResult();
        using var finalPeer = await listener.AcceptTcpClientAsync(timeout.Token);
        await ReplyHello(finalPeer.GetStream(), Hello(), timeout.Token);
        var request = await Wire.ReadAsync(finalPeer.GetStream(), timeout.Token);
        Assert.Equal(HdrVideoFormat.Sdr, HdrVideoProtocol.Format(request.Json()));
        await Wire.WriteAsync(finalPeer.GetStream(), Message.Control(MessageType.Reject, request.Session,
            new { code = "BUSY", message = "Future rejection" }), timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.True(source.Disposed);
        Assert.False(source.Started);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"version":1}""")]
    [InlineData("""{"version":1,"videoModes":[],"hdrToSdr":"true"}""")]
    public async Task MissingOrMalformedHdrCapabilityPayloadNeverAcknowledgesExtendedSetup(string payload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Invalid peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var response = Hello();
        response["receiveCapabilities"] = JsonNode.Parse(payload);
        await ReplyHello(peer.GetStream(), response, timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.IsType<ProtocolException>(error.InnerException);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(peer.GetStream(), timeout.Token).AsTask());
        Assert.False(source.Configured);
        Assert.False(source.Prepared);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyHelloOnPreflightOrFinalConnectionNeverRequestsSessionOrStartsCapture(bool finalConnection)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "Busy peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, timeout.Token);
        using var preflight = await listener.AcceptTcpClientAsync(timeout.Token);
        TcpClient? finalPeer = null;
        try
        {
            var stream = preflight.GetStream();
            if (finalConnection)
            {
                await ReplyHello(stream, Hello(), timeout.Token);
                await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(stream, timeout.Token).AsTask());
                finalPeer = await listener.AcceptTcpClientAsync(timeout.Token);
                stream = finalPeer.GetStream();
            }
            Assert.Equal(MessageType.Hello, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Reject, 0,
                new { code = "BUSY", message = "Fixture busy" }), timeout.Token);
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            Assert.Contains("BUSY: Fixture busy", error.Message);
            await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(stream, timeout.Token).AsTask());
            Assert.Equal(finalConnection ? 1 : 0, source.ConfigureCalls);
            Assert.Equal(finalConnection ? 1 : 0, source.PrepareCalls);
            Assert.False(source.Started);
            Assert.True(source.Disposed);
            Assert.False(listener.Pending());
        }
        finally { finalPeer?.Dispose(); }
    }

    [Fact]
    public async Task MissingAcceptanceAcknowledgementNeverStartsHdrCapture()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback,
            ((IPEndPoint)listener.LocalEndpoint).Port, "HDR peer", false),
            new(MaxFps: 60, VideoCodec: "h265"), source, _ => { }, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        await Wire.ReadAsync(stream, timeout.Token);
        var response = Hello();
        response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true, true).WireValue;
        response["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
        await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), timeout.Token);
        var request = await Wire.ReadAsync(stream, timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
            JsonData.Object(("tracks", JsonData.Value(new[] { 1 })), ("mediaToken", new string('A', 64)),
                ("receiverOptions", ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000))))), timeout.Token);
        var failure = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.IsType<ProtocolException>(failure.InnerException?.InnerException);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task PreparationReadTransfersPartialPingAndQueuedLivenessBeforeAcceptance()
    {
        await using var fixture = await HeldSetup.CreateAsync();
        await fixture.SendAsync(MessageType.Ping, 0, new { nonce = -7 });
        await fixture.ExpectPongAsync(-7);
        Assert.False(fixture.Source.PreparationRetired.Task.IsCompleted);

        using var ping = new MemoryStream();
        await Wire.WriteAsync(ping, Message.Control(MessageType.Ping, 0, new { nonce = int.MinValue }), fixture.Token);
        var bytes = ping.ToArray();
        await fixture.Stream.WriteAsync(bytes.AsMemory(0, 3), fixture.Token);
        fixture.Release.TrySetResult();
        var request = await Wire.ReadAsync(fixture.Stream, fixture.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        Assert.False(fixture.Source.Started);

        using var queued = new MemoryStream();
        await queued.WriteAsync(bytes.AsMemory(3), fixture.Token);
        await Wire.WriteAsync(queued, Message.Control(MessageType.Pong, 0, new { nonce = 0 }), fixture.Token);
        await Wire.WriteAsync(queued, Message.Control(MessageType.Ping, 0, new { nonce = int.MaxValue }), fixture.Token);
        var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 1 })),
            ("mediaToken", new string('A', 64)),
            ("receiverOptions", ReceiverOptionProtocol.WireValue(new(VideoQueueLimitMs: 2000))));
        HdrVideoProtocol.AddFormat(acceptance, fixture.Source.ColorFormat);
        await Wire.WriteAsync(queued, Message.Control(MessageType.SessionAccept, request.Session, acceptance), fixture.Token);
        await fixture.Stream.WriteAsync(queued.ToArray(), fixture.Token);
        await fixture.ExpectPongAsync(int.MinValue);
        await fixture.ExpectPongAsync(int.MaxValue);

        using var lane = await fixture.Listener.AcceptTcpClientAsync(fixture.Token);
        var hello = await Wire.ReadAsync(lane.GetStream(), fixture.Token);
        Assert.Equal(request.Session, hello.Session);
        await Wire.WriteAsync(lane.GetStream(), Message.Control(MessageType.Hello, request.Session,
            new { channel = "video", incarnation = 1 }), fixture.Token);
        await fixture.Source.CaptureStarted.Task.WaitAsync(fixture.Token);
        fixture.Stop.Cancel();
        var stopping = await Wire.ReadAsync(fixture.Stream, fixture.Token);
        Assert.Equal(MessageType.Stop, stopping.Type);
        await fixture.SendAsync(MessageType.SessionEnd, request.Session, new { reason = "user" });
        await fixture.Run.WaitAsync(fixture.Token);
        Assert.True(fixture.Source.Disposed);
    }

    [Theory]
    [InlineData(false, "nonce-missing")]
    [InlineData(false, "nonce-string")]
    [InlineData(false, "nonce-float")]
    [InlineData(false, "wrong-session")]
    [InlineData(false, "unexpected")]
    [InlineData(false, "reject")]
    [InlineData(false, "eof")]
    [InlineData(true, "nonce-missing")]
    [InlineData(true, "nonce-string")]
    [InlineData(true, "nonce-float")]
    [InlineData(true, "wrong-session")]
    [InlineData(true, "unexpected")]
    [InlineData(true, "reject")]
    [InlineData(true, "accept-session")]
    [InlineData(true, "eof")]
    public async Task SetupLivenessPreservesStrictFailuresAndJoinsPreparation(bool afterRequest, string scenario)
    {
        await using var fixture = await HeldSetup.CreateAsync();
        long session = 0;
        if (afterRequest)
        {
            fixture.Release.TrySetResult();
            session = (await Wire.ReadAsync(fixture.Stream, fixture.Token)).Session;
        }
        var expected = scenario switch
        {
            "nonce-missing" or "nonce-string" => "Missing or invalid nonce.",
            "nonce-float" => "Expected a signed 32-bit integer.",
            "wrong-session" => "Setup control requires session zero.",
            "unexpected" => afterRequest ? "Invalid recovery session acceptance." : "Expected setup liveness",
            "reject" => afterRequest ? "Receiver rejected recovery session" : "Receiver rejected session setup",
            "accept-session" => "Invalid recovery session acceptance.",
            "eof" => "end of the stream",
            _ => throw new InvalidOperationException()
        };
        switch (scenario)
        {
            case "nonce-missing":
                await fixture.SendAsync(MessageType.Ping, 0, new { });
                break;
            case "nonce-string":
                await fixture.SendAsync(MessageType.Pong, 0, new { nonce = "1" });
                break;
            case "nonce-float":
                using (var raw = new MemoryStream())
                {
                    await Wire.WriteAsync(raw, Message.Control(MessageType.Ping, 0, new { nonce = 111 }), fixture.Token);
                    var frame = raw.ToArray();
                    var payload = System.Text.Encoding.UTF8.GetBytes("""{"nonce":1.5}""");
                    Assert.Equal(frame.Length - Wire.HeaderSize, payload.Length);
                    payload.CopyTo(frame, Wire.HeaderSize);
                    await fixture.Stream.WriteAsync(frame, fixture.Token);
                }
                break;
            case "wrong-session":
                await fixture.SendAsync(MessageType.Ping, 1, new { nonce = 7 });
                break;
            case "unexpected":
                await fixture.SendAsync(MessageType.Status, 0, new { state = "test", message = "test" });
                break;
            case "reject":
                await fixture.SendAsync(MessageType.Reject, session, new { code = "BUSY", message = "Fixture rejection" });
                break;
            case "accept-session":
                await fixture.SendAsync(MessageType.SessionAccept, session + 1, new { });
                break;
            case "eof":
                await fixture.Stream.WriteAsync("SC"u8.ToArray(), fixture.Token);
                fixture.Peer.Client.Shutdown(SocketShutdown.Send);
                break;
        }
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.Run.WaitAsync(fixture.Token));
        Assert.Contains(expected, error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(fixture.Source.PreparationRetired.Task.IsCompleted);
        Assert.True(fixture.Source.Disposed);
        Assert.False(fixture.Source.Started);
        Assert.False(fixture.Listener.Pending());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationJoinsPartialSetupReadWithoutStartingCapture(bool afterRequest)
    {
        await using var fixture = await HeldSetup.CreateAsync();
        if (afterRequest)
        {
            fixture.Release.TrySetResult();
            Assert.Equal(MessageType.SessionRequest, (await Wire.ReadAsync(fixture.Stream, fixture.Token)).Type);
        }
        await fixture.Stream.WriteAsync("SCP"u8.ToArray(), fixture.Token);
        fixture.Stop.Cancel();
        await fixture.Run.WaitAsync(fixture.Token);
        Assert.True(fixture.Source.PreparationRetired.Task.IsCompleted);
        Assert.True(fixture.Source.Disposed);
        Assert.False(fixture.Source.Started);
    }

    [Fact]
    public async Task SetupStopIsAcknowledgedBeforePreparationRetires()
    {
        await using var fixture = await HeldSetup.CreateAsync();
        await fixture.SendAsync(MessageType.Stop, 0, new { reason = "fixture stop" });
        var ended = await Wire.ReadAsync(fixture.Stream, fixture.Token);
        Assert.Equal(MessageType.SessionEnd, ended.Type);
        Assert.Equal(0, ended.Session);
        Assert.Equal("fixture stop", StrictJson.String(ended.Json(), "reason", 1024));
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.Run.WaitAsync(fixture.Token));
        Assert.Contains("Receiver stopped session setup.", error.Message);
        Assert.True(fixture.Source.PreparationRetired.Task.IsCompleted);
        Assert.True(fixture.Source.Disposed);
        Assert.False(fixture.Source.Started);
    }

    [Fact]
    public async Task PreparationFailureCancelsPendingReadAndPreservesOriginalError()
    {
        await using var fixture = await HeldSetup.CreateAsync();
        await fixture.Stream.WriteAsync("SCP"u8.ToArray(), fixture.Token);
        fixture.Release.TrySetException(new IOException("Fixture preparation failed"));
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.Run.WaitAsync(fixture.Token));
        Assert.Contains("Fixture preparation failed", error.Message);
        Assert.True(fixture.Source.PreparationRetired.Task.IsCompleted);
        Assert.True(fixture.Source.Disposed);
        Assert.False(fixture.Source.Started);
    }

    [Fact]
    public async Task ProtocolFailureWaitsForPreparationCancellationCleanup()
    {
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await HeldSetup.CreateAsync(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                cancelling.TrySetResult();
                await retire.Task;
            }
        });
        try
        {
            await fixture.SendAsync(MessageType.Ping, 0, new { });
            await cancelling.Task.WaitAsync(fixture.Token);
            Assert.False(fixture.Run.IsCompleted);
            Assert.False(fixture.Source.Disposed);
        }
        finally { retire.TrySetResult(); }
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.Run.WaitAsync(fixture.Token));
        Assert.Contains("Missing or invalid nonce.", error.Message);
        Assert.True(fixture.Source.PreparationRetired.Task.IsCompleted);
        Assert.True(fixture.Source.Disposed);
    }

    private sealed class HeldSetup : IAsyncDisposable
    {
        private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TcpListener Listener { get; } = new(IPAddress.Loopback, 0);
        public Source Source { get; }
        public TcpClient Peer { get; private set; } = null!;
        public Task Run { get; private set; } = Task.CompletedTask;
        public NetworkStream Stream => Peer.GetStream();
        public CancellationToken Token => limit.Token;

        private HeldSetup(Func<CancellationToken, Task>? preparation) => Source = new()
        {
            PreparationDelay = preparation is null ? Release.Task : null,
            Preparation = preparation
        };

        public static async Task<HeldSetup> CreateAsync(Func<CancellationToken, Task>? preparation = null)
        {
            var fixture = new HeldSetup(preparation);
            fixture.Listener.Start();
            fixture.Run = new SenderSession().RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)fixture.Listener.LocalEndpoint).Port, "Setup peer", false),
                new(MaxFps: 60, VideoCodec: "h265"), fixture.Source, _ => { }, fixture.Stop.Token);
            fixture.Peer = await fixture.Listener.AcceptTcpClientAsync(fixture.Token);
            var response = Hello();
            response["receiveCapabilities"] = new HdrReceiverCapabilities(true, true, true).WireValue;
            await ReplyHello(fixture.Stream, response, fixture.Token);
            await fixture.Source.PreparationStarted.Task.WaitAsync(fixture.Token);
            return fixture;
        }

        public Task SendAsync(MessageType type, long session, object payload) =>
            Wire.WriteAsync(Stream, Message.Control(type, session, payload), Token).AsTask();

        public async Task ExpectPongAsync(int nonce)
        {
            var pong = await Wire.ReadAsync(Stream, Token);
            Assert.Equal(MessageType.Pong, pong.Type);
            Assert.Equal(0, pong.Session);
            Assert.Equal(nonce, StrictJson.Integer(pong.Json(), "nonce"));
        }

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            Release.TrySetResult();
            try { await Run.WaitAsync(Token); }
            catch (IOException) when (Run.IsFaulted) { }
            finally
            {
                Peer?.Dispose();
                Listener.Stop();
                Stop.Dispose();
                limit.Dispose();
            }
        }
    }
}
