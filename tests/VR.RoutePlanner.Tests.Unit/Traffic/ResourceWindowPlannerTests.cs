using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Безопасные интервалы: окно ресурса против активных резервов, сдвиг ожиданием
/// в безопасной точке и выбор обхода, если он дешевле ожидания.
/// </summary>
public sealed class ResourceWindowPlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IsFree_IgnoresNonActiveAndNonOverlappingReservations()
    {
        var resource = Resource(Guid.NewGuid(), Start, Start.AddSeconds(5), WaitNode());

        Assert.True(ResourceWindowPlanner.IsFree(resource, []));
        Assert.True(ResourceWindowPlanner.IsFree(
            resource,
            [Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Reserved, Start.AddSeconds(20), Start.AddSeconds(30))]));

        // Освобожденный резерв ресурс не держит.
        Assert.True(ResourceWindowPlanner.IsFree(
            resource,
            [Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Released, Start.AddSeconds(1), Start.AddSeconds(10))]));

        // RESERVED и OCCUPIED пересекаются с окном ресурса.
        Assert.False(ResourceWindowPlanner.IsFree(
            resource,
            [Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Reserved, Start.AddSeconds(1), Start.AddSeconds(10))]));
        Assert.False(ResourceWindowPlanner.IsFree(
            resource,
            [Reservation(resource.ResourceId, "AGV-2", ReservationStatus.Occupied, Start.AddSeconds(-10), Start.AddSeconds(0))]));
    }

    [Fact]
    public void Decide_ShiftsWindowToSafeWaitPoint()
    {
        var resource = Resource(Guid.NewGuid(), Start, Start.AddSeconds(5), WaitNode());

        var decision = Planner().Decide(
            resource,
            [Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Occupied, Start.AddSeconds(1), Start.AddSeconds(10))]);

        Assert.Equal(ResourceWindowOutcome.Wait, decision.Outcome);
        Assert.True(decision.Allowed);
        Assert.Equal("wa1", decision.WaitAtNodeCode);
        Assert.Equal("AGV-1", decision.BlockedByRobotId);

        // Окно [Start-2, Start+7] сдвигается за конец чужого резерва: 12 секунд ожидания.
        Assert.Equal(TimeSpan.FromSeconds(12), decision.Wait);

        var shifted = resource.WindowStart + decision.Wait;
        Assert.Equal(Start.AddSeconds(10), shifted);
        Assert.False(resource.Overlaps(shifted, shifted + resource.WindowLength));
    }

    [Fact]
    public void Decide_PrefersDetour_WhenDetourIsCheaperThanWait()
    {
        var resource = Resource(Guid.NewGuid(), Start, Start.AddSeconds(5), WaitNode());
        var active = new[]
        {
            Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Reserved, Start.AddSeconds(1), Start.AddSeconds(10)),
        };

        // Обход 3 с плюс порог 5 с дешевле ожидания 12 с.
        var decision = Planner(detourPenaltySeconds: 5).Decide(resource, active, detourSeconds: 3);

        Assert.Equal(ResourceWindowOutcome.Detour, decision.Outcome);
        Assert.True(decision.Allowed);
    }

    [Fact]
    public void Decide_Waits_WhenDetourIsMoreExpensiveThanWait()
    {
        var resource = Resource(Guid.NewGuid(), Start, Start.AddSeconds(5), WaitNode());
        var active = new[]
        {
            Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Reserved, Start.AddSeconds(1), Start.AddSeconds(10)),
        };

        var decision = Planner(detourPenaltySeconds: 5).Decide(resource, active, detourSeconds: 30);

        Assert.Equal(ResourceWindowOutcome.Wait, decision.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(12), decision.Wait);
    }

    [Fact]
    public void Decide_Blocked_WhenNoSafePointAndNoDetour()
    {
        var resource = Resource(Guid.NewGuid(), Start, Start.AddSeconds(5), waitPoint: null);

        var decision = Planner().Decide(
            resource,
            [Reservation(resource.ResourceId, "AGV-1", ReservationStatus.Occupied, Start.AddSeconds(1), Start.AddSeconds(10))]);

        Assert.Equal(ResourceWindowOutcome.Blocked, decision.Outcome);
        Assert.False(decision.Allowed);
        Assert.Equal("AGV-1", decision.BlockedByRobotId);
    }

    private static RouteTimeNode WaitNode() => new("wa1", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);

    private static RouteResourceTime Resource(
        Guid resourceId,
        DateTimeOffset arrival,
        DateTimeOffset departure,
        RouteTimeNode? waitPoint)
    {
        // Запас окна как в Routing:Reservation:HeadwaySeconds по умолчанию — 2 секунды.
        var headway = TimeSpan.FromSeconds(2);
        return new RouteResourceTime(
            resourceId,
            "801-wa1-wa2",
            IsNode: false,
            arrival,
            departure,
            arrival - headway,
            departure + headway,
            waitPoint);
    }

    private static ActiveReservation Reservation(
        Guid resourceId,
        string robotId,
        ReservationStatus status,
        DateTimeOffset start,
        DateTimeOffset end) =>
        new(resourceId, robotId, status, start, end);

    private static ResourceWindowPlanner Planner(double detourPenaltySeconds = 5) =>
        new(new SegmentOptions { DetourPenaltySeconds = detourPenaltySeconds });
}
