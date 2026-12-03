using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Детектор блокировок: граф ожиданий по отказам резервов и владельцам ресурсов.
/// </summary>
public sealed class TrafficDeadlockDetectorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Find_TwoRobotsWaitingForEachOther_ReturnsCycle()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var cycles = TrafficDeadlockDetector.Find(
            [
                Wait("98001", second, Start),
                Wait("98002", first, Start),
            ],
            [
                Reservation(first, "98001"),
                Reservation(second, "98002"),
            ]);

        var cycle = Assert.Single(cycles);
        Assert.Equal(["98001", "98002"], cycle.Robots.OrderBy(robot => robot).ToArray());
    }

    [Fact]
    public void Find_OneWayWait_ReturnsNothing()
    {
        var resource = Guid.NewGuid();

        var cycles = TrafficDeadlockDetector.Find(
            [Wait("98002", resource, Start)],
            [Reservation(resource, "98001")]);

        Assert.Empty(cycles);
    }

    [Fact]
    public void Find_ChainWithoutCycle_ReturnsNothing()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        // 98003 ждет 98002, 98002 ждет 98001, а 98001 никого не ждет.
        var cycles = TrafficDeadlockDetector.Find(
            [
                Wait("98003", second, Start),
                Wait("98002", first, Start),
            ],
            [
                Reservation(first, "98001"),
                Reservation(second, "98002"),
            ]);

        Assert.Empty(cycles);
    }

    [Fact]
    public void Find_ThreeRobotCycle_ReturnsAllParticipants()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();

        var cycles = TrafficDeadlockDetector.Find(
            [
                Wait("98001", second, Start),
                Wait("98002", third, Start),
                Wait("98003", first, Start),
            ],
            [
                Reservation(first, "98001"),
                Reservation(second, "98002"),
                Reservation(third, "98003"),
            ]);

        var cycle = Assert.Single(cycles);
        Assert.Equal(["98001", "98002", "98003"], cycle.Robots.OrderBy(robot => robot).ToArray());
    }

    [Fact]
    public void Find_OwnerFromReservations_WhenRefusalDidNotNameIt()
    {
        var resource = Guid.NewGuid();
        var other = Guid.NewGuid();

        // Отказ от очереди направления владельца не называет: он берется из активных резервов.
        var cycles = TrafficDeadlockDetector.Find(
            [
                Wait("98001", resource, Start),
                Wait("98002", other, Start),
            ],
            [
                Reservation(resource, "98002"),
                Reservation(other, "98001"),
            ]);

        Assert.Single(cycles);
    }

    [Fact]
    public void Find_IgnoredWhenResourceNoLongerHeld()
    {
        var resource = Guid.NewGuid();

        // Владелец неизвестен и ресурс уже освобожден: ожидание не образует ребро графа.
        var cycles = TrafficDeadlockDetector.Find(
            [
                Wait("98001", resource, Start),
                Wait("98002", resource, Start, owner: "98001"),
            ],
            []);

        Assert.Empty(cycles);
    }

    [Fact]
    public void HoldsEdge_TrueForEdgeReservation_FalseForNode()
    {
        var reservations = new[]
        {
            Reservation(Guid.NewGuid(), "98001"),
            Reservation(Guid.NewGuid(), "98002", TrafficResourceKind.PARALLEL),
        };

        Assert.False(TrafficDeadlockDetector.HoldsEdge("98001", reservations));
        Assert.True(TrafficDeadlockDetector.HoldsEdge("98002", reservations));
        Assert.False(TrafficDeadlockDetector.HoldsEdge("98003", reservations));
    }

    private static TrafficWait Wait(
        string robot,
        Guid resource,
        DateTimeOffset at,
        string? owner = null) =>
        new(robot, resource, owner, at, at);

    private static ActiveReservation Reservation(
        Guid resource,
        string robot,
        TrafficResourceKind kind = TrafficResourceKind.EXCLUSIVE) =>
        new(resource, robot, ReservationStatus.Reserved, Start, Start.AddMinutes(5), kind);
}
