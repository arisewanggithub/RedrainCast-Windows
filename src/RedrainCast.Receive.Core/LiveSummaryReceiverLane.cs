using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace RedrainCast.Receive.Core;

/// <summary>
/// Non-I/O readiness supplied only by an authorized, already integrated live-only listener.
/// A legacy diagnostic listener is not a provider for this contract.
/// </summary>
public interface ILiveSummaryReceiverListener
{
    /// <summary>
    /// Runs the non-I/O admission decision synchronously at most once under the current
    /// listener/network/permission fence. Never retains the callback; invokes nothing unless
    /// the authorized, complete live-only feature is already ready on this exact address.
    /// </summary>
    void TryWithReadyBinding(System.Net.IPAddress localAddress, Action<LiveSummaryReceiverBinding> admission);
}

public readonly record struct LiveSummaryReceiverBinding(int Port, long ListenerGeneration,
    long NetworkGeneration, long PolicyGeneration)
{
    internal bool Valid => Port is >= 1 and <= 65535 && ListenerGeneration > 0 &&
        NetworkGeneration > 0 && PolicyGeneration > 0;
}

public enum LiveSummaryProbeAdmission { Registered, Unavailable, Invalid, Pending, HelloCompleted }
public enum LiveSummaryLaneAdmission { Reserved, SessionEnded, Busy, Protocol, EpochExhausted }

/// <summary>
/// Created once per diagnostic connection and never reused. Reference identity binds state;
/// the future listener must independently verify the actual socket and enforce watchdogs.
/// </summary>
public sealed class LiveSummaryDiagnosticConnection
{
}

/// <summary>
/// Draft 13 state only: one nonce and one lane reservation per cast control connection.
/// No listener, worker, capture, wire ACK or legacy diagnostics are created here.
/// </summary>
public sealed class LiveSummaryReceiverLane
{
    private readonly object gate = new();
    private string? nonce;
    private long nonceExpiry;
    private LiveSummaryReceiverBinding binding;
    private bool helloCompleted, negotiated, acknowledged, closed;
    private long? lastNow;
    private long epoch;
    private Reservation? reserved;

    internal LiveSummaryProbeAdmission Register(string value, LiveSummaryReceiverBinding ready, long now)
    {
        lock (gate)
        {
            if (!Hex(value, 32, lowercase: true)) return LiveSummaryProbeAdmission.Invalid;
            if (!Observe(now) || !ready.Valid) return LiveSummaryProbeAdmission.Unavailable;
            if (helloCompleted) return LiveSummaryProbeAdmission.HelloCompleted;
            if (nonce is not null)
            {
                if (now >= nonceExpiry || binding != ready) Close();
                return closed ? LiveSummaryProbeAdmission.Unavailable : LiveSummaryProbeAdmission.Pending;
            }
            if (!Deadline(now, 5000, out nonceExpiry)) return LiveSummaryProbeAdmission.Unavailable;
            nonce = value;
            binding = ready;
            return LiveSummaryProbeAdmission.Registered;
        }
    }

    internal int? CompleteHello(JsonElement hello, LiveSummaryReceiverBinding? ready, long now)
    {
        lock (gate)
        {
            if (helloCompleted) return null;
            helloCompleted = true;
            var pending = nonce;
            nonce = null;
            if (!Observe(now) || ready is not { Valid: true } current || current != binding ||
                pending is null || now >= nonceExpiry ||
                !hello.TryGetProperty("liveSummary", out var offer) ||
                !Fields(offer, "version", "probeNonce") || !Integer(offer, "version", 1) ||
                !Text(offer, "probeNonce", out var offered) || !Hex(offered, 32, lowercase: true) ||
                !EqualHex(pending, offered)) return null;
            negotiated = true;
            return current.Port;
        }
    }

    internal LiveSummaryLaneAdmission Reserve(Packet hello, string ownerToken, LiveSummaryDiagnosticConnection connection,
        LiveSummaryReceiverBinding ready, long now, out Reservation? reservation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (gate)
        {
            reservation = null;
            if (!Current(ready, now)) return LiveSummaryLaneAdmission.SessionEnded;
            if (hello.Type != PacketType.Hello || hello.Session <= 0 || hello.Track != 0 ||
                hello.Generation != 0 || hello.Flags != 0 || hello.PtsUs != -1 ||
                hello.Payload.Length is < 1 or > 16384) return LiveSummaryLaneAdmission.Protocol;
            JsonElement value;
            try { value = JsonObject.Parse(hello.Payload); }
            catch (ProtocolException) { return LiveSummaryLaneAdmission.Protocol; }
            if (!Depth(value, 1) ||
                !Fields(value, "role", "version", "pairId", "captureEpoch", "ownerToken", "attachToken", "leaseMs") ||
                !Text(value, "role", out var role) || role != "diagnostic-live" ||
                !Integer(value, "version", 1) || !Integer(value, "leaseMs", 60000) ||
                !Text(value, "pairId", out var pair) || !Identifier(pair) ||
                !Text(value, "captureEpoch", out var epochText) || !Positive(epochText, out var requestedEpoch) ||
                !Text(value, "ownerToken", out var offeredOwner) || !Hex(offeredOwner, 64, lowercase: false) ||
                !Hex(ownerToken, 64, lowercase: false) || !EqualHex(ownerToken, offeredOwner) ||
                !Text(value, "attachToken", out var attachToken) || !Hex(attachToken, 64, lowercase: true))
                return LiveSummaryLaneAdmission.Protocol;
            if (epoch == long.MaxValue) return LiveSummaryLaneAdmission.EpochExhausted;
            if (requestedEpoch <= epoch) return LiveSummaryLaneAdmission.Protocol;
            epoch = requestedEpoch;
            if (reserved is not null) return LiveSummaryLaneAdmission.Busy;
            if (!Deadline(now, 5000, out var attachDeadline) || !Deadline(now, 60000, out var leaseDeadline))
                return LiveSummaryLaneAdmission.SessionEnded;
            reserved = reservation = new(this, connection, hello.Session, pair, requestedEpoch, attachToken,
                attachDeadline, leaseDeadline);
            return LiveSummaryLaneAdmission.Reserved;
        }
    }

    private bool Observe(long now)
    {
        if (closed) return false;
        if (lastNow is { } previous && now < previous) { Close(); return false; }
        lastNow = now;
        return true;
    }

    private bool Deadline(long now, int duration, out long deadline)
    {
        try { deadline = checked(now + duration); return true; }
        catch (OverflowException) { deadline = 0; Close(); return false; }
    }

    private bool Current(LiveSummaryReceiverBinding ready, long now)
    {
        if (!Observe(now) || !negotiated || !acknowledged) return false;
        if (ready.Valid && binding == ready) return true;
        Close();
        return false;
    }

    internal int? AckPort(LiveSummaryReceiverBinding ready, long now)
    {
        lock (gate)
        {
            if (Observe(now) && negotiated && ready.Valid && binding == ready && now < nonceExpiry)
                return ready.Port;
            Close();
            return null;
        }
    }

    internal bool CompleteAck(LiveSummaryReceiverBinding ready, long now)
    {
        lock (gate)
        {
            if (acknowledged || AckPort(ready, now) is null) return false;
            acknowledged = true;
            return true;
        }
    }

    internal void Close()
    {
        lock (gate)
        {
            closed = true;
            negotiated = false;
            nonce = null;
            reserved = null;
        }
    }

    public sealed class Reservation : IDisposable
    {
        private readonly LiveSummaryReceiverLane owner;
        private readonly LiveSummaryDiagnosticConnection connection;
        private readonly string attachToken;
        private readonly long attachDeadline, leaseDeadline;
        private bool attached, readyCompleted, disposed;

        internal Reservation(LiveSummaryReceiverLane owner, LiveSummaryDiagnosticConnection connection,
            long session, string pairId, long captureEpoch,
            string attachToken, long attachDeadline, long leaseDeadline)
        {
            this.owner = owner;
            this.connection = connection;
            Session = session;
            PairId = pairId;
            CaptureEpoch = captureEpoch;
            this.attachToken = attachToken;
            this.attachDeadline = attachDeadline;
            this.leaseDeadline = leaseDeadline;
        }

        public long Session { get; }
        public string PairId { get; }
        public long CaptureEpoch { get; }

        /// <summary>State validation only; an integrated listener owns framing, deadlines and READY completion.</summary>
        public bool TryAttach(LiveSummaryDiagnosticConnection connection, JsonElement value,
            LiveSummaryReceiverBinding ready, long nowMs)
        {
            RequireConnection(connection);
            lock (owner.gate)
            {
                if (attached || !IsCurrent(connection, ready, nowMs) ||
                    !Depth(value, 1) ||
                    !Fields(value, "v", "type", "session", "pairId", "captureEpoch", "attachToken", "leaseMs") ||
                    !Integer(value, "v", 1) || !Integer(value, "leaseMs", 60000) ||
                    !Text(value, "type", out var type) || type != "ATTACH" ||
                    !Text(value, "session", out var session) || !Positive(session, out var sessionId) || sessionId != Session ||
                    !Text(value, "pairId", out var pair) || pair != PairId ||
                    !Text(value, "captureEpoch", out var epoch) || !Positive(epoch, out var epochId) || epochId != CaptureEpoch ||
                    !Text(value, "attachToken", out var token) || !Hex(token, 64, lowercase: true) ||
                    !EqualHex(attachToken, token))
                {
                    Dispose();
                    return false;
                }
                attached = true;
                return true;
            }
        }

        public bool IsCurrent(LiveSummaryDiagnosticConnection connection, LiveSummaryReceiverBinding ready, long nowMs)
        {
            RequireConnection(connection);
            lock (owner.gate)
            {
                if (disposed || !ReferenceEquals(owner.reserved, this)) return false;
                if (owner.Current(ready, nowMs) && nowMs < leaseDeadline &&
                    (readyCompleted || nowMs < attachDeadline)) return true;
                Dispose();
                return false;
            }
        }

        public bool CompleteReady(LiveSummaryDiagnosticConnection connection, LiveSummaryReceiverBinding ready, long nowMs)
        {
            RequireConnection(connection);
            lock (owner.gate)
            {
                if (!IsCurrent(connection, ready, nowMs) || !attached || readyCompleted) return false;
                readyCompleted = true;
                return true;
            }
        }

        /// <summary>Called by a future listener's watchdog; does not schedule or close a socket.</summary>
        public bool Expire(LiveSummaryDiagnosticConnection connection, LiveSummaryReceiverBinding ready, long nowMs)
        {
            RequireConnection(connection);
            lock (owner.gate)
            {
                if (disposed || !ReferenceEquals(owner.reserved, this)) return false;
                return !IsCurrent(connection, ready, nowMs);
            }
        }

        public void Fence(LiveSummaryDiagnosticConnection connection)
        {
            RequireConnection(connection);
            Dispose();
        }

        private void RequireConnection(LiveSummaryDiagnosticConnection candidate)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            if (!ReferenceEquals(connection, candidate))
                throw new ArgumentException("Diagnostic connection does not own this reservation.", nameof(candidate));
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                disposed = true;
                if (ReferenceEquals(owner.reserved, this)) owner.reserved = null;
            }
        }
    }

    private static bool Fields(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!actual.Add(property.Name)) return false;
        return actual.SetEquals(fields);
    }

    private static bool Depth(JsonElement value, int depth)
    {
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return true;
        if (depth > 8) return false;
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(item => Depth(item, depth + 1));
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(item => names.Add(item.Name) && Depth(item.Value, depth + 1));
    }

    private static bool Text(JsonElement value, string name, out string text)
    {
        text = "";
        if (!value.TryGetProperty(name, out var member) || member.ValueKind != JsonValueKind.String) return false;
        text = member.GetString()!;
        return true;
    }

    private static bool Integer(JsonElement value, string name, int expected) =>
        value.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Number &&
        member.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0 &&
        member.TryGetInt32(out var number) && number == expected;

    private static bool Identifier(string value) => value.Length is >= 1 and <= 64 &&
        value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-');

    private static bool Positive(string value, out long number)
    {
        number = 0;
        return value.Length is >= 1 and <= 19 && value[0] is >= '1' and <= '9' &&
            value.All(character => character is >= '0' and <= '9') &&
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static bool Hex(string value, int length, bool lowercase) => value.Length == length &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' ||
            !lowercase && character is >= 'A' and <= 'F');

    private static bool EqualHex(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));
}
