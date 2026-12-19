using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Правило ресурса узкого коридора: одно окно на проезд, пересечение с активным окном
/// другого робота возвращает владельца, непересекающееся окно пропускается.
/// </summary>
public sealed class NarrowCorridorRulesTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Evaluate_OverlappingCorridorWindow_ReturnsOwner()
    {
        var resource = Guid.NewGuid();
        var active = new[]
        {
            Row("AGV-A", "ORD_A", resource, Start, Start.AddSeconds(60), TrafficResourceKind.NARROW_CORRIDOR),
        };
        var window = new ReservationWindow(
            resource,
            Start.AddSeconds(30),
            Start.AddSeconds(90),
            TrafficResourceKind.NARROW_CORRIDOR,
            Capacity: 1);

        var owner = ReservationRules.Evaluate(window, active, [], "AGV-B", "ORD_B");

        Assert.NotNull(owner);
        Assert.Equal("AGV-A", owner!.RobotId);
    }

    [Fact]
    public void Evaluate_NonOverlappingCorridorWindow_ReturnsNull()
    {
        var resource = Guid.NewGuid();
        var active = new[]
        {
            Row("AGV-A", "ORD_A", resource, Start, Start.AddSeconds(60), TrafficResourceKind.NARROW_CORRIDOR),
        };
        var window = new ReservationWindow(
            resource,
            Start.AddSeconds(90),
            Start.AddSeconds(120),
            TrafficResourceKind.NARROW_CORRIDOR,
            Capacity: 1);

        var owner = ReservationRules.Evaluate(window, active, [], "AGV-B", "ORD_B");

        Assert.Null(owner);
    }

    [Fact]
    public void Evaluate_OwnCorridorWindow_ReturnsNull()
    {
        var resource = Guid.NewGuid();
        var active = new[]
        {
            Row("AGV-A", "ORD_A", resource, Start, Start.AddSeconds(60), TrafficResourceKind.NARROW_CORRIDOR),
        };
        var window = new ReservationWindow(
            resource,
            Start.AddSeconds(10),
            Start.AddSeconds(30),
            TrafficResourceKind.NARROW_CORRIDOR,
            Capacity: 1);

        var owner = ReservationRules.Evaluate(window, active, [], "AGV-A", "ORD_A");

        Assert.Null(owner);
    }

    private static ReservationRecord Row(
        string robot,
        string order,
        Guid resource,
        DateTimeOffset start,
        DateTimeOffset end,
        TrafficResourceKind kind) =>
        new()
        {
            Id = Guid.NewGuid(),
            RobotId = robot,
            OrderId = order,
            MapVersionId = Guid.NewGuid(),
            ResourceId = resource,
            StartTime = start,
            EndTime = end,
            Kind = (short)kind,
            Status = (short)ReservationStatus.Reserved,
            CreatedAt = start,
            UpdatedAt = start,
        };
}
