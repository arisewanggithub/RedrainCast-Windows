using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class ReceiverTelemetryTests
{
    private static TelemetryRow Sample(long value = 0, IReadOnlyList<long>? details = null)
        => new(8, 12, 0, 0, 100, value, details ?? []);
    private static TelemetryBatch Parse(byte[] bytes) => SessionTelemetryV2.Parse(bytes, TelemetryEndpoint.Receiver, true);
    private static byte[] Payload(long sequence) => SessionTelemetryV2.Serialize(
        new(sequence, 100, false, [], [], null, null, 0, 0, 0, 0), TelemetryEndpoint.Receiver, true);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task SaturationPreservesAnchorsBoundsAndFinalAccounting()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        long[] details = [0, -1, 3, 8, 0];
        var pressure = new TelemetryRow(5, 8, 2, 7, 90, 123, details);
        Assert.True(collector.Event(pressure, pressure: true));
        collector.SessionFailure("DECODER_FAILED");
        details[0] = 999;
        for (var index = 0; index < 48; index++)
            collector.State(index, Sample(index, Enumerable.Repeat(long.MinValue, 20).ToArray()));
        for (var index = 0; index < 500; index++)
            collector.Event(Sample(index, Enumerable.Repeat(long.MaxValue, 20).ToArray()));
        collector.PublicationUnsent();
        var payload = collector.Publish();
        var first = Parse(payload);
        Assert.InRange(payload.Length, 1, 8192);
        Assert.InRange(first.Current.Count, 1, 64);
        Assert.InRange(first.Events.Count, 1, 64);
        Assert.Equal(0, first.FirstPressure!.Details[0]);
        Assert.Equal(7, first.FirstFailure!.Value);
        Assert.True(first.Dropped > 0);
        Assert.True(first.Omitted > 0);
        Assert.Equal(1, first.Unsent);
        await collector.Quiesce();
        Assert.False(collector.State(0, Sample()));
        Assert.False(collector.Event(Sample()));
        var final = Parse(collector.Publish(final: true));
        Assert.True(final.Final);
        Assert.Equal(first.Sequence + 1, final.Sequence);
        Assert.Equal(first.FirstPressure!.AtNs, final.FirstPressure!.AtNs);
        Assert.Equal(first.FirstFailure!.Value, final.FirstFailure!.Value);
        Assert.True(final.Omitted > first.Omitted);
        Assert.Throws<InvalidOperationException>(() => collector.Publish());
    }

    [Fact]
    public void OperationsRejectStaleIdsAndCrossGenerationCompletion()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        var begin = new TelemetryRow(6, 3, 2, 4, 100, 0, [0, -1, 0, 10, 12]);
        collector.Operation(0, begin);
        collector.Operation(0, begin with { Stage = 4, Generation = 3 });
        Assert.Equal(12, Assert.Single(Parse(collector.Publish()).Current).Details[4]);
        collector.Operation(0, begin with { Details = [0, -1, 0, 10, 11] });
        Assert.Equal(12, Assert.Single(Parse(collector.Publish()).Current).Details[4]);
        collector.Operation(0, begin with { Stage = 4 });
        Assert.Empty(Parse(collector.Publish()).Current);
    }

    [Fact]
    public void ProducersEnforceActualRowSizeAndRoleRelevantAnchors()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        Assert.Throws<ArgumentException>(() => collector.State(0, Sample(details: new long[21])));
        Assert.Throws<ArgumentException>(() => collector.Event(new(3, 8, 2, 0, 100, 0, [0, -1, 0, 0, 0]), pressure: true));
        Assert.Throws<ArgumentException>(() => collector.Event(new(11, 0, 2, 0, 100, 0, [1, -1, 0])));
        Assert.Throws<InvalidOperationException>(() => collector.Publish(final: true));
        long[] mutable = [1, 2];
        collector.State(0, Sample(details: mutable));
        collector.State(0, Sample(10, mutable));
        mutable[0] = 999;
        var batch = Parse(collector.Publish());
        Assert.Equal(1, Assert.Single(batch.Current).Details[0]);
        Assert.Equal(1, batch.Coalesced);
    }

    [Fact]
    public void Exact512ByteRowIsAdmittedBut513BytesIsRejected()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        var details = Enumerable.Repeat(long.MinValue, 19).Append(123456L).ToArray();
        var row = new TelemetryRow(8, 12, 0, int.MaxValue, long.MaxValue, long.MinValue, details);
        collector.Event(row);
        var bytes = collector.Publish();
        var parsed = Parse(bytes);
        Assert.Single(parsed.Events);
        using var json = System.Text.Json.JsonDocument.Parse(bytes);
        Assert.Equal(512, System.Text.Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("events")[0].GetRawText()));
        details[19] = 1234567;
        Assert.Throws<ArgumentException>(() => collector.Event(row));
    }

    [Fact]
    public async Task QuiescenceClosesAdmissionWithoutRacingLateProducerCounts()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        var start = Signal();
        var workers = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
        {
            await start.Task;
            for (var sample = 0; sample < 100; sample++)
                collector.State(index, Sample(sample));
        })).ToArray();
        start.TrySetResult();
        await collector.Quiesce();
        Assert.Equal(0, collector.ActiveProducers);
        var final = Parse(collector.Publish(final: true));
        await Task.WhenAll(workers);
        Assert.True(final.Final);
        Assert.Equal(0, collector.ActiveProducers);
        Assert.False(collector.State(0, Sample()));
    }

    [Fact]
    public async Task OrdinaryControlPrecedesReplaceablePendingTelemetry()
    {
        var sent = new ConcurrentQueue<long>();
        var finished = Signal();
        var unsent = 0;
        using var writer = new ReceiverTelemetryWriter((payload, _) =>
        {
            sent.Enqueue(Parse(payload).Sequence);
            finished.TrySetResult();
            return Task.CompletedTask;
        }, error => throw new Xunit.Sdk.XunitException(error.ToString()),
            () => throw new Xunit.Sdk.XunitException("Unexpected abort"),
            () => Interlocked.Increment(ref unsent), CancellationToken.None);
        await writer.WaitAsync(CancellationToken.None);
        Assert.True(writer.Offer(Payload(1)));
        var pending = Payload(2);
        Assert.True(writer.Offer(pending));
        Array.Fill(pending, (byte)0);
        var control = writer.WaitAsync(CancellationToken.None);
        writer.Release();
        await control.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(sent);
        writer.Release();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await writer.Quiesce();
        Assert.Equal(new long[] { 2 }, sent.ToArray());
        Assert.Equal(1, unsent);
    }

    [Fact]
    public async Task OnlyOnePeriodicFrameCanBeInFlightAndQuiescenceDiscardsPending()
    {
        var started = Signal();
        var release = Signal();
        var sent = new ConcurrentQueue<long>();
        var unsent = 0;
        using var writer = new ReceiverTelemetryWriter(async (payload, token) =>
        {
            sent.Enqueue(Parse(payload).Sequence);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        }, error => throw new Xunit.Sdk.XunitException(error.ToString()), () => { },
            () => Interlocked.Increment(ref unsent), CancellationToken.None);
        writer.Offer(Payload(1));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        writer.Offer(Payload(2));
        writer.Offer(Payload(3));
        var flight = writer.Quiesce();
        Assert.False(flight.IsCompleted);
        Assert.False(writer.Offer(Payload(4)));
        release.TrySetResult();
        await flight.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 1 }, sent.ToArray());
        Assert.Equal(3, unsent);
    }

    [Fact]
    public async Task RetiredResourcesAllowFinalBeforeMatchingTerminal()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        collector.SessionFailure("TIMEOUT");
        var final = await ReceiverTelemetryFinal.PrepareAsync(collector, true, true, CancellationToken.None,
            error => throw new Xunit.Sdk.XunitException(error.ToString()),
            _ => throw new Xunit.Sdk.XunitException("Unexpected preparation timeout"));
        var evidence = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        var order = new List<string>();
        using var writer = new ReceiverTelemetryWriter((payload, _) =>
        {
            order.Add("final");
            evidence.Accept(payload);
            return Task.CompletedTask;
        }, _ => { }, () => throw new Xunit.Sdk.XunitException("Unexpected abort"), () => { }, CancellationToken.None);
        await writer.WriteTerminalAsync(final, (terminal, _) =>
        {
            order.Add("terminal");
            evidence.AcceptTerminal(System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                finalSeq = terminal.FinalSequence!.Value.ToString(),
                cleanupSucceeded = terminal.CleanupSucceeded
            }));
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal(new[] { "final", "terminal" }, order);
        Assert.True(evidence.Complete);
    }

    [Fact]
    public async Task BlockedRetirementCannotSealFinalOrClaimSuccessfulCleanup()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        var final = await ReceiverTelemetryFinal.PrepareAsync(collector, false, true, CancellationToken.None,
            _ => throw new Xunit.Sdk.XunitException("Unexpected failure"),
            _ => throw new Xunit.Sdk.XunitException("Unexpected timeout"));
        Assert.Null(final.Payload);
        Assert.Null(final.Sequence);
        Assert.False(final.CleanupSucceeded);
        Assert.Equal(TelemetryFinalSkipReason.Unavailable, final.SkipReason);
        var observed = false;
        using var writer = new ReceiverTelemetryWriter((_, _) => throw new Xunit.Sdk.XunitException("Premature final"),
            _ => { }, () => { }, () => { }, CancellationToken.None);
        await writer.WriteTerminalAsync(final, (terminal, _) =>
        {
            Assert.False(terminal.CleanupSucceeded);
            Assert.Null(terminal.FinalSequence);
            Assert.Equal(TelemetryFinalSkipReason.Unavailable, terminal.FinalSkipReason);
            observed = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.True(observed);
    }

    [Fact]
    public async Task StartedFinalFailureClosesTransportWithoutTerminal()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        var final = await ReceiverTelemetryFinal.PrepareAsync(collector, true, false, CancellationToken.None,
            _ => { }, _ => { });
        var aborted = false;
        var terminal = false;
        using var writer = new ReceiverTelemetryWriter((_, _) => throw new IOException("partial frame"),
            _ => { }, () => aborted = true, () => { }, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteTerminalAsync(final, (_, _) =>
        {
            terminal = true;
            return Task.CompletedTask;
        }, CancellationToken.None));
        Assert.True(aborted);
        Assert.False(terminal);
    }

    [Fact]
    public async Task ExpiredPreparationIsExplicitAndNeverReportsAFinalSequence()
    {
        var collector = new ReceiverTelemetryCollector(() => 100);
        using var expired = new CancellationTokenSource();
        expired.Cancel();
        var reported = false;
        var final = await ReceiverTelemetryFinal.PrepareAsync(collector, true, true, expired.Token,
            _ => throw new Xunit.Sdk.XunitException("Unexpected failure"), timeout =>
            {
                Assert.Equal(0, timeout.ActiveProducers);
                Assert.True(timeout.ElapsedNs >= 0);
                Assert.Contains("TELEMETRY_FINAL_PREPARATION_TIMEOUT", timeout.Diagnostic);
                reported = true;
            });
        Assert.True(reported);
        Assert.Null(final.Sequence);
        Assert.Equal(TelemetryFinalSkipReason.PreparationTimeout, final.SkipReason);
    }

    [Fact]
    public async Task InvalidFinalReferenceIsRejectedBeforeAnyFrameStarts()
    {
        var sent = false;
        using var writer = new ReceiverTelemetryWriter((_, _) =>
        {
            sent = true;
            return Task.CompletedTask;
        }, _ => { }, () => { }, () => { }, CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentException>(() => writer.WriteTerminalAsync(
            new(Payload(1), 1, true, null), (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.False(sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmittedLegacySessionRejectsUnnegotiatedTelemetryButPreservesOrdinaryStatus(bool telemetry)
    {
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
            streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
            receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue,
            sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
        }), deadline.Token);
        var hello = await Wire.ReadAsync(client.GetStream(), deadline.Token);
        Assert.True(SessionTelemetryV2.Negotiated(hello.Object()));
        await Wire.WriteAsync(client.GetStream(),
            Packet.Control(PacketType.SessionRequest, 1, RequestTests.Settings(false)), deadline.Token);
        Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
        await Wire.WriteAsync(client.GetStream(), telemetry
            ? new(PacketType.Status, 1, 0, 0, -1, 0, Payload(1))
            : Packet.Control(PacketType.Status, 1, new { state = "sample", message = "ordinary status" }), deadline.Token);
        if (!telemetry)
            await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Stop, 1, new { reason = "test" }), deadline.Token);
        var terminal = await Wire.ReadAsync(client.GetStream(), deadline.Token);
        Assert.Equal(telemetry ? PacketType.Error : PacketType.SessionEnd, terminal.Type);
        if (telemetry)
        {
            Assert.Equal("PROTOCOL", JsonObject.Text(terminal.Object(), "code"));
            Assert.Contains("not negotiated", JsonObject.Text(terminal.Object(), "message"));
        }
        Assert.False(terminal.Object().TryGetProperty("finalSeq", out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReceiverTelemetryDeclinePreservesOrdinarySessionAndRejectsSelection(bool decline, bool select)
    {
        await using var server = decline
            ? new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
                bindAddress: IPAddress.Loopback, enableSessionTelemetry: false)
            : new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
                bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        var stream = client.GetStream();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
            streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
            receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue,
            sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
        }), deadline.Token);
        var hello = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.Equal(!decline, hello.Object().TryGetProperty("sessionTelemetry", out _));
        Assert.Equal(!decline, SessionTelemetryV2.Negotiated(hello.Object()));
        Assert.True(StreamRecovery.Negotiated(hello.Object()));
        var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
        if (select) request["sessionTelemetry"] = SessionTelemetryV2.Capability();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, request), deadline.Token);
        var response = await Wire.ReadAsync(stream, deadline.Token);
        if (select)
        {
            Assert.Equal(PacketType.Reject, response.Type);
            Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(response.Object(), "code"));
            Assert.Contains("Unsolicited session telemetry selection", JsonObject.Text(response.Object(), "message"));
            return;
        }
        Assert.Equal(PacketType.SessionAccept, response.Type);
        Assert.False(response.Object().TryGetProperty("sessionTelemetry", out _));
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Status, 1,
            new { state = "sample", message = "ordinary status" }), deadline.Token);
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 1, new { reason = "test" }), deadline.Token);
        var terminal = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.SessionEnd, terminal.Type);
        Assert.False(terminal.Object().TryGetProperty("finalSeq", out _));
    }

    [Fact]
    public async Task DecliningTelemetryStillRejectsMalformedHelloCapability()
    {
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback, enableSessionTelemetry: false);
        server.Start(advertise: false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
            streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
            sessionTelemetry = new { version = 2, intervalMs = "invalid", maxBatchBytes = 8192 }
        }), deadline.Token);
        var rejection = await Wire.ReadAsync(client.GetStream(), deadline.Token);
        Assert.Equal(PacketType.Reject, rejection.Type);
        Assert.False(rejection.Object().TryGetProperty("sessionTelemetry", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidOrUnsolicitedTelemetrySelectionIsRejected(bool malformed)
    {
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        var stream = client.GetStream();
        var hello = JsonData.Object(("role", "sender"), ("versions", JsonData.Value(new[] { 4 })),
            ("name", "Telemetry peer"), ("streamRecovery", true),
            ("streamRecoveryVersion", StreamRecovery.Version), ("audioRecoveryCommitRevision", 1));
        if (malformed) hello["sessionTelemetry"] = SessionTelemetryV2.Capability();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, hello), deadline.Token);
        Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(stream, deadline.Token)).Type);
        var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
        request["sessionTelemetry"] = malformed
            ? JsonData.Object(("version", 2), ("intervalMs", "invalid"), ("maxBatchBytes", 8192))
            : SessionTelemetryV2.Capability();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, request),
            deadline.Token);
        var reject = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.Reject, reject.Type);
        Assert.Equal("UNSUPPORTED_CONFIG", JsonObject.Text(reject.Object(), "code"));
    }

    [Fact]
    public async Task SlowPlaybackRetirementReportsUnavailableWithinOrdinaryStopBudget()
    {
        var release = Signal();
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(release.Task), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var control = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await control.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
            var stream = control.GetStream();
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, new
            {
                role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
                streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
                receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue,
                sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
            }), deadline.Token);
            var hello = await Wire.ReadAsync(stream, deadline.Token);
            Assert.True(SessionTelemetryV2.Negotiated(hello.Object()));
            var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
            request["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, request),
                deadline.Token);
            Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(stream, deadline.Token)).Type);
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 1, new { reason = "test" }),
                deadline.Token);
            using var response = new CancellationTokenSource(TimeSpan.FromMilliseconds(1700));
            Packet terminal;
            do { terminal = await Wire.ReadAsync(stream, response.Token); }
            while (terminal.Type == PacketType.Status);
            Assert.Equal(PacketType.SessionEnd, terminal.Type);
            var reference = TelemetryTerminal.Parse(terminal.Object(), true);
            Assert.Null(reference.FinalSequence);
            Assert.False(reference.CleanupSucceeded);
            Assert.Equal(TelemetryFinalSkipReason.Unavailable, reference.FinalSkipReason);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
            using var successor = new TcpClient();
            await successor.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
            await Wire.WriteAsync(successor.GetStream(), Packet.Control(PacketType.Hello, 0,
                new { role = "sender", versions = new[] { 4 }, name = "Successor",
                    streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1 }),
                deadline.Token);
            var rejection = await Wire.ReadAsync(successor.GetStream(), deadline.Token);
            Assert.Equal(PacketType.Reject, rejection.Type);
            Assert.Equal("BUSY", JsonObject.Text(rejection.Object(), "code"));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task PlaybackFailureRacingLocalStopDoesNotSendASecondTerminal()
    {
        var configuring = Signal();
        var fail = Signal();
        async ValueTask Configure(CancellationToken _)
        {
            configuring.TrySetResult();
            await fail.Task;
            throw new InvalidOperationException("test playback failure");
        }
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(configure: Configure), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var control = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await control.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
            var stream = control.GetStream();
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, new
            {
                role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
                streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
                receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue,
                sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
            }), deadline.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(stream, deadline.Token)).Type);
            var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
            request["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, request),
                deadline.Token);
            var acceptance = await Wire.ReadAsync(stream, deadline.Token);
            var token = JsonObject.Text(acceptance.Object(), "mediaToken", 64);
            async Task<TcpClient> Attach(string channel)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
                await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 1,
                    new { role = "media", channel, token, incarnation = 1 }), deadline.Token);
                Assert.Equal(PacketType.Hello,
                    (await Wire.ReadAsync(client.GetStream(), deadline.Token)).Type);
                return client;
            }
            using var video = await Attach("video");
            using var fixture = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "fixtures", "synthetic-h264.json")));
            var source = fixture.RootElement.GetProperty("generations")[0];
            var config = QueueAndTrackTests.Configuration();
            var configBody = System.Text.Json.Nodes.JsonNode.Parse(config.Payload)!.AsObject();
            configBody["width"] = source.GetProperty("width").GetInt32();
            configBody["height"] = source.GetProperty("height").GetInt32();
            configBody["csd"] = JsonData.Value(new[] { source.GetProperty("frames")[0].GetProperty("configuration").GetString()! });
            await Wire.WriteAsync(video.GetStream(), config with { Payload = JsonData.Bytes(configBody) }, deadline.Token);
            await configuring.Task.WaitAsync(deadline.Token);
            var disconnect = server.DisconnectAsync("test");
            fail.TrySetResult();
            var final = await Wire.ReadAsync(stream, deadline.Token);
            Assert.Equal(PacketType.Status, final.Type);
            var batch = SessionTelemetryV2.Parse(final.Payload, TelemetryEndpoint.Receiver, true);
            Assert.True(batch.Final);
            var terminal = await Wire.ReadAsync(stream, deadline.Token);
            Assert.Equal(PacketType.Stop, terminal.Type);
            Assert.Equal(batch.Sequence, TelemetryTerminal.Parse(terminal.Object(), true).FinalSequence);
            await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionEnd, 1, new { reason = "test" }),
                deadline.Token);
            await disconnect.WaitAsync(deadline.Token);
            var buffer = new byte[1];
            Assert.Equal(0, await stream.ReadAsync(buffer, deadline.Token));
        }
        finally { fail.TrySetResult(); }
    }

    [Fact]
    public async Task ControlWriteHalfCloseKeepsReplyOpenUntilRetirement()
    {
        var retiring = Signal();
        var release = Signal();
        await using var server = new ReceiverServer("Telemetry test",
            new PlaybackFactory(release.Task, disposalStarted: retiring), _ => { }, bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var control = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await control.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
            var stream = control.GetStream();
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, new
            {
                role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
                streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
                receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue,
                sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
            }), deadline.Token);
            Assert.Equal(PacketType.Hello, (await Wire.ReadAsync(stream, deadline.Token)).Type);
            var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
            request["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, request),
                deadline.Token);
            Assert.Equal(PacketType.SessionAccept, (await Wire.ReadAsync(stream, deadline.Token)).Type);
            control.Client.Shutdown(SocketShutdown.Send);
            await retiring.Task.WaitAsync(deadline.Token);
            var reading = Wire.ReadAsync(stream, deadline.Token).AsTask();
            Assert.False(reading.IsCompleted);
            release.TrySetResult();
            var final = await reading.WaitAsync(deadline.Token);
            Assert.Equal(PacketType.Status, final.Type);
            var batch = SessionTelemetryV2.Parse(final.Payload, TelemetryEndpoint.Receiver, true);
            Assert.True(batch.Final);
            var terminal = await Wire.ReadAsync(stream, deadline.Token);
            Assert.Equal(PacketType.Error, terminal.Type);
            Assert.Equal(batch.Sequence, TelemetryTerminal.Parse(terminal.Object(), true).FinalSequence);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("fatal")]
    [InlineData("media-eof")]
    [InlineData("local-stop")]
    [InlineData("crossed-stop")]
    public async Task NegotiatedReceiverPublishesFinalBeforeTerminal(string scenario)
    {
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var control = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await control.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        var stream = control.GetStream();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
            streamRecovery = true, streamRecoveryVersion = 2, audioRecoveryCommitRevision = 1,
            receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue,
            sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
        }), deadline.Token);
        var hello = await Wire.ReadAsync(stream, deadline.Token);
        Assert.True(SessionTelemetryV2.Negotiated(hello.Object()));
        var request = System.Text.Json.JsonSerializer.SerializeToNode(RequestTests.Settings(false))!.AsObject();
        request["sessionTelemetry"] = SessionTelemetryV2.Capability();
        await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionRequest, 1, request),
            deadline.Token);
        var acceptance = await Wire.ReadAsync(stream, deadline.Token);
        Assert.Equal(PacketType.SessionAccept, acceptance.Type);
        Assert.True(SessionTelemetryV2.Negotiated(acceptance.Object()));
        var token = JsonObject.Text(acceptance.Object(), "mediaToken", 64);
        async Task<TcpClient> Attach(string channel)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
            await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 1,
                new { role = "media", channel, token, incarnation = 1 }), deadline.Token);
            var ack = await Wire.ReadAsync(client.GetStream(), deadline.Token);
            Assert.Equal(channel, JsonObject.Text(ack.Object(), "channel"));
            return client;
        }
        using var video = await Attach("video");
        Task? disconnect = null;
        if (scenario == "stop")
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 1, new { reason = "test" }),
                deadline.Token);
        else if (scenario == "fatal")
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Error, 1,
                new { code = "CAPTURE_FAILED", message = "test", fatal = true }), deadline.Token);
        else if (scenario == "media-eof")
        {
            video.Client.Shutdown(SocketShutdown.Send);
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Ping, 1, new { nonce = 7 }), deadline.Token);
            Assert.Equal(PacketType.Pong, (await Wire.ReadAsync(stream, deadline.Token)).Type);
            await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 1, new { reason = "test" }), deadline.Token);
        }
        else
            disconnect = server.DisconnectAsync("test");

        TelemetryBatch? batch = null;
        Packet terminal;
        while (true)
        {
            var packet = await Wire.ReadAsync(stream, deadline.Token);
            if (packet.Type == PacketType.Ping)
            {
                await Wire.WriteAsync(stream, Packet.Control(PacketType.Pong, 1,
                    new { nonce = JsonObject.Number(packet.Object(), "nonce") }), deadline.Token);
                continue;
            }
            if (packet.Type != PacketType.Status) { terminal = packet; break; }
            var received = SessionTelemetryV2.Parse(packet.Payload, TelemetryEndpoint.Receiver, true);
            if (received.Final) batch = received;
        }
        Assert.NotNull(batch);
        Assert.Equal(scenario switch
        {
            "stop" or "media-eof" => PacketType.SessionEnd,
            "local-stop" or "crossed-stop" => PacketType.Stop,
            _ => PacketType.Error
        }, terminal.Type);
        var reference = TelemetryTerminal.Parse(terminal.Object(), true);
        Assert.Equal(batch.Sequence, reference.FinalSequence);
        Assert.True(reference.CleanupSucceeded);
        if (disconnect is not null)
        {
            if (scenario == "crossed-stop")
            {
                await Wire.WriteAsync(stream, Packet.Control(PacketType.Stop, 1, new { reason = "crossed" }),
                    deadline.Token);
                var crossed = await Wire.ReadAsync(stream, deadline.Token);
                Assert.Equal(PacketType.SessionEnd, crossed.Type);
                Assert.Equal(reference, TelemetryTerminal.Parse(crossed.Object(), true));
            }
            else
                await Wire.WriteAsync(stream, Packet.Control(PacketType.SessionEnd, 1, new { reason = "test" }),
                    deadline.Token);
            await disconnect.WaitAsync(deadline.Token);
        }
    }

    private sealed class PlaybackFactory(Task? disposal = null, Func<CancellationToken, ValueTask>? configure = null,
        TaskCompletionSource? disposalStarted = null) : IPlaybackFactory
    {
        public string Description => "Telemetry admission test";
        public bool SupportsStreamRecovery => true;
        public ReceiverOptionCapabilities ReceiverOptions => ReceiverOptionCapabilities.Implemented;
        public ValueTask<IPlayback> OpenAsync(CastRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<IPlayback>(new Playback(disposal, configure, disposalStarted));
    }

    private sealed class Playback(Task? disposal, Func<CancellationToken, ValueTask>? configure,
        TaskCompletionSource? disposalStarted) : IStreamRecoveryPlayback
    {
        public long? DecodedRecoveryKeyPtsUs => null;
        public long? FirstRecoverySourceAudioPtsUs => null;
        public long? PresentedRecoveryKeyPtsUs => null;
        public long? PresentedRecoverySourceAudioPtsUs => null;
        public ValueTask RetireRecoveryTrackAsync(uint track) => ValueTask.CompletedTask;
        public void SetAudioRecoveryCutoff(long cutoffPtsUs) { }
        public void SetRecoveryKey(long keyPtsUs) { }
        public ValueTask ConfigureRecoveryTrackAsync(Packet configuration, bool midstream, CancellationToken token) =>
            configure?.Invoke(token) ?? ValueTask.CompletedTask;
        public ValueTask ConfigureRecoveryAsync(Packet video, Packet? audio, bool midstream, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureAsync(Packet configuration, CancellationToken cancellationToken) =>
            configure?.Invoke(cancellationToken) ?? ValueTask.CompletedTask;
        public ValueTask PresentAsync(Packet media, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync()
        {
            disposalStarted?.TrySetResult();
            return disposal is null ? ValueTask.CompletedTask : new ValueTask(disposal);
        }
    }

    [Fact]
    public async Task HelloAcknowledgesTelemetryBeforePlaybackAdmission()
    {
        await using var server = new ReceiverServer("Telemetry test", new PlaybackFactory(), _ => { },
            bindAddress: IPAddress.Loopback);
        server.Start(advertise: false);
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, server.Port, deadline.Token);
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Hello, 0, new
        {
            role = "sender", versions = new[] { 4 }, name = "Telemetry peer",
            streamRecovery = true, streamRecoveryVersion = StreamRecovery.Version, audioRecoveryCommitRevision = 1,
            sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 }
        }), deadline.Token);
        var hello = await Wire.ReadAsync(client.GetStream(), deadline.Token);
        Assert.Equal(PacketType.Hello, hello.Type);
        Assert.True(SessionTelemetryV2.Negotiated(hello.Object()));
        await Wire.WriteAsync(client.GetStream(), Packet.Control(PacketType.Stop, 0, new { reason = "test" }), deadline.Token);
        var terminal = await Wire.ReadAsync(client.GetStream(), deadline.Token);
        Assert.Equal(PacketType.SessionEnd, terminal.Type);
        Assert.False(terminal.Object().TryGetProperty("finalSeq", out _));
    }
}
