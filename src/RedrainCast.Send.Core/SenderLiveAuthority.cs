using System.Diagnostics;

namespace RedrainCast.Send.Core;

/// <summary>
/// Unwired process-local admission state. The backend must supply the actual socket identity
/// and fence every lifecycle change through this instance; tokens do not establish peer liveness.
/// Timer/clock safety is unproved, so this authority cannot admit a live HELLO.
/// </summary>
public sealed class SenderLiveAuthority
{
    public sealed record EndpointTuple(string LocalAddress, int LocalPort, string RemoteAddress, int RemotePort);

    public sealed class CastToken
    {
        internal CastToken() { }
    }

    public sealed class ConnectionToken
    {
        internal ConnectionToken(CastToken cast, object socket, EndpointTuple tuple, CancellationToken lifetime)
        {
            Cast = cast;
            Socket = socket;
            Tuple = tuple;
            Lifetime = lifetime;
        }

        internal CastToken Cast { get; }
        internal object Socket { get; }
        internal CancellationToken Lifetime { get; }
        public EndpointTuple Tuple { get; }
    }

    public sealed class SetupArmToken
    {
        internal SetupArmToken(CastToken cast, object setupIdentity, long sampledAtNs,
            long? nominalSafeUntilNs)
        {
            Cast = cast;
            SetupIdentity = setupIdentity;
            Observation = new(sampledAtNs, nominalSafeUntilNs);
        }

        internal CastToken Cast { get; }
        internal object SetupIdentity { get; }
        public NominalSetupObservation Observation { get; }
    }

    /// <summary>Not the CTS due time and not proof of a conservative platform timer bound.</summary>
    public sealed record NominalSetupObservation(long SampledBeforeArmNs, long? NominalSafeUntilNs);

    public sealed class Context
    {
        internal Context(ConnectionToken connection, SetupArmToken arm, object ordinaryPolicy,
            object diagnosticPolicy, object network)
        {
            Connection = connection;
            Arm = arm;
            OrdinaryPolicy = ordinaryPolicy;
            DiagnosticPolicy = diagnosticPolicy;
            Network = network;
        }

        internal ConnectionToken Connection { get; }
        internal SetupArmToken Arm { get; }
        internal object OrdinaryPolicy { get; }
        internal object DiagnosticPolicy { get; }
        internal object Network { get; }
        public NominalSetupObservation SetupObservation => Arm.Observation;
    }

    public sealed class Admission
    {
        internal Admission(ConnectionToken connection) { Connection = connection; }
        public ConnectionToken Connection { get; }
    }

    public enum Decision
    {
        Ordinary, Stale, Cancelled, PolicyDenied, AlreadyCommitted,
        DiagnosticPermissionRequired, ClockUnknown, NominalBoundElapsed, TimerSafetyUnproved
    }

    public sealed record Result(Decision Decision, Admission? Admission = null);

    private readonly object gate = new();
    private readonly Func<long> clock;
    private CastToken? cast;
    private CancellationToken castLifetime;
    private ConnectionToken? connection;
    private SetupArmToken? arm;
    private CancellationToken setupCancellation;
    private bool setupCompleted;
    private bool setupTokenBound;
    private bool setupCancelled;
    private bool helloCommitted;
    private bool ordinaryPermitted;
    private bool networkPermitted;
    private bool diagnosticConsent;
    private bool probeOptIn;
    // Reference epochs cannot wrap and do not retain a history of retired generations.
    private object ordinaryPolicy = new(), diagnosticPolicy = new(), network = new();
    private long lastClock;
    private bool clockUnknown;

    public SenderLiveAuthority(Func<long>? monotonicNanoseconds = null)
    {
        clock = monotonicNanoseconds ?? NowNs;
    }

    public void SetOrdinaryPolicy(bool permitted)
    {
        lock (gate)
        {
            ordinaryPermitted = permitted;
            ordinaryPolicy = new();
        }
    }

    /// <summary>The host supplies its independently verified ordinary network policy, not a probe result.</summary>
    public void UpdateNetworkPolicy(bool ordinaryAllowed)
    {
        lock (gate)
        {
            networkPermitted = ordinaryAllowed;
            network = new();
        }
    }

    public void SetDiagnosticPermissions(bool consent, bool allowProbe)
    {
        lock (gate)
        {
            diagnosticConsent = consent;
            probeOptIn = allowProbe;
            diagnosticPolicy = new();
        }
    }

    public void RevokeDiagnostics() => SetDiagnosticPermissions(false, false);

    public CastToken BeginCast(CancellationToken lifetime)
    {
        lock (gate)
        {
            cast = new();
            castLifetime = lifetime;
            ClearConnection();
            ClearSetup();
            return cast;
        }
    }

    /// <summary>Call before host cancellation, then cancel outside this authority.</summary>
    public void RetireCast(CastToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (gate)
        {
            if (!ReferenceEquals(cast, token)) return;
            cast = null;
            ClearConnection();
            ClearSetup();
        }
    }

    /// <summary>
    /// Bind after connection using the completed preconnect arm, without resampling.
    /// socketIdentity must be the backend's exact socket reference, not an endpoint or token.
    /// </summary>
    public ConnectionToken BindConnection(CastToken token, SetupArmToken completedArm, object socketIdentity,
        EndpointTuple tuple, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(completedArm);
        ArgumentNullException.ThrowIfNull(socketIdentity);
        ArgumentNullException.ThrowIfNull(tuple);
        if (string.IsNullOrWhiteSpace(tuple.LocalAddress) || string.IsNullOrWhiteSpace(tuple.RemoteAddress) ||
            tuple.LocalPort is < 1 or > 65535 || tuple.RemotePort is < 1 or > 65535)
            throw new ArgumentException("An exact connected socket tuple is required.", nameof(tuple));
        lock (gate)
        {
            RequireCast(token);
            if (connection is not null)
                throw new InvalidOperationException("Retire the existing connection before binding another.");
            if (!ReferenceEquals(arm, completedArm) || !ReferenceEquals(completedArm.Cast, token) ||
                !setupCompleted || setupCancellation.IsCancellationRequested || lifetime.IsCancellationRequested)
                throw new InvalidOperationException("A current completed setup arm and open connection are required.");
            connection = new(token, socketIdentity, tuple, lifetime);
            return connection;
        }
    }

    public void RetireConnection(ConnectionToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (gate)
        {
            if (!ReferenceEquals(connection, token)) return;
            ClearConnection();
            ClearSetup();
        }
    }

    /// <summary>
    /// Call before the existing CancelAfter, before connection or after HELLO.
    /// This method does not arm a timer or reopen a committed HELLO.
    /// </summary>
    public SetupArmToken BeginSetupArm(CastToken token, object setupIdentity, int durationMs)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(setupIdentity);
        if (durationMs <= 0) throw new ArgumentOutOfRangeException(nameof(durationMs));
        var sampled = clock();
        lock (gate)
        {
            RequireCast(token);
            ObserveClock(sampled);
            var durationNs = durationMs * 1_000_000L;
            long? until = !clockUnknown && sampled <= long.MaxValue - durationNs
                ? sampled + durationNs : null;
            if (setupTokenBound && setupCancellation.IsCancellationRequested) setupCancelled = true;
            if (arm is null || !ReferenceEquals(arm.SetupIdentity, setupIdentity))
            {
                setupCancellation = default;
                setupTokenBound = false;
            }
            arm = new(token, setupIdentity, sampled, until);
            setupCompleted = false;
            return arm;
        }
    }

    /// <summary>Publish only after the unchanged CancelAfter succeeds. A stale completion cannot rearm.</summary>
    public bool CompleteSetupArm(SetupArmToken token, object setupIdentity, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(setupIdentity);
        lock (gate)
        {
            if (!ReferenceEquals(arm, token) || !ReferenceEquals(token.SetupIdentity, setupIdentity) ||
                !ReferenceEquals(cast, token.Cast) || setupCompleted)
                return false;
            if (cancellation.IsCancellationRequested) setupCancelled = true;
            if (setupCancelled || castLifetime.IsCancellationRequested ||
                connection is not null && connection.Lifetime.IsCancellationRequested ||
                setupTokenBound && (setupCancellation.IsCancellationRequested || setupCancellation != cancellation))
                return false;
            setupCancellation = cancellation;
            setupTokenBound = true;
            setupCompleted = true;
            return true;
        }
    }

    public Context CaptureContext(ConnectionToken token, SetupArmToken setup)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(setup);
        lock (gate)
        {
            RequireConnection(token);
            if (!ReferenceEquals(arm, setup) || !setupCompleted)
                throw new InvalidOperationException("The setup arm is not current and completed.");
            return new(token, setup, ordinaryPolicy, diagnosticPolicy, network);
        }
    }

    /// <summary>
    /// Acquire the writer and prepare the frame first. On Ordinary, unlock and immediately write.
    /// Admission is consumed even if the later write fails; post-commit revocation cannot retract bytes.
    /// </summary>
    public Result TryAdmitOrdinaryHello(Context context, object socketIdentity, EndpointTuple tuple)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(socketIdentity);
        ArgumentNullException.ThrowIfNull(tuple);
        lock (gate)
        {
            var failure = Validate(context, socketIdentity, tuple);
            if (failure is { } reason) return new(reason);
            helloCommitted = true;
            return new(Decision.Ordinary, new(context.Connection));
        }
    }

    /// <summary>No caller flag or nominal observation can bypass the missing platform timer proof.</summary>
    public Result TryAdmitLiveHello(Context context, object socketIdentity, EndpointTuple tuple)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(socketIdentity);
        ArgumentNullException.ThrowIfNull(tuple);
        var sampled = clock();
        lock (gate)
        {
            ObserveClock(sampled);
            var failure = Validate(context, socketIdentity, tuple);
            if (failure is { } reason) return new(reason);
            if (!ReferenceEquals(context.DiagnosticPolicy, diagnosticPolicy) || !diagnosticConsent || !probeOptIn)
                return new(Decision.DiagnosticPermissionRequired);
            if (clockUnknown || context.SetupObservation.NominalSafeUntilNs is not { } until)
                return new(Decision.ClockUnknown);
            if (sampled >= until) return new(Decision.NominalBoundElapsed);
            return new(Decision.TimerSafetyUnproved);
        }
    }

    private Decision? Validate(Context context, object socketIdentity, EndpointTuple tuple)
    {
        if (!Current(context.Connection) || !ReferenceEquals(context.Arm, arm) || !setupCompleted ||
            !ReferenceEquals(context.Connection.Socket, socketIdentity) || context.Connection.Tuple != tuple)
            return Decision.Stale;
        if (castLifetime.IsCancellationRequested || context.Connection.Lifetime.IsCancellationRequested ||
            setupCancellation.IsCancellationRequested) return Decision.Cancelled;
        if (!ReferenceEquals(context.OrdinaryPolicy, ordinaryPolicy) || !ReferenceEquals(context.Network, network) ||
            !ordinaryPermitted || !networkPermitted) return Decision.PolicyDenied;
        if (helloCommitted) return Decision.AlreadyCommitted;
        return null;
    }

    private bool Current(ConnectionToken token) =>
        ReferenceEquals(cast, token.Cast) && ReferenceEquals(connection, token);

    private void RequireCast(CastToken token)
    {
        if (!ReferenceEquals(cast, token) || castLifetime.IsCancellationRequested)
            throw new InvalidOperationException("The logical cast is not current and open.");
    }

    private void RequireConnection(ConnectionToken token)
    {
        RequireCast(token.Cast);
        if (!Current(token) || token.Lifetime.IsCancellationRequested)
            throw new InvalidOperationException("The connection is not current and open.");
    }

    private void ClearConnection()
    {
        connection = null;
        helloCommitted = false;
    }

    private void ClearSetup()
    {
        arm = null;
        setupCompleted = false;
        setupTokenBound = false;
        setupCancelled = false;
        setupCancellation = default;
    }

    private void ObserveClock(long sampled)
    {
        if (sampled < 0 || sampled < lastClock) clockUnknown = true;
        else lastClock = sampled;
    }

    private static long NowNs()
    {
        var value = (Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency;
        return value >= 0 && value <= long.MaxValue ? (long)value : -1;
    }
}
