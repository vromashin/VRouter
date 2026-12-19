using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Tests.Unit.Support;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Детектор узких ребер и групп коридора на готовых ширинах ребер.
/// </summary>
public sealed class NarrowCorridorDetectorTests
{
    private static readonly Guid MapVersionId = Guid.Parse("5c1a2b3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    [Fact]
    public void Detect_Map801Fixture_GroupsNarrowEdgesAroundWa148()
    {
        var graph = Map801Fixture(out var edges);
        var widths = Widths(
            (edges["wa140-wa148"], 1.8),
            (edges["wa104-wa148"], 1.8),
            (edges["wa187-wa148"], 1.8),
            (edges["wa185-wa148"], 1.8),
            (edges["wa140-out"], 5.0),
            (edges["wa104-out"], 5.0),
            (edges["wa187-out"], 5.0),
            (edges["wa185-out"], 5.0));

        var groups = NarrowCorridorDetector.Detect(graph, widths, Options());

        var group = Assert.Single(groups);
        Assert.Equal("CORRIDOR:wa104", group.Code);
        Assert.Equal(
            new[]
            {
                "801-wa104-wa148",
                "801-wa140-wa148",
                "801-wa185-wa148",
                "801-wa187-wa148",
            },
            group.Edges.Select(edge => edge.EdgeId).ToArray());
        Assert.Equal(
            new[] { "wa104", "wa140", "wa148", "wa185", "wa187" },
            group.NodeIds.ToArray());
        Assert.Equal(
            new[] { "wa104", "wa140", "wa185", "wa187" },
            group.BoundaryNodeIds.ToArray());
    }

    [Fact]
    public void Detect_AllWide_ReturnsNoGroups()
    {
        var graph = Map801Fixture(out var edges);
        var widths = Widths(edges.Values
            .Select(edge => (edge, 5.0))
            .ToArray());

        var groups = NarrowCorridorDetector.Detect(graph, widths, Options());

        Assert.Empty(groups);
    }

    [Fact]
    public void Detect_UnknownAndDefaultWidths_ReturnsNoGroups()
    {
        var graph = Map801Fixture(out var edges);
        var widths = edges.Values
            .Select((edge, index) => index % 2 == 0
                ? new EdgeWidth(MapVersionId, edge.Id, 1.8, 1.0, 2, Domain.Traffic.WidthSource.Default, null)
                : new EdgeWidth(MapVersionId, edge.Id, 0.0, 1.0, 0, Domain.Traffic.WidthSource.Raster, null))
            .ToList();

        var groups = NarrowCorridorDetector.Detect(graph, widths, Options());

        Assert.Empty(groups);
    }

    [Fact]
    public void Detect_WideEdgeSplitsComponent()
    {
        var n1 = GraphFixtures.Node("n1", 0, 0);
        var n2 = GraphFixtures.Node("n2", 1, 0);
        var n3 = GraphFixtures.Node("n3", 2, 0);
        var n4 = GraphFixtures.Node("n4", 3, 0);
        var e12 = GraphFixtures.Edge(n1, n2, length: 1);
        var e23 = GraphFixtures.Edge(n2, n3, length: 1);
        var e34 = GraphFixtures.Edge(n3, n4, length: 1);
        var graph = GraphFixtures.Graph(new[] { n1, n2, n3, n4 }, new[] { e12, e23, e34 });
        var widths = Widths(
            (e12, 1.8),
            (e23, 5.0),
            (e34, 1.8));

        var groups = NarrowCorridorDetector.Detect(graph, widths, Options());

        Assert.Equal(2, groups.Count);
        Assert.Equal("CORRIDOR:n1", groups[0].Code);
        Assert.Equal(new[] { "801-n1-n2" }, groups[0].Edges.Select(edge => edge.EdgeId).ToArray());
        Assert.Equal(new[] { "n2" }, groups[0].BoundaryNodeIds.ToArray());

        Assert.Equal("CORRIDOR:n3", groups[1].Code);
        Assert.Equal(new[] { "801-n3-n4" }, groups[1].Edges.Select(edge => edge.EdgeId).ToArray());
        Assert.Equal(new[] { "n3" }, groups[1].BoundaryNodeIds.ToArray());
    }

    [Fact]
    public void IsNarrowWidth_UsesThresholdFromOptions()
    {
        var options = Options();

        Assert.Equal(2.6, NarrowCorridorDetector.NarrowWidthThresholdMeters(options), 6);
        Assert.True(NarrowCorridorDetector.IsNarrowWidth(2.59, options));
        Assert.False(NarrowCorridorDetector.IsNarrowWidth(2.6, options));
        Assert.False(NarrowCorridorDetector.IsNarrowWidth(2.61, options));
        Assert.False(NarrowCorridorDetector.IsNarrowWidth(null, options));
        Assert.False(NarrowCorridorDetector.IsNarrowWidth(0, options));
        Assert.False(NarrowCorridorDetector.IsNarrowWidth(double.NaN, options));
    }

    private static RoutePlannerOptions Options() => new()
    {
        InflationRadius = 0.4,
        Traffic = new TrafficOptions { SafetyFieldMeters = 1.8 },
    };

    private static IReadOnlyList<EdgeWidth> Widths(
        params (WarehouseEdge Edge, double Width)[] entries)
    {
        return entries
            .Select(item => new EdgeWidth(
                MapVersionId,
                item.Edge.Id,
                item.Width,
                2.0,
                2,
                Domain.Traffic.WidthSource.Manual,
                "fixture"))
            .ToList();
    }

    private static WarehouseGraph Map801Fixture(out Dictionary<string, WarehouseEdge> edges)
    {
        static WarehouseNode Node(string id, double x, double y) => GraphFixtures.Node(id, x, y);

        var wa148 = Node("wa148", 0, 0);
        var wa140 = Node("wa140", -10, 0);
        var wa104 = Node("wa104", 10, 0);
        var wa187 = Node("wa187", 0, 10);
        var wa185 = Node("wa185", 0, -10);
        var out140 = Node("out140", -20, 0);
        var out104 = Node("out104", 20, 0);
        var out187 = Node("out187", 0, 20);
        var out185 = Node("out185", 0, -20);

        var list = new[]
        {
            GraphFixtures.Edge(wa140, wa148, length: 10),
            GraphFixtures.Edge(wa104, wa148, length: 10),
            GraphFixtures.Edge(wa187, wa148, length: 10),
            GraphFixtures.Edge(wa185, wa148, length: 10),
            GraphFixtures.Edge(wa140, out140, length: 10),
            GraphFixtures.Edge(wa104, out104, length: 10),
            GraphFixtures.Edge(wa187, out187, length: 10),
            GraphFixtures.Edge(wa185, out185, length: 10),
        };

        var byKey = new Dictionary<string, WarehouseEdge>(StringComparer.Ordinal)
        {
            ["wa140-wa148"] = list[0],
            ["wa104-wa148"] = list[1],
            ["wa187-wa148"] = list[2],
            ["wa185-wa148"] = list[3],
            ["wa140-out"] = list[4],
            ["wa104-out"] = list[5],
            ["wa187-out"] = list[6],
            ["wa185-out"] = list[7],
        };

        edges = byKey;
        return GraphFixtures.Graph(
            new[] { wa148, wa140, wa104, wa187, wa185, out140, out104, out187, out185 },
            list);
    }
}
