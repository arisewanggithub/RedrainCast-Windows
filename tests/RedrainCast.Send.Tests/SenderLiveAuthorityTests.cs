using RedrainCast.Send.Core;
using Xunit;

namespace RedrainCast.Send.Tests;

public sealed class SenderLiveAuthorityTests
{
    private sealed class Fixture
    {
        public long Now;
        public SenderLiveAuthority Authority { get; }
        public SenderLiveAuthority.CastToken Cast { get; }
        public object Socket { get; } = new();
        public object Setup { get; } = new();
        public SenderLiveAuthority.EndpointTuple Tuple { get; } = new("127.0.0.1", 40000, "127.0.0.1", 27183);
        public SenderLiveAuthority.ConnectionToken Connection { get; }
        public SenderLiveAuthority.SetupArmToken Arm { get; }
        public SenderLiveAuthority.Context Context { get; }

        public Fixture(long now = 0, CancellationToken setupCancellation = default)
        {
            Now = now;
            Authority = new(() => Now);
            Authority.SetOrdinaryPolicy(true);
            Authority.UpdateNetworkPolicy(true);
            Authority.SetDiagnosticPermissions(true, true);
            Cast = Authority.BeginCast(default);
            Arm = Authority.BeginSetupArm(Cast, Setup, 10_000);
            Assert.True(Authority.CompleteSetupArm(Arm, Setup, setupCancellation));
            Connection = Authority.BindConnection(Cast, Arm, Socket, Tuple, default);
            Context = Authority.CaptureContext(Connection, Arm);
        }

        public SenderLiveAuthority.Result Ordinary() =>
            Authority.TryAdmitOrdinaryHello(Context, Socket, Tuple);

        public SenderLiveAuthority.Result Live() =>
            Authority.TryAdmitLiveHello(Context, Socket, Tuple);
    }

    [Fact]
    public void NominalBoundAndConsentCannotAdmitLiveOrConsumeOrdinary()
    {
        var f = new Fixture();
        Assert.Equal(SenderLiveAuthority.Decision.TimerSafetyUnproved, f.Live().Decision);
        Assert.Null(f.Live().Admission);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary, f.Ordinary().Decision);
        Assert.Equal(SenderLiveAuthority.Decision.AlreadyCommitted, f.Ordinary().Decision);
    }

    [Fact]
    public void DiagnosticRevocationDoesNotCancelSetupOrDenyOrdinary()
    {
        using var cancellation = new CancellationTokenSource();
        var f = new Fixture(setupCancellation: cancellation.Token);
        f.Authority.RevokeDiagnostics();
        Assert.False(cancellation.IsCancellationRequested);
        Assert.Equal(SenderLiveAuthority.Decision.DiagnosticPermissionRequired, f.Live().Decision);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary, f.Ordinary().Decision);
    }

    [Fact]
    public void OrdinaryRequiresIndependentCurrentPolicyAndExactSocketTuple()
    {
        var f = new Fixture();
        Assert.Equal(SenderLiveAuthority.Decision.Stale,
            f.Authority.TryAdmitOrdinaryHello(f.Context, new object(), f.Tuple).Decision);
        Assert.Equal(SenderLiveAuthority.Decision.Stale,
            f.Authority.TryAdmitOrdinaryHello(f.Context, f.Socket, f.Tuple with { RemotePort = 1 }).Decision);
        f.Authority.SetOrdinaryPolicy(false);
        Assert.Equal(SenderLiveAuthority.Decision.PolicyDenied, f.Ordinary().Decision);
        f.Authority.SetOrdinaryPolicy(true);
        Assert.Equal(SenderLiveAuthority.Decision.PolicyDenied, f.Ordinary().Decision);
        var refreshed = f.Authority.CaptureContext(f.Connection, f.Arm);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary,
            f.Authority.TryAdmitOrdinaryHello(refreshed, f.Socket, f.Tuple).Decision);
    }

    [Fact]
    public void NetworkRevisionInvalidatesPreviouslyCapturedContext()
    {
        var f = new Fixture();
        f.Authority.UpdateNetworkPolicy(true);
        Assert.Equal(SenderLiveAuthority.Decision.PolicyDenied, f.Ordinary().Decision);
    }

    [Fact]
    public void ConcurrentOrdinaryAdmissionsHaveOnlyOneCommit()
    {
        var f = new Fixture();
        var results = new SenderLiveAuthority.Result[2];
        Parallel.For(0, results.Length, index => results[index] = f.Ordinary());
        Assert.Single(results, result => result.Decision == SenderLiveAuthority.Decision.Ordinary);
        Assert.Single(results, result => result.Decision == SenderLiveAuthority.Decision.AlreadyCommitted);
    }

    [Fact]
    public void TokensFromAnotherProcessAuthorityCannotAuthorize()
    {
        var f = new Fixture();
        var other = new Fixture();
        Assert.Equal(SenderLiveAuthority.Decision.Stale,
            other.Authority.TryAdmitOrdinaryHello(f.Context, f.Socket, f.Tuple).Decision);
        Assert.False(other.Authority.CompleteSetupArm(f.Arm, f.Setup, default));
    }

    [Fact]
    public void RetirementPrecedesCancellationAndCannotRetireNewCast()
    {
        using var cancellation = new CancellationTokenSource();
        var f = new Fixture(setupCancellation: cancellation.Token);
        f.Authority.RetireCast(f.Cast);
        Assert.False(cancellation.IsCancellationRequested);
        Assert.Equal(SenderLiveAuthority.Decision.Stale, f.Ordinary().Decision);
        var next = f.Authority.BeginCast(default);
        f.Authority.RetireCast(f.Cast);
        var setup = new object();
        var arm = f.Authority.BeginSetupArm(next, setup, 10_000);
        Assert.True(f.Authority.CompleteSetupArm(arm, setup, default));
        Assert.NotNull(f.Authority.BindConnection(next, arm, new object(), f.Tuple, default));
    }

    [Fact]
    public void RearmDiscardsOldObservationAndRejectsLateCompletion()
    {
        var f = new Fixture();
        var replacementSetup = new object();
        var next = f.Authority.BeginSetupArm(f.Cast, replacementSetup, 45_000);
        Assert.Equal(SenderLiveAuthority.Decision.Stale, f.Ordinary().Decision);
        Assert.False(f.Authority.CompleteSetupArm(f.Arm, f.Setup, default));
        Assert.False(f.Authority.CompleteSetupArm(next, f.Setup, default));
        Assert.True(f.Authority.CompleteSetupArm(next, replacementSetup, default));
        Assert.False(f.Authority.CompleteSetupArm(next, replacementSetup, default));
        var context = f.Authority.CaptureContext(f.Connection, next);
        Assert.Equal(SenderLiveAuthority.Decision.TimerSafetyUnproved,
            f.Authority.TryAdmitLiveHello(context, f.Socket, f.Tuple).Decision);
    }

    [Fact]
    public void ReplacementFencesOldConnectionArmAndRetirement()
    {
        var f = new Fixture();
        var socket = new object();
        Assert.Throws<InvalidOperationException>(() =>
            f.Authority.BindConnection(f.Cast, f.Arm, socket, f.Tuple, default));
        f.Authority.RetireConnection(f.Connection);
        Assert.Throws<InvalidOperationException>(() =>
            f.Authority.BindConnection(f.Cast, f.Arm, socket, f.Tuple, default));
        Assert.Equal(SenderLiveAuthority.Decision.Stale, f.Ordinary().Decision);
        Assert.False(f.Authority.CompleteSetupArm(f.Arm, f.Setup, default));
        var setup = new object();
        var arm = f.Authority.BeginSetupArm(f.Cast, setup, 10_000);
        Assert.True(f.Authority.CompleteSetupArm(arm, setup, default));
        var next = f.Authority.BindConnection(f.Cast, arm, socket, f.Tuple, default);
        f.Authority.RetireConnection(f.Connection);
        var context = f.Authority.CaptureContext(next, arm);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary,
            f.Authority.TryAdmitOrdinaryHello(context, socket, f.Tuple).Decision);
    }

    [Fact]
    public void FailedOrPartialWriteCannotReturnAdmissionForRetry()
    {
        var f = new Fixture();
        var committed = f.Ordinary();
        Assert.NotNull(committed.Admission);
        f.Authority.RevokeDiagnostics();
        Assert.Same(f.Connection, committed.Admission.Connection);
        Assert.Equal(SenderLiveAuthority.Decision.AlreadyCommitted, f.Ordinary().Decision);
    }

    [Fact]
    public void CancelledSetupCannotAdmitOrdinaryOrResurrectAfterRearm()
    {
        using var cancellation = new CancellationTokenSource();
        var f = new Fixture(setupCancellation: cancellation.Token);
        cancellation.Cancel();
        Assert.Equal(SenderLiveAuthority.Decision.Cancelled, f.Ordinary().Decision);
        var next = f.Authority.BeginSetupArm(f.Cast, f.Setup, 10_000);
        Assert.False(f.Authority.CompleteSetupArm(next, f.Setup, cancellation.Token));
        Assert.False(f.Authority.CompleteSetupArm(next, f.Setup, default));
        var freshSetup = new object();
        var replacement = f.Authority.BeginSetupArm(f.Cast, freshSetup, 10_000);
        Assert.False(f.Authority.CompleteSetupArm(replacement, freshSetup, default));
    }

    [Fact]
    public void EqualityAndOverflowSuppressOnlyLive()
    {
        var equality = new Fixture();
        equality.Now = equality.Arm.Observation.NominalSafeUntilNs!.Value;
        Assert.Equal(SenderLiveAuthority.Decision.NominalBoundElapsed, equality.Live().Decision);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary, equality.Ordinary().Decision);
        var overflow = new Fixture(long.MaxValue);
        Assert.Equal(SenderLiveAuthority.Decision.ClockUnknown, overflow.Live().Decision);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary, overflow.Ordinary().Decision);
    }

    [Fact]
    public void ClockRegressionCannotBeRepairedIntoLiveEligibility()
    {
        var f = new Fixture(100);
        f.Now = 99;
        Assert.Equal(SenderLiveAuthority.Decision.ClockUnknown, f.Live().Decision);
        f.Now = 101;
        Assert.Equal(SenderLiveAuthority.Decision.ClockUnknown, f.Live().Decision);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary, f.Ordinary().Decision);
    }

    [Fact]
    public void UnknownClockDoesNotCreateCastExpiry()
    {
        var f = new Fixture(-1);
        Assert.Null(f.Arm.Observation.NominalSafeUntilNs);
        Assert.Equal(SenderLiveAuthority.Decision.ClockUnknown, f.Live().Decision);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary, f.Ordinary().Decision);
    }

    [Fact]
    public void PreconnectArmIsBoundWithoutResamplingOrExtendingObservation()
    {
        long now = 100;
        var reads = 0;
        var authority = new SenderLiveAuthority(() => { reads++; return now; });
        authority.SetOrdinaryPolicy(true);
        authority.UpdateNetworkPolicy(true);
        var cast = authority.BeginCast(default);
        var setup = new object();
        var arm = authority.BeginSetupArm(cast, setup, 10_000);
        var observation = arm.Observation;
        Assert.True(authority.CompleteSetupArm(arm, setup, default));
        now = 20_000_000_100;
        var socket = new object();
        var tuple = new SenderLiveAuthority.EndpointTuple("127.0.0.1", 40000, "127.0.0.1", 27183);
        var connection = authority.BindConnection(cast, arm, socket, tuple, default);
        var context = authority.CaptureContext(connection, arm);
        Assert.Equal(1, reads);
        Assert.Same(observation, context.SetupObservation);
        Assert.Equal(SenderLiveAuthority.Decision.Ordinary,
            authority.TryAdmitOrdinaryHello(context, socket, tuple).Decision);
    }

    [Fact]
    public void IncompleteOrSupersededPreconnectArmCannotBind()
    {
        var f = new Fixture();
        f.Authority.RetireConnection(f.Connection);
        var setup = new object();
        var first = f.Authority.BeginSetupArm(f.Cast, setup, 10_000);
        Assert.Throws<InvalidOperationException>(() =>
            f.Authority.BindConnection(f.Cast, first, f.Socket, f.Tuple, default));
        var nextSetup = new object();
        var next = f.Authority.BeginSetupArm(f.Cast, nextSetup, 10_000);
        Assert.False(f.Authority.CompleteSetupArm(first, setup, default));
        Assert.True(f.Authority.CompleteSetupArm(next, nextSetup, default));
        Assert.Throws<InvalidOperationException>(() =>
            f.Authority.BindConnection(f.Cast, first, f.Socket, f.Tuple, default));
        Assert.NotNull(f.Authority.BindConnection(f.Cast, next, f.Socket, f.Tuple, default));
    }

    [Fact]
    public void PostHelloRearmRetainsCommitmentAndDoesNotCancelMediaLifetime()
    {
        using var cancellation = new CancellationTokenSource();
        var f = new Fixture(setupCancellation: cancellation.Token);
        var admission = f.Ordinary().Admission;
        Assert.NotNull(admission);
        f.Now = -1;
        var next = f.Authority.BeginSetupArm(f.Cast, f.Setup, 45_000);
        Assert.Equal(SenderLiveAuthority.Decision.Stale, f.Ordinary().Decision);
        Assert.False(cancellation.IsCancellationRequested);
        Assert.True(f.Authority.CompleteSetupArm(next, f.Setup, cancellation.Token));
        var context = f.Authority.CaptureContext(f.Connection, next);
        Assert.Same(f.Connection, admission.Connection);
        Assert.Null(context.SetupObservation.NominalSafeUntilNs);
        Assert.Equal(SenderLiveAuthority.Decision.AlreadyCommitted,
            f.Authority.TryAdmitOrdinaryHello(context, f.Socket, f.Tuple).Decision);
        Assert.Equal(SenderLiveAuthority.Decision.AlreadyCommitted,
            f.Authority.TryAdmitLiveHello(context, f.Socket, f.Tuple).Decision);
        Assert.Throws<InvalidOperationException>(() =>
            f.Authority.BindConnection(f.Cast, next, f.Socket, f.Tuple, default));
    }

    [Fact]
    public void CancelledCompletedPreconnectArmCannotBind()
    {
        using var cancellation = new CancellationTokenSource();
        var f = new Fixture();
        f.Authority.RetireConnection(f.Connection);
        var setup = new object();
        var arm = f.Authority.BeginSetupArm(f.Cast, setup, 10_000);
        Assert.True(f.Authority.CompleteSetupArm(arm, setup, cancellation.Token));
        cancellation.Cancel();
        Assert.Throws<InvalidOperationException>(() =>
            f.Authority.BindConnection(f.Cast, arm, f.Socket, f.Tuple, default));
        var rearm = f.Authority.BeginSetupArm(f.Cast, setup, 10_000);
        Assert.False(f.Authority.CompleteSetupArm(rearm, setup, default));
    }
}
