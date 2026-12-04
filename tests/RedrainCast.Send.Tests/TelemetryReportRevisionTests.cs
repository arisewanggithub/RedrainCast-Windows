using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class TelemetryReportRevisionTests
{
    private static byte[] Payload(long sequence, bool final = false) => SessionTelemetryV2.Serialize(
        new(sequence, sequence, final, [], [], null, null, 0, 0, 0, 0), TelemetryEndpoint.Sender, true);

    [Fact]
    public void InitialAndWindowSnapshotsDoNotSealOrMutatePreviouslyHandedOffBytes()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        Assert.Null(intake.TakePendingSnapshot(0));
        intake.AcceptSenderStatus(Payload(1), 1);
        intake.MarkLocalPressure(2);
        var initial = intake.TakePendingSnapshot(2)!;
        var original = initial.CopyPayload();
        Array.Fill(initial.CopyPayload(), (byte)'x');
        intake.AcceptSenderStatus(Payload(2), 3);
        Assert.Null(intake.TakePendingSnapshot(3));
        Assert.Null(intake.TakePendingSnapshot(2 + ReceiverTelemetryIntake.PostTriggerWindowNs - 1));
        var window = intake.TakePendingSnapshot(2 + ReceiverTelemetryIntake.PostTriggerWindowNs)!;
        Assert.Null(intake.TakePendingSnapshot(2 + ReceiverTelemetryIntake.PostTriggerWindowNs));
        intake.AcceptSenderStatus(Payload(3, final: true), 3 + ReceiverTelemetryIntake.PostTriggerWindowNs);
        using var terminal = JsonDocument.Parse("""{"finalSeq":"3","cleanupSucceeded":true}""");
        intake.AcceptSenderTerminal(terminal.RootElement, 3 + ReceiverTelemetryIntake.PostTriggerWindowNs);
        var final = intake.FinishSnapshot(4 + ReceiverTelemetryIntake.PostTriggerWindowNs)!;
        Assert.Equal(original, initial.CopyPayload());
        Assert.Equal(initial.ReportId, window.ReportId);
        Assert.Equal(initial.ReportId, final.ReportId);
        Assert.Equal((0, 1, 2), (initial.Revision, window.Revision, final.Revision));
        using var first = JsonDocument.Parse(original);
        using var closed = JsonDocument.Parse(window.CopyPayload());
        using var last = JsonDocument.Parse(final.CopyPayload());
        Assert.False(first.RootElement.GetProperty("final").GetBoolean());
        Assert.False(first.RootElement.GetProperty("windowClosed").GetBoolean());
        Assert.False(first.RootElement.GetProperty("senderComplete").GetBoolean());
        Assert.True(closed.RootElement.GetProperty("windowClosed").GetBoolean());
        Assert.False(window.Final);
        Assert.True(final.Final);
        Assert.True(last.RootElement.GetProperty("senderComplete").GetBoolean());
        Assert.Throws<InvalidOperationException>(() => intake.TakePendingSnapshot(5 + ReceiverTelemetryIntake.PostTriggerWindowNs));
    }

    [Fact]
    public void EarlyTeardownCollapsesWindowRevisionWithoutFalseWindowClosure()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        intake.MarkLocalFailure(TelemetryLocalFailure.Capture, 1);
        var initial = intake.TakePendingSnapshot(1)!;
        var final = intake.FinishSnapshot(2)!;
        Assert.Equal(initial.ReportId, final.ReportId);
        using var report = JsonDocument.Parse(final.CopyPayload());
        Assert.True(report.RootElement.GetProperty("final").GetBoolean());
        Assert.False(report.RootElement.GetProperty("windowClosed").GetBoolean());
        Assert.False(report.RootElement.GetProperty("senderComplete").GetBoolean());
    }

    [Fact]
    public void RevisionsUpsertOneReportAndCannotOverwriteFinalWithOlderEvidence()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"telemetry-revision-test-{Guid.NewGuid():N}");
        try
        {
            var intake = new ReceiverTelemetryIntake(42, false);
            intake.MarkLocalPressure(1);
            var initial = intake.TakePendingSnapshot(1)!;
            var window = intake.TakePendingSnapshot(1 + ReceiverTelemetryIntake.PostTriggerWindowNs)!;
            var final = intake.FinishSnapshot(2 + ReceiverTelemetryIntake.PostTriggerWindowNs)!;
            var store = new TelemetryFailureReportStore(directory);
            Assert.Equal(initial.ReportId, store.Persist(initial));
            Assert.Equal(initial.ReportId, store.Persist(initial));
            Assert.Equal(initial.ReportId, store.Persist(window));
            Assert.Equal(initial.ReportId, store.Persist(final));
            Assert.Equal(new[] { initial.ReportId }, store.List());
            Assert.Throws<InvalidOperationException>(() => store.Persist(window));
            Assert.Equal(initial.ReportId, store.Persist(final));
            Assert.Equal(final.CopyPayload(), store.Read(initial.ReportId));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.new"));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DelayedPollingStillEmitsInitialAndWindowBeforeFinal()
    {
        var intake = new ReceiverTelemetryIntake(42, false);
        intake.MarkLocalPressure(1);
        var now = 2 + ReceiverTelemetryIntake.PostTriggerWindowNs;
        var initial = intake.TakePendingSnapshot(now)!;
        var closed = intake.TakePendingSnapshot(now)!;
        Assert.Equal(0, initial.Revision);
        Assert.Equal(1, closed.Revision);
        Assert.Null(intake.TakePendingSnapshot(now));
        Assert.False(closed.Final);
        Assert.Equal(2, intake.FinishSnapshot(now)!.Revision);
    }
}
