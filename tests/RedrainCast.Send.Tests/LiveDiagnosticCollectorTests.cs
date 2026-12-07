using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class LiveDiagnosticCollectorTests
{
    private sealed class Fixture
    {
        public long Now;
        public Action? OnClock;
        public LiveDiagnosticCollector Collector { get; }
        public LiveDiagnosticCollector.Owner Owner { get; }
        public string PairId { get; }
        public LiveDiagnosticCollector.Claim Claim { get; }
        public string Token { get; } = new('a', 64);

        public Fixture(bool ready = true, params string[] receiverFlags)
        {
            Collector = new(["session", "recovery"], () => { OnClock?.Invoke(); return Now; });
            Collector.EnableLocalConsent();
            Owner = Collector.AcquireCollector();
            PairId = Collector.ArmNextCast(Owner, ["session"], receiverFlags.Length == 0 ? ["session"] : receiverFlags,
                1000, 100);
            Claim = Collector.ClaimNextCast(77)!;
            if (ready) Ready();
        }

        public JsonObject Acceptance() => JsonData.Object(("diagProxy", JsonData.Object(("version", 2),
            ("pairId", PairId), ("armGeneration", D(Claim.ArmGeneration)), ("laneToken", Token),
            ("captureId", "receiver-capture"), ("clockId", "receiver-clock"))));

        public Message ReadyMessage()
        {
            var bootstrap = JsonData.Object(("session", "77"), ("pairId", PairId),
                ("captureId", "receiver-capture"), ("clockId", "receiver-clock"), ("complete", true), ("loss", false),
                ("stages", JsonData.Array(DiagnosticProxyProtocol.BootstrapStages.Select((stage, index) => (stage, index)),
                    item => JsonData.Object(("stage", item.stage), ("monoNs", D(item.index + 1))))));
            return Message.Control(MessageType.Hello, 77, JsonData.Object(("version", 2), ("state", "ready"),
                ("pairId", PairId), ("armGeneration", D(Claim.ArmGeneration)), ("captureId", "receiver-capture"),
                ("clockId", "receiver-clock"), ("bootstrap", bootstrap)));
        }

        public void Ready()
        {
            Capability();
            Collector.AcceptReceiver(Claim, E(Acceptance()));
            Collector.CommitReady(Claim, ReadyMessage(), 900_000_000);
        }

        public void Capability() => Collector.RequireReceiverCapability(Claim, E(JsonData.Object(("diagProxy",
            DiagnosticProxyProtocol.ReceiverCapability(Claim.ReceiverFlags)))));

        public JsonObject Frame(string type) => JsonData.Object(("v", 2), ("type", type), ("pairId", PairId),
            ("session", "77"), ("armGeneration", D(Claim.ArmGeneration)), ("captureId", "receiver-capture"));

        public JsonObject Source(long sequence, bool receiver = true, bool bound = true, string kind = "SAMPLE") =>
            SourceRecord(sequence, receiver ? "receiver-capture" : Claim.SenderCaptureId,
                receiver ? "receiver" : "sender", bound, kind);

        public bool Record(long sequence, bool bound = true, string kind = "SAMPLE")
        {
            var frame = Frame("RECORD");
            frame["record"] = Source(sequence, bound: bound, kind: kind);
            return Accept(frame);
        }

        public bool Accept(JsonObject frame)
        {
            var element = E(frame);
            return Collector.AcceptReceiverFrame(Claim, new(element, DiagnosticProxyWire.EncodeFrame(element).Length + 4));
        }

        public JsonObject Terminal(bool truncated = false, long published = 0)
        {
            var frame = Frame("ENDED");
            frame["clockId"] = "receiver-clock";
            frame["reason"] = "receiver_retired_stop";
            frame["endedNs"] = "100";
            frame["mediaRetirement"] = "succeeded";
            frame["ownershipCleanup"] = "unknown";
            frame["tailTruncated"] = truncated;
            frame["captureEnd"] = JsonData.Object(("atNs", "90"), ("reason", "receiver_retired_stop"),
                ("complete", !truncated), ("truncated", truncated));
            frame["sourceLoss"] = Loss(published);
            return frame;
        }

        public JsonObject Fetch(long sender = 0, long receiver = 0, int limit = 32, int bytes = 15_360) =>
            Collector.Fetch(Owner, PairId, sender, receiver, limit, bytes);
    }

    private static string D(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static JsonElement E(JsonNode node) => JsonSerializer.SerializeToElement(node);
    private static JsonObject SourceRecord(long seq, string capture, string role, bool bound, string kind = "SAMPLE")
    {
        var result = JsonData.Object(("captureId", capture), ("seq", D(seq)), ("monoNs", "1"),
            ("kind", kind), ("data", new JsonObject()));
        if (bound) { result["role"] = role; result["session"] = "77"; }
        return result;
    }

    private static JsonObject Loss(long published)
    {
        var admission = JsonData.Object(("total", "0"));
        foreach (var reason in new[] { "routine_capacity", "critical_capacity", "closed_capture", "expired", "oversized_record" })
            admission[reason] = JsonData.Object(("count", "0"), ("firstMonoNs", null), ("lastMonoNs", null));
        var retention = new JsonObject();
        foreach (var reason in new[] { "routine", "critical", "oversized" })
            retention[reason] = JsonData.Object(("count", "0"), ("firstSeq", null), ("lastSeq", null), ("exactRange", false));
        return JsonData.Object(("schema", "loss_watermarks"), ("publishedSeq", D(published)),
            ("oldestRetainedSeq", "0"), ("latestRetainedSeq", "0"), ("admission", admission), ("retention", retention));
    }

    [Fact]
    public void ConsentIsLocalAndClaimIsOnlyConsumedOnce()
    {
        var collector = new LiveDiagnosticCollector(["session"], () => 0);
        Assert.Null(collector.ClaimNextCast(77));
        Assert.Throws<InvalidOperationException>(() => collector.AcquireCollector());
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        Assert.Throws<InvalidOperationException>(() => collector.AcquireCollector());
        Assert.Null(collector.ClaimNextCast(77));
        collector.ArmNextCast(owner, ["session"], ["session"], 1000, 100);
        var claim = collector.ClaimNextCast(77)!;
        Assert.NotNull(claim);
        Assert.Null(collector.ClaimNextCast(78));
        Assert.False(collector.IsMediaStartPermitted(claim));
        Assert.Throws<InvalidOperationException>(() => collector.ArmNextCast(owner, ["session"], ["session"], 1000, 100));
        collector.RevokeLocalConsent();
        Assert.True(claim.Lifetime.IsCancellationRequested);
        Assert.False(collector.IsMediaStartPermitted(claim));
    }

    [Theory]
    [InlineData(999, 100)]
    [InlineData(180001, 100)]
    [InlineData(1000, 99)]
    [InlineData(1000, 5001)]
    public void InvalidStartCannotPartiallyArm(int duration, int period)
    {
        var collector = new LiveDiagnosticCollector(["session"], () => 0);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        Assert.Throws<ArgumentOutOfRangeException>(() => collector.ArmNextCast(owner, ["session"], ["session"], duration, period));
        Assert.Null(collector.ClaimNextCast(77));
    }

    [Theory]
    [InlineData("audio.timing")]
    [InlineData("audio.timing.work")]
    [InlineData("audio.timing.detail")]
    [InlineData("audio.timing.owner")]
    [InlineData("tail.details")]
    [InlineData("video.timing")]
    [InlineData("unknown")]
    public void UnimplementedReceiverFeaturesAreRejectedBeforeArming(string flag)
    {
        var collector = new LiveDiagnosticCollector(["session"], () => 0);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        Assert.Throws<ArgumentException>(() => collector.ArmNextCast(owner, ["session"], [flag], 1000, 100));
        Assert.Null(collector.ClaimNextCast(77));
        Assert.Throws<ArgumentException>(() => collector.ArmNextCast(owner, ["audio.capture"], ["session"], 1000, 100));
        Assert.Throws<ArgumentException>(() => collector.ArmNextCast(owner, ["session"], ["session", "session"], 1000, 100));
        Assert.Throws<ArgumentException>(() => collector.ArmNextCast(owner, ["session"], ["video.timing"], 1000, 100));
        Assert.Throws<ArgumentException>(() => collector.ArmNextCast(owner, ["session"],
            ["video.progress", "video.timing"], 1000, 100));
    }

    [Fact]
    public void NegotiationSendsTokenOnlyToLaneAndRequiresValidatedReady()
    {
        var f = new Fixture(ready: false);
        var offerHello = JsonData.Object(("diagProxy", f.Collector.CreateHelloOffer(f.Claim)));
        var offer = DiagnosticProxyProtocol.ParseOffer(E(offerHello), 0)!;
        Assert.Equal(f.Claim.ExpiresNs, offer.ExpiresNs);
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Throws<InvalidOperationException>(() => f.Collector.AcceptReceiver(f.Claim, E(f.Acceptance())));
        f.Capability();
        var lane = f.Collector.AcceptReceiver(f.Claim, E(f.Acceptance()));
        Assert.Equal(1000, DiagnosticProxyProtocol.ValidateLaneHello(lane.Json(), 77, offer, f.Token));
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Null(f.Fetch()["receiver"]);
        f.Collector.CommitReady(f.Claim, f.ReadyMessage(), 900_000_000);
        Assert.True(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.NotNull(f.Fetch()["receiver"]);
        var status = f.Collector.Status(f.Owner, f.PairId).ToJsonString();
        Assert.DoesNotContain(f.Token, status);
        Assert.NotNull(f.Collector.Status(f.Owner)["bootstrap"]);
        Assert.Null(f.Collector.Status(f.Owner)["receiverOutcome"]);
    }

    [Fact]
    public void CoveredContextPinsReceiverIdentityAndRetirementDoesNotInventConfirmation()
    {
        var f = new Fixture();
        var status = f.Collector.Status(f.Owner);
        Assert.Equal("receiver-capture", status["receiverCaptureId"]!.GetValue<string>());
        Assert.Equal("receiver-clock", status["receiverClockId"]!.GetValue<string>());
        Assert.Equal("active", status["receiverRole"]!["state"]!.GetValue<string>());
        var page = f.Fetch();
        Assert.Equal("covered", page["state"]!.GetValue<string>());
        Assert.Equal("receiver-capture", page["receiverCaptureId"]!.GetValue<string>());
        Assert.Equal("receiver-clock", page["receiverClockId"]!.GetValue<string>());
        Assert.True(page["bootstrap"]!["complete"]!.GetValue<bool>());
        Assert.False(page["bootstrap"]!["loss"]!.GetValue<bool>());
        Assert.Null(page["receiverRole"]!["outcome"]);

        f.Collector.FinishSender(f.Claim);
        status = f.Collector.Status(f.Owner);
        Assert.Equal("draining", status["state"]!.GetValue<string>());
        Assert.Null(status["endReason"]);
        Assert.False(f.Claim.Lifetime.IsCancellationRequested);
        f.Now = 250_000_000;
        f.Collector.Tick();
        status = f.Collector.Status(f.Owner);
        Assert.Equal("session_ended", status["endReason"]!.GetValue<string>());
        Assert.Equal("finished", status["receiverRole"]!["state"]!.GetValue<string>());
        Assert.False(status["receiverRole"]!["outcome"]!["confirmed"]!.GetValue<bool>());
    }

    [Fact]
    public void RetirementAcceptsTerminalBeforeGraceAndFencesAtDeadline()
    {
        var f = new Fixture();
        f.Collector.FinishSender(f.Claim);
        f.Now = 249_999_999;
        Assert.True(f.Accept(f.Terminal()));
        var status = f.Collector.Status(f.Owner);
        Assert.Equal("frozen", status["state"]!.GetValue<string>());
        Assert.True(status["receiverRole"]!["outcome"]!["confirmed"]!.GetValue<bool>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);

        f = new Fixture();
        f.Collector.FinishSender(f.Claim);
        f.Now = 250_000_000;
        Assert.Throws<InvalidOperationException>(() => f.Accept(f.Terminal()));
        status = f.Collector.Status(f.Owner);
        Assert.Equal("frozen", status["state"]!.GetValue<string>());
        Assert.False(status["receiverRole"]!["outcome"]!["confirmed"]!.GetValue<bool>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void RevocationDuringRetirementCancelsImmediately()
    {
        var f = new Fixture();
        f.Collector.FinishSender(f.Claim);
        f.Collector.RevokeLocalConsent();
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.Throws<InvalidOperationException>(() => f.Accept(f.Terminal()));
    }

    [Fact]
    public void ReceiverFirstTerminalKeepsSenderRecordingUntilSenderRetires()
    {
        var f = new Fixture();
        Assert.True(f.Accept(f.Terminal()));
        var status = f.Collector.Status(f.Owner);
        Assert.Equal("draining", status["state"]!.GetValue<string>());
        Assert.Equal("active", status["senderRole"]!["state"]!.GetValue<string>());
        Assert.True(f.Collector.IsSenderRecordingPermitted(f.Claim));
        Assert.False(f.Claim.Lifetime.IsCancellationRequested);
        f.Now = 300_000_000;
        Assert.Equal(LiveDiagnosticSubmission.Staged,
            f.Collector.StageSender(f.Claim, E(f.Source(1, receiver: false))));
        f.Collector.ReceiverDisconnected(f.Claim);
        f.Collector.CloseReceiverLane(f.Claim);
        Assert.Equal(LiveDiagnosticLaneClosure.TerminalCommitted, f.Collector.ReceiverLaneClosed(f.Claim));
        Assert.True(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
        f.Collector.RetireSender(f.Claim);
        Assert.False(f.Collector.IsSenderRecordingPermitted(f.Claim));
        Assert.Equal("frozen", f.Collector.Status(f.Owner)["state"]!.GetValue<string>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void ReceiverFirstEofIsIdempotentAndDoesNotConfirmOrStopSender()
    {
        var f = new Fixture();
        f.Collector.ReceiverDisconnected(f.Claim);
        f.Collector.ReceiverDisconnected(f.Claim);
        f.Collector.CloseReceiverLane(f.Claim);
        Assert.Equal(LiveDiagnosticLaneClosure.UnexpectedUnconfirmed, f.Collector.ReceiverLaneClosed(f.Claim));
        Assert.True(f.Collector.IsSenderRecordingPermitted(f.Claim));
        Assert.False(f.Claim.Lifetime.IsCancellationRequested);
        Assert.True(f.Collector.SubmitSender(f.Claim, E(f.Source(1, receiver: false))));
        var status = f.Collector.Status(f.Owner);
        Assert.Equal("draining", status["state"]!.GetValue<string>());
        Assert.Equal("active", status["senderRole"]!["state"]!.GetValue<string>());
        Assert.False(status["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
        Assert.True(status["receiverOutcome"]!["tailTruncated"]!.GetValue<bool>());
        Assert.Throws<InvalidOperationException>(() => f.Accept(f.Terminal()));
        f.Collector.FinishSender(f.Claim);
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.Equal("frozen", f.Collector.Status(f.Owner)["state"]!.GetValue<string>());
    }

    [Fact]
    public void DuplicateSenderRetirementCannotRenewTailGrace()
    {
        var f = new Fixture();
        f.Collector.RetireSender(f.Claim);
        f.Now = 200_000_000;
        f.Collector.RetireSender(f.Claim);
        f.Collector.FinishSender(f.Claim);
        Assert.Equal(LiveDiagnosticSubmission.Closed,
            f.Collector.StageSender(f.Claim, E(f.Source(1, receiver: false))));
        f.Now = 250_000_000;
        f.Collector.Tick();
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.False(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
    }

    [Fact]
    public void SenderFirstEofFreezesEarlyWithoutTerminalConfirmation()
    {
        var f = new Fixture();
        f.Collector.FinishSender(f.Claim);
        f.Now = 1;
        f.Collector.CloseReceiverLane(f.Claim);
        f.Collector.ReceiverDisconnected(f.Claim);
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.False(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
    }

    [Fact]
    public void ReceiverFirstDrainDoesNotExtendSharedLeaseAndExplicitEndIsImmediate()
    {
        var f = new Fixture();
        f.Collector.CloseReceiverLane(f.Claim);
        f.Now = 1_000_000_000;
        Assert.False(f.Collector.IsSenderRecordingPermitted(f.Claim));
        Assert.Equal("lease_expired", f.Collector.Status(f.Owner)["endReason"]!.GetValue<string>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        f = new Fixture();
        Assert.True(f.Accept(f.Terminal()));
        f.Collector.End(f.Owner, f.PairId);
        Assert.Equal("requested", f.Collector.Status(f.Owner)["endReason"]!.GetValue<string>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void TerminalObservationDoesNotRetireSenderAndEarliestPhaseBoundWins()
    {
        var f = new Fixture();
        f.Collector.ObserveSenderTerminal(f.Claim, 0, 100_000_000);
        Assert.True(f.Collector.IsSenderRecordingPermitted(f.Claim));
        Assert.False(f.Claim.Lifetime.IsCancellationRequested);
        f.Now = 50_000_000;
        f.Collector.ObserveSenderTerminal(f.Claim, f.Now, 900_000_000);
        f.Now = 100_000_000;
        f.Collector.Tick();
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.Equal("session_ended", f.Collector.Status(f.Owner)["endReason"]!.GetValue<string>());
    }

    [Fact]
    public void EstablishedTerminalWithoutPhaseBoundCannotExtendOriginalLease()
    {
        var f = new Fixture();
        f.Now = 100_000_000;
        f.Collector.ObserveSenderTerminal(f.Claim, f.Now, phaseDeadlineNs: null);
        f.Now = 999_999_999;
        Assert.True(f.Collector.IsSenderRecordingPermitted(f.Claim));
        f.Now = 1_000_000_000;
        f.Collector.Tick();
        Assert.Equal("lease_expired", f.Collector.Status(f.Owner)["endReason"]!.GetValue<string>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public async Task TerminalPhaseDeadlineCancelsWithoutCollectorTraffic()
    {
        var f = new Fixture();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = f.Claim.Lifetime.Register(() => cancelled.TrySetResult());
        f.Collector.ObserveSenderTerminal(f.Claim, 0, 20_000_000);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("frozen", f.Collector.Status(f.Owner)["state"]!.GetValue<string>());
        Assert.False(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
    }

    [Fact]
    public void TerminalTwentyTwoSecondCapNeverRenewsOnLaterObservation()
    {
        long now = 0;
        var collector = new LiveDiagnosticCollector(["session"], () => now);
        collector.EnableLocalConsent();
        var owner = collector.AcquireCollector();
        var pair = collector.ArmNextCast(owner, ["session"], ["session"], 60_000, 100);
        var claim = collector.ClaimNextCast(77)!;
        collector.ObserveSenderTerminal(claim, 0);
        now = 21_999_999_999;
        collector.ObserveSenderTerminal(claim, now);
        Assert.True(collector.IsSenderRecordingPermitted(claim));
        now = 22_000_000_000;
        collector.Tick();
        Assert.True(claim.Lifetime.IsCancellationRequested);
        Assert.Equal("session_ended", collector.Status(owner, pair)["endReason"]!.GetValue<string>());
    }

    [Fact]
    public void SenderTailGraceCannotOutliveOriginalLease()
    {
        var f = new Fixture();
        f.Now = 900_000_000;
        f.Collector.FinishSender(f.Claim);
        f.Now = 1_000_000_000;
        Assert.Throws<InvalidOperationException>(() => f.Accept(f.Terminal()));
        Assert.Equal("lease_expired", f.Collector.Status(f.Owner)["endReason"]!.GetValue<string>());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void StaleLaneClosureCannotCloseReplacementPair()
    {
        var f = new Fixture();
        f.Collector.End(f.Owner, f.PairId);
        f.Collector.Clear(f.Owner, f.PairId);
        var nextPair = f.Collector.ArmNextCast(f.Owner, ["session"], ["session"], 1000, 100);
        var next = f.Collector.ClaimNextCast(78)!;
        Assert.Equal(LiveDiagnosticLaneClosure.Stale, f.Collector.ReceiverLaneClosed(f.Claim));
        f.Collector.ObserveSenderTerminal(f.Claim, 0, 0);
        Assert.False(next.Lifetime.IsCancellationRequested);
        Assert.Equal("binding", f.Collector.Status(f.Owner, nextPair)["state"]!.GetValue<string>());
        f.Collector.End(f.Owner, nextPair);
    }

    [Fact]
    public void CommittedSenderTerminalMakesMissingEndedExpectedButUnconfirmed()
    {
        var f = new Fixture();
        Assert.True(f.Record(1));
        f.Collector.ObserveSenderTerminal(f.Claim, 0);
        Assert.Equal(LiveDiagnosticLaneClosure.ExpectedUnconfirmed, f.Collector.ReceiverLaneClosed(f.Claim));
        var status = f.Collector.Status(f.Owner);
        Assert.Null(status["reason"]);
        Assert.False(status["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
        Assert.True(status["receiverOutcome"]!["tailTruncated"]!.GetValue<bool>());
        Assert.Equal("unknown", status["receiverOutcome"]!["ownershipCleanup"]!.GetValue<string>());
        var page = f.Fetch()["receiver"]!;
        Assert.Equal(0, page["pendingRecords"]!.GetValue<int>());
        Assert.Equal("1", page["latestSeq"]!.GetValue<string>());
        Assert.Null(page["sourceLoss"]);
        Assert.True(f.Collector.IsSenderRecordingPermitted(f.Claim));
        Assert.Throws<InvalidOperationException>(() => f.Record(2));
        f.Collector.RetireSender(f.Claim);
    }

    [Fact]
    public void EofBeforeTerminalCannotBeRetroactivelyReclassifiedAsExpected()
    {
        var f = new Fixture();
        Assert.Equal(LiveDiagnosticLaneClosure.UnexpectedUnconfirmed, f.Collector.ReceiverLaneClosed(f.Claim));
        f.Collector.ObserveSenderTerminal(f.Claim, 0);
        Assert.Equal(LiveDiagnosticLaneClosure.UnexpectedUnconfirmed, f.Collector.ReceiverLaneClosed(f.Claim));
        Assert.Equal("coverage_lost", f.Collector.Status(f.Owner)["reason"]!.GetValue<string>());
        f.Collector.RetireSender(f.Claim);
    }

    [Fact]
    public void SenderRetirementAloneDoesNotCommitExpectedTerminal()
    {
        var f = new Fixture();
        f.Collector.RetireSender(f.Claim);
        Assert.Equal(LiveDiagnosticLaneClosure.UnexpectedUnconfirmed, f.Collector.ReceiverLaneClosed(f.Claim));
        Assert.Equal("coverage_lost", f.Collector.Status(f.Owner)["reason"]!.GetValue<string>());
    }

    [Fact]
    public void MalformedTailAfterCommittedTerminalDrainsWithoutInventingCoverageLoss()
    {
        var f = new Fixture();
        Assert.True(f.Record(1));
        f.Collector.ObserveSenderTerminal(f.Claim, 0);
        var terminal = f.Terminal();
        terminal["clockId"] = "other";
        Assert.Throws<FormatException>(() => f.Accept(terminal));
        Assert.Equal(LiveDiagnosticLaneClosure.ExpectedUnconfirmed, f.Collector.ReceiverLaneClosed(f.Claim));
        Assert.Null(f.Collector.Status(f.Owner)["reason"]);
        Assert.False(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
        Assert.Equal("1", f.Fetch()["receiver"]!["latestSeq"]!.GetValue<string>());
        Assert.Equal(0, f.Fetch()["receiver"]!["pendingRecords"]!.GetValue<int>());
        f.Collector.RetireSender(f.Claim);
    }

    [Fact]
    public void ValidatedTerminalCloseDrainsPendingRecordsAndPreservesConfirmation()
    {
        var f = new Fixture();
        Assert.True(f.Record(1));
        Assert.True(f.Accept(f.Terminal()));
        Assert.Equal(1, f.Fetch()["receiver"]!["pendingRecords"]!.GetValue<int>());
        Assert.Equal(LiveDiagnosticLaneClosure.TerminalCommitted, f.Collector.ReceiverLaneClosed(f.Claim));
        Assert.Equal(LiveDiagnosticLaneClosure.TerminalCommitted, f.Collector.ReceiverLaneClosed(f.Claim));
        var page = f.Fetch()["receiver"]!;
        Assert.Equal("1", page["latestSeq"]!.GetValue<string>());
        Assert.Equal(0, page["pendingRecords"]!.GetValue<int>());
        Assert.True(page["endConfirmed"]!.GetValue<bool>());
        f.Collector.RetireSender(f.Claim);
    }

    [Fact]
    public void MediaStartCanCommitOnlyOnceWhileCoveredAndConsented()
    {
        var f = new Fixture();
        Assert.True(f.Collector.TryCommitMediaStart(f.Claim));
        Assert.False(f.Collector.TryCommitMediaStart(f.Claim));
        f.Collector.RevokeLocalConsent();
        Assert.False(f.Collector.TryCommitMediaStart(f.Claim));
    }

    [Fact]
    public async Task BindingWritesCannotStartAfterRevocationOrExpiry()
    {
        var f = new Fixture(ready: false);
        f.Capability();
        f.Collector.AcceptReceiver(f.Claim, E(f.Acceptance()));
        var starts = 0;
        ValueTask Start() { starts++; return ValueTask.CompletedTask; }
        await f.Collector.StartHelloWrite(f.Claim, _ => Start());
        await f.Collector.StartBindingWrite(f.Claim, Start);
        await f.Collector.StartLaneHelloWrite(f.Claim, _ => Start());
        f.Collector.RevokeLocalConsent();
        Assert.Throws<InvalidOperationException>(() => f.Collector.StartHelloWrite(f.Claim, _ => Start()));
        Assert.Throws<InvalidOperationException>(() => f.Collector.StartBindingWrite(f.Claim, Start));
        Assert.Throws<InvalidOperationException>(() => f.Collector.StartLaneHelloWrite(f.Claim, _ => Start()));
        Assert.Equal(3, starts);

        f = new Fixture(ready: false);
        f.Now = 1_000_000_000;
        Assert.Throws<InvalidOperationException>(() => f.Collector.StartHelloWrite(f.Claim, _ => Start()));
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.Equal(3, starts);
    }

    [Fact]
    public async Task RetirementDeadlineCancelsClaimEvenWithoutCollectorTraffic()
    {
        var f = new Fixture();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = f.Claim.Lifetime.Register(() => cancelled.TrySetResult());
        f.Collector.FinishSender(f.Claim);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("frozen", f.Collector.Status(f.Owner)["state"]!.GetValue<string>());
    }

    [Fact]
    public void SenderLossSeparatesRetainedEvictionsAndLeavesProducerAdmissionUnknown()
    {
        var f = new Fixture();
        for (var seq = 1; seq <= 4098; seq++)
        {
            var kind = seq <= 3585 ? "SAMPLE" : "SESSION";
            Assert.True(f.Collector.SubmitSender(f.Claim, E(f.Source(seq, receiver: false, kind: kind))));
            if (seq % 512 == 0) f.Collector.Drain(f.Claim);
        }
        f.Collector.Drain(f.Claim);
        var sender = f.Fetch()["sender"]!;
        var loss = sender["lossWatermarks"]!;
        Assert.Null(sender["droppedBeforeRetention"]);
        Assert.Null(loss[4]);
        Assert.Equal("2", sender["evictedAfterRetention"]!.GetValue<string>());
        Assert.Equal("1", loss[6]![0]![0]!.GetValue<string>());
        Assert.Equal("1", loss[6]![0]![1]!.GetValue<string>());
        Assert.Equal("1", loss[6]![1]![0]!.GetValue<string>());
        Assert.Equal("3586", loss[6]![1]![1]!.GetValue<string>());
        Assert.Equal(sender["oldestSeq"]!.GetValue<string>(), loss[2]!.GetValue<string>());
        Assert.Equal(sender["latestSeq"]!.GetValue<string>(), loss[1]!.GetValue<string>());
    }

    [Fact]
    public void UnsupportedPeerCannotFallBackToUnarmedMedia()
    {
        var f = new Fixture(ready: false);
        Assert.Throws<FormatException>(() => f.Collector.RequireReceiverCapability(f.Claim, E(new JsonObject())));
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.Equal("frozen", f.Collector.Status(f.Owner)["state"]!.GetValue<string>());
    }

    [Fact]
    public void ReadyCommitRechecksLeaseAfterValidationAndDoesNotPublishPartialIntake()
    {
        var f = new Fixture(ready: false);
        f.Capability();
        f.Collector.AcceptReceiver(f.Claim, E(f.Acceptance()));
        var reads = 0;
        f.OnClock = () => { if (++reads == 2) f.Now = 1_000_000_000; };
        Assert.Throws<InvalidOperationException>(() => f.Collector.CommitReady(f.Claim, f.ReadyMessage(), 900_000_000));
        f.OnClock = null;
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Null(f.Fetch()["receiver"]);
        Assert.Null(f.Collector.Status(f.Owner)["bootstrap"]);
    }

    [Fact]
    public void FailedBootstrapPermanentlyStopsThisArmedAttempt()
    {
        var f = new Fixture(ready: false);
        f.Capability();
        f.Collector.AcceptReceiver(f.Claim, E(f.Acceptance()));
        var wrong = f.ReadyMessage() with { Session = 78 };
        Assert.Throws<FormatException>(() => f.Collector.CommitReady(f.Claim, wrong, 900_000_000));
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Null(f.Fetch()["receiver"]);
        Assert.Throws<InvalidOperationException>(() => f.Collector.CommitReady(f.Claim, f.ReadyMessage(), 900_000_000));
    }

    [Fact]
    public void InvalidAcceptanceDoesNotAuthorizeAnyTokenLane()
    {
        var f = new Fixture(ready: false);
        f.Capability();
        var acceptance = f.Acceptance();
        acceptance["diagProxy"]!["laneToken"] = "secret-not-a-token";
        var error = Assert.Throws<FormatException>(() => f.Collector.AcceptReceiver(f.Claim, E(acceptance)));
        Assert.DoesNotContain("secret", error.Message);
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Null(f.Fetch()["receiver"]);
    }

    [Fact]
    public void ClockRegressionRevokesConsentAndCancelsTheCastClaim()
    {
        var f = new Fixture();
        f.Now = 10;
        f.Collector.Tick();
        f.Now = 9;
        Assert.Throws<InvalidOperationException>(() => f.Collector.Tick());
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        f.Now = 10;
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Throws<InvalidOperationException>(() => f.Collector.AcquireCollector());
        f.Collector.EnableLocalConsent();
        var owner = f.Collector.AcquireCollector();
        Assert.Null(f.Collector.Status(owner)["pair"]);
    }

    [Fact]
    public void LeaseIncludesWaitingAndFrozenReconnectDoesNotRenewRetention()
    {
        var f = new Fixture(ready: false);
        f.Now = 999_000_000;
        var offer = f.Collector.CreateHelloOffer(f.Claim);
        Assert.Equal(1, offer["offer"]!["durationMs"]!.GetValue<int>());
        f.Now = 1_000_000_000;
        f.Collector.Tick();
        Assert.True(f.Claim.Lifetime.IsCancellationRequested);
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        f.Collector.ReleaseCollector(f.Owner);
        var replacement = f.Collector.AcquireCollector();
        Assert.Equal(f.PairId, f.Collector.Status(replacement)["pairId"]!.GetValue<string>());
        f.Now = 120_999_999_999;
        f.Collector.Fetch(replacement, f.PairId, 0, 0, 1);
        f.Now = 121_000_000_000;
        f.Collector.Tick();
        Assert.Null(f.Collector.Status(replacement)["pair"]);
        Assert.Throws<InvalidOperationException>(() => f.Collector.Drain(f.Claim));
    }

    [Fact]
    public void RevocationClearsEvidenceAndCancellationCallbacksRunOutsideGate()
    {
        var f = new Fixture();
        f.Record(1);
        f.Collector.Drain(f.Claim);
        var callback = false;
        using var registration = f.Claim.Lifetime.Register(() =>
        {
            // Another thread must be able to enter the gate while cancellation executes.
            var task = Task.Run(() => f.Collector.Tick());
            Assert.True(task.Wait(TimeSpan.FromSeconds(2)));
            callback = true;
        });
        f.Collector.RevokeLocalConsent();
        Assert.True(callback);
        f.Collector.EnableLocalConsent();
        var owner = f.Collector.AcquireCollector();
        Assert.Null(f.Collector.Status(owner)["pair"]);
        Assert.Throws<InvalidOperationException>(() => f.Collector.SubmitSender(f.Claim, E(f.Source(2, receiver: false))));
    }

    [Fact]
    public void IndependentCursorsAdvanceOnlyForActuallyIncludedSources()
    {
        var f = new Fixture();
        for (var seq = 1; seq <= 3; seq++)
        {
            Assert.True(f.Record(seq));
            Assert.True(f.Collector.SubmitSender(f.Claim, E(f.Source(seq, receiver: false))));
        }
        f.Collector.Drain(f.Claim);
        var first = f.Fetch(limit: 1);
        Assert.Equal("1", first["sender"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.Equal("0", first["receiver"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.True(first["receiver"]!["hasMore"]!.GetValue<bool>());
        var second = f.Fetch(sender: 1, limit: 1);
        Assert.Equal("1", second["sender"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.Equal("1", second["receiver"]!["nextAfterSeq"]!.GetValue<string>());
        var third = f.Fetch(sender: 1, receiver: 1, limit: 4);
        Assert.Equal(4, third["records"]!.AsArray().Count);
        Assert.Equal("3", third["sender"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.Equal("3", third["receiver"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.False(third["sender"]!["hasMore"]!.GetValue<bool>());
        Assert.False(third["receiver"]!["hasMore"]!.GetValue<bool>());
    }

    [Fact]
    public void PendingWorkIsNotDrainedAndPrebindSourceIsNeverRewritten()
    {
        var f = new Fixture();
        var source = f.Source(1, bound: false);
        var frame = f.Frame("RECORD");
        frame["record"] = source.DeepClone();
        Assert.True(f.Accept(frame));
        var pending = f.Fetch();
        Assert.Empty(pending["records"]!.AsArray());
        Assert.Equal(1, pending["receiver"]!["pendingRecords"]!.GetValue<int>());
        f.Collector.End(f.Owner, f.PairId);
        f.Collector.Drain(f.Claim);
        var fetched = f.Fetch();
        var envelope = fetched["records"]![0]!;
        Assert.Null(envelope["session"]);
        Assert.True(JsonNode.DeepEquals(source, envelope["record"]));
        Assert.Equal(0, fetched["receiver"]!["pendingRecords"]!.GetValue<int>());
        Assert.False(fetched["receiver"]!["endConfirmed"]!.GetValue<bool>());
    }

    [Fact]
    public void SenderPublicationWatermarkCannotSkipAnUnaccountedTicket()
    {
        var f = new Fixture();
        Assert.Throws<FormatException>(() => f.Collector.SubmitSender(f.Claim, E(f.Source(2, receiver: false))));
        Assert.True(f.Collector.SubmitSender(f.Claim, E(f.Source(1, receiver: false))));
        Assert.Throws<FormatException>(() => f.Collector.SubmitSender(f.Claim, E(f.Source(3, receiver: false))));
        f.Collector.Drain(f.Claim);
        var page = f.Fetch()["sender"]!;
        Assert.Equal("1", page["latestSeq"]!.GetValue<string>());
        var loss = page["lossWatermarks"]!;
        Assert.Equal("compact1", loss[0]!.GetValue<string>());
        Assert.Equal("1", loss[1]!.GetValue<string>());
        Assert.Equal("1", loss[2]!.GetValue<string>());
        Assert.Equal("1", loss[3]!.GetValue<string>());
        Assert.Null(loss[4]);
        Assert.Null(page["droppedBeforeRetention"]);
    }

    [Fact]
    public void ProducerAndSenderCleanupAreExplicitWhenClosureRacesMedia()
    {
        var f = new Fixture();
        Assert.Equal(LiveDiagnosticSubmission.Staged, f.Collector.StageSender(f.Claim, E(f.Source(1, receiver: false))));
        f.Collector.End(f.Owner, f.PairId);
        Assert.Equal(LiveDiagnosticSubmission.Closed, f.Collector.StageSender(f.Claim, E(f.Source(2, receiver: false))));
        f.Collector.RetireSender(f.Claim);
        f.Collector.Drain(f.Claim);
        Assert.Single(f.Fetch()["records"]!.AsArray());
        f.Collector.RevokeLocalConsent();
        f.Collector.RetireSender(f.Claim);
        Assert.Equal(LiveDiagnosticSubmission.Closed, f.Collector.StageSender(f.Claim, E(f.Source(2, receiver: false))));
    }

    [Fact]
    public void ReceiverStagingProtectsEightCriticalSlotsAndReportsRejectedTickets()
    {
        var f = new Fixture();
        for (var seq = 1; seq <= 56; seq++) Assert.True(f.Record(seq));
        Assert.False(f.Record(57));
        for (var seq = 58; seq <= 65; seq++) Assert.True(f.Record(seq, kind: "SESSION"));
        Assert.False(f.Record(66, kind: "SESSION"));
        var staged = f.Fetch();
        Assert.Equal(64, staged["receiver"]!["pendingRecords"]!.GetValue<int>());
        var loss = staged["receiver"]!["intakeLoss"]!;
        Assert.Equal("2", loss["count"]!.GetValue<string>());
        Assert.Equal("57", loss["firstSeq"]!.GetValue<string>());
        Assert.Equal("66", loss["lastSeq"]!.GetValue<string>());
        Assert.False(loss["exactRange"]!.GetValue<bool>());
        f.Collector.Drain(f.Claim);
        Assert.Equal("66", f.Fetch()["receiver"]!["latestSeq"]!.GetValue<string>());
    }

    [Fact]
    public void ForcedCutoffIsSeparateFromStagingAndRetentionLoss()
    {
        var f = new Fixture();
        Assert.True(f.Record(1));
        Assert.True(f.Record(3));
        f.Collector.ReceiverDisconnected(f.Claim);
        f.Collector.ReceiverDisconnected(f.Claim);
        Assert.Equal(2, f.Fetch()["receiver"]!["pendingRecords"]!.GetValue<int>());
        f.Collector.Drain(f.Claim, discardReceiver: true);
        var page = f.Fetch()["receiver"]!;
        Assert.Equal("2", page["forcedLoss"]!["count"]!.GetValue<string>());
        Assert.False(page["forcedLoss"]!["exactRange"]!.GetValue<bool>());
        Assert.Equal("0", page["intakeLoss"]!["count"]!.GetValue<string>());
        Assert.Equal("0", page["retentionLoss"]!["count"]!.GetValue<string>());
        Assert.Equal("finished", page["state"]!.GetValue<string>());
        Assert.False(page["endConfirmed"]!.GetValue<bool>());
        Assert.Equal("2", page["cutoffOrdinal"]!.GetValue<string>());
        var outcome = f.Collector.Status(f.Owner)["receiverOutcome"]!;
        Assert.False(outcome["confirmed"]!.GetValue<bool>());
        Assert.Null(outcome["reason"]);
        Assert.True(outcome["tailTruncated"]!.GetValue<bool>());
    }

    [Fact]
    public void LegacyEndedIsValidatedAndRetainedWithoutConflatingConfirmationWithLoss()
    {
        var f = new Fixture();
        Assert.True(f.Record(1));
        Assert.True(f.Accept(f.Terminal(truncated: true, published: 9)));
        var pending = f.Fetch()["receiver"]!;
        Assert.Equal("finishing", pending["state"]!.GetValue<string>());
        Assert.Equal(1, pending["pendingRecords"]!.GetValue<int>());
        var pendingRole = f.Collector.Status(f.Owner)["receiverRole"]!;
        Assert.Equal("finishing", pendingRole["state"]!.GetValue<string>());
        Assert.Null(pendingRole["outcome"]);
        Assert.Throws<InvalidOperationException>(() => f.Record(2));
        f.Collector.Drain(f.Claim);
        var page = f.Fetch()["receiver"]!;
        Assert.True(page["endConfirmed"]!.GetValue<bool>());
        Assert.Equal("finished", page["state"]!.GetValue<string>());
        Assert.True(page["terminal"]!["tailTruncated"]!.GetValue<bool>());
        Assert.Equal("1", page["latestSeq"]!.GetValue<string>());
        Assert.Equal("9", page["sourceLoss"]![1]!.GetValue<string>());
        Assert.Equal("finished", f.Collector.Status(f.Owner)["receiverRole"]!["state"]!.GetValue<string>());
        Assert.True(f.Collector.Status(f.Owner)["receiverRole"]!["outcome"]!["confirmed"]!.GetValue<bool>());
        Assert.True(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
        f.Collector.FinishSender(f.Claim);
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
    }

    [Theory]
    [InlineData("clockId", "other")]
    [InlineData("reason", "peer-secret")]
    [InlineData("ownershipCleanup", "succeeded")]
    [InlineData("extra", "secret")]
    public void MalformedEndedCannotConfirmCoverage(string field, string value)
    {
        var f = new Fixture();
        var terminal = f.Terminal();
        terminal[field] = value;
        var error = Assert.Throws<FormatException>(() => f.Accept(terminal));
        Assert.DoesNotContain("secret", error.Message);
        Assert.False(f.Fetch()["receiver"]!["endConfirmed"]!.GetValue<bool>());
        Assert.False(f.Collector.Status(f.Owner)["receiverOutcome"]!["confirmed"]!.GetValue<bool>());
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
    }

    [Fact]
    public void LaneOwnerSourceIdentityAndIncreasingSequencesAreStrict()
    {
        var f = new Fixture();
        Assert.True(f.Record(1));
        Assert.Throws<FormatException>(() => f.Record(1));
        Assert.Throws<InvalidOperationException>(() => f.Record(2));
        f.Collector.Drain(f.Claim);
        Assert.Single(f.Fetch()["records"]!.AsArray());
        f = new Fixture();
        var frame = f.Frame("RECORD");
        frame["record"] = f.Source(2);
        frame["session"] = "78";
        Assert.Throws<FormatException>(() => f.Accept(frame));
        f = new Fixture();
        frame = f.Frame("RECORD");
        frame["record"] = f.Source(2);
        frame["session"] = "77";
        frame["record"]!["captureId"] = "wrong";
        Assert.Throws<FormatException>(() => f.Accept(frame));
        f = new Fixture();
        frame = f.Frame("RECORD");
        frame["record"] = f.Source(2);
        frame["extra"] = true;
        Assert.Throws<FormatException>(() => f.Accept(frame));
        f = new Fixture();
        Assert.Throws<FormatException>(() => f.Accept(f.Frame("AUDIO_PRESSURE")));
        f = new Fixture();
        Assert.Throws<FormatException>(() => f.Accept(f.Frame("CLOCK_RESPONSE")));
    }

    [Fact]
    public void SourceLossTotalsAndExactRangesAreCheckedWithoutMutatingPreviousSnapshot()
    {
        var f = new Fixture();
        var frame = f.Frame("LOSS");
        frame["watermarks"] = Loss(20);
        Assert.True(f.Accept(frame));
        frame["watermarks"]!["admission"]!["total"] = "1";
        Assert.Throws<FormatException>(() => f.Accept(frame));
        Assert.Equal("20", f.Fetch()["receiver"]!["sourceLoss"]![1]!.GetValue<string>());
        f = new Fixture();
        frame = f.Frame("LOSS");
        frame["watermarks"] = Loss(30);
        frame["watermarks"]!["retention"]!["routine"] = JsonData.Object(("count", "2"), ("firstSeq", "1"),
            ("lastSeq", "9"), ("exactRange", true));
        Assert.Throws<FormatException>(() => f.Accept(frame));
        Assert.Null(f.Fetch()["receiver"]!["sourceLoss"]);
    }

    [Fact]
    public void ShortUnselectedVideoTimingCannotBypassUnsupportedSelection()
    {
        var f = new Fixture(true, "video.progress");
        var frame = f.Frame("RECORD");
        var record = f.Source(1, kind: "VIDEO_PROGRESS");
        record["data"] = JsonData.Object(("metrics", JsonData.Object(("schema", "video_frame_timing"))));
        frame["record"] = record;
        Assert.Throws<FormatException>(() => f.Accept(frame));
        Assert.False(f.Collector.IsMediaStartPermitted(f.Claim));
        Assert.Equal(0, f.Fetch()["receiver"]!["pendingRecords"]!.GetValue<int>());
    }

    [Fact]
    public void ByteLimitedPagesDoNotSkipLargeRecordsOrAdvanceOmittedRole()
    {
        var f = new Fixture(true, "video.progress");
        var large = f.Source(1, kind: "VIDEO_PROGRESS");
        large["data"] = JsonData.Object(("metrics", JsonData.Object(("schema", "progress"),
            ("sample", new string('x', 1450)))));
        var frame = f.Frame("RECORD");
        frame["record"] = large;
        Assert.True(f.Accept(frame));
        Assert.True(f.Collector.SubmitSender(f.Claim, E(f.Source(1, receiver: false))));
        f.Collector.Drain(f.Claim);
        var small = f.Fetch(bytes: 2048);
        Assert.Single(small["records"]!.AsArray());
        Assert.True(JsonData.Bytes(small).Length <= 2048);
        Assert.Equal("0", small["receiver"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.True(small["receiver"]!["hasMore"]!.GetValue<bool>());
        Assert.Throws<InvalidOperationException>(() => f.Fetch(sender: 1, bytes: 2048));
        var largePage = f.Fetch(sender: 1);
        Assert.Single(largePage["records"]!.AsArray());
        Assert.Equal("1", largePage["receiver"]!["nextAfterSeq"]!.GetValue<string>());
        Assert.True(JsonData.Bytes(largePage).Length <= 15_360);
    }

    [Fact]
    public void ReceiverRetentionIsBoundedAndDoesNotInventSourceLoss()
    {
        var f = new Fixture();
        for (var seq = 1; seq <= 4100; seq++)
        {
            Assert.True(f.Record(seq));
            f.Collector.Drain(f.Claim);
        }
        var page = f.Fetch()["receiver"]!;
        Assert.Equal("5", page["oldestSeq"]!.GetValue<string>());
        Assert.Equal("4100", page["latestSeq"]!.GetValue<string>());
        Assert.Equal("4", page["retentionLoss"]!["count"]!.GetValue<string>());
        Assert.True(page["retentionLoss"]!["exactRange"]!.GetValue<bool>());
        Assert.Null(page["sourceLoss"]);
        Assert.False(page["endConfirmed"]!.GetValue<bool>());
    }
}
