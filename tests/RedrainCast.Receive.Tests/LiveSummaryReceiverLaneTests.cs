using System.Globalization;
using System.Text.Json;
using RedrainCast.Protocol;
using RedrainCast.Receive.Core;
using Xunit;

namespace RedrainCast.Receive.Tests;

public sealed class LiveSummaryReceiverLaneTests
{
    private const string Nonce = "0123456789abcdef0123456789abcdef";
    private static readonly string OwnerToken = new('A', 64);
    private static readonly string AttachToken = new('b', 64);
    private static readonly LiveSummaryReceiverBinding Ready = new(43210, 1, 1, 1);

    private static LiveSummaryReceiverLane Negotiated()
    {
        var lane = new LiveSummaryReceiverLane();
        Assert.Equal(LiveSummaryProbeAdmission.Registered, lane.Register(Nonce, Ready, 0));
        var hello = JsonObject.Parse(JsonData.Bytes(JsonData.Object(("liveSummary",
            JsonData.Object(("version", 1), ("probeNonce", Nonce))))));
        Assert.Equal(Ready.Port, lane.CompleteHello(hello, Ready, 1));
        Assert.True(lane.CompleteAck(Ready, 2));
        return lane;
    }

    private static Packet Hello(long epoch) => Packet.Control(PacketType.Hello, 9,
        JsonData.Object(("role", "diagnostic-live"), ("version", 1), ("pairId", "pair"),
            ("captureEpoch", epoch.ToString(CultureInfo.InvariantCulture)), ("ownerToken", OwnerToken),
            ("attachToken", AttachToken), ("leaseMs", 60000)));

    private static JsonElement Attach(long epoch) => JsonObject.Parse(JsonData.Bytes(
        JsonData.Object(("v", 1), ("type", "ATTACH"), ("session", "9"), ("pairId", "pair"),
            ("captureEpoch", epoch.ToString(CultureInfo.InvariantCulture)),
            ("attachToken", AttachToken), ("leaseMs", 60000))));

    private static LiveSummaryReceiverLane.Reservation Reserve(LiveSummaryReceiverLane lane,
        LiveSummaryDiagnosticConnection connection, long epoch = 1, long now = 100)
    {
        Assert.Equal(LiveSummaryLaneAdmission.Reserved,
            lane.Reserve(Hello(epoch), OwnerToken, connection, Ready, now, out var reservation));
        Assert.NotNull(reservation);
        return reservation;
    }

    [Fact]
    public void WrongConnectionCannotMutateClockOrReleaseReservation()
    {
        var lane = Negotiated();
        var connection = new LiveSummaryDiagnosticConnection();
        var other = new LiveSummaryDiagnosticConnection();
        using var reservation = Reserve(lane, connection);
        Assert.Throws<ArgumentException>(() => reservation.TryAttach(other, Attach(1), Ready, 100000));
        Assert.Throws<ArgumentException>(() => reservation.CompleteReady(other, Ready, -100));
        Assert.Throws<ArgumentException>(() => reservation.IsCurrent(other, Ready, 100000));
        Assert.Throws<ArgumentException>(() => reservation.Expire(other, Ready, 100000));
        Assert.Throws<ArgumentException>(() => reservation.Fence(other));
        Assert.True(reservation.IsCurrent(connection, Ready, 101));
        Assert.True(reservation.TryAttach(connection, Attach(1), Ready, 102));
        Assert.True(reservation.CompleteReady(connection, Ready, 103));
        Assert.True(reservation.IsCurrent(connection, Ready, 104));
    }

    [Theory]
    [InlineData(false, 5100)]
    [InlineData(true, 60100)]
    public void DeadlineEqualityRetiresOnlyTheMatchingReservation(bool completeReady, long deadline)
    {
        var lane = Negotiated();
        var connection = new LiveSummaryDiagnosticConnection();
        using var reservation = Reserve(lane, connection);
        if (completeReady)
        {
            Assert.True(reservation.TryAttach(connection, Attach(1), Ready, 101));
            Assert.True(reservation.CompleteReady(connection, Ready, 102));
        }
        Assert.False(reservation.Expire(connection, Ready, deadline - 1));
        Assert.True(reservation.Expire(connection, Ready, deadline));
        Assert.False(reservation.IsCurrent(connection, Ready, deadline));
        using var successor = Reserve(lane, new LiveSummaryDiagnosticConnection(), 2, deadline);
    }

    [Fact]
    public void ExpiryChecksOnCurrentAndReadyReleaseTheWaitingSlot()
    {
        var lane = Negotiated();
        var connection = new LiveSummaryDiagnosticConnection();
        using var reservation = Reserve(lane, connection);
        Assert.True(reservation.TryAttach(connection, Attach(1), Ready, 101));
        Assert.False(reservation.CompleteReady(connection, Ready, 5100));
        Assert.False(reservation.IsCurrent(connection, Ready, 5100));
        using var successor = Reserve(lane, new LiveSummaryDiagnosticConnection(), 2, 5100);
    }

    [Fact]
    public void StaleCleanupCannotReleaseSuccessorOrAdvanceItsClock()
    {
        var lane = Negotiated();
        var connection = new LiveSummaryDiagnosticConnection();
        using var retired = Reserve(lane, connection);
        retired.Fence(connection);
        var nextConnection = new LiveSummaryDiagnosticConnection();
        using var successor = Reserve(lane, nextConnection, 2, 101);
        retired.Dispose();
        retired.Fence(connection);
        Assert.False(retired.Expire(connection, Ready, long.MaxValue));
        Assert.False(retired.IsCurrent(connection, Ready, long.MinValue));
        Assert.True(successor.TryAttach(nextConnection, Attach(2), Ready, 102));
        Assert.True(successor.CompleteReady(nextConnection, Ready, 103));
    }

    [Fact]
    public void ValidBusyEpochIsConsumedWithoutInvalidatingEarlierReservation()
    {
        var lane = Negotiated();
        var connection = new LiveSummaryDiagnosticConnection();
        using var reservation = Reserve(lane, connection);
        var contender = new LiveSummaryDiagnosticConnection();
        Assert.Equal(LiveSummaryLaneAdmission.Busy,
            lane.Reserve(Hello(2), OwnerToken, contender, Ready, 101, out var busy));
        Assert.Null(busy);
        Assert.True(reservation.TryAttach(connection, Attach(1), Ready, 102));
        Assert.True(reservation.CompleteReady(connection, Ready, 103));
        reservation.Dispose();
        Assert.Equal(LiveSummaryLaneAdmission.Protocol,
            lane.Reserve(Hello(2), OwnerToken, contender, Ready, 104, out var replay));
        Assert.Null(replay);
        using var successor = Reserve(lane, contender, 3, 105);
    }
}
