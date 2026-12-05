using System.Text.Json;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

public sealed class SessionTelemetryV2CompletenessTests
{
    private static byte[] Batch(long sequence, bool final = false) =>
        SessionTelemetryV2WireTests.Bytes(SessionTelemetryV2WireTests.Empty
            .Replace("\"seq\":\"1\"", $"\"seq\":\"{sequence}\"")
            .Replace("\"final\":false", $"\"final\":{(final ? "true" : "false")}"));

    private static void Terminal(TelemetryEvidenceTracker tracker, string text)
    {
        using var document = JsonDocument.Parse(text);
        tracker.AcceptTerminal(document.RootElement);
    }

    [Fact]
    public void FinalAndTerminalAndCleanupAreSeparateFromCastOutcome()
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        tracker.Accept(Batch(1));
        Assert.False(tracker.Complete);
        tracker.Accept(Batch(2, true));
        Assert.Equal(TelemetryIncompleteReason.MissingTerminal, tracker.IncompleteReasons);
        Terminal(tracker, """{"code":"AUDIO_FAILED","finalSeq":"2","cleanupSucceeded":true}""");
        Assert.True(tracker.Complete);
        Assert.Throws<FormatException>(() => tracker.Accept(Batch(3)));
        Assert.Throws<FormatException>(() => Terminal(tracker, """{"finalSeq":"2","cleanupSucceeded":true}"""));
    }

    [Theory]
    [InlineData("""{"finalSeq":"1","cleanupSucceeded":false}""", TelemetryIncompleteReason.CleanupFailed)]
    [InlineData("""{"finalSeq":"1"}""", TelemetryIncompleteReason.CleanupUnknown)]
    [InlineData("""{"finalSeq":"2","cleanupSucceeded":true}""", TelemetryIncompleteReason.FinalSequenceMismatch)]
    [InlineData("""{"cleanupSucceeded":true}""", TelemetryIncompleteReason.MissingFinalReference)]
    [InlineData("""{"finalSeq":null,"cleanupSucceeded":true,"finalSkipReason":"UNAVAILABLE"}""",
        TelemetryIncompleteReason.MissingFinalReference | TelemetryIncompleteReason.FinalSkipped)]
    public void IncompleteReasonsRemainDistinct(string terminal, TelemetryIncompleteReason expected)
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        tracker.Accept(Batch(1, true));
        Terminal(tracker, terminal);
        Assert.Equal(expected, tracker.IncompleteReasons);
        Assert.False(tracker.Complete);
    }

    [Theory]
    [InlineData(TelemetryEndpoint.Receiver, true)]
    [InlineData(TelemetryEndpoint.Sender, false)]
    public void GapsRemainVisibleButDoNotPreventReceiverTerminalCompleteness(
        TelemetryEndpoint endpoint, bool complete)
    {
        var tracker = new TelemetryEvidenceTracker(endpoint, true);
        tracker.Accept(Batch(3));
        tracker.Accept(Batch(6, true));
        Terminal(tracker, """{"finalSeq":"6","cleanupSucceeded":true}""");
        Assert.Equal(4, tracker.MissingPublications);
        Assert.Equal(TelemetryIncompleteReason.PublicationGap, tracker.IncompleteReasons);
        Assert.Equal(complete, tracker.Complete);
    }

    [Theory]
    [InlineData("""{"finalSeq":"3","cleanupSucceeded":false}""", TelemetryIncompleteReason.CleanupFailed)]
    [InlineData("""{"finalSeq":"3"}""", TelemetryIncompleteReason.CleanupUnknown)]
    [InlineData("""{"finalSeq":"4","cleanupSucceeded":true}""", TelemetryIncompleteReason.FinalSequenceMismatch)]
    [InlineData("""{"cleanupSucceeded":true}""", TelemetryIncompleteReason.MissingFinalReference)]
    [InlineData("""{"finalSeq":null,"cleanupSucceeded":true,"finalSkipReason":"UNAVAILABLE"}""",
        TelemetryIncompleteReason.MissingFinalReference | TelemetryIncompleteReason.FinalSkipped)]
    public void ReceiverGapDoesNotHideOtherIncompleteEvidence(string terminal, TelemetryIncompleteReason expected)
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        tracker.Accept(Batch(3, true));
        Terminal(tracker, terminal);
        Assert.Equal(2, tracker.MissingPublications);
        Assert.Equal(expected | TelemetryIncompleteReason.PublicationGap, tracker.IncompleteReasons);
        Assert.False(tracker.Complete);
    }

    [Fact]
    public void ReceiverGapWithoutTerminalStillRequiresTheTerminal()
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        tracker.Accept(Batch(3, true));
        Assert.Equal(TelemetryIncompleteReason.PublicationGap | TelemetryIncompleteReason.MissingTerminal,
            tracker.IncompleteReasons);
        Assert.False(tracker.Complete);
    }

    [Theory]
    [InlineData(TelemetryEndpoint.Receiver)]
    [InlineData(TelemetryEndpoint.Sender)]
    public void ControlLossAfterMatchingTerminalPreservesExistingIncompleteSignal(TelemetryEndpoint endpoint)
    {
        var tracker = new TelemetryEvidenceTracker(endpoint, true);
        tracker.Accept(Batch(1, true));
        Terminal(tracker, """{"finalSeq":"1","cleanupSucceeded":true}""");
        Assert.True(tracker.Complete);
        tracker.MarkControlLost();
        Assert.True(tracker.ControlLost);
        Assert.Equal(TelemetryIncompleteReason.ControlLost, tracker.IncompleteReasons);
        Assert.False(tracker.Complete);
    }

    [Fact]
    public void InvalidSequenceDoesNotMutateEvidenceAndLargeGapsDoNotOverflow()
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        tracker.Accept(Batch(2));
        Assert.Throws<FormatException>(() => tracker.Accept(Batch(2)));
        Assert.Throws<FormatException>(() => tracker.Accept(Batch(1)));
        Assert.Equal(2, tracker.LastSequence);
        Assert.Equal(1, tracker.MissingPublications);
        tracker.Accept(Batch(long.MaxValue, true));
        Assert.Equal(long.MaxValue - 2, tracker.MissingPublications);
    }

    [Fact]
    public void MissingFinalControlLossAndUnsupportedStayVisible()
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        Terminal(tracker, """{"finalSeq":"1","cleanupSucceeded":true}""");
        Assert.Equal(TelemetryIncompleteReason.MissingFinal, tracker.IncompleteReasons);
        Assert.Throws<FormatException>(() => tracker.Accept(Batch(1, true)));
        tracker.MarkControlLost();
        Assert.True(tracker.IncompleteReasons.HasFlag(TelemetryIncompleteReason.ControlLost));
        var unsupported = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, false);
        Assert.Equal(TelemetryIncompleteReason.Unsupported, unsupported.IncompleteReasons);
        Assert.Throws<FormatException>(() => unsupported.Accept(Batch(1)));
        Assert.Throws<FormatException>(() => Terminal(unsupported, "{}"));
    }

    [Theory]
    [InlineData("""{"finalSeq":1}""")]
    [InlineData("""{"finalSeq":"0"}""")]
    [InlineData("""{"finalSeq":"01"}""")]
    [InlineData("""{"cleanupSucceeded":null}""")]
    [InlineData("""{"cleanupSucceeded":"true"}""")]
    [InlineData("""{"finalSkipReason":"arbitrary"}""")]
    [InlineData("""{"finalSkipReason":null}""")]
    [InlineData("""{"finalSeq":"1","finalSkipReason":"WRITE_SKIPPED"}""")]
    [InlineData("""{"finalSeq":"1","finalSeq":"2"}""")]
    public void MalformedTerminalExtensionsFailClosed(string text)
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        Assert.Throws<FormatException>(() => Terminal(tracker, text));
        Assert.Null(tracker.Terminal);
    }

    [Theory]
    [InlineData("PREPARATION_TIMEOUT", TelemetryFinalSkipReason.PreparationTimeout)]
    [InlineData("PREPARATION_FAILED", TelemetryFinalSkipReason.PreparationFailed)]
    [InlineData("UNAVAILABLE", TelemetryFinalSkipReason.Unavailable)]
    [InlineData("WRITE_SKIPPED", TelemetryFinalSkipReason.WriteSkipped)]
    public void TypedSkipReasonsAreRetained(string wire, TelemetryFinalSkipReason expected)
    {
        var tracker = new TelemetryEvidenceTracker(TelemetryEndpoint.Receiver, true);
        Terminal(tracker, $$"""{"finalSeq":null,"cleanupSucceeded":true,"finalSkipReason":"{{wire}}"}""");
        Assert.Equal(expected, tracker.Terminal!.FinalSkipReason);
        Assert.True(tracker.IncompleteReasons.HasFlag(TelemetryIncompleteReason.FinalSkipped));
    }

    [Theory]
    [InlineData("-2147483648")]
    [InlineData("2147483647")]
    [InlineData("-0")]
    [InlineData("2.0")]
    [InlineData("2e0")]
    [InlineData("200e-2")]
    public void UnknownTerminalNumbersFollowAndroidStrictJsonNotIntegerFieldRules(string token)
    {
        using var document = JsonDocument.Parse($$"""{"unknown":{{token}}}""");
        TelemetryTerminal.Parse(document.RootElement, true);
    }

    [Theory]
    [InlineData("-2147483649")]
    [InlineData("2147483648")]
    [InlineData("1e999")]
    public void UnknownTerminalNumbersStillRejectOutOfRangeTokens(string token)
    {
        using var document = JsonDocument.Parse($$"""{"unknown":{{token}}}""");
        Assert.Throws<FormatException>(() => TelemetryTerminal.Parse(document.RootElement, true));
    }

    [Theory]
    [InlineData(15, "0", true)]
    [InlineData(16, "", true)]
    [InlineData(16, "0", false)]
    [InlineData(17, "", false)]
    public void NestingUsesAndroidRootZeroValueDepth(int arrays, string inner, bool valid)
    {
        var nested = new string('[', arrays) + inner + new string(']', arrays);
        using var document = JsonDocument.Parse($$"""{"unknown":{{nested}}}""");
        if (valid) TelemetryTerminal.Parse(document.RootElement, true);
        else Assert.Throws<FormatException>(() => TelemetryTerminal.Parse(document.RootElement, true));
    }
}
