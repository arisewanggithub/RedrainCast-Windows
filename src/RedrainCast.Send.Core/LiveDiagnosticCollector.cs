using System.Collections.Frozen;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedrainCast.Protocol;

namespace RedrainCast.Send.Core;

public enum LiveDiagnosticState { Armed, Binding, Covered, Draining, Frozen }
public enum LiveDiagnosticFinishReason { Requested, LeaseExpired, OwnerDisconnected, SetupFailed, SenderFinished }
public enum LiveDiagnosticSubmission { Staged, CapacityRejected, Closed }
public enum LiveDiagnosticLaneClosure { Stale, TerminalCommitted, ExpectedUnconfirmed, UnexpectedUnconfirmed }

/// <summary>
/// Portable, locally opted-in paired collection foundation for Android contract 8203e8c.
/// No sender instrumentation or app host is installed; SenderSession exposes only an internal test seam.
/// The separate local listener
/// is an explicitly started loopback validation slice, not a LAN endpoint or advertised proxy.
/// A host must gate every cast/media start, call Tick at deadlines, and close transports when
/// a claim's Lifetime is cancelled. Do not advertise this foundation as a live endpoint.
/// LAN/VPN interface validation, receiver clock exchanges, extended video/audio timing, detailed
/// tails and producer-side admission loss remain unsupported. Freeze conservatively closes
/// an unfinished receiver without terminal confirmation; no cleanup success is inferred.
/// </summary>
public sealed class LiveDiagnosticCollector
{
    public sealed class Owner
    {
        internal Owner() { }
    }

    internal sealed record ConnectionPermit(object CollectorIdentity, object ConsentEpoch);
    internal sealed record ResponsePermit(ConnectionPermit Connection, Owner? Owner, object? PairIdentity,
        Claim? Claim, long Generation, LiveDiagnosticState? State);
    internal sealed record AuthorizedResponse(byte[] Payload, ResponsePermit Permit);
    internal sealed class AuthorizationException() : InvalidOperationException("Diagnostic authorization is no longer current.");

    public sealed class Claim
    {
        internal Claim(string pairId, long generation, long session, string captureId, long expiresNs,
            int samplePeriodMs, IReadOnlySet<string> receiverFlags, CancellationToken lifetime)
        {
            PairId = pairId;
            ArmGeneration = generation;
            Session = session;
            SenderCaptureId = captureId;
            ExpiresNs = expiresNs;
            SamplePeriodMs = samplePeriodMs;
            ReceiverFlags = receiverFlags;
            Lifetime = lifetime;
        }

        public string PairId { get; }
        public long ArmGeneration { get; }
        public long Session { get; }
        public string SenderCaptureId { get; }
        public long ExpiresNs { get; }
        public int SamplePeriodMs { get; }
        public IReadOnlySet<string> ReceiverFlags { get; }
        public CancellationToken Lifetime { get; }
    }

    private sealed class Pair(Owner owner, string id, string captureId, long generation, long startedNs, long expiresNs, int periodMs,
        IReadOnlySet<string> senderFlags, IReadOnlySet<string> receiverFlags, string clockId)
    {
        public Owner Owner { get; } = owner;
        public string Id { get; } = id;
        public long Generation { get; } = generation;
        public long StartedNs { get; } = startedNs;
        public long ExpiresNs { get; } = expiresNs;
        public int PeriodMs { get; } = periodMs;
        public IReadOnlySet<string> SenderFlags { get; } = senderFlags;
        public IReadOnlySet<string> ReceiverFlags { get; } = receiverFlags;
        public string CaptureId { get; } = captureId;
        public CancellationTokenSource Cancellation { get; } = new();
        public LiveDiagnosticBuffer Sender { get; } = new("sender", captureId, clockId, senderFlags);
        public LiveDiagnosticBuffer? Receiver { get; set; }
        public DiagnosticProxyProtocol.Acceptance? Acceptance { get; set; }
        public string? ReceiverCaptureId { get; set; }
        public string? ReceiverClockId { get; set; }
        public Claim? Claim { get; set; }
        public JsonElement? Bootstrap { get; set; }
        public JsonObject? Outcome { get; set; }
        public bool CoverageLost { get; set; }
        public bool SenderFinished { get; set; }
        public bool ReceiverFinished { get; set; }
        public bool SenderTerminalCommitted { get; set; }
        public LiveDiagnosticLaneClosure? ReceiverClosure { get; set; }
        public bool ReceiverCapabilityValidated { get; set; }
        public bool MediaStartCommitted { get; set; }
        public long RetirementDeadlineNs { get; set; }
        public Timer? RetirementTimer { get; set; }
        public long? TerminalDeadlineNs { get; set; }
        public Timer? TerminalTimer { get; set; }
        public LiveDiagnosticState State { get; set; } = LiveDiagnosticState.Armed;
        public LiveDiagnosticFinishReason? Reason { get; set; }
        public long FrozenExpiryNs { get; set; }
        public bool PreferReceiver { get; set; }
    }

    private static readonly IReadOnlySet<string> SenderVocabulary = new[]
    {
        "session", "recovery", "audio.capture", "audio.transport", "audio.queue", "video.progress", "transport.health"
    }.ToFrozenSet(StringComparer.Ordinal);
    // Extended timing, pressure markers, tail.details and remote clock transactions are not implemented.
    private static readonly IReadOnlySet<string> ReceiverVocabulary = new[]
    {
        "session", "recovery", "audio.transport", "audio.queue", "audio.output",
        "video.progress", "transport.health"
    }.ToFrozenSet(StringComparer.Ordinal);
    private const long FrozenRetentionNs = 120_000_000_000;
    private const long RetirementGraceNs = 250_000_000;
    private readonly object gate = new();
    private readonly Func<long> clock;
    private readonly IReadOnlySet<string> senderRuntimeFlags;
    private readonly string clockId = Guid.NewGuid().ToString("N");
    private readonly Queue<CancellationTokenSource> cancellations = new();
    private Owner? owner;
    private Pair? pair;
    private bool consent;
    private readonly object collectorIdentity = new();
    private object consentEpoch = new();
    private long generation;
    private long lastNow;

    /// <param name="senderRuntimeFlags">Only flags actually instrumented by the host, not protocol capabilities.</param>
    /// <param name="monotonicNanoseconds">A nonnegative, nondecreasing clock; never wall-clock time.</param>
    public LiveDiagnosticCollector(IEnumerable<string> senderRuntimeFlags, Func<long> monotonicNanoseconds)
    {
        ArgumentNullException.ThrowIfNull(senderRuntimeFlags);
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        var flags = senderRuntimeFlags.Take(17).ToArray();
        if (flags.Length is < 1 or > 16 || flags.Distinct(StringComparer.Ordinal).Count() != flags.Length ||
            flags.Any(flag => !SenderVocabulary.Contains(flag)))
            throw new ArgumentException("Invalid instrumented sender flags.", nameof(senderRuntimeFlags));
        this.senderRuntimeFlags = flags.ToFrozenSet(StringComparer.Ordinal);
        clock = monotonicNanoseconds;
    }

    public void EnableLocalConsent() => Run(() =>
    {
        if (!consent) consentEpoch = new();
        consent = true;
        return true;
    });

    public bool LocalConsentEnabled => Run(() => consent);

    internal long MonotonicNow() => Run(() => lastNow);

    internal ConnectionPermit CaptureConnectionPermit() => Run(() => new ConnectionPermit(collectorIdentity, consentEpoch));

    internal bool IsConnectionPermitted(ConnectionPermit permission) => Run(() => Current(permission));

    internal AuthorizedResponse ExecuteControl(ConnectionPermit permission, LiveDiagnosticControl control,
        JsonElement request, long now) => Run(() =>
    {
        if (!Current(permission) || !control.IsBoundTo(this, permission) ||
            control.CurrentOwner is { } connection && !ReferenceEquals(owner, connection))
            throw new AuthorizationException();
        var response = control.HandleCore(request, now);
        return new AuthorizedResponse(response, new(permission, owner, pair, pair?.Claim,
            pair?.Generation ?? 0, pair?.State));
    });

    /// <summary>False refuses delivery. Only the NetworkStream write is initiated here; await outside the gate.</summary>
    internal bool TryStartWrite(ResponsePermit permission, NetworkStream stream, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken, out ValueTask write)
    {
        ArgumentNullException.ThrowIfNull(permission);
        var result = Run(() =>
        {
            if (!Current(permission.Connection) || !ReferenceEquals(owner, permission.Owner) ||
                !ReferenceEquals(pair, permission.PairIdentity) || !ReferenceEquals(pair?.Claim, permission.Claim) ||
                (pair?.Generation ?? 0) != permission.Generation || pair?.State != permission.State ||
                cancellationToken.IsCancellationRequested)
                return (Started: false, Write: default(ValueTask));
            ArgumentNullException.ThrowIfNull(stream);
            return (Started: true, Write: stream.WriteAsync(payload, cancellationToken));
        });
        write = result.Write;
        return result.Started;
    }

    internal void RevokeLocalConsent(ConnectionPermit permission) => Run(() =>
    {
        if (!Current(permission)) return false;
        RevokeLocalConsent();
        return true;
    });

    private bool Current(ConnectionPermit permission) => consent &&
        ReferenceEquals(permission.CollectorIdentity, collectorIdentity) &&
        ReferenceEquals(permission.ConsentEpoch, consentEpoch);

    public JsonObject ControlCapabilities(Owner connection) => Run(() =>
    {
        RequireOwner(connection);
        return JsonData.Object(("access", "loopback"), ("clockId", clockId),
            ("senderFlags", JsonData.Value(senderRuntimeFlags.Order(StringComparer.Ordinal).ToArray())),
            ("receiverFlags", JsonData.Value(ReceiverVocabulary.Order(StringComparer.Ordinal).ToArray())),
            ("delivery", "fetch"), ("runtimeComplete", false),
            ("limits", JsonData.Object(("frameBytes", 16_384), ("fetchRecords", 32), ("durationMs", 180_000))));
    });

    public JsonObject SampleSenderClock(Owner connection, long clientSendNs, long receiveNs) => Run(() =>
    {
        RequireOwner(connection);
        if (clientSendNs < 0 || receiveNs < 0 || receiveNs > lastNow)
            throw new ArgumentOutOfRangeException(nameof(clientSendNs));
        return JsonData.Object(("clientSendNs", Decimal(clientSendNs)), ("receiveNs", Decimal(receiveNs)),
            ("sendNs", Decimal(lastNow)), ("clockId", clockId));
    });

    /// <summary>Idempotent transport cleanup, including after consent revocation cleared ownership.</summary>
    public void DisconnectCollector(Owner connection) => Run(() =>
    {
        if (!ReferenceEquals(owner, connection)) return false;
        if (pair is { State: not LiveDiagnosticState.Frozen } current)
            Freeze(current, LiveDiagnosticFinishReason.OwnerDisconnected);
        owner = null;
        return true;
    });

    public void DrainRetained(Owner connection, string pairId) => Run(() =>
    {
        var current = RequirePair(connection, pairId);
        current.Sender.Drain();
        current.Receiver?.Drain();
        return true;
    });

    /// <summary>Also used by the host on observed network/interface change. Clears all retained evidence.</summary>
    public void RevokeLocalConsent() => Run(() =>
    {
        consent = false;
        consentEpoch = new();
        owner = null;
        ClearPair();
        return true;
    });

    public Owner AcquireCollector() => Run(() =>
    {
        RequireConsent();
        if (owner is not null) throw new InvalidOperationException("A diagnostic collector already owns the slot.");
        var connection = new Owner();
        owner = connection;
        return connection;
    });

    public void ReleaseCollector(Owner connection) => Run(() =>
    {
        RequireOwner(connection);
        if (pair is { State: not LiveDiagnosticState.Frozen } current)
            Freeze(current, LiveDiagnosticFinishReason.OwnerDisconnected);
        owner = null;
        return true;
    });

    public string ArmNextCast(Owner connection, IEnumerable<string> senderFlags, IEnumerable<string> receiverFlags,
        int durationMs, int samplePeriodMs) => Run(() =>
    {
        RequireOwner(connection);
        if (pair is not null) throw new InvalidOperationException("Clear the previous diagnostic pair first.");
        if (durationMs is < 1000 or > 180_000 || samplePeriodMs is < 100 or > 5000)
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Invalid diagnostic timing.");
        var sender = Select(senderFlags, senderRuntimeFlags);
        var receiver = Select(receiverFlags, ReceiverVocabulary);
        if (generation == long.MaxValue || lastNow > long.MaxValue - durationMs * 1_000_000L)
            throw new InvalidOperationException("Diagnostic identity or lease exhausted.");
        pair = new(connection, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), ++generation,
            lastNow, lastNow + durationMs * 1_000_000L, samplePeriodMs, sender, receiver, clockId);
        return pair.Id;
    });

    /// <summary>Only at new-cast admission. Null means an ordinary cast: no diagnostic negotiation or delay.</summary>
    public Claim? ClaimNextCast(long session) => Run(() =>
    {
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        if (!consent || pair is not { State: LiveDiagnosticState.Armed } current) return null;
        current.State = LiveDiagnosticState.Binding;
        return current.Claim = new(current.Id, current.Generation, session, current.CaptureId,
            current.ExpiresNs, current.PeriodMs, current.ReceiverFlags, current.Cancellation.Token);
    });

    public JsonObject CreateHelloOffer(Claim claim) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        return HelloOffer(current);
    });

    private JsonObject HelloOffer(Pair current) =>
        JsonData.Object(("version", 2), ("offer", JsonData.Object(("session", Decimal(current.Claim!.Session)),
            ("pairId", current.Id), ("armGeneration", Decimal(current.Generation)),
            ("receiverFlags", JsonData.Value(current.ReceiverFlags.Order(StringComparer.Ordinal).ToArray())),
            ("durationMs", RemainingMs(current)), ("samplePeriodMs", current.PeriodMs))));

    internal ValueTask StartHelloWrite(Claim claim, Func<JsonObject, ValueTask> start) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        return start(HelloOffer(current));
    });

    internal ValueTask StartBindingWrite(Claim claim, Func<ValueTask> start) => Run(() =>
    {
        _ = RequireClaim(claim, LiveDiagnosticState.Binding);
        return start();
    });

    public void RequireReceiverCapability(Claim claim, JsonElement receiverHello) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        try
        {
            if (!DiagnosticProxyProtocol.SupportsReceiver(receiverHello, current.ReceiverFlags))
                throw new FormatException("Receiver does not support the selected diagnostic configuration.");
            current.ReceiverCapabilityValidated = true;
        }
        catch (FormatException)
        {
            Freeze(current, LiveDiagnosticFinishReason.SetupFailed);
            throw;
        }
        return true;
    });

    public JsonObject CreateRequestIdentity(Claim claim) => Run(() =>
    {
        _ = RequireClaim(claim, LiveDiagnosticState.Binding);
        return JsonData.Object(("version", 2), ("pairId", claim.PairId),
            ("armGeneration", Decimal(claim.ArmGeneration)));
    });

    /// <summary>The token is emitted only in the HELLO on the receiver's existing cast listener.</summary>
    public Message AcceptReceiver(Claim claim, JsonElement response) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        if (!current.ReceiverCapabilityValidated)
            throw new InvalidOperationException("Receiver diagnostic capability must be validated first.");
        if (current.Acceptance is not null) throw new InvalidOperationException("Receiver already accepted.");
        DiagnosticProxyProtocol.Acceptance accepted;
        try { accepted = DiagnosticProxyProtocol.ParseAcceptance(response, Offer(current)); }
        catch (FormatException)
        {
            Freeze(current, LiveDiagnosticFinishReason.SetupFailed);
            throw;
        }
        var hello = Message.Control(MessageType.Hello, claim.Session,
            JsonData.Object(("role", "diagnostic"), ("version", 2), ("pairId", claim.PairId),
                ("armGeneration", Decimal(claim.ArmGeneration)), ("token", accepted.LaneToken),
                ("remainingMs", RemainingMs(current))));
        current.Acceptance = accepted;
        return hello;
    });

    /// <summary>Resample the original lease after connect, immediately before writing lane HELLO.</summary>
    public Message CreateLaneHello(Claim claim) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        return LaneHello(current);
    });

    private Message LaneHello(Pair current)
    {
        if (current.Acceptance is not { } accepted) throw new InvalidOperationException("Receiver is not accepted.");
        return Message.Control(MessageType.Hello, current.Claim!.Session,
            JsonData.Object(("role", "diagnostic"), ("version", 2), ("pairId", current.Id),
                ("armGeneration", Decimal(current.Generation)), ("token", accepted.LaneToken),
                ("remainingMs", RemainingMs(current))));
    }

    internal ValueTask StartLaneHelloWrite(Claim claim, Func<Message, ValueTask> start) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        return start(LaneHello(current));
    });

    /// <summary>Commit after SCPY READY validation, immediately before permitting any armed media startup.</summary>
    public void CommitReady(Claim claim, Message ready, long setupDeadlineNs) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        if (current.Acceptance is not { } accepted) throw new InvalidOperationException("Receiver is not accepted.");
        JsonElement bootstrap;
        try
        {
            if (lastNow >= setupDeadlineNs || ready.Type != MessageType.Hello || ready.Session != claim.Session ||
                ready.Track != 0 || ready.Generation != 0 || ready.PtsUs != -1 || ready.Flags != 0)
                throw new FormatException("Invalid or expired diagnostic READY.");
            bootstrap = DiagnosticProxyProtocol.ValidateReady(ready.Json(), Offer(current), accepted);
        }
        catch (Exception error) when (error is FormatException or ProtocolException)
        {
            Freeze(current, LiveDiagnosticFinishReason.SetupFailed);
            throw new FormatException("Invalid diagnostic READY or bootstrap.");
        }
        // Validation may outlive the lease. No partially validated intake is made visible.
        Refresh();
        if (pair != current || current.State != LiveDiagnosticState.Binding || lastNow >= setupDeadlineNs)
        {
            if (current.State == LiveDiagnosticState.Binding) Freeze(current, LiveDiagnosticFinishReason.SetupFailed);
            throw new InvalidOperationException("Diagnostic setup expired.");
        }
        current.Receiver = new("receiver", accepted.CaptureId, accepted.ClockId, current.ReceiverFlags);
        current.ReceiverCaptureId = accepted.CaptureId;
        current.ReceiverClockId = accepted.ClockId;
        current.Bootstrap = bootstrap;
        current.State = LiveDiagnosticState.Covered;
        return true;
    });

    public bool IsMediaStartPermitted(Claim claim) => Run(() =>
        consent && pair is { State: LiveDiagnosticState.Covered, CoverageLost: false } current &&
        current.Outcome is null && ReferenceEquals(current.Claim, claim));

    internal bool TryCommitMediaStart(Claim claim) => Run(() =>
    {
        if (!consent || pair is not { State: LiveDiagnosticState.Covered, CoverageLost: false } current ||
            current.Outcome is not null || current.MediaStartCommitted || !ReferenceEquals(current.Claim, claim))
            return false;
        current.MediaStartCommitted = true;
        return true;
    });

    public bool SubmitSender(Claim claim, JsonElement record) => Run(() =>
    {
        var current = RequireActiveClaim(claim);
        return current.Sender.Stage(record, claim.Session, 0);
    });

    public bool IsSenderRecordingPermitted(Claim claim) => Run(() =>
        consent && pair is { SenderFinished: false } current && ReferenceEquals(current.Claim, claim) &&
        current.State is LiveDiagnosticState.Binding or LiveDiagnosticState.Covered or LiveDiagnosticState.Draining);

    /// <summary>Explicit producer result when capture closure races an already started cast.</summary>
    public LiveDiagnosticSubmission StageSender(Claim claim, JsonElement record) => Run(() =>
    {
        if (!consent || pair is not { } current || !ReferenceEquals(current.Claim, claim) ||
            current.SenderFinished ||
            current.State is not (LiveDiagnosticState.Binding or LiveDiagnosticState.Covered or LiveDiagnosticState.Draining))
            return LiveDiagnosticSubmission.Closed;
        return current.Sender.Stage(record, claim.Session, 0)
            ? LiveDiagnosticSubmission.Staged : LiveDiagnosticSubmission.CapacityRejected;
    });

    public bool AcceptReceiverFrame(Claim claim, DiagnosticProxyWire.ReceivedFrame received) => Run(() =>
    {
        var current = RequireRetainedClaim(claim);
        if (current.State is not (LiveDiagnosticState.Covered or LiveDiagnosticState.Draining))
            throw new InvalidOperationException("Diagnostic receiver is closed.");
        if (current.ReceiverFinished || current.CoverageLost || current.Outcome is not null)
            throw new InvalidOperationException("Diagnostic receiver is closed.");
        try
        {
            var intake = current.Receiver!;
            var accepted = current.Acceptance!;
            var frame = received.Value;
            if (received.Bytes is < 5 or > DiagnosticProxyWire.MaximumFrameBytes + 4)
                throw new FormatException("Invalid diagnostic frame accounting.");
            _ = DiagnosticProxyWire.EncodeFrame(frame);
            DiagnosticProxyWire.ValidateIdentity(frame, new(claim.PairId, claim.Session, claim.ArmGeneration, accepted.CaptureId));
            switch (frame.GetProperty("type").GetString())
            {
                case "RECORD":
                    LiveDiagnosticValidation.Fields(frame, "v", "type", "pairId", "session", "armGeneration", "captureId", "record");
                    return intake.Stage(frame.GetProperty("record"), claim.Session, received.Bytes);
                case "LOSS":
                    LiveDiagnosticValidation.Fields(frame, "v", "type", "pairId", "session", "armGeneration", "captureId", "watermarks");
                    intake.SetSourceLoss(LiveDiagnosticValidation.SourceLoss(frame.GetProperty("watermarks")));
                    return true;
                case "ENDED":
                    var terminal = LiveDiagnosticValidation.Terminal(frame, accepted.ClockId);
                    var loss = LiveDiagnosticValidation.SourceLoss(frame.GetProperty("sourceLoss"));
                    intake.SetSourceLoss(loss);
                    intake.Close(terminal);
                    current.Outcome = terminal;
                    current.ReceiverFinished = true;
                    if (current.SenderFinished)
                    {
                        intake.Drain();
                        Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
                    }
                    else current.State = LiveDiagnosticState.Draining;
                    return true;
                default:
                    throw new FormatException("Unsupported diagnostic receiver lane message.");
            }
        }
        catch (FormatException)
        {
            CloseReceiver(current);
            throw;
        }
    });

    /// <summary>Legacy cutoff-only notification; the caller subsequently chooses retain or discard in Drain.</summary>
    public void ReceiverDisconnected(Claim claim) => ReceiverLaneClosed(claim, drain: false);

    /// <summary>Idempotent lane shutdown for a revoked, frozen, or replaced cast.</summary>
    public void CloseReceiverLane(Claim claim) => ReceiverLaneClosed(claim);

    /// <summary>Atomically classify lane closure; EOF never substitutes for a validated ENDED.</summary>
    public LiveDiagnosticLaneClosure ReceiverLaneClosed(Claim claim) => ReceiverLaneClosed(claim, drain: true);

    private LiveDiagnosticLaneClosure ReceiverLaneClosed(Claim claim, bool drain) => Run(() =>
    {
        if (!consent || pair is not { } current || !ReferenceEquals(current.Claim, claim))
            return LiveDiagnosticLaneClosure.Stale;
        if (current.Receiver is null) return LiveDiagnosticLaneClosure.Stale;
        if (current.ReceiverFinished)
        {
            if (drain) current.Receiver.Drain();
            return current.Outcome is not null ? LiveDiagnosticLaneClosure.TerminalCommitted :
                current.ReceiverClosure ?? LiveDiagnosticLaneClosure.Stale;
        }
        if (current.State is not (LiveDiagnosticState.Covered or LiveDiagnosticState.Draining))
            return LiveDiagnosticLaneClosure.Stale;
        return CloseReceiver(current, drain);
    });

    private LiveDiagnosticLaneClosure CloseReceiver(Pair current, bool drain = true)
    {
        var closure = current.SenderTerminalCommitted
            ? LiveDiagnosticLaneClosure.ExpectedUnconfirmed : LiveDiagnosticLaneClosure.UnexpectedUnconfirmed;
        current.ReceiverClosure = closure;
        current.ReceiverFinished = true;
        if (closure == LiveDiagnosticLaneClosure.UnexpectedUnconfirmed) current.CoverageLost = true;
        current.Receiver!.CloseUnconfirmed();
        if (drain) current.Receiver.Drain();
        if (current.SenderFinished) Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
        else current.State = LiveDiagnosticState.Draining;
        return closure;
    }

    /// <summary>Setup timeout/cancellation can race consent revocation and deadline expiry.</summary>
    public void AbortSetup(Claim claim) => Run(() =>
    {
        if (pair is not { State: LiveDiagnosticState.Binding } current ||
            !ReferenceEquals(current.Claim, claim)) return false;
        Freeze(current, LiveDiagnosticFinishReason.SetupFailed);
        return true;
    });

    public void Drain(Claim claim, bool discardReceiver = false) => Run(() =>
    {
        var current = RequireRetainedClaim(claim);
        current.Sender.Drain();
        current.Receiver?.Drain(discardReceiver);
        return true;
    });

    public void SetupFailed(Claim claim) => Run(() =>
    {
        var current = RequireClaim(claim, LiveDiagnosticState.Binding);
        Freeze(current, LiveDiagnosticFinishReason.SetupFailed);
        return true;
    });

    public void FinishSender(Claim claim) => Run(() =>
    {
        var current = RequireRetainedClaim(claim);
        if (current.State == LiveDiagnosticState.Frozen || current.SenderFinished) return false;
        BeginRetirement(current);
        return true;
    });

    /// <summary>Only a local terminal event or validated peer terminal, never provisional media EOF.</summary>
    public void ObserveSenderTerminal(Claim claim, long observedAtNs, long? phaseDeadlineNs = null) => Run(() =>
    {
        if (!consent || pair is not { State: not LiveDiagnosticState.Frozen } current ||
            !ReferenceEquals(current.Claim, claim)) return false;
        if (observedAtNs < 0 || observedAtNs > lastNow || phaseDeadlineNs is < 0)
            throw new ArgumentOutOfRangeException(nameof(observedAtNs));
        current.SenderTerminalCommitted = true;
        const long terminalGraceNs = 22_000_000_000;
        var deadline = observedAtNs > long.MaxValue - terminalGraceNs
            ? long.MaxValue : observedAtNs + terminalGraceNs;
        deadline = Math.Min(deadline, current.ExpiresNs);
        if (phaseDeadlineNs is { } phase) deadline = Math.Min(deadline, phase);
        if (current.TerminalDeadlineNs is { } previous && deadline >= previous) return false;
        current.TerminalDeadlineNs = deadline;
        current.TerminalTimer?.Dispose();
        if (deadline <= lastNow)
        {
            Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
            return true;
        }
        current.TerminalTimer = new Timer(_ =>
        {
            try
            {
                Run(() =>
                {
                    if (ReferenceEquals(pair, current) && current.State != LiveDiagnosticState.Frozen)
                        Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
                    return true;
                });
            }
            catch (InvalidOperationException) { System.Diagnostics.Trace.TraceError("Paired diagnostic terminal deadline failed."); }
        }, null, TimeSpan.FromTicks((deadline - lastNow + 99) / 100), Timeout.InfiniteTimeSpan);
        return true;
    });

    /// <summary>Idempotent sender cleanup after lease expiry, capture END, or consent revocation.</summary>
    public void RetireSender(Claim claim) => Run(() =>
    {
        if (!consent || pair is not { } current || !ReferenceEquals(current.Claim, claim) ||
            current.SenderFinished ||
            current.State is not (LiveDiagnosticState.Binding or LiveDiagnosticState.Covered or LiveDiagnosticState.Draining)) return false;
        BeginRetirement(current);
        return true;
    });

    public void End(Owner connection, string pairId) => Run(() =>
    {
        var current = RequirePair(connection, pairId);
        if (current.State != LiveDiagnosticState.Frozen) Freeze(current, LiveDiagnosticFinishReason.Requested);
        return true;
    });

    public void Clear(Owner connection, string pairId) => Run(() =>
    {
        var current = RequirePair(connection, pairId);
        if (current.State != LiveDiagnosticState.Frozen) throw new InvalidOperationException("Freeze the diagnostic pair first.");
        ClearPair();
        return true;
    });

    /// <summary>In-process result, not a control response. The adapter must budget the full wire envelope.</summary>
    public JsonObject Fetch(Owner connection, string pairId, long afterSenderSeq, long afterReceiverSeq,
        int limit, int maximumResultBytes = 15_360) => Run(() =>
    {
        var current = RequirePair(connection, pairId);
        if (afterSenderSeq < 0 || afterReceiverSeq < 0 || limit is < 1 or > 32 ||
            maximumResultBytes is < 2048 or > 15_360) throw new ArgumentOutOfRangeException(nameof(limit));
        var sender = current.Sender.Candidates(afterSenderSeq, limit);
        var receiver = current.Receiver?.Candidates(afterReceiverSeq, limit) ?? [];
        var records = new JsonArray();
        var nextSender = afterSenderSeq;
        var nextReceiver = afterReceiverSeq;
        var senderIndex = 0;
        var receiverIndex = 0;
        var preferReceiver = current.PreferReceiver;
        JsonObject Result()
        {
            var result = Context(current);
            result.Remove("setupFailure");
            result["setupFailureAvailable"] = false;
            if (current.Bootstrap.HasValue)
                result["bootstrap"] = JsonData.Object(("complete", true), ("loss", false));
            result["receiverRole"]!.AsObject().Remove("outcome");
            result.Remove("senderFlags");
            result.Remove("receiverFlags");
            result.Remove("startedNs");
            result.Remove("expiresNs");
            result.Remove("receiverOutcome");
            result["records"] = records.DeepClone();
            result["sender"] = current.Sender.Page(nextSender);
            result["receiver"] = current.Receiver?.Page(nextReceiver);
            result["bootstrapAvailable"] = current.Bootstrap.HasValue;
            return result;
        }
        var result = Result();
        if (JsonData.Bytes(result).Length > maximumResultBytes)
            throw new InvalidOperationException("Diagnostic page metadata exceeds the byte limit.");
        while (records.Count < limit && (senderIndex < sender.Length || receiverIndex < receiver.Length))
        {
            var useReceiver = receiverIndex < receiver.Length && (preferReceiver || senderIndex == sender.Length);
            var candidate = useReceiver ? receiver[receiverIndex] : sender[senderIndex];
            var previous = useReceiver ? nextReceiver : nextSender;
            records.Add(JsonNode.Parse(candidate.Payload));
            if (useReceiver) nextReceiver = candidate.Sequence; else nextSender = candidate.Sequence;
            var attempted = Result();
            if (JsonData.Bytes(attempted).Length > maximumResultBytes)
            {
                records.RemoveAt(records.Count - 1);
                if (useReceiver) { nextReceiver = previous; receiverIndex = receiver.Length; }
                else { nextSender = previous; senderIndex = sender.Length; }
                continue;
            }
            result = attempted;
            if (useReceiver) receiverIndex++; else senderIndex++;
            preferReceiver = !useReceiver;
        }
        if (records.Count == 0 && (sender.Length > 0 || receiver.Length > 0))
            throw new InvalidOperationException("Diagnostic record cannot fit the requested page.");
        current.PreferReceiver = preferReceiver;
        return result;
    });

    public JsonObject Status(Owner connection, string? pairId = null) => Run(() =>
    {
        RequireOwner(connection);
        if (pair is null)
        {
            if (pairId is not null) throw new InvalidOperationException("Diagnostic pair not found.");
            return JsonData.Object(("pair", null));
        }
        var current = RequirePair(connection, pairId ?? pair.Id);
        return Context(current);
    });

    private JsonObject Context(Pair current)
    {
        var outcome = current.Outcome is not null ? Outcome(current.Outcome) :
            current.Receiver is null || !current.ReceiverFinished && !current.CoverageLost &&
                current.State != LiveDiagnosticState.Frozen
                ? null : UnconfirmedOutcome();
        var receiverState = current.Receiver is null ? "unavailable" :
            current.State == LiveDiagnosticState.Frozen || current.Receiver.IsFinished ? "finished" :
            current.Receiver.IsFinishing ? "finishing" : "active";
        var endReason = current.Reason switch
        {
            LiveDiagnosticFinishReason.Requested => "requested",
            LiveDiagnosticFinishReason.LeaseExpired => "lease_expired",
            LiveDiagnosticFinishReason.OwnerDisconnected => "client_disconnected",
            LiveDiagnosticFinishReason.SetupFailed => "setup_failed",
            LiveDiagnosticFinishReason.SenderFinished => "session_ended",
            _ => null
        };
        return JsonData.Object(("pairId", current.Id), ("state", current.State.ToString().ToLowerInvariant()),
            ("session", current.Claim is null ? null : Decimal(current.Claim.Session)),
            ("armGeneration", Decimal(current.Generation)), ("startedNs", Decimal(current.StartedNs)),
            ("expiresNs", Decimal(current.ExpiresNs)),
            ("senderCaptureId", current.CaptureId), ("senderClockId", clockId),
            ("receiverCaptureId", current.ReceiverCaptureId), ("receiverClockId", current.ReceiverClockId),
            ("endReason", endReason), ("setupStage", null), ("setupFailure", null),
            ("senderRole", JsonData.Object(("state", current.State == LiveDiagnosticState.Frozen || current.SenderFinished ? "finished" : "active"),
                ("ownershipCleanup", "unknown"))),
            ("receiverRole", JsonData.Object(("state", receiverState),
                ("outcome", receiverState == "finished" ? outcome?.DeepClone() : null),
                ("ownershipCleanup", "unknown"))),
            ("reason", current.CoverageLost ? "coverage_lost" : current.Reason?.ToString()),
            ("senderFlags", JsonData.Value(current.SenderFlags.Order(StringComparer.Ordinal).ToArray())),
            ("receiverFlags", JsonData.Value(current.ReceiverFlags.Order(StringComparer.Ordinal).ToArray())),
            ("bootstrap", current.Bootstrap.HasValue ? JsonNode.Parse(current.Bootstrap.Value.GetRawText()) : null),
            ("receiverOutcome", outcome));
    }

    public void Tick() => Run(() => true);

    private T Run<T>(Func<T> action)
    {
        // A typed control transaction calls existing collector operations under the outer gate.
        // Defer refresh and host cancellation callbacks until that transaction has completed.
        if (Monitor.IsEntered(gate)) return action();
        try
        {
            lock (gate) { Refresh(); return action(); }
        }
        finally
        {
            // Cancellation invokes host callbacks. Never run those callbacks under the collector gate.
            CancellationTokenSource[] pending;
            lock (gate) { pending = cancellations.ToArray(); cancellations.Clear(); }
            foreach (var cancellation in pending)
            {
                try { cancellation.Cancel(); }
                finally { cancellation.Dispose(); }
            }
        }
    }

    private void Refresh()
    {
        var now = clock();
        if (now < lastNow || now < 0)
        {
            consent = false;
            owner = null;
            ClearPair();
            throw new InvalidOperationException("Diagnostic clock moved backwards; local consent was revoked.");
        }
        lastNow = now;
        if (pair is not { } current) return;
        if (current.State != LiveDiagnosticState.Frozen && now >= current.ExpiresNs)
            Freeze(current, LiveDiagnosticFinishReason.LeaseExpired);
        else if (current.State != LiveDiagnosticState.Frozen && current.TerminalDeadlineNs is { } terminal &&
            now >= terminal)
            Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
        else if (current.State == LiveDiagnosticState.Draining && current.SenderFinished &&
            now >= current.RetirementDeadlineNs)
            Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
        if (current.State == LiveDiagnosticState.Frozen && now >= current.FrozenExpiryNs) ClearPair();
    }

    private void Freeze(Pair current, LiveDiagnosticFinishReason reason)
    {
        current.RetirementTimer?.Dispose();
        current.RetirementTimer = null;
        current.TerminalTimer?.Dispose();
        current.TerminalTimer = null;
        current.State = LiveDiagnosticState.Frozen;
        current.Reason = reason;
        current.FrozenExpiryNs = lastNow > long.MaxValue - FrozenRetentionNs ? long.MaxValue : lastNow + FrozenRetentionNs;
        current.Acceptance = null;
        current.Sender.CloseUnconfirmed();
        current.Receiver?.CloseUnconfirmed();
        cancellations.Enqueue(current.Cancellation);
    }

    private void ClearPair()
    {
        pair?.RetirementTimer?.Dispose();
        pair?.TerminalTimer?.Dispose();
        if (pair is { State: not LiveDiagnosticState.Frozen } current) cancellations.Enqueue(current.Cancellation);
        pair = null;
    }

    private void BeginRetirement(Pair current)
    {
        current.SenderFinished = true;
        current.Sender.CloseUnconfirmed();
        if (current.State is not (LiveDiagnosticState.Covered or LiveDiagnosticState.Draining) || current.ReceiverFinished)
        {
            Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
            return;
        }
        current.State = LiveDiagnosticState.Draining;
        current.RetirementDeadlineNs = lastNow > long.MaxValue - RetirementGraceNs
            ? long.MaxValue : lastNow + RetirementGraceNs;
        current.RetirementDeadlineNs = Math.Min(current.RetirementDeadlineNs, current.ExpiresNs);
        if (current.TerminalDeadlineNs is { } terminal)
            current.RetirementDeadlineNs = Math.Min(current.RetirementDeadlineNs, terminal);
        current.RetirementTimer = new Timer(_ =>
        {
            try
            {
                Run(() =>
                {
                    if (ReferenceEquals(pair, current) && current.State == LiveDiagnosticState.Draining)
                        Freeze(current, LiveDiagnosticFinishReason.SenderFinished);
                    return true;
                });
            }
            catch (InvalidOperationException) { System.Diagnostics.Trace.TraceError("Paired diagnostic retirement failed."); }
        }, null, TimeSpan.FromTicks((current.RetirementDeadlineNs - lastNow + 99) / 100),
            Timeout.InfiniteTimeSpan);
    }

    private void RequireConsent()
    {
        if (!consent) throw new InvalidOperationException("Explicit local diagnostic consent is required.");
    }

    private void RequireOwner(Owner connection)
    {
        RequireConsent();
        if (!ReferenceEquals(owner, connection) || connection is null)
            throw new InvalidOperationException("Diagnostic collector does not own the slot.");
    }

    private Pair RequirePair(Owner connection, string id)
    {
        RequireOwner(connection);
        if (pair is not { } current || current.Id != id) throw new InvalidOperationException("Diagnostic pair not found.");
        if (current.State != LiveDiagnosticState.Frozen && !ReferenceEquals(current.Owner, connection))
            throw new InvalidOperationException("Active diagnostic pair is owner-restricted.");
        return current;
    }

    private Pair RequireRetainedClaim(Claim claim)
    {
        RequireConsent();
        if (pair is not { } current || !ReferenceEquals(current.Claim, claim))
            throw new InvalidOperationException("Stale diagnostic cast claim.");
        return current;
    }

    private Pair RequireClaim(Claim claim, LiveDiagnosticState state)
    {
        var current = RequireRetainedClaim(claim);
        if (current.State != state) throw new InvalidOperationException("Invalid diagnostic cast state.");
        return current;
    }

    private Pair RequireActiveClaim(Claim claim)
    {
        var current = RequireRetainedClaim(claim);
        if (current.SenderFinished ||
            current.State is not (LiveDiagnosticState.Binding or LiveDiagnosticState.Covered or LiveDiagnosticState.Draining))
            throw new InvalidOperationException("Diagnostic cast is closed.");
        return current;
    }

    private int RemainingMs(Pair current)
    {
        var remaining = (current.ExpiresNs - lastNow) / 1_000_000L;
        if (remaining < 1) throw new InvalidOperationException("Diagnostic lease expired.");
        return (int)Math.Min(remaining, 180_000);
    }

    private static DiagnosticProxyProtocol.Offer Offer(Pair current) => new(current.Claim!.Session,
        current.Id, current.Generation, current.ReceiverFlags, current.ExpiresNs, current.PeriodMs);

    private static IReadOnlySet<string> Select(IEnumerable<string> flags, IReadOnlySet<string> supported)
    {
        ArgumentNullException.ThrowIfNull(flags);
        var selected = flags.Take(17).ToArray();
        if (selected.Length is < 1 or > 16 || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            selected.Any(flag => !supported.Contains(flag)))
            throw new ArgumentException("Unsupported or duplicate diagnostic flags.", nameof(flags));
        return selected.ToFrozenSet(StringComparer.Ordinal);
    }

    private static JsonObject Outcome(JsonObject frame) => JsonData.Object(("confirmed", true),
        ("reason", frame["reason"]!.DeepClone()), ("endedNs", frame["endedNs"]!.DeepClone()),
        ("mediaRetirement", frame["mediaRetirement"]!.DeepClone()), ("ownershipCleanup", "unknown"),
        ("tailTruncated", frame["tailTruncated"]!.DeepClone()), ("captureEnd", frame["captureEnd"]!.DeepClone()));

    private static JsonObject UnconfirmedOutcome() => JsonData.Object(("confirmed", false), ("reason", null),
        ("endedNs", null), ("mediaRetirement", "unknown"), ("ownershipCleanup", "unknown"), ("tailTruncated", true),
        ("captureEnd", JsonData.Object(("atNs", null), ("reason", null), ("complete", false), ("truncated", true))));

    private static string Decimal(long value) => LiveDiagnosticBuffer.Decimal(value);
}
