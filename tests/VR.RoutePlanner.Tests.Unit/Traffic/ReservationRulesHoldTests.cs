using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Правила резервов: стоянка стоящего робота проверяется только по своему ресурсу,
/// а для движущихся роботов стоянка соседа работает как обычная занятость.
/// </summary>
public sealed class ReservationRulesHoldTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid Node = Guid.NewGuid();
    private static readonly Guid Edge = Guid.NewGuid();
    private static readonly Guid NearNode = Guid.NewGuid();

    [Fact]
    public void Evaluate_HoldWindow_IgnoresMatrixNeighbour()
    {
        var neighbourHold = Row("98003", "HOLD:98003", NearNode, ReservationStatus.Reserved);
        var conflicts = new[]
        {
            new TrafficConflictRecord
            {
                Id = Guid.NewGuid(),
                FirstResourceId = Node,
                SecondResourceId = NearNode,
                Kind = (short)TrafficConflictKind.RotationZone,
            },
        };

        var blocked = ReservationRules.Evaluate(
            new ReservationWindow(Node, Start, Start.AddMinutes(30)),
            [neighbourHold],
            conflicts,
            "98002",
            "HOLD:98002");

        // Стоящий робот не разворачивается: сосед в зоне разворота не мешает закрепить место.
        Assert.Null(blocked);
    }

    [Fact]
    public void Evaluate_HoldWindow_SameResource_Blocked()
    {
        var other = Row("98003", "HOLD:98003", Node, ReservationStatus.Reserved);

        var blocked = ReservationRules.Evaluate(
            new ReservationWindow(Node, Start, Start.AddMinutes(30)),
            [other],
            [],
            "98002",
            "HOLD:98002");

        Assert.NotNull(blocked);
        Assert.Equal("98003", blocked!.RobotId);
    }

    [Fact]
    public void Evaluate_MovingWindow_HoldNeighbourBlocks()
    {
        var hold = Row("98003", "HOLD:98003", NearNode, ReservationStatus.Reserved);
        var conflicts = new[]
        {
            new TrafficConflictRecord
            {
                Id = Guid.NewGuid(),
                FirstResourceId = Edge,
                SecondResourceId = NearNode,
                Kind = (short)TrafficConflictKind.RotationZone,
            },
        };

        var blocked = ReservationRules.Evaluate(
            new ReservationWindow(Edge, Start, Start.AddMinutes(1), TrafficResourceKind.PARALLEL, 1, 1),
            [hold],
            conflicts,
            "98002",
            "TSK:ABC");

        // Движущийся робот уступает стоящему: тот держит зону разворота.
        Assert.NotNull(blocked);
        Assert.Equal("98003", blocked!.RobotId);
    }

    private static ReservationRecord Row(
        string robotId,
        string orderId,
        Guid resourceId,
        ReservationStatus status) =>
        new()
        {
            Id = Guid.NewGuid(),
            RobotId = robotId,
            OrderId = orderId,
            MapVersionId = Guid.NewGuid(),
            ResourceId = resourceId,
            StartTime = Start,
            EndTime = Start.AddHours(1),
            Status = (short)status,
            Kind = (short)TrafficResourceKind.EXCLUSIVE,
            CreatedAt = Start,
            UpdatedAt = Start,
        };
}
