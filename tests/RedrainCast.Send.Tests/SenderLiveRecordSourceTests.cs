using System.Text.Json;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SenderLiveRecordSourceTests
{
    [Fact]
    public void LateSourceEmitsOnlyObservedSessionAndLiveTerminal()
    {
        long now = 100;
        var source = new SenderLiveRecordSource(93, () => now++);
        Assert.Empty(source.CopySnapshot().Records);
        Assert.True(source.TryObserveSessionOutcome(SenderLiveRecordSource.Outcome.Ended));
        Assert.True(source.Close(SenderLiveRecordSource.StopReason.SessionEnded));
        Assert.False(source.TryObserveSessionStarted());
        var snapshot = source.CopySnapshot();
        Assert.True(snapshot.AdmissionClosed);
        Assert.True(snapshot.TerminalRecorded);
        Assert.Equal(2, snapshot.Records.Count);

        using var session = JsonDocument.Parse(snapshot.Records[0]);
        var record = session.RootElement;
        Assert.Equal(snapshot.CaptureId, record.GetProperty("captureId").GetString());
        Assert.Equal("1", record.GetProperty("seq").GetString());
        Assert.Equal("100", record.GetProperty("monoNs").GetString());
        Assert.Equal("sender", record.GetProperty("role").GetString());
        Assert.Equal("93", record.GetProperty("session").GetString());
        Assert.Equal("SESSION", record.GetProperty("kind").GetString());
        Assert.False(record.TryGetProperty("clockId", out _));
        Assert.False(record.TryGetProperty("v", out _));
        Assert.Equal("ended", record.GetProperty("data").GetProperty("stage").GetString());
        Assert.Equal("stopped", record.GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal("unspecified", record.GetProperty("data").GetProperty("point").GetString());

        using var terminal = JsonDocument.Parse(snapshot.Records[1]);
        Assert.Equal("diagnostic_stopped", terminal.RootElement.GetProperty("kind").GetString());
        var data = terminal.RootElement.GetProperty("data");
        Assert.Equal("session_ended", data.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("pendingProducers").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("tailTruncated").ValueKind);
    }

    [Fact]
    public void BoundedRetentionReportsExactEvictionsAndNeverExposesMutableSourceBytes()
    {
        long now = 10;
        var source = new SenderLiveRecordSource(93, () => now++, maximumRecords: 1);
        Assert.True(source.TryObserveSessionStarted());
        Assert.True(source.TryObserveSessionOutcome(SenderLiveRecordSource.Outcome.Failed));
        Assert.False(source.TryObserveSessionOutcome(SenderLiveRecordSource.Outcome.Ended));
        Assert.True(source.Close(SenderLiveRecordSource.StopReason.Requested));
        var snapshot = source.CopySnapshot();
        Assert.Equal("live1", snapshot.Watermarks[0]!.GetValue<string>());
        Assert.Equal("3", snapshot.Watermarks[1]!.GetValue<string>());
        Assert.Equal("3", snapshot.Watermarks[2]!.GetValue<string>());
        Assert.Equal("3", snapshot.Watermarks[3]!.GetValue<string>());
        Assert.Null(snapshot.Watermarks[4]);
        var critical = snapshot.Watermarks[6]![1]!;
        Assert.Equal("2", critical[0]!.GetValue<string>());
        Assert.Equal("1", critical[1]!.GetValue<string>());
        Assert.Equal("2", critical[2]!.GetValue<string>());
        Assert.True(critical[3]!.GetValue<bool>());
        snapshot.Records[0][0] = 0;
        snapshot.Watermarks[0] = "changed";
        var again = source.CopySnapshot();
        Assert.Equal((byte)'{', again.Records[0][0]);
        Assert.Equal("live1", again.Watermarks[0]!.GetValue<string>());
    }

    [Fact]
    public void BackwardClockClosesWithoutInventingTerminal()
    {
        long now = 10;
        var source = new SenderLiveRecordSource(93, () => now);
        Assert.True(source.TryObserveSessionStarted());
        now = 9;
        Assert.False(source.TryObserveSessionOutcome(SenderLiveRecordSource.Outcome.Failed));
        Assert.False(source.Close(SenderLiveRecordSource.StopReason.SourceError));
        var snapshot = source.CopySnapshot();
        Assert.True(snapshot.AdmissionClosed);
        Assert.False(snapshot.TerminalRecorded);
        Assert.Single(snapshot.Records);
        Assert.Null(snapshot.Watermarks[4]);
    }
}
