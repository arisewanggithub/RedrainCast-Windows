using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;
using Xunit.Abstractions;

namespace RedrainCast.Send.Tests;

public sealed class SenderTelemetryCollectionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PressureBurstPinsContextCountsDropsAndNeverInventsFailure()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false));
        telemetry.SourceObserved(1, 1, 123, 100);
        telemetry.WriteObserved(1, 1, 123, 100, 1, false);
        for (var count = 0; count < 1000; count++)
            telemetry.Pressure(1, 1, 124 + count, 200, -1, SenderPressureReason.Capacity);
        telemetry.SourceObserved(1, 2, 9999, 100);
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        var root = report.RootElement;
        Assert.Equal(0, root.GetProperty("localFailure").GetInt32());
        Assert.Equal("1000", root.GetProperty("localPressureCount").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("senderFirstFailure").ValueKind);
        Assert.Equal("124", root.GetProperty("senderFirstPressure")[5].GetString());
        Assert.True(root.GetProperty("senderComplete").GetBoolean());
        var final = Final(root);
        Assert.True(final.Dropped > 0);
        Assert.Contains(final.Events, row => row.Kind == 7 && row.Generation == 1 && row.Value == 123);
        Assert.Contains(final.Current, row => row.Kind == 7 && row.Generation == 2 && row.Value == 9999);
        Assert.DoesNotContain(final.Current.Concat(final.Events), row => row.Kind == 11);
    }

    [Fact]
    public async Task ReceiverAdmissionKeepsCausalRowsAndGapCompletenessSeparateFromOutcome()
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false), receiverNegotiated: true);
        var pressure = new TelemetryRow(2, 8, 2, 1, 1, 10, [100, -1, 3, 8, 0]);
        var causal = new TelemetryRow(11, 0, 2, 1, 1, 1, [123, -1, 1]);
        telemetry.AcceptReceiver(Receiver(new(1, 1, false, [], [causal], pressure, null, 0, 0, 0, 0)));
        telemetry.AcceptReceiver(Receiver(new(3, 3, true, [], [causal], pressure, null, 0, 0, 0, 0)));
        telemetry.AcceptReceiver(Message.Control(MessageType.Stop, 42,
            new { reason = "user", finalSeq = "3", cleanupSucceeded = true }));
        telemetry.ReceiverControlLost();
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        var root = report.RootElement;
        Assert.Equal(0, root.GetProperty("localFailure").GetInt32());
        Assert.True(root.GetProperty("receiverComplete").GetBoolean());
        Assert.Equal((int)TelemetryIncompleteReason.PublicationGap, root.GetProperty("receiverIncompleteReasons").GetInt32());
        Assert.Equal("1", root.GetProperty("missingPublications").GetString());
        Assert.Contains(root.GetProperty("receiver").EnumerateArray(),
            block => block[1].GetProperty("events").EnumerateArray().Any(row => row[0].GetInt32() == 11));
    }

    [Fact]
    public async Task ReceiverNegotiationPreservesExistingSenderEvidence()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false));
        telemetry.Pressure(1, 1, 123, 100, -1, SenderPressureReason.Capacity);
        Assert.False(telemetry.ReceiverNegotiated);
        telemetry.EnableReceiverTelemetry();
        Assert.True(telemetry.ReceiverNegotiated);
        Assert.Throws<InvalidOperationException>(telemetry.EnableReceiverTelemetry);
        telemetry.AcceptReceiver(Receiver(new(1, 1, true, [], [], null, null, 0, 0, 0, 0)));
        telemetry.AcceptReceiver(Message.Control(MessageType.SessionEnd, 42,
            new { reason = "user", finalSeq = "1", cleanupSucceeded = true }));
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
        Assert.True(report.RootElement.GetProperty("senderComplete").GetBoolean());
        Assert.Equal("123", report.RootElement.GetProperty("senderFirstPressure")[5].GetString());
    }

    [Fact]
    public async Task ReceiverNegotiationCannotFollowControlLoss()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false));
        telemetry.ReceiverControlLost();
        Assert.Throws<InvalidOperationException>(telemetry.EnableReceiverTelemetry);
        await telemetry.FinishAsync(true);
    }

    [Fact]
    public async Task FailurePinsOldContextAndRetainsIndependentCleanupAndSettledOutcome()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false));
        telemetry.State("Streaming");
        telemetry.SourceObserved(1, 1, 123, 100);
        telemetry.RecordFailure(new IOException("Private transport error"), code: "INTERNAL",
            observedOrigin: SenderFailureOrigin.ReceiverWrite);
        telemetry.SourceObserved(1, 2, 9999, 100);
        telemetry.RecordFailure(new TimeoutException("Private cleanup error"), cleanup: true);
        telemetry.RecordOutcome(new TimeoutException("Private settled error"), "TIMEOUT");
        await telemetry.FinishAsync(false);
        var payload = intake.Finish(long.MaxValue)!;
        using var report = JsonDocument.Parse(payload);
        var final = Final(report.RootElement);
        Assert.Equal(10, final.FirstFailure!.Value);
        Assert.Equal(new long[] { 6, 3 }, final.FirstFailure.Details);
        Assert.Contains(final.Events, row => row.Kind == 7 && row.Generation == 1 && row.Value == 123);
        Assert.Contains(final.Current, row => row.Kind == 7 && row.Generation == 2 && row.Value == 9999);
        Assert.Contains(final.Current, row => row.Kind == 1 && row.Stage == 5 &&
            row.Value == 10 && row.Details.SequenceEqual(new long[] { 7, 5 }));
        Assert.Contains(final.Current, row => row.Kind == 1 && row.Stage == 16 &&
            row.Value == 8 && row.Details.SequenceEqual(new long[] { 6, 4 }));
        Assert.DoesNotContain("Private", System.Text.Encoding.UTF8.GetString(payload));
        Assert.False(report.RootElement.GetProperty("senderComplete").GetBoolean());
    }

    [Fact]
    public async Task StaleWriteCompletionCannotEraseANewerInflightOperation()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false));
        telemetry.WriteObserved(1, 1, 123, 100, 1, false);
        telemetry.WriteObserved(1, 2, 456, 100, 2, false);
        telemetry.WriteObserved(1, 1, 123, 100, 1, true);
        telemetry.Pressure(1, 2, 456, 100, -1, SenderPressureReason.Capacity);
        telemetry.WriteObserved(1, 2, 456, 100, 2, true);
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        var final = Final(report.RootElement);
        Assert.Contains(final.Events, row => row.Kind == 8 && row.Stage == 3 &&
            row.Generation == 2 && row.Details[4] == 2);
        Assert.Contains(final.Current, row => row.Kind == 8 && row.Stage == 4 &&
            row.Generation == 2 && row.Details[4] == 2);
    }

    [Fact]
    public async Task HotSamplesAllocateOnlyOneCompactCheckpointBeforePublication()
    {
        var telemetry = new SenderLocalTelemetry(new ReceiverTelemetryIntake(42, false), new());
        try
        {
            for (var index = 1; index <= 512; index++)
                HotSample(telemetry, (uint)(index % 2 + 1), (uint)index, complete: true);
            const int iterations = 10_000;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 1; index <= iterations; index++)
                HotSample(telemetry, (uint)(index % 2 + 1), (uint)index, complete: true);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            output.WriteLine($"Hot samples: {iterations * 4}; allocated bytes: {allocated}; bytes/sample: {allocated / (iterations * 4.0)}");
            Assert.InRange(allocated, 1, iterations * 4L * 112);
        }
        finally { await telemetry.FinishAsync(true); }
    }

    [Fact]
    public async Task ConcurrentScalarSamplesKeepExactCountsCoherentFrozenRowsAndWriteIdentity()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new());
        HotSample(telemetry, 1, 1);
        HotSample(telemetry, 2, 1);
        const int iterations = 1_000;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(producer => Task.Run(() =>
        {
            var track = (uint)(producer % 2 + 1);
            for (var index = 0; index < iterations; index++)
            {
                var generation = (uint)(producer * iterations + index + 2);
                HotSample(telemetry, track, generation);
                if (producer == 0 && index == iterations / 2)
                    telemetry.Pressure(track, generation, generation * 1000L, generation * 4L, -1,
                        SenderPressureReason.Capacity);
            }
        })));
        for (var slot = 0; slot < 6; slot++)
            Assert.Equal(2 * iterations + 1, Updates(telemetry, slot));
        foreach (var track in new[] { 1u, 2u })
        {
            HotSample(telemetry, track, 10_001);
            telemetry.WriteObserved(track, 10_002, 10_001_000, 40_004, 10_001, true);
            telemetry.WriteObserved(track, 10_001, 10_001_000, 40_004, 10_002, true);
            Assert.Equal(2 * iterations + 2, Updates(telemetry, 4 + (int)track - 1));
            telemetry.WriteObserved(track, 10_001, 10_001_000, 40_004, 10_001, true);
            Assert.Equal(2 * iterations + 3, Updates(telemetry, 4 + (int)track - 1));
        }
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        var final = Final(report.RootElement);
        var frozen = final.Events.Where(row => row.Kind is 3 or 7 or 8 or 9).ToArray();
        Assert.Equal(6, frozen.Length);
        Assert.All(frozen, row => Assert.True(row.Generation < 10_001));
        var current = final.Current.Where(row => row.Kind is 3 or 7 or 8 or 9).ToArray();
        Assert.Equal(6, current.Length);
        Assert.All(current, row => Assert.Equal(10_001, row.Generation));
        foreach (var row in frozen.Concat(current))
        {
            Assert.True(row.AtNs > 0);
            Assert.Equal(row.Generation * (row.Kind == 9 ? 10L : 1000L), row.Value);
            Assert.Equal(row.Kind switch
            {
                9 => new long[] { row.Generation, -1, row.Generation * 1024L, -1, -1 },
                8 => new long[] { row.Generation * 4L, -1, 0, 2, row.Generation },
                _ => new long[] { row.Generation * 4L, -1, 0, 1, 0 }
            }, row.Details);
        }
        Assert.All(current.Where(row => row.Kind == 8), row => Assert.Equal(4, row.Stage));
    }

    private static void HotSample(SenderLocalTelemetry telemetry, uint track, uint generation, bool complete = false)
    {
        var bytes = (int)generation * 4;
        telemetry.SourceObserved(track, generation, generation * 1000L, bytes);
        telemetry.QueueChanged(track, generation, (int)generation, generation * 1024L, generation * 10L);
        telemetry.WriteObserved(track, generation, generation * 1000L, bytes, generation, false);
        if (complete) telemetry.WriteObserved(track, generation, generation * 1000L, bytes, generation, true);
    }

    private static long Updates(SenderLocalTelemetry telemetry, int slot)
    {
        var checkpoints = (Array)typeof(SenderLocalTelemetry).GetField("current",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(telemetry)!;
        var checkpoint = checkpoints.GetValue(slot)!;
        return (long)checkpoint.GetType().GetProperty("Updates")!.GetValue(checkpoint)!;
    }

    [Fact]
    public async Task NegotiatedFatalKeepsTheReplyLaneOpenForReceiverCleanupAndFinalEvidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var senderControl = new TcpClient();
        var connecting = senderControl.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        using var receiverControl = await listener.AcceptTcpClientAsync(timeout.Token);
        await connecting;
        var intake = new ReceiverTelemetryIntake(42, true);
        var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true, AudioCodec: "raw");
        var telemetry = new SenderLocalTelemetry(intake, settings, receiverNegotiated: true);
        await using var audio = new FailedAudio();
        var run = RecoverySender.RunAsync(
            endpoint: new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            settings: settings, source: null, audio: audio, status: _ => { }, session: 42L,
            control: senderControl.GetStream(), stop: timeout.Token, effectiveOptions: null,
            telemetry: telemetry, ownerRetired: null, pairedDiagnostics: null, pairedClaim: null,
            pairedSetupDeadlineNs: 0L);
        var stream = receiverControl.GetStream();
        var request = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, 42,
            new { tracks = new[] { 2 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), timeout.Token);
        using var sound = await listener.AcceptTcpClientAsync(timeout.Token);
        await Attach(sound, 42, "audio", timeout.Token);
        audio.Fail.TrySetResult();
        Message fatal;
        do { fatal = await Wire.ReadAsync(stream, timeout.Token); } while (fatal.Type == MessageType.Ping);
        Assert.Equal(MessageType.Error, fatal.Type);
        Assert.Equal("AUDIO_FAILED", StrictJson.String(fatal.Json(), "code", 80));
        await Task.Delay(2100, timeout.Token);
        Assert.False(run.IsCompleted);
        await Wire.WriteAsync(stream, Receiver(new(1, 1, true, [], [], null, null, 0, 0, 0, 0)), timeout.Token);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, 42,
            new { reason = "fatal", finalSeq = "1", cleanupSucceeded = true }), timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("Synthetic audio failure", error.Message);
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
    }

    [Fact]
    public async Task NegotiatedStopMarksEvidenceIncompleteAfterAcknowledgementTimeout()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var senderControl = new TcpClient();
        var connecting = senderControl.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        using var receiverControl = await listener.AcceptTcpClientAsync(timeout.Token);
        await connecting;
        var intake = new ReceiverTelemetryIntake(42, true);
        var settings = new CaptureSettings(EnableVideo: false, EnableAudio: true, AudioCodec: "raw");
        var telemetry = new SenderLocalTelemetry(intake, settings, receiverNegotiated: true);
        await using var audio = new WaitingAudio();
        var run = RecoverySender.RunAsync(
            endpoint: new(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
            settings: settings, source: null, audio: audio, status: _ => { }, session: 42L,
            control: senderControl.GetStream(), stop: stop.Token, effectiveOptions: null,
            telemetry: telemetry, ownerRetired: null, pairedDiagnostics: null, pairedClaim: null,
            pairedSetupDeadlineNs: 0L);
        var stream = receiverControl.GetStream();
        var request = await Wire.ReadAsync(stream, timeout.Token);
        Assert.Equal(MessageType.SessionRequest, request.Type);
        await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, 42,
            new { tracks = new[] { 2 }, mediaToken = new string('A', 64),
                receiverOptions = request.Json().GetProperty("receiverOptions") }), timeout.Token);
        using var sound = await listener.AcceptTcpClientAsync(timeout.Token);
        await Attach(sound, 42, "audio", timeout.Token);
        telemetry.Pressure(2, 1, 0, 1, -1, SenderPressureReason.Capacity);
        stop.Cancel();
        Message message;
        do { message = await Wire.ReadAsync(stream, timeout.Token); } while (message.Type == MessageType.Ping);
        Assert.Equal(MessageType.Stop, message.Type);
        var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        Assert.Contains("Stop acknowledgement failed", error.Message);
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        Assert.False(report.RootElement.GetProperty("receiverComplete").GetBoolean());
        var reasons = (TelemetryIncompleteReason)report.RootElement.GetProperty("receiverIncompleteReasons").GetInt32();
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.ControlLost));
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.MissingFinal));
    }

    [Fact]
    public async Task SenderNegotiatesReceiverTelemetryThroughAcceptanceAndRetainsFinalEvidence()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-telemetry-negotiation-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var stop = new CancellationTokenSource();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            await using var worker = new TelemetryReportWorker(new(directory.FullName));
            var audio = new WaitingAudio();
            var run = new SenderSession(worker).RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
                new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
                null, _ => { }, stop.Token, audio);
            using var control = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = control.GetStream();
            var hello = await Wire.ReadAsync(stream, timeout.Token);
            Assert.True(SessionTelemetryV2.Negotiated(hello.Json()));
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0,
                new { role = "receiver", name = "Test", versions = new[] { 4 },
                    streamRecovery = true, streamRecoveryVersion = 2, audioRecoveryCommitRevision = 2, videoClockVersion = 1, audioOnlyVersion = 1,
                    sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 },
                    receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue }), timeout.Token);
            var request = await Wire.ReadAsync(stream, timeout.Token);
            Assert.True(SessionTelemetryV2.Negotiated(request.Json()));
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
                new { tracks = new[] { 2 }, mediaToken = new string('A', 64),
                    sessionTelemetry = new { version = 2, intervalMs = 1000, maxBatchBytes = 8192 },
                    receiverOptions = request.Json().GetProperty("receiverOptions") }), timeout.Token);
            using var sound = await listener.AcceptTcpClientAsync(timeout.Token);
            await Attach(sound, request.Session, "audio", timeout.Token);
            stop.Cancel();
            Message message;
            do { message = await Wire.ReadAsync(stream, timeout.Token); } while (message.Type == MessageType.Ping);
            Assert.Equal(MessageType.Stop, message.Type);
            var pressure = new TelemetryRow(2, 8, 2, 1, 1, 10, [100, -1, 3, 8, 0]);
            var final = SessionTelemetryV2.Serialize(new(1, 1, true, [], [], pressure, null, 0, 0, 0, 0),
                TelemetryEndpoint.Receiver, true);
            await Wire.WriteAsync(stream, new(MessageType.Status, request.Session, 0, 0, -1, 0, final), timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionEnd, request.Session,
                new { reason = "user", finalSeq = "1", cleanupSucceeded = true }), timeout.Token);
            await run.WaitAsync(timeout.Token);
            using var report = JsonDocument.Parse(await worker.ReadAsync(Assert.Single(await worker.ListAsync())));
            Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
            Assert.Equal("1", report.RootElement.GetProperty("finalSequence").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SenderRejectsUnsolicitedOrMalformedTelemetryAcceptance(bool malformed)
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-telemetry-rejection-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            await using var worker = new TelemetryReportWorker(new(directory.FullName));
            var run = new SenderSession(worker).RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
                new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
                null, _ => { }, timeout.Token, new WaitingAudio());
            using var control = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = control.GetStream();
            var hello = await Wire.ReadAsync(stream, timeout.Token);
            Assert.True(SessionTelemetryV2.Negotiated(hello.Json()));
            var response = JsonData.Object(("role", "receiver"), ("name", "Test"),
                ("versions", JsonData.Value(new[] { 4 })), ("streamRecovery", true),
                ("streamRecoveryVersion", 2), ("audioRecoveryCommitRevision", 2), ("videoClockVersion", 1), ("audioOnlyVersion", 1));
            response["receiverOptions"] = ReceiverOptionCapabilities.Implemented.WireValue;
            if (malformed) response["sessionTelemetry"] = SessionTelemetryV2.Capability();
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0, response), timeout.Token);
            var request = await Wire.ReadAsync(stream, timeout.Token);
            Assert.Equal(malformed, SessionTelemetryV2.Negotiated(request.Json()));
            var acceptance = JsonData.Object(("tracks", JsonData.Value(new[] { 2 })),
                ("mediaToken", new string('A', 64)));
            acceptance["receiverOptions"] = System.Text.Json.Nodes.JsonNode.Parse(request.Json().GetProperty("receiverOptions").GetRawText());
            acceptance["sessionTelemetry"] = malformed
                ? JsonData.Object(("version", 2), ("intervalMs", "invalid"), ("maxBatchBytes", 8192))
                : SessionTelemetryV2.Capability();
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session, acceptance), timeout.Token);
            var failure = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
            Assert.Contains(malformed ? "signed-int32 JSON integer" : "Unsolicited receiver telemetry acceptance",
                failure.Message);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PeriodicPublicationIsBoundedAndHasNoCatchUpBurst()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var telemetry = new SenderLocalTelemetry(intake, new(EnableAudio: false));
        telemetry.Pressure(1, 1, 0, 1, -1, SenderPressureReason.Capacity);
        await Task.Delay(2300);
        await telemetry.FinishAsync(true);
        using var report = JsonDocument.Parse(intake.Finish(long.MaxValue)!);
        var periodic = report.RootElement.GetProperty("sender").EnumerateArray()
            .Select(block => block[1]).Where(batch => !batch.GetProperty("final").GetBoolean()).ToArray();
        Assert.True(periodic.Length >= 2);
        for (var index = 1; index < periodic.Length; index++)
        {
            var previous = long.Parse(periodic[index - 1].GetProperty("atNs").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            var next = long.Parse(periodic[index].GetProperty("atNs").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(next - previous >= 1_000_000_000);
        }
        Assert.All(periodic, batch => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(batch.GetRawText()), 1, 8192));
    }

    [Fact]
    public async Task RecoveryPrerollPressurePersistsAReportAfterAnOtherwiseCleanStop()
    {
        var directory = Directory.CreateTempSubdirectory("RedrainCast-pressure-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            await using var worker = new TelemetryReportWorker(new(directory.FullName));
            var audio = new BurstAudio();
            var run = new SenderSession(worker).RunAsync(new(IPAddress.Loopback,
                ((IPEndPoint)listener.LocalEndpoint).Port, "Test", false),
                new(EnableVideo: false, EnableAudio: true, AudioCodec: "raw"),
                null, _ => { }, timeout.Token, audio);
            using var control = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = control.GetStream();
            var hello = await Wire.ReadAsync(stream, timeout.Token);
            Assert.True(SessionTelemetryV2.Negotiated(hello.Json()));
            await Wire.WriteAsync(stream, Message.Control(MessageType.Hello, 0,
                new { role = "receiver", name = "Test", versions = new[] { 4 },
                    streamRecovery = true, streamRecoveryVersion = 2, audioRecoveryCommitRevision = 2, videoClockVersion = 1, audioOnlyVersion = 1,
                    receiverOptions = ReceiverOptionCapabilities.Implemented.WireValue }), timeout.Token);
            var request = await Wire.ReadAsync(stream, timeout.Token);
            Assert.False(request.Json().TryGetProperty("sessionTelemetry", out _));
            await Wire.WriteAsync(stream, Message.Control(MessageType.SessionAccept, request.Session,
                new { tracks = new[] { 2 }, mediaToken = new string('A', 64),
                    receiverOptions = ReceiverOptionProtocol.WireValue(new(false, null, 2000)) }), timeout.Token);
            using var sound = await listener.AcceptTcpClientAsync(timeout.Token);
            await Attach(sound, request.Session, "audio", timeout.Token);
            Assert.Equal(MessageType.StreamConfig, (await Wire.ReadAsync(sound.GetStream(), timeout.Token)).Type);
            await audio.BurstCompleted.Task.WaitAsync(timeout.Token);
            await Wire.WriteAsync(stream, Message.Control(MessageType.Stop, request.Session, new { reason = "user" }), timeout.Token);
            Assert.Equal(MessageType.SessionEnd, (await Wire.ReadAsync(stream, timeout.Token)).Type);
            await run.WaitAsync(timeout.Token);
            using var report = JsonDocument.Parse(await worker.ReadAsync(Assert.Single(await worker.ListAsync())));
            var root = report.RootElement;
            Assert.Equal(0, root.GetProperty("localFailure").GetInt32());
            Assert.True(root.GetProperty("localPressure").GetBoolean());
            Assert.True(long.Parse(root.GetProperty("localPressureCount").GetString()!) > 1);
            Assert.Equal(2, root.GetProperty("senderFirstPressure")[2].GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("senderFirstFailure").ValueKind);
            Assert.True(root.GetProperty("senderComplete").GetBoolean());
            Assert.True(audio.Disposed);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Message Receiver(TelemetryBatch batch) =>
        new(MessageType.Status, 42, 0, 0, -1, 0, SessionTelemetryV2.Serialize(batch, TelemetryEndpoint.Receiver, true));

    private static TelemetryBatch Final(JsonElement report) => SessionTelemetryV2.Parse(
        System.Text.Encoding.UTF8.GetBytes(report.GetProperty("sender").EnumerateArray().Last()[1].GetRawText()),
        TelemetryEndpoint.Sender, true);

    private static async Task Attach(TcpClient client, long session, string channel, CancellationToken token)
    {
        var hello = await Wire.ReadAsync(client.GetStream(), token);
        Assert.Equal(MessageType.Hello, hello.Type);
        Assert.Equal(channel, StrictJson.String(hello.Json(), "channel", 16));
        Assert.Equal(1, StrictJson.Integer(hello.Json(), "incarnation"));
        await Wire.WriteAsync(client.GetStream(), Message.Control(MessageType.Hello, session,
            new { channel, incarnation = 1 }), token);
    }

    private sealed class BurstAudio : IAudioSource
    {
        public TaskCompletionSource BurstCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            var pts = (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
            for (var index = 0; index < 200; index++) yield return new(new byte[1920], pts + index * 10_000L);
            BurstCompleted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FailedAudio : IAudioSource
    {
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await Fail.Task.WaitAsync(token);
            await Task.FromException(new IOException("Synthetic audio failure"));
            yield break;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class WaitingAudio : IAudioSource
    {
        public System.Text.Json.Nodes.JsonNode Configuration => JsonData.Object(("codec", "raw"), ("sampleRate", 48000),
            ("channels", 2), ("csd", JsonData.Value(Array.Empty<string>())), ("sampleFormat", "s16le"));
        public void BeginTransmission() { }
        public async IAsyncEnumerable<AudioPacket> ReadPacketsAsync([EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            yield break;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
