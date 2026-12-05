using System.Text;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class ReceiverTelemetryPersistenceTests
{
    private static Message Status(long seq, bool final = false, bool pressure = false)
    {
        var batch = new TelemetryBatch(seq, seq, final, [], [],
            pressure ? new(2, 8, 2, 1, seq, 0, [0, 1, 2, 3, 4, 5, 6, 7, 8]) : null,
            null, 0, 0, 0, 0);
        return new(MessageType.Status, 42, 0, 0, -1, 0,
            SessionTelemetryV2.Serialize(batch, TelemetryEndpoint.Receiver, true));
    }

    private static Message Terminal(long? final, bool cleanup = true, MessageType type = MessageType.Stop) =>
        new(type, 42, 0, 0, -1, 0, Encoding.UTF8.GetBytes(
            $$"""{"finalSeq":{{(final is { } seq ? $"\"{seq}\"" : "null")}},"cleanupSucceeded":{{(cleanup ? "true" : "false")}}}"""));

    [Fact]
    public void CompletePressureReportPersistsMetadataWithoutTerminalMessageText()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"telemetry-test-{Guid.NewGuid():N}");
        try
        {
            var intake = new ReceiverTelemetryIntake(42, true);
            intake.AcceptStatus(Status(1, pressure: true), 10);
            intake.AcceptStatus(Status(2, final: true), 20);
            var terminal = Terminal(2, type: MessageType.Error) with
            {
                Payload = Encoding.UTF8.GetBytes("""{"finalSeq":"2","cleanupSucceeded":true,"message":"private exception text"}""")
            };
            intake.AcceptTerminal(terminal, 30);
            var store = new TelemetryFailureReportStore(directory);
            var id = store.Persist(intake, 40);
            Assert.NotNull(id);
            var bytes = store.Read(id!.Value);
            Assert.DoesNotContain("private exception text", Encoding.UTF8.GetString(bytes));
            using var report = JsonDocument.Parse(bytes);
            Assert.True(report.RootElement.GetProperty("final").GetBoolean());
            Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
            Assert.Equal(JsonValueKind.Array, report.RootElement.GetProperty("firstPressure").ValueKind);
            Assert.Equal(2, report.RootElement.GetProperty("receiver").GetArrayLength());
            Assert.Equal(new[] { id.Value }, store.List());
            Assert.Throws<InvalidOperationException>(() => intake.AcceptStatus(Status(3), 50));
            store.Clear();
            Assert.Empty(store.List());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CleanCastDoesNotCreateDirectoryOrReport()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"telemetry-test-{Guid.NewGuid():N}");
        var intake = new ReceiverTelemetryIntake(42, true);
        intake.AcceptStatus(Status(1, final: true), 1);
        intake.AcceptTerminal(Terminal(1), 2);
        Assert.Null(new TelemetryFailureReportStore(directory).Persist(intake, 3));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void ByteRetentionAndTerminalTailAreBoundedAndOmissionsAreExplicit()
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        for (var seq = 1; seq <= 200; seq++)
        {
            var message = Status(seq, pressure: seq == 1);
            message = message with { Payload = message.Payload.Concat(
                Enumerable.Repeat((byte)' ', SessionTelemetryV2.MaximumBatchBytes - message.Payload.Length)).ToArray() };
            intake.AcceptStatus(message, seq);
            Assert.InRange(intake.RetainedBytes, 0, ReceiverTelemetryIntake.MaximumRetainedBytes);
        }
        intake.AcceptStatus(Status(201, final: true), 201);
        intake.AcceptTerminal(Terminal(201), 202);
        using var report = JsonDocument.Parse(intake.Finish(203)!);
        Assert.Equal("201", report.RootElement.GetProperty("finalSequence").GetString());
        Assert.True(long.Parse(report.RootElement.GetProperty("retentionOmitted").GetString()!) > 0);
        Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
        Assert.InRange(report.RootElement.GetProperty("receiver").GetArrayLength(), 1, 122);
    }

    [Fact]
    public void FrozenHistoryAndFinalSurviveRollingExpiryAndGapIsNotMediaLoss()
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        intake.AcceptStatus(Status(2, pressure: true), 1);
        intake.AcceptStatus(Status(3, final: true), 2);
        intake.AcceptTerminal(Terminal(3), 3);
        using var report = JsonDocument.Parse(intake.Finish(ReceiverTelemetryIntake.WindowNs + 10)!);
        Assert.True(report.RootElement.GetProperty("receiverComplete").GetBoolean());
        Assert.Equal((int)TelemetryIncompleteReason.PublicationGap,
            report.RootElement.GetProperty("receiverIncompleteReasons").GetInt32());
        Assert.Equal("1", report.RootElement.GetProperty("missingPublications").GetString());
        Assert.Equal("0", report.RootElement.GetProperty("retentionOmitted").GetString());
        Assert.Equal(2, report.RootElement.GetProperty("receiver").GetArrayLength());
        Assert.Equal("3", report.RootElement.GetProperty("finalSequence").GetString());
    }

    [Fact]
    public void TriggerFreezesPrehistoryAndPostWindowAlongsideTerminalTail()
    {
        const long second = 1_000_000_000;
        var intake = new ReceiverTelemetryIntake(42, true);
        intake.AcceptStatus(Status(1), second);
        intake.AcceptStatus(Status(2, pressure: true), 60 * second);
        intake.AcceptStatus(Status(3), 65 * second);
        intake.AcceptStatus(Status(4, pressure: true), 72 * second);
        intake.AcceptStatus(Status(5), 132 * second);
        intake.AcceptStatus(Status(6, final: true), 133 * second);
        intake.AcceptTerminal(Terminal(6), 133 * second);
        using var report = JsonDocument.Parse(intake.Finish(133 * second)!);
        var sequences = report.RootElement.GetProperty("receiver").EnumerateArray()
            .Select(block => block[1].GetProperty("seq").GetString()).ToArray();
        Assert.Equal(new[] { "1", "2", "3", "5", "6" }, sequences);
        Assert.Equal("1", report.RootElement.GetProperty("retentionOmitted").GetString());
    }

    [Fact]
    public void LocalFailureUsesItsOwnTimestampForThePostTriggerWindow()
    {
        const long second = 1_000_000_000;
        var intake = new ReceiverTelemetryIntake(42, true);
        intake.AcceptStatus(Status(1), second);
        intake.MarkLocalFailure(TelemetryLocalFailure.Capture, 2 * second);
        intake.AcceptStatus(Status(2), 12 * second);
        intake.AcceptStatus(Status(3), 12 * second + 1);
        intake.MarkLocalFailure(TelemetryLocalFailure.Cleanup, 13 * second);
        using var report = JsonDocument.Parse(intake.Finish(73 * second)!);
        var sequences = report.RootElement.GetProperty("receiver").EnumerateArray()
            .Select(block => block[1].GetProperty("seq").GetString()).ToArray();
        Assert.Equal(new[] { "1", "2" }, sequences);
        Assert.Equal((int)TelemetryLocalFailure.Capture, report.RootElement.GetProperty("localFailure").GetInt32());
        Assert.Equal("1", report.RootElement.GetProperty("retentionOmitted").GetString());
    }

    [Fact]
    public void LocalPressureCreatesReportWithoutInventingAFailure()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        intake.MarkLocalPressure(5);
        intake.MarkLocalPressure(6);
        using var report = JsonDocument.Parse(intake.Finish(7)!);
        Assert.True(report.RootElement.GetProperty("localPressure").GetBoolean());
        Assert.Equal("2", report.RootElement.GetProperty("localPressureCount").GetString());
        Assert.Equal((int)TelemetryLocalFailure.None, report.RootElement.GetProperty("localFailure").GetInt32());
        Assert.False(report.RootElement.GetProperty("receiverComplete").GetBoolean());
    }

    [Fact]
    public void LocalPressureBatchesAccumulateWithoutReanchoringThePostWindow()
    {
        const long second = 1_000_000_000;
        var intake = new ReceiverTelemetryIntake(42, true);
        intake.AcceptStatus(Status(1), second);
        intake.MarkLocalPressure(2 * second, 4);
        intake.MarkLocalPressure(3 * second);
        intake.MarkLocalPressure(4 * second, 7);
        intake.AcceptStatus(Status(2), 12 * second);
        intake.AcceptStatus(Status(3), 12 * second + 1);
        using var report = JsonDocument.Parse(intake.Finish(73 * second)!);
        Assert.Equal("12", report.RootElement.GetProperty("localPressureCount").GetString());
        var sequences = report.RootElement.GetProperty("receiver").EnumerateArray()
            .Select(block => block[1].GetProperty("seq").GetString()).ToArray();
        Assert.Equal(new[] { "1", "2" }, sequences);
        Assert.Equal("1", report.RootElement.GetProperty("retentionOmitted").GetString());
        Assert.False(report.RootElement.GetProperty("receiverComplete").GetBoolean());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    public void InvalidLocalPressureCountsDoNotTriggerOrAdvanceTime(long count)
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => intake.MarkLocalPressure(10, count));
        Assert.Equal("count", error.ParamName);
        Assert.Null(intake.Finish(0));
    }

    [Fact]
    public void LocalPressureOverflowPreservesCountAndLastAcceptedTimestamp()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        intake.MarkLocalPressure(5, long.MaxValue - 1);
        intake.MarkLocalPressure(5);
        Assert.Throws<OverflowException>(() => intake.MarkLocalPressure(10, 1));
        using var report = JsonDocument.Parse(intake.Finish(5)!);
        Assert.Equal(long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            report.RootElement.GetProperty("localPressureCount").GetString());
        Assert.Equal((int)TelemetryLocalFailure.None, report.RootElement.GetProperty("localFailure").GetInt32());
        Assert.Equal((int)TelemetryIncompleteReason.Unsupported,
            report.RootElement.GetProperty("receiverIncompleteReasons").GetInt32());
    }

    [Fact]
    public void LocalPressureBatchesRejectRegressedTimestampsAndSealedIntake()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        intake.MarkLocalPressure(5, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => intake.MarkLocalPressure(4, 2));
        using var report = JsonDocument.Parse(intake.Finish(5)!);
        Assert.Equal("3", report.RootElement.GetProperty("localPressureCount").GetString());
        Assert.Throws<InvalidOperationException>(() => intake.MarkLocalPressure(6, 2));
        Assert.Throws<InvalidOperationException>(() => intake.MarkLocalPressure(6));
    }

    [Fact]
    public void FrozenPostTriggerAndRollingHistoryRemainBoundedWithoutDuplicateBlocks()
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        for (var seq = 1; seq <= 200; seq++)
        {
            var message = Status(seq, pressure: seq == 1);
            message = message with { Payload = message.Payload.Concat(
                Enumerable.Repeat((byte)' ', SessionTelemetryV2.MaximumBatchBytes - message.Payload.Length)).ToArray() };
            intake.AcceptStatus(message, seq);
            Assert.InRange(intake.RetainedBytes, 0, ReceiverTelemetryIntake.MaximumRetainedBytes);
        }
        intake.AcceptStatus(Status(201, final: true), 201);
        intake.AcceptTerminal(Terminal(201), 202);
        using var report = JsonDocument.Parse(intake.Finish(203)!);
        var sequences = report.RootElement.GetProperty("receiver").EnumerateArray()
            .Select(block => long.Parse(block[1].GetProperty("seq").GetString()!)).ToArray();
        Assert.Equal(sequences.OrderBy(value => value).Distinct(), sequences);
        Assert.Equal(1, sequences[0]);
        Assert.Equal(201, sequences[^1]);
        Assert.True(long.Parse(report.RootElement.GetProperty("retentionOmitted").GetString()!) > 0);
    }

    [Fact]
    public void UnnegotiatedOrMalformedOrWrongSessionInputCannotMutateRetention()
    {
        var unsupported = new ReceiverTelemetryIntake(42, false);
        Assert.Throws<FormatException>(() => unsupported.AcceptStatus(Status(1), 1));
        unsupported.MarkLocalFailure(TelemetryLocalFailure.Capture, 0);
        using var local = JsonDocument.Parse(unsupported.Finish(2)!);
        Assert.Equal((int)TelemetryIncompleteReason.Unsupported,
            local.RootElement.GetProperty("receiverIncompleteReasons").GetInt32());
        var intake = new ReceiverTelemetryIntake(42, true);
        Assert.Throws<FormatException>(() => intake.AcceptStatus(Status(1) with { Session = 43 }, 1));
        Assert.Throws<FormatException>(() => intake.AcceptStatus(Status(1) with { Payload = "bad"u8.ToArray() }, 1));
        Assert.Equal(0, intake.RetainedBytes);
        intake.AcceptStatus(Status(1), 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => intake.AcceptStatus(Status(2), 4));
        Assert.Throws<FormatException>(() => intake.AcceptStatus(Status(1), 6));
        Assert.Equal(1, intake.RetainedPublications);
        intake.MarkControlLost(6);
        using var report = JsonDocument.Parse(intake.Finish(7)!);
        var reasons = (TelemetryIncompleteReason)report.RootElement.GetProperty("receiverIncompleteReasons").GetInt32();
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.ControlLost));
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.MissingFinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureWithoutFinalAndCleanupFailureRemainIncomplete(bool cleanup)
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        intake.AcceptTerminal(Terminal(null, cleanup, MessageType.Error), 1);
        using var report = JsonDocument.Parse(intake.Finish(2)!);
        Assert.False(report.RootElement.GetProperty("receiverComplete").GetBoolean());
        Assert.Equal(cleanup, report.RootElement.GetProperty("cleanupSucceeded").GetBoolean());
    }

    [Fact]
    public void AdmittedMetadataIsCopiedAndTerminalSkipRemainsTyped()
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        var status = Status(1, pressure: true);
        intake.AcceptStatus(status, 1);
        Array.Fill(status.Payload, (byte)'x');
        intake.AcceptTerminal(Terminal(null) with
        {
            Payload = Encoding.UTF8.GetBytes(
                """{"finalSeq":null,"cleanupSucceeded":true,"finalSkipReason":"WRITE_SKIPPED"}""")
        }, 2);
        using var report = JsonDocument.Parse(intake.Finish(3)!);
        Assert.Equal("1", report.RootElement.GetProperty("receiver")[0][1].GetProperty("seq").GetString());
        Assert.Equal((int)TelemetryFinalSkipReason.WriteSkipped,
            report.RootElement.GetProperty("finalSkipReason").GetInt32());
        var reasons = (TelemetryIncompleteReason)report.RootElement.GetProperty("receiverIncompleteReasons").GetInt32();
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.FinalSkipped));
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.MissingFinal));
    }

    [Fact]
    public void StorePrunesOnlyOwnedReportsByCountAndAge()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"telemetry-test-{Guid.NewGuid():N}");
        var now = DateTime.UtcNow;
        try
        {
            Directory.CreateDirectory(directory);
            var unrelated = Path.Combine(directory, "unrelated.json");
            File.WriteAllText(unrelated, "keep");
            var store = new TelemetryFailureReportStore(directory, () => now);
            var ids = new List<Guid>();
            for (var i = 0; i < 10; i++)
            {
                var intake = new ReceiverTelemetryIntake(42, false);
                intake.MarkLocalFailure(TelemetryLocalFailure.Cleanup, 0);
                ids.Add(store.Persist(intake, 1)!.Value);
                now = now.AddSeconds(1);
            }
            Assert.Equal(TelemetryFailureReportStore.MaximumReports, store.List().Count);
            Assert.DoesNotContain(ids[0], store.List());
            now += TelemetryFailureReportStore.MaximumAge + TimeSpan.FromSeconds(1);
            Assert.Empty(store.List());
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void StorageFailurePropagatesRatherThanReturningSuccessfulReport()
    {
        var path = Path.Combine(Path.GetTempPath(), $"telemetry-test-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(path, "not a directory");
            var intake = new ReceiverTelemetryIntake(42, false);
            intake.MarkLocalFailure(TelemetryLocalFailure.Startup, 0);
            Assert.Throws<IOException>(() => new TelemetryFailureReportStore(path).Persist(intake, 1));
        }
        finally { File.Delete(path); }
    }
}
