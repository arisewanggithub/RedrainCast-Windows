using System.Reflection;
using RedrainCast.Protocol;
using Xunit;

namespace RedrainCast.Tests;

public sealed class DirectTelemetryObserverTests
{
    [Fact]
    public void FullQueueRejectsWithoutEvictionAndRetainsExactAcceptedOrder()
    {
        var observer = new DirectTelemetryObserver();
        for (var index = 1; index <= DirectTelemetryObserver.Capacity; index++)
            Assert.True(observer.TryWrite(Read(index)));
        Assert.False(observer.TryWrite(Read(257)));
        Assert.Equal(1, observer.DroppedCount);
        Assert.Equal(0, observer.RejectedAfterRetireCount);
        Assert.Equal(0, observer.InvalidObservationCount);
        for (var index = 1; index <= DirectTelemetryObserver.Capacity; index++)
        {
            Assert.True(observer.TryRead(out var item));
            Assert.Equal(index, item.ConnectionOrdinal);
        }
        Assert.False(observer.TryRead(out _));
        Assert.True(observer.TryWrite(Read(258)));
    }

    [Fact]
    public void RetirementSealsQueueButDoesNotFreezeDropCounters()
    {
        var observer = new DirectTelemetryObserver();
        Assert.True(observer.TryWrite(Read()));
        observer.Retire();
        observer.Retire();
        Assert.False(observer.RetiredAndDrained);
        Assert.True(observer.TryRead(out _));
        Assert.True(observer.RetiredAndDrained);
        Assert.False(observer.TryWrite(Read()));
        Assert.True(observer.RetiredAndDrained);
        Assert.False(observer.TryRead(out _));
        Assert.Equal(1, observer.DroppedCount);
        Assert.Equal(1, observer.RejectedAfterRetireCount);
    }

    [Fact]
    public async Task ConcurrentEnqueueAndRetirementAccountForEveryAttemptAfterProducerJoin()
    {
        var observer = new DirectTelemetryObserver();
        const int attempts = 2048;
        var accepted = 0;
        var writers = Enumerable.Range(1, attempts).Select(index => Task.Run(() =>
        {
            if (observer.TryWrite(Read(index))) Interlocked.Increment(ref accepted);
        })).ToArray();
        var retirement = Task.Run(observer.Retire);
        await Task.WhenAll(writers.Append(retirement));
        var drained = 0;
        while (observer.TryRead(out _)) drained++;
        Assert.True(observer.RetiredAndDrained);
        Assert.Equal(accepted, drained);
        Assert.InRange(drained, 0, DirectTelemetryObserver.Capacity);
        Assert.Equal(attempts, accepted + observer.DroppedCount);
        Assert.InRange(observer.RejectedAfterRetireCount, 0, observer.DroppedCount);
        Assert.Equal(0, observer.InvalidObservationCount);
        Assert.False(observer.TryWrite(Read()));
        Assert.False(observer.TryRead(out _));
    }

    [Fact]
    public void SaturatingCountersNeverWrapAndExposeAttemptedOverflow()
    {
        var observer = new DirectTelemetryObserver();
        SetCounter(observer, "droppedCount", long.MaxValue - 1);
        SetCounter(observer, "invalidObservationCount", long.MaxValue - 1);
        Assert.False(observer.TryWrite(default));
        Assert.False(observer.CountSaturated);
        Assert.False(observer.TryWrite(default));
        Assert.True(observer.CountSaturated);
        Assert.Equal(long.MaxValue, observer.DroppedCount);
        Assert.Equal(long.MaxValue, observer.InvalidObservationCount);
        SetCounter(observer, "rejectedAfterRetireCount", long.MaxValue);
        observer.Retire();
        Assert.False(observer.TryWrite(Read()));
        Assert.Equal(long.MaxValue, observer.RejectedAfterRetireCount);
        Assert.Equal(long.MaxValue, observer.DroppedCount);
    }

    [Fact]
    public void UninspectedReadCannotSmugglePayloadFactsOrClaimConsumption()
    {
        var observer = new DirectTelemetryObserver();
        var read = Read();
        Assert.True(observer.TryWrite(read));
        Assert.False(observer.TryWrite(read with { Status = Status() }));
        Assert.False(observer.TryWrite(read with { Phase = DirectTelemetryPhase.Consumed }));
        Assert.False(observer.TryWrite(read with { Direction = DirectTelemetryDirection.Outbound }));
        Assert.Equal(3, observer.DroppedCount);
        Assert.Equal(3, observer.InvalidObservationCount);
        Assert.True(observer.TryRead(out var actual));
        Assert.Equal(read, actual);
        Assert.False(observer.TryRead(out _));
    }

    [Fact]
    public void LocalWriteAndValidatedReceiveHaveDistinctProvenance()
    {
        var observer = new DirectTelemetryObserver();
        var received = ValidatedStatus();
        var written = received with
        {
            Direction = DirectTelemetryDirection.Outbound,
            Phase = DirectTelemetryPhase.WriteCompleted,
            Provenance = DirectTelemetryProvenance.LocalGeneratedValidated
        };
        Assert.True(observer.TryWrite(received));
        Assert.True(observer.TryWrite(written));
        Assert.False(observer.TryWrite(written with { Provenance = DirectTelemetryProvenance.ReceivedValidated }));
        Assert.False(observer.TryWrite(received with { Phase = DirectTelemetryPhase.WriteCompleted }));
    }

    [Fact]
    public void InvalidValidationRetainsOnlyControlledIssueAndActualRejectIsNotError()
    {
        var observer = new DirectTelemetryObserver();
        var invalid = Read() with
        {
            Phase = DirectTelemetryPhase.Validated,
            Validation = DirectTelemetryValidation.Invalid,
            Issue = DirectTelemetryIssue.Unnegotiated
        };
        Assert.True(observer.TryWrite(invalid));
        Assert.False(observer.TryWrite(invalid with { Issue = DirectTelemetryIssue.None }));
        Assert.False(observer.TryWrite(invalid with { Status = Status() }));
        var reject = Read() with
        {
            Stage = DirectTelemetryStage.Terminal,
            ControlType = DirectTelemetryControlType.Reject
        };
        Assert.True(observer.TryWrite(reject));
        Assert.False(observer.TryWrite(reject with { Stage = DirectTelemetryStage.SessionAccept }));
        Assert.True(observer.TryRead(out _));
        Assert.True(observer.TryRead(out var actual));
        Assert.Equal(DirectTelemetryControlType.Reject, actual.ControlType);
        Assert.NotEqual(DirectTelemetryControlType.Error, actual.ControlType);
    }

    [Fact]
    public void CapabilityAbsenceUnsupportedVersionParametersAndSelectionStayDistinct()
    {
        var observer = new DirectTelemetryObserver();
        var supported = new DirectTelemetryCapabilitySnapshot(
            DirectTelemetryCapabilityOutcome.Supported, Number(2), Number(1000), Number(8192),
            DirectTelemetryJsonKind.Object, false);
        var absent = new DirectTelemetryCapabilitySnapshot(
            DirectTelemetryCapabilityOutcome.Absent, default, default, default,
            DirectTelemetryJsonKind.Missing, null);
        var unsupportedVersion = supported with
        {
            Outcome = DirectTelemetryCapabilityOutcome.UnsupportedVersion, Version = Number(3), Selected = null
        };
        var unsupportedParameters = supported with
        {
            Outcome = DirectTelemetryCapabilityOutcome.UnsupportedParameters, IntervalMs = Number(2000)
        };
        foreach (var snapshot in new[] { supported, absent, unsupportedVersion, unsupportedParameters })
            Assert.True(observer.TryWrite(Capability(snapshot)));
        Assert.False(observer.TryWrite(Capability(absent with { ContainerKind = DirectTelemetryJsonKind.Null })));
        Assert.False(observer.TryWrite(Capability(absent with { Selected = true })));
        Assert.False(observer.TryWrite(Capability(unsupportedVersion with { Selected = true })));
        Assert.False(observer.TryWrite(Capability(supported with { IntervalMs = Number(2000) })));
        Assert.False(observer.TryWrite(Capability(supported with { Version = Number(-1) })));
    }

    [Fact]
    public void TerminalMissingNullAndValidFieldsAreIndependentWithoutInventedValues()
    {
        var observer = new DirectTelemetryObserver();
        var missing = new DirectTelemetryField<long>(
            DirectTelemetryFieldState.Absent, DirectTelemetryJsonKind.Missing, null);
        var explicitNull = new DirectTelemetryField<long>(
            DirectTelemetryFieldState.Null, DirectTelemetryJsonKind.Null, null);
        var sequence = new DirectTelemetryField<long>(
            DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.String, long.MaxValue);
        var cleanup = new DirectTelemetryField<bool>(
            DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Boolean, false);
        var value = ValidatedStatus() with
        {
            Stage = DirectTelemetryStage.Terminal, ControlType = DirectTelemetryControlType.Stop,
            Status = null, Terminal = new(missing, default, default)
        };
        Assert.True(observer.TryWrite(value));
        Assert.True(observer.TryWrite(value with { Terminal = new(explicitNull, cleanup, default) }));
        Assert.True(observer.TryWrite(value with { Terminal = new(sequence, cleanup, default) }));
        Assert.False(observer.TryWrite(value with
        {
            Terminal = new(sequence with { Value = 0 }, cleanup, default)
        }));
        Assert.False(observer.TryWrite(value with
        {
            Terminal = new(explicitNull with { Value = 1 }, cleanup, default)
        }));
        Assert.False(observer.TryWrite(value with
        {
            Terminal = new(sequence, cleanup, new(DirectTelemetryFieldState.Value,
                DirectTelemetryJsonKind.String, TelemetryFinalSkipReason.WriteSkipped))
        }));
        Assert.True(observer.TryRead(out var absent));
        Assert.True(observer.TryRead(out var nullValue));
        Assert.NotEqual(absent.Terminal, nullValue.Terminal);
    }

    [Fact]
    public void InvalidFieldsRetainKindButNeverAnUntrustedValue()
    {
        var observer = new DirectTelemetryObserver();
        var field = new DirectTelemetryField<long>(
            DirectTelemetryFieldState.Invalid, DirectTelemetryJsonKind.Number, null);
        var value = ValidatedStatus() with
        {
            Stage = DirectTelemetryStage.Terminal, ControlType = DirectTelemetryControlType.Stop,
            Status = null, Terminal = new(field, default, default)
        };
        Assert.True(observer.TryWrite(value));
        Assert.False(observer.TryWrite(value with { Terminal = new(field with { Value = 42 }, default, default) }));
    }

    [Fact]
    public void InvalidNumericBoundsAndUnknownEnumsAreExplicitlyAccountedWithoutAdmission()
    {
        var observer = new DirectTelemetryObserver();
        var valid = ValidatedStatus();
        var invalid = new[]
        {
            valid with { ConnectionOrdinal = 0 },
            valid with { LocalAtNs = -1 },
            valid with { LocalEndpoint = (TelemetryEndpoint)42 },
            valid with { Stage = (DirectTelemetryStage)42 },
            valid with { Issue = (DirectTelemetryIssue)42 },
            valid with { Status = Status() with { Sequence = 0 } },
            valid with { Status = Status() with { Version = 3 } },
            valid with { Status = Status() with { AtNs = -1 } },
            valid with { Status = Status() with { Dropped = -1 } },
            valid with { Status = Status() with { CurrentRows = 65 } },
            valid with { Status = Status() with { EventsRows = -1 } }
        };
        foreach (var value in invalid) Assert.False(observer.TryWrite(value));
        Assert.Equal(invalid.Length, observer.InvalidObservationCount);
        Assert.Equal(invalid.Length, observer.DroppedCount);
        Assert.False(observer.TryRead(out _));
        Assert.True(observer.TryWrite(valid with
        {
            Status = Status() with { Sequence = long.MaxValue, Dropped = long.MaxValue, EventsRows = 64 }
        }));
    }

    private static DirectTelemetryObservation Read(long ordinal = 1) => new(
        TelemetryEndpoint.Sender, ordinal, 0, DirectTelemetryStage.Status,
        DirectTelemetryDirection.Inbound, DirectTelemetryPhase.ReadCompleted,
        DirectTelemetryProvenance.UninspectedWire, DirectTelemetryControlType.Status,
        DirectTelemetryValidation.Uninspected, DirectTelemetryIssue.None);

    private static DirectTelemetryStatusSnapshot Status() => new(2, 1, 0, false, 0, 0, 0, 0, 0, 0, false, false);

    private static DirectTelemetryObservation ValidatedStatus() => Read() with
    {
        Phase = DirectTelemetryPhase.Validated,
        Provenance = DirectTelemetryProvenance.ReceivedValidated,
        Validation = DirectTelemetryValidation.Valid,
        Status = Status()
    };

    private static DirectTelemetryObservation Capability(DirectTelemetryCapabilitySnapshot capability) =>
        ValidatedStatus() with
        {
            Stage = DirectTelemetryStage.HelloOffer, ControlType = DirectTelemetryControlType.Hello,
            Status = null, Capability = capability
        };

    private static DirectTelemetryField<int> Number(int value) =>
        new(DirectTelemetryFieldState.Value, DirectTelemetryJsonKind.Number, value);

    private static void SetCounter(DirectTelemetryObserver observer, string name, long value) =>
        typeof(DirectTelemetryObserver).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(observer, value);
}
