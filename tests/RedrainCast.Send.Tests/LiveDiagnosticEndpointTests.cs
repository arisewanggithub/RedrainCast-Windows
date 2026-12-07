using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class LiveDiagnosticEndpointTests
{
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> timers = [];
        private readonly Channel<ManualTimer> created = Channel.CreateUnbounded<ManualTimer>();
        private long ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (timers)
            {
                timers.Add(timer);
                timer.Change(dueTime, period);
            }
            created.Writer.TryWrite(timer);
            return timer;
        }

        public async Task NextTimer(CancellationToken token) { _ = await created.Reader.ReadAsync(token); }

        public void Advance(TimeSpan amount)
        {
            ManualTimer[] due;
            lock (timers)
            {
                ticks += amount.Ticks;
                due = timers.Where(timer => timer.Due <= ticks).ToArray();
                foreach (var timer in due) timer.Due = long.MaxValue;
            }
            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            public long Due = long.MaxValue;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.timers)
                {
                    if (disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner.ticks + dueTime.Ticks;
                    return true;
                }
            }
            public void Fire() => callback(state);
            public void Dispose() { lock (owner.timers) { disposed = true; Due = long.MaxValue; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static long Now() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
        (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private static byte[] Request(string id, string op, JsonObject? args = null) =>
        Encoding.UTF8.GetBytes(JsonData.Object(("v", 2), ("id", id), ("op", op),
            ("args", args ?? new JsonObject())).ToJsonString() + "\n");

    private static byte[] Query(string nonce = "0123456789abcdef0123456789abcdef")
    {
        var json = JsonData.Object(("protocol", LiveDiagnosticDiscovery.Protocol), ("version", 1), ("nonce", nonce));
        return Encoding.UTF8.GetBytes(json.ToJsonString().PadRight(256, ' '));
    }

    [Fact]
    public async Task ResponseWriteStartedBeforeRevocationMayCompleteButCannotRestartAfterReenable()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        using var control = new LiveDiagnosticControl(collector, Now);
        var request = Request("hello", "HELLO");
        var response = control.HandleAuthorized(request.AsSpan(0, request.Length - 1));
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port, timeout.Token);
            using var peer = await server.AcceptTcpClientAsync(timeout.Token);
            using var sending = peer.GetStream();
            using var receiving = client.GetStream();
            Assert.True(collector.TryStartWrite(response.Permit, sending, response.Payload, timeout.Token, out var started));
            collector.RevokeLocalConsent();
            await started;
            var received = new byte[response.Payload.Length];
            await receiving.ReadExactlyAsync(received, timeout.Token);
            Assert.Equal(response.Payload, received);
            collector.EnableLocalConsent();
            Assert.False(collector.TryStartWrite(response.Permit, sending, response.Payload, timeout.Token, out _));
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task OldListenerCannotServeNewConsentEpochAfterRevocationAndReenable()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        await using var endpoint = LiveDiagnosticListener.StartLoopback(collector, Now, _ => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        using var stream = client.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        await stream.WriteAsync(Request("hello", "HELLO"), timeout.Token);
        Assert.True(JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!["ok"]!.GetValue<bool>());
        collector.RevokeLocalConsent();
        collector.EnableLocalConsent();
        await endpoint.Completion.WaitAsync(timeout.Token);
        await endpoint.DisposeAsync();
        Assert.True(collector.LocalConsentEnabled);
        var owner = collector.AcquireCollector();
        collector.DisconnectCollector(owner);
    }

    [Fact]
    public async Task LineReaderPreservesPipeliningAndRejectsOversizeAndTruncation()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("one\ntwo\n"));
        var reader = new LiveDiagnosticLineReader(stream);
        Assert.Equal("one", Encoding.UTF8.GetString((await reader.ReadAsync())!));
        Assert.Equal("two", Encoding.UTF8.GetString((await reader.ReadAsync())!));
        Assert.Null(await reader.ReadAsync());
        using var truncated = new MemoryStream("partial"u8.ToArray());
        await Assert.ThrowsAsync<FormatException>(async () => await new LiveDiagnosticLineReader(truncated).ReadAsync());
        using var oversized = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 16_385) + "\n"));
        await Assert.ThrowsAsync<FormatException>(async () => await new LiveDiagnosticLineReader(oversized).ReadAsync());
        using var exact = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 16_384) + "\n"));
        Assert.Equal(16_384, (await new LiveDiagnosticLineReader(exact).ReadAsync())!.Length);
    }

    [Fact]
    public void DiscoveryRejectsInactiveEndpointsNonLoopbackPeersAndBadPadding()
    {
        var valid = Query();
        Assert.Null(LiveDiagnosticDiscovery.Reply(valid, IPAddress.Loopback, IPAddress.Loopback, 1234, false));
        Assert.Null(LiveDiagnosticDiscovery.Reply(valid, IPAddress.Parse("192.168.1.2"), IPAddress.Loopback, 1234, true));
        Assert.Null(LiveDiagnosticDiscovery.Reply(valid, IPAddress.Loopback, IPAddress.Any, 1234, true));
        Assert.Null(LiveDiagnosticDiscovery.Reply(valid, IPAddress.Loopback, IPAddress.Loopback, 0, true));
        Assert.Null(LiveDiagnosticDiscovery.Reply(valid.AsSpan(1), IPAddress.Loopback, IPAddress.Loopback, 1234, true));
        var malformed = Query(new string('A', 32));
        Assert.Null(LiveDiagnosticDiscovery.Reply(malformed, IPAddress.Loopback, IPAddress.Loopback, 1234, true));
        valid[^1] = (byte)'\n';
        Assert.Null(LiveDiagnosticDiscovery.Reply(valid, IPAddress.Loopback, IPAddress.Loopback, 1234, true));
        var reply = LiveDiagnosticDiscovery.Reply(Query(), IPAddress.Loopback, IPAddress.Loopback, 1234, true)!;
        Assert.True(reply.Length <= 256);
        var value = JsonNode.Parse(reply)!;
        Assert.Equal("0123456789abcdef0123456789abcdef", value["nonce"]!.GetValue<string>());
        Assert.Equal(1, value["version"]!.GetValue<int>());
        Assert.Equal(2, value["diagnostic"]!["version"]!.GetValue<int>());
        Assert.Equal(1234, value["diagnostic"]!["port"]!.GetValue<int>());
    }

    [Fact]
    public async Task ExplicitLoopbackListenerProcessesControlAndRevocationClosesSockets()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        var events = new ConcurrentQueue<LiveDiagnosticListenerEvent>();
        Assert.Throws<InvalidOperationException>(() => LiveDiagnosticListener.StartLoopback(collector, Now, events.Enqueue));
        collector.EnableLocalConsent();
        await using var endpoint = LiveDiagnosticListener.StartLoopback(collector, Now, events.Enqueue);
        Assert.Equal(IPAddress.Loopback, endpoint.Endpoint.Address);
        Assert.Null(endpoint.DiscoveryPort);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        using var stream = client.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        await stream.WriteAsync(Request("hello", "HELLO"), timeout.Token);
        var hello = JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!;
        Assert.True(hello["ok"]!.GetValue<bool>());
        Assert.False(hello["result"]!["runtimeComplete"]!.GetValue<bool>());
        Assert.Null(hello["result"]!["pairedNextCast"]);
        await stream.WriteAsync(Request("start", "START", JsonData.Object(
            ("target", JsonData.Object(("nextSession", true))), ("senderFlags", JsonData.Value(new[] { "session" })),
            ("receiverFlags", JsonData.Value(new[] { "session" })), ("durationMs", 1000), ("samplePeriodMs", 100))), timeout.Token);
        var started = JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!;
        Assert.True(started["ok"]!.GetValue<bool>());
        var claim = collector.ClaimNextCast(77)!;
        Assert.Equal(started["result"]!["pairId"]!.GetValue<string>(), claim.PairId);
        Assert.False(collector.IsMediaStartPermitted(claim));
        collector.RevokeLocalConsent();
        await endpoint.Completion.WaitAsync(timeout.Token);
        Assert.True(claim.Lifetime.IsCancellationRequested);
        Assert.False(collector.LocalConsentEnabled);
        Assert.Contains(LiveDiagnosticListenerEvent.ConsentRevoked, events);
        Assert.Contains(LiveDiagnosticListenerEvent.Stopped, events);
    }

    [Fact]
    public async Task DiscoverySocketDoesNotAnnounceIncompleteRuntime()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        await using var endpoint = LiveDiagnosticListener.StartLoopback(collector, Now, _ => { }, discoveryPort: 0);
        Assert.NotNull(endpoint.DiscoveryPort);
        using var socket = new UdpClient(AddressFamily.InterNetwork);
        await socket.SendAsync(Query(), new IPEndPoint(IPAddress.Loopback, endpoint.DiscoveryPort!.Value));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await socket.ReceiveAsync(timeout.Token));
    }

    [Fact]
    public async Task InvalidHelloResponsesCannotRenewAbsoluteAdmissionDeadline()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var time = new ManualTime();
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var endpoint = LiveDiagnosticListener.StartLoopback(collector, Now,
            value => { if (value == LiveDiagnosticListenerEvent.ReadDeadline) expired.TrySetResult(); }, timeProvider: time);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        await time.NextTimer(timeout.Token);
        using var stream = client.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        for (var index = 0; index < 2; index++)
        {
            time.Advance(TimeSpan.FromSeconds(2));
            await stream.WriteAsync(Request($"bad-{index}", "HELLO", JsonData.Object(("extra", true))), timeout.Token);
            var response = JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!;
            Assert.False(response["ok"]!.GetValue<bool>());
        }
        time.Advance(TimeSpan.FromSeconds(1));
        await expired.Task.WaitAsync(timeout.Token);
        Assert.True(collector.LocalConsentEnabled);
    }

    [Fact]
    public async Task SuccessfulHelloAllowsIdleBeyondFormerThirtySecondDeadline()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var time = new ManualTime();
        var events = new ConcurrentQueue<LiveDiagnosticListenerEvent>();
        await using var endpoint = LiveDiagnosticListener.StartLoopback(collector, Now, events.Enqueue, timeProvider: time);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        await time.NextTimer(timeout.Token);
        using var stream = client.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        await stream.WriteAsync(Request("hello", "HELLO"), timeout.Token);
        Assert.True(JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!["ok"]!.GetValue<bool>());
        // Completion of a second exchange proves the worker disabled the admission timer.
        await stream.WriteAsync(Request("first-ping", "PING"), timeout.Token);
        Assert.True(JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!["ok"]!.GetValue<bool>());
        time.Advance(TimeSpan.FromMinutes(1));
        await stream.WriteAsync(Request("after-idle", "PING"), timeout.Token);
        Assert.True(JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!["ok"]!.GetValue<bool>());
        Assert.DoesNotContain(LiveDiagnosticListenerEvent.ReadDeadline, events);
    }

    [Fact]
    public async Task PostHelloIncompleteLineStartsBoundedDeadlineOnlyAfterFirstByte()
    {
        var collector = new LiveDiagnosticCollector(["session"], Now);
        collector.EnableLocalConsent();
        var time = new ManualTime();
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var endpoint = LiveDiagnosticListener.StartLoopback(collector, Now,
            value => { if (value == LiveDiagnosticListenerEvent.ReadDeadline) expired.TrySetResult(); }, timeProvider: time);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(endpoint.Endpoint.Address, endpoint.Endpoint.Port, timeout.Token);
        await time.NextTimer(timeout.Token);
        using var stream = client.GetStream();
        var reader = new LiveDiagnosticLineReader(stream);
        await stream.WriteAsync(Request("hello", "HELLO"), timeout.Token);
        Assert.True(JsonNode.Parse((await reader.ReadAsync(timeout.Token))!)!["ok"]!.GetValue<bool>());
        await stream.WriteAsync("{"u8.ToArray(), timeout.Token);
        await time.NextTimer(timeout.Token);
        time.Advance(TimeSpan.FromSeconds(5));
        await expired.Task.WaitAsync(timeout.Token);
        Assert.True(collector.LocalConsentEnabled);
    }
}
