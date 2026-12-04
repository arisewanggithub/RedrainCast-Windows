using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RedrainCast.Send.Core;

/// <summary>Bounded latest-value handoff, fenced to both listener consent and cast ownership.</summary>
public sealed class LiveTelemetryRegistry
{
    internal sealed class Permission(bool diagnosticRecordsAllowed)
    {
        internal bool DiagnosticRecordsAllowed { get; } = diagnosticRecordsAllowed;
    }

    internal sealed class DiagnosticOwner(Permission permission)
    {
        internal Permission Permission { get; } = permission;
        internal bool OwnsArm { get; set; }
    }

    internal enum ArmResult { Armed, Current, Busy, PermissionRequired, StateUnavailable }
    private sealed record DiagnosticArm(DiagnosticOwner Owner, long DeadlineNs);
    private sealed record SocketTuple(IPAddress LocalAddress, int LocalPort, IPAddress RemoteAddress, int RemotePort);

    internal sealed class DiagnosticBinding
    {
        internal DiagnosticBinding(DiagnosticOwner owner, Session session, NetworkStream stream, Socket socket,
            SenderLiveDiagnosticBridge bridge, object tuple)
        {
            Owner = owner;
            Session = session;
            Stream = stream;
            Socket = socket;
            Bridge = bridge;
            Tuple = tuple;
        }

        internal DiagnosticOwner Owner { get; }
        internal Session Session { get; }
        internal NetworkStream Stream { get; }
        internal Socket Socket { get; }
        internal SenderLiveDiagnosticBridge Bridge { get; }
        internal object Tuple { get; }
    }

    public sealed class Session
    {
        private readonly LiveTelemetryRegistry registry;
        private readonly Permission permission;
        private Snapshot? sender;
        private Snapshot? receiver;
        private int supported;
        private readonly SenderLiveRecordSource? diagnosticSource;
        internal bool DiagnosticsRetired { get; set; }

        internal Session(LiveTelemetryRegistry registry, Permission permission, long id,
            SenderLiveRecordSource? diagnosticSource)
        {
            this.registry = registry;
            this.permission = permission;
            this.diagnosticSource = diagnosticSource;
            Id = id;
        }

        public long Id { get; }
        public bool Current => ReferenceEquals(Volatile.Read(ref registry.current), this) &&
            ReferenceEquals(Volatile.Read(ref registry.permission), permission);
        // This is a snapshot, not an authorization to start a diagnostic write.
        internal bool DiagnosticRecordsConsentCurrent => permission.DiagnosticRecordsAllowed && Current;
        internal SenderLiveRecordSource? DiagnosticSource => diagnosticSource;
        internal void ObserveDiagnosticSessionStarted()
        {
            if (Current) diagnosticSource?.TryObserveSessionStarted();
        }
        public bool ReceiverSupported => Volatile.Read(ref supported) != 0;
        internal void ReceiverNegotiated() => Volatile.Write(ref supported, 1);
        internal void PublishSender(long sequence, long at, byte[] payload) => Publish(ref sender, sequence, at, payload);
        internal void PublishReceiver(long sequence, long at, byte[] payload) => Publish(ref receiver, sequence, at, payload);

        private void Publish(ref Snapshot? slot, long sequence, long at, byte[] payload)
        {
            if (Current) Volatile.Write(ref slot, new(sequence, at, payload));
        }

        public Snapshot? Latest(bool fromReceiver, long after)
        {
            if (after < 0 || !Current) return null;
            var value = Volatile.Read(ref (fromReceiver ? ref receiver : ref sender));
            if (value is null || value.Sequence <= after) return null;
            return Current ? value : null;
        }
    }

    public sealed class Snapshot
    {
        private readonly byte[] payload;
        internal Snapshot(long sequence, long at, byte[] payload)
        {
            Sequence = sequence;
            ArrivalNs = at;
            this.payload = payload.ToArray();
        }
        public long Sequence { get; }
        public long ArrivalNs { get; }
        public byte[] CopyPayload() => payload.ToArray();
    }

    private Permission? permission;
    private Session? current;
    private readonly object gate = new();
    private readonly Func<long> clock;
    private long lastClock = -1;
    private bool clockFailed;
    private DiagnosticOwner? diagnosticOwner;
    private DiagnosticArm? diagnosticArm;
    private DiagnosticBinding? diagnosticBinding;
    internal bool DiagnosticFenceHeld => Monitor.IsEntered(gate);
    public Session? Current => Volatile.Read(ref current) is { Current: true } session ? session : null;

    public LiveTelemetryRegistry() : this(NowNs) { }

    internal LiveTelemetryRegistry(Func<long> monotonicNanoseconds)
    {
        ArgumentNullException.ThrowIfNull(monotonicNanoseconds);
        clock = monotonicNanoseconds;
    }

    internal Permission Enable(bool diagnosticRecordsAllowed)
    {
        lock (gate)
        {
            if (permission is not null) throw new InvalidOperationException("A live telemetry listener is already enabled.");
            var token = new Permission(diagnosticRecordsAllowed);
            Volatile.Write(ref permission, token);
            return token;
        }
    }

    internal void Revoke(Permission token)
    {
        lock (gate)
        {
            if (!ReferenceEquals(permission, token)) return;
            Volatile.Write(ref permission, null);
            InvalidateDiagnosticBinding();
            current?.DiagnosticSource?.Discard();
            Volatile.Write(ref current, null);
            diagnosticArm = null;
            diagnosticOwner = null;
        }
    }

    internal DiagnosticOwner? TryAcquireDiagnosticOwner(Permission token)
    {
        lock (gate)
        {
            if (!ReferenceEquals(permission, token) || !token.DiagnosticRecordsAllowed ||
                diagnosticOwner is not null) return null;
            return diagnosticOwner = new DiagnosticOwner(token);
        }
    }

    internal ArmResult ArmNextDiagnosticSession(DiagnosticOwner owner, int waitMs)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (waitMs is < 1 or > 600_000) throw new ArgumentOutOfRangeException(nameof(waitMs));
        lock (gate)
        {
            if (!ReferenceEquals(diagnosticOwner, owner) ||
                !ReferenceEquals(permission, owner.Permission) || !owner.Permission.DiagnosticRecordsAllowed)
                return ArmResult.PermissionRequired;
            if (diagnosticArm is { } previous)
            {
                if (!TryNow(out var observed)) return ArmResult.StateUnavailable;
                if (observed < previous.DeadlineNs) return ArmResult.Busy;
                diagnosticArm = null;
                owner.OwnsArm = false;
            }
            if (owner.OwnsArm) return ArmResult.Busy;
            if (current is { } existing)
                return existing.DiagnosticsRetired ? ArmResult.StateUnavailable : ArmResult.Current;
            if (!TryNow(out var now)) return ArmResult.StateUnavailable;
            var duration = waitMs * 1_000_000L;
            if (now > long.MaxValue - duration) return ArmResult.StateUnavailable;
            diagnosticArm = new(owner, now + duration);
            owner.OwnsArm = true;
            return ArmResult.Armed;
        }
    }

    internal void ReleaseDiagnosticOwner(DiagnosticOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (gate)
        {
            if (!ReferenceEquals(diagnosticOwner, owner)) return;
            diagnosticOwner = null;
            diagnosticArm = null;
            InvalidateDiagnosticBinding();
            current?.DiagnosticSource?.Discard();
        }
    }

    internal Session? Begin(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        lock (gate)
        {
            if (permission is not { } token) return null;
            InvalidateDiagnosticBinding();
            if (current?.DiagnosticSource is { } previousSource)
            {
                previousSource.Discard();
                if (diagnosticOwner is { } previousOwner) previousOwner.OwnsArm = false;
            }
            SenderLiveRecordSource? source = null;
            if (diagnosticArm is { } arm)
            {
                diagnosticArm = null;
                if (ReferenceEquals(diagnosticOwner, arm.Owner) && ReferenceEquals(token, arm.Owner.Permission) &&
                    TryNow(out var now) && now < arm.DeadlineNs)
                    source = new SenderLiveRecordSource(id, clock);
                else arm.Owner.OwnsArm = false;
            }
            var session = new Session(this, token, id, source);
            Volatile.Write(ref current, session);
            return session;
        }
    }

    internal void Retire(Session session)
    {
        lock (gate)
            if (ReferenceEquals(current, session))
            {
                Volatile.Write(ref current, null);
                InvalidateDiagnosticBinding();
                session.DiagnosticSource?.Close(SenderLiveRecordSource.StopReason.SessionEnded);
                if (session.DiagnosticSource is not null && diagnosticOwner is { } owner)
                    owner.OwnsArm = false;
            }
    }

    internal void RetireDiagnostics(Session session)
    {
        lock (gate)
        {
            if (!ReferenceEquals(current, session) || session.DiagnosticsRetired) return;
            session.DiagnosticsRetired = true;
            InvalidateDiagnosticBinding();
            session.DiagnosticSource?.Discard();
        }
    }

    internal DiagnosticBinding? TryAttachDiagnostic(DiagnosticOwner owner, Session session,
        NetworkStream stream, Socket socket, SenderLiveDiagnosticBridge bridge,
        RecoverySender.AcceptedLiveDiagnostics acceptance)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(acceptance);
        lock (gate)
        {
            if (!ReferenceEquals(diagnosticOwner, owner) || !ReferenceEquals(current, session) ||
                !ReferenceEquals(permission, owner.Permission) || !owner.Permission.DiagnosticRecordsAllowed ||
                session.DiagnosticsRetired || diagnosticBinding is not null ||
                !acceptance.Matches(session.Id, stream, socket, bridge) || !TrySocketTuple(socket, out var tuple))
                return null;
            return diagnosticBinding = new(owner, session, stream, socket, bridge, tuple!);
        }
    }

    internal bool TryStartDiagnosticWrite(DiagnosticBinding binding, SenderLiveDiagnosticBridge.OutboundRequest request,
        CancellationToken token, out ValueTask write)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(request);
        lock (gate)
        {
            if (!ReferenceEquals(diagnosticBinding, binding) || !ReferenceEquals(diagnosticOwner, binding.Owner) ||
                !ReferenceEquals(current, binding.Session) || !ReferenceEquals(permission, binding.Owner.Permission) ||
                !binding.Owner.Permission.DiagnosticRecordsAllowed || binding.Session.DiagnosticsRetired ||
                token.IsCancellationRequested || !TrySocketTuple(binding.Socket, out var tuple) ||
                !Equals(binding.Tuple, tuple))
            {
                write = default;
                return false;
            }
            return binding.Bridge.TryStartWriteUnderOwnerFence(this, request, binding.Stream, token, out write);
        }
    }

    internal bool TryStartWrite(Permission token, Session? session, NetworkStream stream,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken, out ValueTask write)
    {
        lock (gate)
        {
            if (!ReferenceEquals(permission, token) ||
                session is not null && !ReferenceEquals(current, session))
            {
                write = default;
                return false;
            }
            write = stream.WriteAsync(payload, cancellationToken);
            return true;
        }
    }

    private bool TryNow(out long now)
    {
        now = -1;
        if (clockFailed) return false;
        try { now = clock(); }
        catch (Exception) { clockFailed = true; return false; }
        if (now < 0 || now < lastClock) { clockFailed = true; return false; }
        lastClock = now;
        return true;
    }

    private void InvalidateDiagnosticBinding()
    {
        var binding = diagnosticBinding;
        diagnosticBinding = null;
        binding?.Bridge.Close();
    }

    private static bool TrySocketTuple(Socket socket, out SocketTuple? tuple)
    {
        try
        {
            if (socket.LocalEndPoint is IPEndPoint local && socket.RemoteEndPoint is IPEndPoint remote)
            {
                tuple = new(local.Address, local.Port, remote.Address, remote.Port);
                return true;
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
        tuple = null;
        return false;
    }

    private static long NowNs() =>
        checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency));
}
