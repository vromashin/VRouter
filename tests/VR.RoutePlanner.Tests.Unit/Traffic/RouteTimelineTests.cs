using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Расчет времени по маршруту: скорость по профилю, повороты, груз и окна с запасом HeadwaySeconds.
/// </summary>
public sealed class RouteTimelineTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Запас коридора выше верхней полосы: скорость равна ProfileTopSpeedMetersPerSecond.</summary>
    private const double WideClearance = 1.5;

    [Fact]
    public void Calculate_WithTurnsAndHeadway_BuildsArrivalDepartureAndWindows()
    {
        var wa1 = Node("wa1", SafeWaitPoint.WaypointNodeType);
        var wa2 = Node("wa2", SafeWaitPoint.WaypointNodeType);
        var wa3 = Node("wa3", SafeWaitPoint.WaypointNodeType);
        var firstEdge = Guid.NewGuid();
        var secondEdge = Guid.NewGuid();

        var timeline = Calculator().Calculate(
            [
                Leg("801-wa1-wa2", firstEdge, wa1, wa2, 10, turnDegrees: 0),
                Leg("801-wa2-wa3", secondEdge, wa2, wa3, 10, turnDegrees: 90),
            ],
            Start,
            hasLoad: false);

        // Первое ребро: 10 м со скоростью 2 м/с = 5 с. Второе: 5 с плюс поворот 90 градусов = 2 с.
        Assert.Equal(12.0, timeline.TotalSeconds, 3);
        Assert.Equal(Start.AddSeconds(12), timeline.Finish);

        var first = timeline.Find(firstEdge);
        Assert.NotNull(first);
        Assert.Equal(Start, first.Arrival);
        Assert.Equal(Start.AddSeconds(5), first.Departure);
        Assert.Equal(Start.AddSeconds(-2), first.WindowStart);
        Assert.Equal(Start.AddSeconds(7), first.WindowEnd);

        var second = timeline.Find(secondEdge);
        Assert.NotNull(second);
        Assert.Equal(Start.AddSeconds(5), second.Arrival);
        Assert.Equal(Start.AddSeconds(12), second.Departure);
        Assert.Equal(Start.AddSeconds(3), second.WindowStart);
        Assert.Equal(Start.AddSeconds(14), second.WindowEnd);

        // Узел на стыке ребер попадает в выдачу один раз, с прибытием и убытием.
        var junction = timeline.Find(wa2.ResourceId);
        Assert.NotNull(junction);
        Assert.Equal(Start.AddSeconds(5), junction.Arrival);
        Assert.Equal(Start.AddSeconds(5), junction.Departure);
        Assert.Equal(Start.AddSeconds(3), junction.WindowStart);
        Assert.Equal(Start.AddSeconds(7), junction.WindowEnd);

        Assert.Equal(5, timeline.Entries.Count);
    }

    [Fact]
    public void Calculate_WithLoad_AppliesLoadSpeedFactor()
    {
        var edge = Guid.NewGuid();
        var legs = new[]
        {
            Leg("801-wa1-wa2", edge, Node("wa1", SafeWaitPoint.WaypointNodeType), Node("wa2", SafeWaitPoint.WaypointNodeType), 20, turnDegrees: 0),
        };

        var empty = Calculator().Calculate(legs, Start, hasLoad: false);
        var loaded = Calculator().Calculate(legs, Start, hasLoad: true);

        // Скорость профиля 2 м/с, с грузом умножается на LoadSpeedFactor 0.7: 1.4 м/с.
        Assert.Equal(10.0, empty.TotalSeconds, 3);
        Assert.Equal(20 / 1.4, loaded.TotalSeconds, 3);
        Assert.True(loaded.TotalSeconds > empty.TotalSeconds);
    }

    [Fact]
    public void Calculate_WorkingNodeIsNotSafePoint_NoWait()
    {
        var edge = Guid.NewGuid();

        var timeline = Calculator().Calculate(
            [
                Leg(
                    "801-wa1-wa2",
                    edge,
                    Node("wa1", SafeWaitPoint.WorkingNodeType),
                    Node("wa2", SafeWaitPoint.ChargingNodeType),
                    10,
                    turnDegrees: 0,
                    waitSeconds: 4),
            ],
            Start,
            hasLoad: false);

        var edgeTime = timeline.Find(edge);
        Assert.NotNull(edgeTime);

        // Рабочий узел не безопасная точка: точка ожидания не назначается, ребро начинается сразу.
        Assert.Null(edgeTime.WaitPoint);
        Assert.Equal(Start, edgeTime.Arrival);
        Assert.Equal(Start.AddSeconds(5), edgeTime.Departure);
    }

    [Fact]
    public void Calculate_WaitInWaypoint_ShiftsDeparture()
    {
        var edge = Guid.NewGuid();

        var timeline = Calculator().Calculate(
            [
                Leg(
                    "801-wa1-wa2",
                    edge,
                    Node("wa1", SafeWaitPoint.WaypointNodeType),
                    Node("wa2", SafeWaitPoint.WaypointNodeType),
                    10,
                    turnDegrees: 0,
                    waitSeconds: 4),
            ],
            Start,
            hasLoad: false);

        var edgeTime = timeline.Find(edge);
        Assert.NotNull(edgeTime);
        Assert.Equal("wa1", edgeTime.WaitPoint?.NodeCode);
        Assert.Equal(Start.AddSeconds(4), edgeTime.Arrival);
        Assert.Equal(Start.AddSeconds(9), edgeTime.Departure);
    }

    private static RouteTimeNode Node(string code, string nodeType) =>
        new(code, Guid.NewGuid(), nodeType);

    private static RouteTimeLeg Leg(
        string edgeCode,
        Guid edgeResourceId,
        RouteTimeNode from,
        RouteTimeNode to,
        double lengthMeters,
        double turnDegrees,
        double waitSeconds = 0) =>
        new(edgeCode, edgeResourceId, from, to, lengthMeters, WideClearance, turnDegrees, waitSeconds);

    private static RouteTimelineCalculator Calculator() =>
        new(new EdgeCostCalculator(new CostOptions()), new ReservationOptions { HeadwaySeconds = 2 });
}
