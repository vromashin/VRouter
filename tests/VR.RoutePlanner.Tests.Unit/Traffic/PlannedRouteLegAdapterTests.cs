using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Tests.Unit.Planning;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Адаптер маршрута A* к временам ресурсов этапа 4, шаг 3: коды узлов берутся из графа,
/// ресурсы узлов и ребер - из разрешения карты, времена считает <see cref="RouteTimelineCalculator"/>.
/// </summary>
public sealed class PlannedRouteLegAdapterTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Node0Resource = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Node1Resource = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Node2Resource = Guid.Parse("10000000-0000-0000-0000-000000000003");

    private static readonly Guid Edge0Resource = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Edge1Resource = Guid.Parse("20000000-0000-0000-0000-000000000002");

    [Fact]
    public void TryBuild_RouteFromPlanner_GivesNodesResourcesAndTurn()
    {
        var (graph, map, _) = Fixture();
        var route = Route(
            Segment("801-e0", RouteEdgeDirection.Forward, Edge0Resource),
            Segment("801-e1", RouteEdgeDirection.Forward, Edge1Resource));

        var legs = PlannedRouteLegAdapter.TryBuild(route, graph, map);

        Assert.NotNull(legs);
        Assert.Equal(2, legs.Count);

        var first = legs[0];
        Assert.Equal("801-e0", first.EdgeCode);
        Assert.Equal(Edge0Resource, first.EdgeResourceId);
        Assert.Equal("wa0", first.FromNode.NodeCode);
        Assert.Equal("wa1", first.ToNode.NodeCode);
        Assert.Equal(Node0Resource, first.FromNode.ResourceId);
        Assert.Equal(Node1Resource, first.ToNode.ResourceId);
        Assert.Equal("WAYPOINT", first.FromNode.NodeType);
        Assert.Equal(0, first.TurnDegrees);
        Assert.Equal(10, first.LengthMeters);

        // Второе ребро выходит из wa1 под 90 градусов к первому: поворот берется из геометрии.
        var second = legs[1];
        Assert.Equal("801-e1", second.EdgeCode);
        Assert.Equal(Edge1Resource, second.EdgeResourceId);
        Assert.Equal("wa1", second.FromNode.NodeCode);
        Assert.Equal("wa2", second.ToNode.NodeCode);
        Assert.Equal(90, second.TurnDegrees, 3);
    }

    [Fact]
    public void TryBuild_WithTimeline_GivesResourcesInArrivalOrder()
    {
        var (graph, map, _) = Fixture();
        var route = Route(
            Segment("801-e0", RouteEdgeDirection.Forward, Edge0Resource),
            Segment("801-e1", RouteEdgeDirection.Forward, Edge1Resource));

        var legs = PlannedRouteLegAdapter.TryBuild(route, graph, map);
        Assert.NotNull(legs);

        var timeline = new RouteTimelineCalculator(
                new EdgeCostCalculator(new Application.Configuration.CostOptions()),
                headwaySeconds: 2)
            .Calculate(legs, Start, hasLoad: false);

        // Узлы на стыке попадают в выдачу один раз: wa0, e0, wa1, e1, wa2.
        Assert.Equal(5, timeline.Entries.Count);
        var first = timeline.Find(Node0Resource);
        Assert.NotNull(first);
        Assert.True(first.IsNode);
        Assert.Equal(Start, first.Arrival);
        Assert.Equal(Edge0Resource, timeline.Entries.First(entry => !entry.IsNode).ResourceId);
        var last = timeline.Find(Node2Resource);
        Assert.NotNull(last);
        Assert.True(last.IsNode);
        Assert.True(timeline.Finish > Start);
        Assert.Equal(Edge0Resource, timeline.Find(Edge0Resource)!.ResourceId);

        // Окна не пересекаются внутри одного варианта маршрута: следующее прибытие позже предыдущего.
        for (var index = 1; index < timeline.Entries.Count; index++)
        {
            Assert.True(timeline.Entries[index].Arrival >= timeline.Entries[index - 1].Arrival);
        }
    }

    [Fact]
    public void TryBuild_BackwardSegment_SwapsNodes()
    {
        var (graph, map, _) = Fixture();
        var route = Route(Segment("801-e0", RouteEdgeDirection.Backward, Edge0Resource));

        var legs = PlannedRouteLegAdapter.TryBuild(route, graph, map);

        Assert.NotNull(legs);
        var leg = Assert.Single(legs);
        Assert.Equal("wa1", leg.FromNode.NodeCode);
        Assert.Equal("wa0", leg.ToNode.NodeCode);
    }

    [Fact]
    public void TryBuild_EdgeMissingInGraph_ReturnsNull()
    {
        var (graph, map, _) = Fixture();
        var route = Route(new RouteSegment(
            "801-unknown",
            RouteEdgeDirection.Forward,
            10,
            1,
            2,
            1,
            1,
            false,
            Edge0Resource,
            true));

        Assert.Null(PlannedRouteLegAdapter.TryBuild(route, graph, map));
    }

    [Fact]
    public void TryBuild_EmptyRoute_ReturnsEmptyList()
    {
        var (graph, map, _) = Fixture();

        var legs = PlannedRouteLegAdapter.TryBuild(Route(), graph, map);

        Assert.NotNull(legs);
        Assert.Empty(legs);
    }

    /// <summary>
    /// Граф из трех узлов <c>wa0-&gt;wa1-&gt;wa2</c> с поворотом 90 градусов и разрешение ресурсов
    /// для всех узлов и ребер.
    /// </summary>
    private static (WarehouseGraph Graph, FakeTrafficResourceMap Map, IReadOnlyList<WarehouseEdge> Edges) Fixture()
    {
        var nodes = new[]
        {
            Node("wa0", 0, 0),
            Node("wa1", 10, 0),
            Node("wa2", 10, 10),
        };

        var edges = new[]
        {
            Edge("801-e0", nodes[0], nodes[1]),
            Edge("801-e1", nodes[1], nodes[2]),
        };

        var map = new FakeTrafficResourceMap()
            .Node("wa0", Node0Resource)
            .Node("wa1", Node1Resource)
            .Node("wa2", Node2Resource)
            .Edge("801-e0", Edge0Resource, fromNodeId: "wa0")
            .Edge("801-e1", Edge1Resource, fromNodeId: "wa1");

        return (PlanningFixtures.Graph(nodes, edges), map, edges);
    }

    private static WarehouseNode Node(string code, double x, double y) => new(
        Guid.NewGuid(),
        code,
        Guid.Empty,
        x,
        y,
        0,
        null,
        null,
        "WAYPOINT",
        null,
        null,
        true);

    private static WarehouseEdge Edge(string code, WarehouseNode from, WarehouseNode to) => new(
        Guid.NewGuid(),
        code,
        from.Id,
        to.Id,
        Guid.Empty,
        10,
        1.0,
        true,
        null,
        null,
        null,
        null,
        true,
        new[] { new MapPoint(from.X, from.Y, null), new MapPoint(to.X, to.Y, null) },
        null,
        true);

    private static RouteSegment Segment(
        string code,
        RouteEdgeDirection direction,
        Guid resourceId) =>
        new(code, direction, 10, 1, 2, 1, 1, false, resourceId, true);

    private static PlannedRoute Route(params RouteSegment[] segments) =>
        new(segments, segments.Length * 10, segments.Length, segments.Length, 0, 2, false, null);
}
