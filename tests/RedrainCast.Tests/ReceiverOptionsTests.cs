using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using RedrainCast.Core;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using RedrainCast.Send.Core;
using Xunit;
using Wire = RedrainCast.Receive.Core.Wire;

namespace RedrainCast.Tests;

public sealed class ReceiverOptionsTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"optionalFeatures":{"version":1,"supported":[]}}""", false)]
    [InlineData("""{"optionalFeatures":{"version":1,"supported":["future.feature.v1","diagnostic.video.receiveDrop.v1"]}}""", true)]
    [InlineData("""{"optionalFeatures":{"version":2,"supported":["diagnostic.video.receiveDrop.v1"]}}""", false)]
    public void OptionalFeatureDiscoveryUsesOnlyMutuallyUnderstoodNames(string value, bool receiveDrop)
    {
        var features = OptionalFeatureProtocol.Capabilities(Json(value)).Intersect(DiagnosticFeatureIds.VideoDropPoints);
        Assert.Equal(receiveDrop, features.Supports(DiagnosticFeatureIds.ReceiveDrop));
        Assert.False(features.Supports("future.feature.v1"));
        Assert.False(features.Supports(DiagnosticFeatureIds.QueueDrop));
    }

    [Theory]
    [InlineData("""{"version":1.0,"supported":[]}""")]
    [InlineData("""{"version":"1","supported":[]}""")]
    [InlineData("""{"version":0,"supported":[]}""")]
    [InlineData("""{"version":1,"supported":[true]}""")]
    [InlineData("""{"version":1,"supported":["feature.v1","feature.v1"]}""")]
    [InlineData("""{"version":2,"version":2,"supported":[]}""")]
    public void MalformedOptionalFeatureEnvelopesFailEvenForFutureRevisions(string value) =>
        Assert.Throws<FormatException>(() => OptionalFeatureProtocol.Capabilities(Json($"{{\"optionalFeatures\":{value}}}")));

    [Fact]
    public void OptionalFeaturesCanBeAddedRemovedAndSessionLimitedWithoutChangingTheParser()
    {
        var sender = new OptionalFeatureCapabilities("feature.keep.v1", "feature.removed.v1");
        var receiver = OptionalFeatureProtocol.Capabilities(Json(
            """{"optionalFeatures":{"version":1,"supported":["feature.keep.v1","feature.new.v1"],"futureMetadata":true}}"""));
        var negotiated = sender.Intersect(receiver);
        Assert.Equal(["feature.keep.v1"], negotiated.Names);
        Assert.Empty(OptionalFeatureProtocol.SessionCapabilities(Json("{}"), negotiated).Names);
        Assert.Equal(["feature.keep.v1"], OptionalFeatureProtocol.SessionCapabilities(Json(
            """{"optionalFeatures":{"version":1,"supported":["feature.keep.v1","feature.new.v1"]}}"""), negotiated).Names);
        Assert.Throws<FormatException>(() => OptionalFeatureProtocol.Capabilities(Json(
            """{"optionalFeatures":{"version":1,"supported":[]},"optionalFeatures":{"version":1,"supported":[]}}""")));
        Assert.Throws<FormatException>(() => OptionalFeatureProtocol.Capabilities(JsonSerializer.SerializeToElement(
            new { optionalFeatures = new { version = 1, supported = Enumerable.Range(0, 17).Select(index => $"feature{index}") } })));
    }

    [Fact]
    public void OptionalFeatureEnvelopeLimitCountsUtf8Bytes()
    {
        const string prefix = "{\"version\":1,\"supported\":[],\"padding\":\"";
        const string suffix = "\"}";
        var remaining = 2048 - Encoding.UTF8.GetByteCount(prefix + suffix);
        var envelope = prefix + new string('\u00e9', remaining / 2) + (remaining % 2 == 0 ? "" : "x") + suffix;
        Assert.Equal(2048, Encoding.UTF8.GetByteCount(envelope));
        Assert.Empty(OptionalFeatureProtocol.Capabilities(Json($"{{\"optionalFeatures\":{envelope}}}")).Names);
        envelope = envelope.Insert(envelope.Length - suffix.Length, "x");
        Assert.Throws<FormatException>(() => OptionalFeatureProtocol.Capabilities(Json($"{{\"optionalFeatures\":{envelope}}}")));
    }

    [Fact]
    public void OptionalFeatureOffersCannotExceedTheLimitAfterJsonEscaping()
    {
        var bounded = new OptionalFeatureCapabilities(Enumerable.Range(0, 16)
            .Select(index => $"{index:D2}{new string('<', 20)}").ToArray());
        var wire = bounded.WireValue;
        Assert.True(JsonData.Bytes(wire).Length <= OptionalFeatureProtocol.MaximumBytes);
        Assert.Equal(bounded.Names, OptionalFeatureProtocol.Capabilities(JsonData.Object(
            ("optionalFeatures", wire)).Deserialize<JsonElement>()).Names);
        var excessive = new OptionalFeatureCapabilities(Enumerable.Range(0, 16)
            .Select(index => $"{index:D2}{new string('<', 21)}").ToArray());
        Assert.Throws<InvalidOperationException>(() => excessive.WireValue);
    }

#if DEBUG
    [Fact]
    public async Task LocalDropSupportIsIndependentAndDoesNotBlockNormalRestorationOrChangeInvalidModeErrors()
    {
        var factory = new Factory(true, recovery: true)
        {
            OptionalFeatures = new(DiagnosticFeatureIds.ReceiveDrop)
        };
        await using var server = new ReceiverServer("optional receiver", factory, _ => { }, 0, IPAddress.Loopback);
        var expected = new DebugVideoCut(1, () => 0).Snapshot;
        Assert.Throws<NotSupportedException>(() => server.SetVideoCut(expected, DebugVideoCutMode.QueueDrop));
        Assert.Throws<NotSupportedException>(() => server.SetVideoCut(expected, DebugVideoCutMode.DecodeDrop));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.SetVideoCut(expected, (DebugVideoCutMode)100));
        Assert.Throws<InvalidOperationException>(() => server.SetVideoCut(expected, DebugVideoCutMode.ReceiveDrop));
        Assert.Throws<InvalidOperationException>(() => server.SetVideoCut(expected, DebugVideoCutMode.Normal));
    }
#endif

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, true, "fixture.feature.v2")]
    public async Task OptionalFeaturesDoNotGateCastingAndUseTheActualSessionSubset(bool offered, bool implemented,
        bool available, string receiverFeature = "fixture.feature.v1")
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var feature = new OptionalFeatureCapabilities("fixture.feature.v1");
        var receiverFeatures = new OptionalFeatureCapabilities(receiverFeature);
        var factory = new Factory(true, recovery: true)
        {
            QueueLimits = true,
            OptionalFeatures = implemented ? receiverFeatures : OptionalFeatureCapabilities.None,
            SessionFeatures = available ? receiverFeatures : OptionalFeatureCapabilities.None
        };
        await using var server = new ReceiverServer("optional receiver", factory, _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        var sender = new SenderSession(supportedFeatures: offered ? feature : OptionalFeatureCapabilities.None);
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source(true);
        var run = sender.RunAsync(new(IPAddress.Loopback, server.Port, "optional receiver", false),
            new(EnableAudio: false, MaxFps: 60), source,
            status => { if (status == "Streaming") streaming.TrySetResult(); }, stop.Token);
        try
        {
            var ready = await Task.WhenAny(streaming.Task, run).WaitAsync(limit.Token);
            if (ready == run) await run;
            Assert.True(streaming.Task.IsCompletedSuccessfully);
            Assert.Equal(offered && implemented && available && receiverFeature == "fixture.feature.v1",
                sender.ReceiverFeatures.Supports("fixture.feature.v1"));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(limit.Token);
        }
        Assert.Empty(sender.ReceiverFeatures.Names);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task SenderOmittingOptionalFeaturesStillCastsToAFeatureSupportingReceiver()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var factory = new Factory(true, recovery: true) { QueueLimits = true, OptionalFeatures = DiagnosticFeatureIds.VideoDropPoints };
        await using var server = new ReceiverServer("optional receiver", factory, _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        var hello = JsonData.Object(("role", "sender"), ("name", "older sender"), ("versions", JsonData.Value(new[] { 4 })),
            ("streamRecovery", true), ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2),
            ("receiverOptions", ReceiverOptionCapabilities.Implemented.WireValue));
        await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.Hello, 0, hello), limit.Token);
        var acknowledgement = await Wire.ReadAsync(peer.GetStream(), limit.Token);
        Assert.Equal(PacketType.Hello, acknowledgement.Type);
        Assert.False(acknowledgement.Object().TryGetProperty("optionalFeatures", out _));
        await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.SessionRequest, 7,
            new CaptureSettings(EnableAudio: false, MaxFps: 60).Request("fixture")), limit.Token);
        var accepted = await Wire.ReadAsync(peer.GetStream(), limit.Token);
        Assert.Equal(PacketType.SessionAccept, accepted.Type);
        Assert.False(accepted.Object().TryGetProperty("optionalFeatures", out _));
        await Wire.WriteAsync(peer.GetStream(), Packet.Control(PacketType.Stop, 7, new { reason = "user" }), limit.Token);
        Assert.Equal(PacketType.SessionEnd, (await Wire.ReadAsync(peer.GetStream(), limit.Token)).Type);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"receiverOptions":{"version":1,"supported":[]}}""", false)]
    [InlineData("""{"receiverOptions":{"version":1,"supported":["future","playbackStats"]}}""", true)]
    [InlineData("""{"receiverOptions":{"version":2,"supported":["playbackStats"]}}""", false)]
    public void CapabilitiesIntersectWithoutRejectingFutureRevision(string value, bool expected) =>
        Assert.Equal(expected, ReceiverOptionProtocol.Capabilities(Json(value)).PlaybackStats);

    [Theory]
    [InlineData("""{"version":1.0,"supported":[]}""")]
    [InlineData("""{"version":"1","supported":[]}""")]
    [InlineData("""{"version":2147483648,"supported":[]}""")]
    [InlineData("""{"version":0,"supported":[]}""")]
    [InlineData("""{"version":1,"supported":true}""")]
    [InlineData("""{"version":1,"supported":["playbackStats","playbackStats"]}""")]
    [InlineData("""{"version":1,"version":1,"supported":[]}""")]
    [InlineData("""{"version":1,"supported":[true]}""")]
    [InlineData("""{"version":1,"supported":[""]}""")]
    public void MalformedCapabilitiesFailStrictly(string value) =>
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Capabilities(Json($"{{\"receiverOptions\":{value}}}")));

    [Theory]
    [InlineData("""{"version":1,"playbackStats":true}""", true)]
    [InlineData("""{"version":1,"playbackStats":false}""", false)]
    [InlineData("""{"version":1,"playbackStats":true,"futureOption":{"mode":42}}""", true)]
    [InlineData("""{"version":2,"playbackStats":true}""", false)]
    [InlineData("""{"version":1,"futureOption":true}""", false)]
    public void RequestsApplyOnlyNegotiatedKnownOptions(string value, bool expected)
    {
        var root = Json($"{{\"receiverOptions\":{value}}}");
        Assert.Equal(expected, ReceiverOptionProtocol.Parse(root, ReceiverOptionCapabilities.Implemented).PlaybackStats);
        Assert.False(ReceiverOptionProtocol.Parse(root, ReceiverOptionCapabilities.None).PlaybackStats);
    }

    [Theory]
    [InlineData("""{"version":1,"playbackStats":1}""")]
    [InlineData("""{"version":2,"playbackStats":"true"}""")]
    [InlineData("""{"version":1,"playbackStats":null}""")]
    [InlineData("""{"version":1,"playbackStats":true,"playbackStats":false}""")]
    [InlineData("""{"version":1.0,"playbackStats":true}""")]
    [InlineData("""{"playbackStats":true}""")]
    [InlineData("""[]""")]
    public void KnownMalformedRequestFieldsFailEvenWithoutNegotiation(string value)
    {
        var root = Json($"{{\"receiverOptions\":{value}}}");
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Parse(root, ReceiverOptionCapabilities.None));
    }

    [Fact]
    public void EnvelopesAndListsAndNamesAreBounded()
    {
        foreach (var value in new[]
        {
            JsonSerializer.SerializeToElement(new { receiverOptions = new { version = 1, supported = Enumerable.Range(0, 17).Select(i => $"f{i}") } }),
            JsonSerializer.SerializeToElement(new { receiverOptions = new { version = 1, supported = new[] { new string('a', 65) } } }),
            Json($"{{\"receiverOptions\":{{\"version\":1,\"padding\":\"{new string('a', 2048)}\"}}}}"),
            Json("""{"receiverOptions":{"version":1},"receiverOptions":{"version":1}}""")
        })
            Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Capabilities(value));
        var fields = Enumerable.Range(0, 17).ToDictionary(i => $"future{i}", _ => (object)true);
        fields["version"] = 1;
        Assert.Throws<FormatException>(() => ReceiverOptionProtocol.Parse(
            JsonSerializer.SerializeToElement(new { receiverOptions = fields }), ReceiverOptionCapabilities.None));
    }

    [Fact]
    public void SettingsPersistExplicitBooleanButDoNotImplicitlySerializeItIntoRequests()
    {
        var settings = new CaptureSettings(ShowPlaybackStatistics: true);
        Assert.True(CaptureSettings.ReadSaved(JsonSerializer.Serialize(settings)).ShowPlaybackStatistics);
        Assert.False(CaptureSettings.ReadSaved("{}").ShowPlaybackStatistics);
        var options = JsonSerializer.SerializeToElement(settings.Request("fake")).GetProperty("receiverOptions");
        Assert.False(options.TryGetProperty("playbackStats", out _));
        Assert.Equal(2000, options.GetProperty("videoQueueLimitMs").GetInt32());
        Assert.True(JsonSerializer.SerializeToElement(settings.Request("fake", new(true, VideoQueueLimitMs: 2000)))
            .GetProperty("receiverOptions").GetProperty("playbackStats").GetBoolean());
        Assert.True(CaptureSettings.ParseInput("1920", "8", 60, "auto",
            System.Globalization.CultureInfo.InvariantCulture, showPlaybackStatistics: true).Settings!.ShowPlaybackStatistics);
        var cast = new OutgoingCast(new(IPAddress.Loopback, 1, "legacy", false))
            .ApplyStatus("Receiver option unavailable: compatible receiver required").ApplyStatus("Streaming");
        Assert.Equal(OutgoingPhase.Casting, cast.Phase);
        Assert.Contains("compatible receiver", cast.Notice);
        Assert.False(new CastRequest("h264", null, 60, "auto").EffectiveOptions.PlaybackStats);
        Assert.False(((IPlaybackFactory)new UnavailablePlaybackFactory()).ReceiverOptions.PlaybackStats);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SenderWithoutQueueLimitCapabilityIsRejected(bool android, bool smuggledOption)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var factory = new Factory(true, recovery: true);
        await using var server = new ReceiverServer("new receiver", factory, _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        var hello = android
            ? """{"role":"sender","versions":[4],"name":"RedrainCast","videoRotation":true,"streamRecovery":true,"streamRecoveryVersion":2,"audioRecoveryCommitRevision":2,"videoClockVersion":1}"""
            : """{"role":"sender","versions":[4],"name":"legacy Windows","streamRecovery":true,"streamRecoveryVersion":2,"audioRecoveryCommitRevision":2,"videoClockVersion":1}""";
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0, Json(hello)), limit.Token);
        var response = await Wire.ReadAsync(client.GetStream(), limit.Token);
        Assert.Equal(PacketType.Hello, response.Type);
        Assert.False(response.Object().TryGetProperty("receiverOptions", out _));
        var request = JsonSerializer.SerializeToNode(new CaptureSettings().Request("Android hardware encoder"))!;
        request["unknownLegacyField"] = "ignored";
        if (smuggledOption) request["receiverOptions"] = JsonSerializer.SerializeToNode(new { version = 1, playbackStats = true });
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.SessionRequest, 7, request), limit.Token);
        Assert.Equal(PacketType.Reject, (await Wire.ReadAsync(client.GetStream(), limit.Token)).Type);
        Assert.Empty(factory.Requests);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task NewSenderNewReceiverBothSessionPathsUseExactlyTheMutualSelection(bool supported, bool requested, bool recovery)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var factory = new Factory(supported, recovery);
        await using var server = new ReceiverServer("new receiver", factory, _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        var source = new Source(recovery);
        var statuses = new ConcurrentQueue<string>();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, server.Port, "new", false),
            new(ShowPlaybackStatistics: requested), source, statuses.Enqueue, stop.Token);
        if (!recovery)
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => run);
            Assert.Empty(factory.Requests);
            Assert.DoesNotContain("Streaming", statuses);
            return;
        }
        while (!statuses.Contains("Streaming"))
        {
            if (run.IsCompleted) await run;
            await Task.Delay(10, limit.Token);
        }
        Assert.True(source.Prepared);
        Assert.Equal(supported && requested, factory.Requests.Single().EffectiveOptions.PlaybackStats);
        Assert.Equal(requested && !supported, statuses.Any(s => s.StartsWith("Receiver option unavailable:", StringComparison.Ordinal)));
        stop.Cancel();
        await run.WaitAsync(limit.Token);
        Assert.True(source.Disposed);
        Assert.Null(server.Statistics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SenderRejectsReceiverWithoutRequiredQueueLimitSupport(bool android)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var source = new Source(true);
        var statuses = new ConcurrentQueue<string>();
        var run = new SenderSession().RunAsync(new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "old", false),
            new(MaxFps: 60, ShowPlaybackStatistics: true), source, statuses.Enqueue, default);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        var stream = peer.GetStream();
        var hello = await Wire.ReadAsync(stream, limit.Token);
        Assert.True(ReceiverOptionProtocol.Capabilities(hello.Object()).PlaybackStats);
        // Legacy Android receivers do not acknowledge the statistics or uncapped-FPS extensions.
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0,
            Json(android
                ? """{"role":"receiver","versions":[4],"name":"Android","streamRecovery":true,"streamRecoveryVersion":2,"audioRecoveryCommitRevision":2,"videoClockVersion":1}"""
                : """{"role":"receiver","versions":[4],"name":"old Windows","streamRecovery":true,"streamRecoveryVersion":2,"audioRecoveryCommitRevision":2,"videoClockVersion":1}""")), limit.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(limit.Token));
        Assert.Contains("queue-limit", error.Message);
        Assert.True(source.Prepared);
        Assert.False(source.Started);
        Assert.True(source.Disposed);
    }

    [Theory]
    [InlineData(true, """{"version":1.0,"supported":["playbackStats"]}""")]
    [InlineData(true, """{"version":1,"supported":["playbackStats","playbackStats"]}""")]
    [InlineData(true, """{"version":2147483648,"supported":[]}""")]
    [InlineData(false, """{"version":1,"playbackStats":"true"}""")]
    [InlineData(false, """{"version":2,"playbackStats":1}""")]
    [InlineData(false, """{"version":1,"playbackStats":true,"playbackStats":false}""")]
    public async Task RawMalformedKnownOptionsRejectAsProtocolNotUnsupportedConfig(bool helloInvalid, string extension)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var server = new ReceiverServer("strict receiver", new Factory(true, recovery: true), _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        var hello = helloInvalid
            ? Json($"{{\"role\":\"sender\",\"versions\":[4],\"name\":\"fixture\",\"streamRecovery\":true,\"streamRecoveryVersion\":2,\"audioRecoveryCommitRevision\":2,\"videoClockVersion\":1,\"receiverOptions\":{extension}}}")
            : Json("""{"role":"sender","versions":[4],"name":"fixture","streamRecovery":true,"streamRecoveryVersion":2,"audioRecoveryCommitRevision":2,"videoClockVersion":1,"receiverOptions":{"version":1,"supported":["playbackStats","futureOption"]}}""");
        await RawJsonAsync(client.GetStream(), PacketType.Hello, 0, hello.GetRawText(), limit.Token);
        var reply = await Wire.ReadAsync(client.GetStream(), limit.Token);
        if (!helloInvalid)
        {
            Assert.Equal(PacketType.Hello, reply.Type);
            var request = JsonSerializer.Serialize(new CaptureSettings().Request("fixture"));
            request = request[..^1] + ",\"receiverOptions\":" + extension + "}";
            await RawJsonAsync(client.GetStream(), PacketType.SessionRequest, 7, request, limit.Token);
            reply = await Wire.ReadAsync(client.GetStream(), limit.Token);
        }
        Assert.Equal(PacketType.Reject, reply.Type);
        Assert.Equal("PROTOCOL", reply.Object().GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task FutureCapabilityWireRequiresCurrentQueueLimitRevision(int revision, bool expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var factory = new Factory(true, recovery: true);
        await using var server = new ReceiverServer("future receiver", factory, _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "future sender",
            streamRecovery = true, streamRecoveryVersion = 2, audioRecoveryCommitRevision = 2, videoClockVersion = 1,
            receiverOptions = new { version = revision, supported = new[] { "playbackStats", "videoQueueLimitMs", "futureOption" } }
        }), limit.Token);
        var hello = (await Wire.ReadAsync(client.GetStream(), limit.Token)).Object();
        Assert.Equal(expected, ReceiverOptionProtocol.Capabilities(hello).PlaybackStats);
        var request = JsonSerializer.SerializeToNode(new CaptureSettings().Request("fixture"))!;
        request["receiverOptions"] = JsonSerializer.SerializeToNode(new { version = revision, playbackStats = true, videoQueueLimitMs = 250, futureOption = true });
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.SessionRequest, 7, request), limit.Token);
        Assert.Equal(expected ? PacketType.SessionAccept : PacketType.Reject, (await Wire.ReadAsync(client.GetStream(), limit.Token)).Type);
        if (!expected)
        {
            Assert.Empty(factory.Requests);
            return;
        }
        Assert.Equal(expected, factory.Requests.Single().EffectiveOptions.PlaybackStats);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Stop, 7, new { reason = "future fixture complete" }), limit.Token);
        Assert.Equal(PacketType.SessionEnd, (await Wire.ReadAsync(client.GetStream(), limit.Token)).Type);
    }

    [Theory]
    [InlineData(2000, 2000)]
    [InlineData(750, 250)]
    public async Task ReceiverEchoesAndReportsAndroidPerTrackQueueCaps(int videoMs, int audioMs)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var factory = new Factory(true, recovery: true) { QueueLimits = true };
        await using var server = new ReceiverServer("Windows receiver", factory, _ => { }, 0, IPAddress.Loopback);
        server.Start(false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        var stream = client.GetStream();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Android sender",
            streamRecovery = true, streamRecoveryVersion = 2, audioRecoveryCommitRevision = 2, videoClockVersion = 1,
            receiverOptions = new { version = 1, supported = new[] { "playbackStats", "videoQueueLimitMs", "audioQueueLimitMs" } }
        }), limit.Token);
        var hello = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.Equal(ReceiverOptionCapabilities.Implemented, ReceiverOptionProtocol.Capabilities(hello.Object()));
        var request = new CaptureSettings(EnableAudio: true).Request("Android hardware encoder");
        request["receiverOptions"] = JsonSerializer.SerializeToNode(new
        {
            version = 1, playbackStats = true, videoQueueLimitMs = videoMs, audioQueueLimitMs = audioMs
        });
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 7, request), limit.Token);
        var accept = await Wire.ReadAsync(stream, limit.Token);
        Assert.Equal(PacketType.SessionAccept, accept.Type);
        var selected = new ReceiverOptions(true, videoMs, audioMs);
        ReceiverOptionProtocol.RequireAcknowledgement(accept.Object(), selected);
        Assert.Equal(selected, Assert.Single(factory.Requests).EffectiveOptions);
        var stats = Assert.IsType<ReceiveStatistics>(server.Statistics);
        var video = Assert.IsType<WaitingQueueStatistics>(stats.VideoWaitingQueue);
        var audio = Assert.IsType<WaitingQueueStatistics>(stats.AudioWaitingQueue);
        Assert.Equal((videoMs * 1000L, 512, (int?)(64 * 1024 * 1024)), (video.SpanLimitUs, video.EntryLimit, video.ByteLimit));
        Assert.Equal((audioMs * 1000L, 512, (int?)(1024 * 1024)), (audio.SpanLimitUs, audio.EntryLimit, audio.ByteLimit));
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 7, new { reason = "queue cap fixture complete" }), limit.Token);
        Assert.Equal(PacketType.SessionEnd, (await Wire.ReadAsync(stream, limit.Token)).Type);
    }

    private static async Task RawJsonAsync(Stream stream, PacketType type, long session, string json, CancellationToken token)
    {
        using var valid = new MemoryStream();
        await Wire.WriteAsync(valid, Packet.Control(type, session, new { }), token);
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[Wire.HeaderSize + payload.Length];
        valid.ToArray().AsSpan(0, Wire.HeaderSize).CopyTo(frame);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(Wire.HeaderSize));
        await stream.WriteAsync(frame, token);
    }

    private sealed class Factory(bool supported, bool recovery = false) : IPlaybackFactory
    {
        public string Description => "portable typed statistics fixture";
        public bool SupportsStreamRecovery => recovery;
        public bool SupportsIndependentVideoClock => recovery;
        public bool QueueLimits { get; init; }
        public OptionalFeatureCapabilities OptionalFeatures { get; init; } = OptionalFeatureCapabilities.None;
        public OptionalFeatureCapabilities? SessionFeatures { get; init; }
        public ReceiverOptionCapabilities ReceiverOptions => new(supported, QueueLimits, QueueLimits);
        public ConcurrentQueue<CastRequest> Requests { get; } = new();
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken token)
        {
            Requests.Enqueue(request);
            return ValueTask.FromResult<IPlayback>(new Output { OptionalFeatures = SessionFeatures ?? OptionalFeatures });
        }
    }
    private sealed class Output : IStreamRecoveryPlayback, IVideoPlaybackProgress
    {
        public OptionalFeatureCapabilities OptionalFeatures { get; init; } = OptionalFeatureCapabilities.None;
        public bool HasPresentedVideo { get; private set; }
        public long? DecodedRecoveryKeyPtsUs { get; private set; }
        public long? FirstRecoverySourceAudioPtsUs => null;
        public long? PresentedRecoveryKeyPtsUs { get; private set; }
        public long? PresentedRecoverySourceAudioPtsUs => null;
        public void SetRecoveryKey(long pts) { }
        public void SetAudioRecoveryCutoff(long pts) { }
        public ValueTask ConfigureAsync(Packet packet, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) =>
            ConfigureAsync(configuration, token);
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet packet, CancellationToken token)
        {
            HasPresentedVideo = true;
            DecodedRecoveryKeyPtsUs = packet.PtsUs;
            if ((packet.Flags & 1) != 0) PresentedRecoveryKeyPtsUs = packet.PtsUs;
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
    }
    private sealed class Source(bool recovery) : IRecoverableVideoSource
    {
        public bool Prepared, Started, Disposed;
        public bool SupportsStreamRecovery => recovery;
        public string EncoderName => "portable fake encoder";
        public int Width => 320;
        public int Height => 192;
        public ValueTask PrepareAsync(CancellationToken token) { Prepared = true; return ValueTask.CompletedTask; }
        public ValueTask RequestKeyFrameAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<EncodedVideo> ReadFramesAsync([EnumeratorCancellation] CancellationToken token)
        {
            Assert.True(Prepared);
            Started = true;
            using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
            var frame = fixture.RootElement.GetProperty("generations")[0].GetProperty("frames")[0];
            var data = Convert.FromBase64String(frame.GetProperty("data").GetString()!);
            var configuration = Convert.FromBase64String(frame.GetProperty("configuration").GetString()!);
            while (true)
            {
                var pts = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 /
                    System.Diagnostics.Stopwatch.Frequency);
                yield return new(data, pts, configuration);
                await Task.Delay(50, token);
            }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
