using VR.RoutePlanner.Application.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Нарезка маршрута на участки этапа 4: граница участка ставится в безопасной точке ожидания
/// не раньше горизонта, а маршрут без безопасных точек остается одним участком.
/// </summary>
public sealed class RouteSegmentSplitTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Split_BeyondHorizon_CutsInSafePoint()
    {
        // 4 ребра по 10 с: горизонт 25 с пройден на третьем ребре, режем там.
        var segments = RouteSegmentSplitter.Split(
            Legs(Safe, Safe, Safe, Safe),
            Arrivals(0, 10, 20, 30, 40),
            horizonSeconds: 25,
            maxSegments: 50);

        Assert.Equal(2, segments.Count);
        Assert.Equal((0, 3), (segments[0].FirstNodeIndex, segments[0].LastNodeIndex));
        Assert.Equal((3, 4), (segments[1].FirstNodeIndex, segments[1].LastNodeIndex));
        Assert.Equal(0, segments[0].StartSeconds);
        Assert.Equal(30, segments[0].EndSeconds);
    }

    [Fact]
    public void Split_UnsafeNode_IsNotBoundary()
    {
        // Горизонт 15 с пройден уже на втором ребре, но узел там рабочий (ждать нельзя):
        // граница уходит в следующий безопасный узел.
        var segments = RouteSegmentSplitter.Split(
            Legs(Safe, Working, Safe, Safe),
            Arrivals(0, 10, 20, 30, 40),
            horizonSeconds: 15,
            maxSegments: 50);

        Assert.Equal(2, segments.Count);
        Assert.Equal(2, segments[0].LastNodeIndex);
        Assert.Equal(2, segments[1].FirstNodeIndex);
        Assert.DoesNotContain(segments, segment => segment.LastNodeIndex == 1 || segment.FirstNodeIndex == 1);
    }

    [Fact]
    public void Split_NoSafePoints_KeepsWholeRoute()
    {
        var segments = RouteSegmentSplitter.Split(
            Legs(Working, Working, Working, Working),
            Arrivals(0, 10, 20, 30, 40),
            horizonSeconds: 5,
            maxSegments: 50);

        var single = Assert.Single(segments);
        Assert.Equal((0, 4), (single.FirstNodeIndex, single.LastNodeIndex));
        Assert.Equal(1, single.Sequence);
    }

    [Fact]
    public void Split_SegmentLimit_LastSegmentTakesRestOfRoute()
    {
        var segments = RouteSegmentSplitter.Split(
            Legs(Safe, Safe, Safe, Safe),
            Arrivals(0, 10, 20, 30, 40),
            horizonSeconds: 5,
            maxSegments: 2);

        Assert.Equal(2, segments.Count);
        Assert.Equal((0, 1), (segments[0].FirstNodeIndex, segments[0].LastNodeIndex));
        Assert.Equal((1, 4), (segments[1].FirstNodeIndex, segments[1].LastNodeIndex));
    }

    [Fact]
    public void Split_EmptyRoute_NoSegments()
    {
        Assert.Empty(RouteSegmentSplitter.Split([], [Start], horizonSeconds: 25, maxSegments: 50));
    }

    [Fact]
    public void NodeArrivals_WaitIsAppliedOnlyInSafePoint()
    {
        var calculator = new RouteTimelineCalculator(
            new Application.Planning.EdgeCostCalculator(new Application.Configuration.CostOptions()),
            headwaySeconds: 2);

        var legs = new[]
        {
            Leg("801-e0", Safe, Working, waitSeconds: 5),
            Leg("801-e1", Working, Safe, waitSeconds: 7),
        };

        var withWait = calculator.NodeArrivals(legs, Start, hasLoad: false);
        var withoutWait = calculator.NodeArrivals(
            legs.Select(leg => leg with { WaitSeconds = 0 }).ToList(),
            Start,
            hasLoad: false);

        // Три узла на два ребра; ожидание учитывается только в безопасной точке (первый узел),
        // ожидание в рабочем узле игнорируется.
        Assert.Equal(3, withWait.Count);
        Assert.Equal(TimeSpan.FromSeconds(5), withWait[1] - withoutWait[1]);
        Assert.Equal(withoutWait[2] - withoutWait[1], withWait[2] - withWait[1]);
    }

    private const string Safe = SafeWaitPoint.WaypointNodeType;

    private const string Working = SafeWaitPoint.WorkingNodeType;

    private static IReadOnlyList<DateTimeOffset> Arrivals(params int[] seconds) =>
        seconds.Select(second => Start.AddSeconds(second)).ToList();

    private static IReadOnlyList<RouteTimeLeg> Legs(params string[] nodeTypes)
    {
        var legs = new List<RouteTimeLeg>();
        for (var index = 0; index < nodeTypes.Length; index++)
        {
            legs.Add(Leg(
                $"801-e{index}",
                nodeTypes[index],
                index == nodeTypes.Length - 1 ? Safe : nodeTypes[index + 1],
                waitSeconds: 0));
        }

        return legs;
    }

    private static RouteTimeLeg Leg(string edgeCode, string fromType, string toType, double waitSeconds) =>
        new(
            edgeCode,
            Guid.NewGuid(),
            new RouteTimeNode($"n{edgeCode}", Guid.NewGuid(), fromType),
            new RouteTimeNode($"n{edgeCode}-to", Guid.NewGuid(), toType),
            LengthMeters: 10,
            ClearanceMeters: 2,
            TurnDegrees: 0,
            WaitSeconds: waitSeconds);
}
