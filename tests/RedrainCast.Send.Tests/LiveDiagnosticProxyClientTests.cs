using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class LiveDiagnosticProxyClientTests
{
    private static long Now() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
        (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
    private static JsonElement E(JsonNode value) => JsonSerializer.SerializeToElement(value);
    private static string D(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static (LiveDiagnosticCollector Collector, LiveDiagnosticCollector.Owner Owner,
        LiveDiagnosticCollector.Claim Claim) Armed()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        collector.ArmNextCast(owner, ["session"], ["session"], 10_000, 100);
        var claim = collector.ClaimNextCast(77)!;
        collector.RequireReceiverCapability(claim, E(JsonData.Object(("diagProxy",
            DiagnosticProxyProtocol.ReceiverCapability(["session"])))));
        return (collector, owner, claim);
    }

    private static Message Acceptance(LiveDiagnosticCollector.Claim claim) =>
        Message.Control(MessageType.SessionAccept, claim.Session, JsonData.Object(("diagProxy",
            JsonData.Object(("version", 2), ("pairId", claim.PairId), ("armGeneration", D(claim.ArmGeneration)),
                ("laneToken", new string('a', 64)), ("captureId", "receiver-capture"), ("clockId", "receiver-clock")))));

    private static Message Ready(LiveDiagnosticCollector.Claim claim)
    {
        var bootstrap = JsonData.Object(("session", D(claim.Session)), ("pairId", claim.PairId),
            ("captureId", "receiver-capture"), ("clockId", "receiver-clock"), ("complete", true), ("loss", false),
            ("stages", JsonData.Array(DiagnosticProxyProtocol.BootstrapStages.Select((stage, index) => (stage, index)),
                item => JsonData.Object(("stage", item.stage), ("monoNs", D(item.index + 1))))));
        return Message.Control(MessageType.Hello, claim.Session, JsonData.Object(("version", 2), ("state", "ready"),
            ("pairId", claim.PairId), ("armGeneration", D(claim.ArmGeneration)), ("captureId", "receiver-capture"),
            ("clockId", "receiver-clock"), ("bootstrap", bootstrap)));
    }

    private static JsonObject Terminal(LiveDiagnosticCollector.Claim claim)
    {
        var admission = JsonData.Object(("total", "0"));
        foreach (var reason in new[] { "routine_capacity", "critical_capacity", "closed_capture", "expired", "oversized_record" })
            admission[reason] = JsonData.Object(("count", "0"), ("firstMonoNs", null), ("lastMonoNs", null));
        var retention = new JsonObject();
        foreach (var reason in new[] { "routine", "critical", "oversized" })
            retention[reason] = JsonData.Object(("count", "0"), ("firstSeq", null), ("lastSeq", null), ("exactRange", false));
        return JsonData.Object(("v", 2), ("type", "ENDED"), ("pairId", claim.PairId),
            ("session", "77"), ("armGeneration", D(claim.ArmGeneration)), ("captureId", "receiver-capture"),
            ("clockId", "receiver-clock"), ("reason", "receiver_retired_stop"), ("endedNs", "100"),
            ("mediaRetirement", "succeeded"), ("ownershipCleanup", "unknown"), ("tailTruncated", false),
            ("captureEnd", JsonData.Object(("atNs", "90"), ("reason", "receiver_retired_stop"),
                ("complete", true), ("truncated", false))),
            ("sourceLoss", JsonData.Object(("schema", "loss_watermarks"), ("publishedSeq", "0"),
                ("oldestRetainedSeq", "0"), ("latestRetainedSeq", "0"),
                ("admission", admission), ("retention", retention))));
    }

    private static async Task<(TcpClient Peer, LiveDiagnosticProxyClient Proxy)> ConnectPeer(
        TcpListener listener, LiveDiagnosticCollector collector, LiveDiagnosticCollector.Claim claim,
        ConcurrentQueue<LiveDiagnosticProxyEvent> events, CancellationToken token)
    {
        var accept = listener.AcceptTcpClientAsync(token).AsTask();
        var connect = LiveDiagnosticProxyClient.ConnectAsync(collector, claim,
            new ReceiverEndpoint(((IPEndPoint)listener.LocalEndpoint).Address,
                ((IPEndPoint)listener.LocalEndpoint).Port, "test", false),
            Acceptance(claim), Now() + 4_000_000_000, Now, events.Enqueue, token);
        var peer = await accept;
        try
        {
            var stream = peer.GetStream();
            _ = await Wire.ReadAsync(stream, token);
            await Wire.WriteAsync(stream, Ready(claim), token);
            return (peer, await connect);
        }
        catch
        {
            peer.Dispose();
            throw;
        }
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public async Task SeparateTokenLaneValidatesReadyAndRetainsSourceOnReceiverEof(AddressFamily family)
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var address = family == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback;
        var listener = new TcpListener(address, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var setup = new CancellationTokenSource();
        try
        {
            var accept = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
            var connect = LiveDiagnosticProxyClient.ConnectAsync(collector, claim,
                new ReceiverEndpoint(address, ((IPEndPoint)listener.LocalEndpoint).Port, "test", false),
                Acceptance(claim), Now() + 4_000_000_000, Now, events.Enqueue, timeout.Token, setup.Token,
                socket =>
                {
                    Assert.Equal(family, socket.AddressFamily);
                    socket.Bind(new IPEndPoint(address, 0));
                });
            using var peer = await accept;
            using var stream = peer.GetStream();
            var hello = await Wire.ReadAsync(stream, timeout.Token);
            var offer = DiagnosticProxyProtocol.ParseOffer(E(JsonData.Object(("diagProxy", collector.CreateHelloOffer(claim)))), Now())!;
            Assert.Equal(MessageType.Hello, hello.Type);
            Assert.InRange(DiagnosticProxyProtocol.ValidateLaneHello(hello.Json(), 77, offer, new string('a', 64)), 1, 10_000);
            Assert.False(collector.IsMediaStartPermitted(claim));
            await Wire.WriteAsync(stream, Ready(claim), timeout.Token);
            await using var proxy = await connect;
            Assert.True(collector.IsMediaStartPermitted(claim));
            setup.Cancel();
            var frame = JsonData.Object(("v", 2), ("type", "RECORD"), ("pairId", claim.PairId),
                ("session", "77"), ("armGeneration", D(claim.ArmGeneration)), ("captureId", "receiver-capture"),
                ("record", JsonData.Object(("captureId", "receiver-capture"), ("seq", "1"), ("monoNs", "1"),
                    ("role", "receiver"), ("session", "77"), ("kind", "SESSION"), ("data", new JsonObject()))));
            await DiagnosticProxyWire.WriteAsync(stream, E(frame), timeout.Token);
            peer.Client.Shutdown(SocketShutdown.Send);
            await proxy.Completion.WaitAsync(timeout.Token);
            var fetched = collector.Fetch(owner, claim.PairId, 0, 0, 32);
            Assert.Single(fetched["records"]!.AsArray());
            Assert.Equal("1", fetched["receiver"]!["nextAfterSeq"]!.GetValue<string>());
            Assert.False(fetched["receiver"]!["endConfirmed"]!.GetValue<bool>());
            Assert.False(collector.IsMediaStartPermitted(claim));
            Assert.Contains(LiveDiagnosticProxyEvent.Ready, events);
            Assert.Single(events, value => value == LiveDiagnosticProxyEvent.ReceiverLost);
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public async Task BadReadyStopsArmedAttemptBeforeAnyMediaPermission(AddressFamily family)
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var address = family == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback;
        var listener = new TcpListener(address, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var accept = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
            var connect = LiveDiagnosticProxyClient.ConnectAsync(collector, claim,
                new ReceiverEndpoint(address, ((IPEndPoint)listener.LocalEndpoint).Port, "test", false),
                Acceptance(claim), Now() + 4_000_000_000, Now, events.Enqueue, timeout.Token);
            using var peer = await accept;
            using var stream = peer.GetStream();
            _ = await Wire.ReadAsync(stream, timeout.Token);
            await Wire.WriteAsync(stream, Ready(claim) with { Session = 78 }, timeout.Token);
            await Assert.ThrowsAsync<FormatException>(async () => await connect);
            Assert.True(claim.Lifetime.IsCancellationRequested);
            Assert.False(collector.IsMediaStartPermitted(claim));
            Assert.Null(collector.Fetch(owner, claim.PairId, 0, 0, 32)["receiver"]);
            Assert.Single(events, value => value == LiveDiagnosticProxyEvent.SetupFailed);
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }

    [Fact]
    public async Task ReceiverTerminalCanArriveDuringSenderRetirementGrace()
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var accept = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
            var connect = LiveDiagnosticProxyClient.ConnectAsync(collector, claim,
                new ReceiverEndpoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "test", false),
                Acceptance(claim), Now() + 4_000_000_000, Now, events.Enqueue, timeout.Token);
            using var peer = await accept;
            using var stream = peer.GetStream();
            _ = await Wire.ReadAsync(stream, timeout.Token);
            await Wire.WriteAsync(stream, Ready(claim), timeout.Token);
            await using var proxy = await connect;
            collector.FinishSender(claim);
            await DiagnosticProxyWire.WriteAsync(stream, E(Terminal(claim)), timeout.Token);
            await proxy.Completion.WaitAsync(timeout.Token);
            var status = collector.Status(owner, claim.PairId);
            Assert.Equal("frozen", status["state"]!.GetValue<string>());
            Assert.True(status["receiverRole"]!["outcome"]!["confirmed"]!.GetValue<bool>());
            Assert.Contains(LiveDiagnosticProxyEvent.ReceiverEnded, events);
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MissingOrInvalidTerminalUsesCollectorClosureClassification(bool senderTerminal, bool invalidEnded)
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var (peer, proxy) = await ConnectPeer(listener, collector, claim, events, timeout.Token);
            using (peer)
            await using (proxy)
            {
                if (senderTerminal) collector.ObserveSenderTerminal(claim, Now());
                if (invalidEnded)
                {
                    var terminal = Terminal(claim);
                    terminal["clockId"] = "wrong-clock";
                    await DiagnosticProxyWire.WriteAsync(peer.GetStream(), E(terminal), timeout.Token);
                }
                else peer.Client.Shutdown(SocketShutdown.Send);
                await proxy.Completion.WaitAsync(timeout.Token);
                var status = collector.Status(owner, claim.PairId);
                Assert.False(status["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
                Assert.True(status["receiverOutcome"]!["tailTruncated"]!.GetValue<bool>());
                Assert.Equal("unknown", status["receiverOutcome"]!["ownershipCleanup"]!.GetValue<string>());
                if (senderTerminal) Assert.Null(status["reason"]);
                else Assert.Equal("coverage_lost", status["reason"]!.GetValue<string>());
                Assert.Equal(senderTerminal ? 0 : 1, events.Count(value => value == LiveDiagnosticProxyEvent.ReceiverLost));
                Assert.DoesNotContain(LiveDiagnosticProxyEvent.ReceiverEnded, events);
                Assert.True(collector.IsSenderRecordingPermitted(claim));
            }
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }

    [Fact]
    public async Task ReceiverFirstValidatedTerminalConfirmsWithoutRetiringSender()
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var (peer, proxy) = await ConnectPeer(listener, collector, claim, events, timeout.Token);
            using (peer)
            await using (proxy)
            {
                await DiagnosticProxyWire.WriteAsync(peer.GetStream(), E(Terminal(claim)), timeout.Token);
                await proxy.Completion.WaitAsync(timeout.Token);
                var status = collector.Status(owner, claim.PairId);
                Assert.Equal("draining", status["state"]!.GetValue<string>());
                Assert.True(status["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
                Assert.True(collector.IsSenderRecordingPermitted(claim));
                Assert.False(claim.Lifetime.IsCancellationRequested);
                Assert.Single(events, value => value == LiveDiagnosticProxyEvent.ReceiverEnded);
                Assert.DoesNotContain(LiveDiagnosticProxyEvent.ReceiverLost, events);
                collector.RetireSender(claim);
                Assert.True(claim.Lifetime.IsCancellationRequested);
            }
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }

    [Fact]
    public async Task RetirementGraceExpiresWithoutConfirmingMissingTerminal()
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var (peer, proxy) = await ConnectPeer(listener, collector, claim, events, timeout.Token);
            using (peer)
            await using (proxy)
            {
                collector.ObserveSenderTerminal(claim, Now());
                collector.RetireSender(claim);
                await proxy.Completion.WaitAsync(timeout.Token);
                var status = collector.Status(owner, claim.PairId);
                Assert.Equal("frozen", status["state"]!.GetValue<string>());
                Assert.Equal("session_ended", status["endReason"]!.GetValue<string>());
                Assert.False(status["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
                Assert.True(status["receiverOutcome"]!["tailTruncated"]!.GetValue<bool>());
                Assert.DoesNotContain(LiveDiagnosticProxyEvent.ReceiverEnded, events);
                Assert.DoesNotContain(LiveDiagnosticProxyEvent.ReceiverLost, events);
            }
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }

    [Theory]
    [InlineData(false, AddressFamily.InterNetwork)]
    [InlineData(true, AddressFamily.InterNetwork)]
    [InlineData(false, AddressFamily.InterNetworkV6)]
    [InlineData(true, AddressFamily.InterNetworkV6)]
    public async Task ExplicitEndOrRevocationClosesLaneWithoutInventingLoss(bool revoke, AddressFamily family)
    {
        var (collector, owner, claim) = Armed();
        var events = new ConcurrentQueue<LiveDiagnosticProxyEvent>();
        var address = family == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback;
        var listener = new TcpListener(address, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var (peer, proxy) = await ConnectPeer(listener, collector, claim, events, timeout.Token);
            using (peer)
            await using (proxy)
            {
                if (revoke) collector.RevokeLocalConsent();
                else collector.End(owner, claim.PairId);
                await proxy.Completion.WaitAsync(timeout.Token);
                Assert.True(claim.Lifetime.IsCancellationRequested);
                Assert.DoesNotContain(LiveDiagnosticProxyEvent.ReceiverEnded, events);
                Assert.DoesNotContain(LiveDiagnosticProxyEvent.ReceiverLost, events);
                if (!revoke)
                {
                    var status = collector.Status(owner, claim.PairId);
                    Assert.Equal("requested", status["endReason"]!.GetValue<string>());
                    Assert.False(status["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
                }
            }
        }
        finally { listener.Stop(); collector.RevokeLocalConsent(); }
    }
}
