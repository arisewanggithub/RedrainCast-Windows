using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SenderLocalTelemetryEvidenceTests
{
    private static byte[] Payload(long sequence, bool final = false, bool failure = false,
        TelemetryEndpoint endpoint = TelemetryEndpoint.Sender)
    {
        var batch = new TelemetryBatch(sequence, sequence, final, [], [], null,
            failure ? new(1, 5, 0, 0, sequence, 5, [5, 1]) : null, 0, 0, 0, 0);
        return SessionTelemetryV2.Serialize(batch, endpoint, true);
    }

    [Fact]
    public void UnsupportedPeerReportRetainsActualLocalFailureFinalAndCleanup()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var payload = Payload(1, failure: true);
        intake.AcceptSenderStatus(payload, 1);
        Array.Fill(payload, (byte)'x');
        intake.AcceptSenderStatus(Payload(2, final: true), 2);
        using var terminal = JsonDocument.Parse("""{"finalSeq":"2","cleanupSucceeded":true}""");
        intake.AcceptSenderTerminal(terminal.RootElement, 3);
        using var report = JsonDocument.Parse(intake.Finish(4)!);
        var root = report.RootElement;
        Assert.Equal((int)TelemetryIncompleteReason.Unsupported, root.GetProperty("receiverIncompleteReasons").GetInt32());
        Assert.Empty(root.GetProperty("receiver").EnumerateArray());
        Assert.True(root.GetProperty("senderComplete").GetBoolean());
        Assert.Equal("2", root.GetProperty("senderFinalSequence").GetString());
        Assert.Equal(5, root.GetProperty("senderFirstFailure")[1].GetInt32());
        Assert.Equal("1", root.GetProperty("sender")[0][1].GetProperty("seq").GetString());
        Assert.Equal(2, root.GetProperty("sender").GetArrayLength());
    }

    [Fact]
    public void LocalFinalAloneNeverClaimsCleanupOrTerminalCompleteness()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        intake.AcceptSenderStatus(Payload(2, final: true, failure: true), 1);
        using var report = JsonDocument.Parse(intake.Finish(2)!);
        var root = report.RootElement;
        Assert.False(root.GetProperty("senderComplete").GetBoolean());
        var reasons = (TelemetryIncompleteReason)root.GetProperty("senderIncompleteReasons").GetInt32();
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.PublicationGap));
        Assert.True(reasons.HasFlag(TelemetryIncompleteReason.MissingTerminal));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("senderCleanupSucceeded").ValueKind);
        Assert.Throws<InvalidOperationException>(() => intake.AcceptSenderStatus(Payload(3), 3));
    }

    [Fact]
    public void SenderRoleValidationRejectsReceiverCausalRowsWithoutMutatingRetention()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        var batch = new TelemetryBatch(1, 1, false, [], [new(11, 0, 2, 1, 1, 0, [1, -1, 1])],
            null, null, 0, 0, 0, 0);
        var receiver = SessionTelemetryV2.Serialize(batch, TelemetryEndpoint.Receiver, true);
        Assert.Throws<FormatException>(() => intake.AcceptSenderStatus(receiver, 1));
        Assert.Equal(0, intake.RetainedBytes);
        intake.AcceptSenderStatus(Payload(1), 1);
        Assert.Throws<FormatException>(() => intake.AcceptSenderStatus(Payload(1), 2));
        Assert.Equal(1, intake.RetainedPublications);
    }

    [Fact]
    public void UnsupportedPeerLocalCleanupFailureIsPersistedWithOriginalSkipReason()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sender-telemetry-test-{Guid.NewGuid():N}");
        try
        {
            var intake = new ReceiverTelemetryIntake(42, false);
            intake.AcceptSenderStatus(Payload(1), 1);
            using var terminal = JsonDocument.Parse(
                """{"finalSeq":null,"cleanupSucceeded":false,"finalSkipReason":"UNAVAILABLE"}""");
            intake.AcceptSenderTerminal(terminal.RootElement, 2);
            var store = new TelemetryFailureReportStore(directory);
            var id = store.Persist(intake, ReceiverTelemetryIntake.WindowNs + 3);
            Assert.NotNull(id);
            using var report = JsonDocument.Parse(store.Read(id!.Value));
            var root = report.RootElement;
            Assert.False(root.GetProperty("senderComplete").GetBoolean());
            Assert.False(root.GetProperty("senderCleanupSucceeded").GetBoolean());
            Assert.Equal((int)TelemetryFinalSkipReason.Unavailable, root.GetProperty("senderFinalSkipReason").GetInt32());
            Assert.Equal("1", root.GetProperty("sender")[0][1].GetProperty("seq").GetString());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LocalTriggerFreezesBothEndpointsAndReportSelectionIsBounded()
    {
        var intake = new ReceiverTelemetryIntake(42, true);
        for (var sequence = 1; sequence <= 200; sequence++)
        {
            var receiver = Payload(sequence, endpoint: TelemetryEndpoint.Receiver);
            receiver = receiver.Concat(Enumerable.Repeat((byte)' ', 8192 - receiver.Length)).ToArray();
            intake.AcceptStatus(new(MessageType.Status, 42, 0, 0, -1, 0, receiver), sequence);
            var sender = Payload(sequence, failure: sequence == 61);
            sender = sender.Concat(Enumerable.Repeat((byte)' ', 8192 - sender.Length)).ToArray();
            intake.AcceptSenderStatus(sender, sequence);
            Assert.InRange(intake.RetainedBytes, 0, ReceiverTelemetryIntake.MaximumRetainedBytes);
        }
        intake.AcceptSenderStatus(Payload(201, final: true), 201);
        var final = Payload(201, final: true, endpoint: TelemetryEndpoint.Receiver);
        intake.AcceptStatus(new(MessageType.Status, 42, 0, 0, -1, 0, final), 201);
        var bytes = intake.Finish(202)!;
        Assert.InRange(bytes.Length, 1, TelemetryFailureReportStore.MaximumReportBytes);
        using var report = JsonDocument.Parse(bytes);
        var root = report.RootElement;
        Assert.Equal("2", root.GetProperty("receiver")[0][1].GetProperty("seq").GetString());
        Assert.Equal("2", root.GetProperty("sender")[0][1].GetProperty("seq").GetString());
        Assert.Equal("201", root.GetProperty("senderFinalSequence").GetString());
        Assert.Equal("201", root.GetProperty("finalSequence").GetString());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("senderFirstFailure").ValueKind);
        Assert.True(long.Parse(root.GetProperty("senderReportOmitted").GetString()!) > 0);
        Assert.True(long.Parse(root.GetProperty("reportOmitted").GetString()!) > 0);
    }
}
