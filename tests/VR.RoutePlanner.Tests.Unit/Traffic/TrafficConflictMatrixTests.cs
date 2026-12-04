using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Support;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Матрица конфликтов: встречные потоки на одном ребре, пересечение траекторий и узкие места.
/// </summary>
public sealed class TrafficConflictMatrixTests
{
    private static readonly Guid MapVersionId = Guid.Parse("6f1d1f60-9f4c-4a43-9c2a-0f0f3f0a1a01");

    [Fact]
    public void Build_DirectionalBidirectionalResource_GivesOppositeFlowsSelfPair()
    {
        var resourceId = Guid.NewGuid();
        var resources = new[]
        {
            Corridor(resourceId, TrafficResourceKind.DIRECTIONAL, hasOppositeDirections: true, Node(1), Line(0, 0, 4, 0)),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2);

        var conflict = Assert.Single(conflicts);
        Assert.Equal(TrafficConflictKind.OppositeFlows, conflict.Kind);
        Assert.Equal(resourceId, conflict.FirstResourceId);
        Assert.Equal(resourceId, conflict.SecondResourceId);
    }

    [Fact]
    public void Build_ParallelEdgesCloserThanSafetyField_GiveParallelProximity()
    {
        var resources = new[]
        {
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, false, Node(1), Line(0, 0, 4, 0)),
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, false, Node(2), Line(0, 1.42, 4, 1.42)),
        };

        // Рёбра не пересекаются, но лежат ближе защитного поля: роботы встанут в полях друг друга.
        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 0.9, rotationRadiusMeters: 0, safetyFieldMeters: 1.8);

        var conflict = Assert.Single(conflicts);
        Assert.Equal(TrafficConflictKind.ParallelProximity, conflict.Kind);
    }

    [Fact]
    public void Build_ParallelEdgesFartherThanSafetyField_NoParallelProximity()
    {
        var resources = new[]
        {
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, false, Node(1), Line(0, 0, 4, 0)),
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, false, Node(2), Line(0, 3.0, 4, 3.0)),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 0.9, rotationRadiusMeters: 0, safetyFieldMeters: 1.8);

        Assert.DoesNotContain(conflicts, item => item.Kind == TrafficConflictKind.ParallelProximity);
    }

    [Fact]
    public void Build_ParallelResourcesOnSharedNode_HaveNoConflict()
    {
        var node = Guid.NewGuid();
        var resources = new[]
        {
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, hasOppositeDirections: true, node, Line(0, 0, 4, 0)),
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, hasOppositeDirections: true, node, Line(0, 5, 4, 5)),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2);

        Assert.Empty(conflicts);
    }

    [Fact]
    public void Build_CrossingTrajectoriesOfParallelCorridors_GiveIntersection()
    {
        var resources = new[]
        {
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, hasOppositeDirections: false, Node(1), Line(0, 0, 4, 0)),
            Corridor(Guid.NewGuid(), TrafficResourceKind.PARALLEL, hasOppositeDirections: false, Node(2), Line(2, -2, 2, 2)),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2);

        var conflict = Assert.Single(conflicts);
        Assert.Equal(TrafficConflictKind.Intersection, conflict.Kind);
    }

    [Fact]
    public void Build_NarrowCorridorNearCrossroad_GivesNarrowSection()
    {
        var crossingId = Guid.NewGuid();
        var corridorId = Guid.NewGuid();
        var node = Guid.NewGuid();
        var resources = new[]
        {
            Corridor(corridorId, TrafficResourceKind.DIRECTIONAL, hasOppositeDirections: false, node, Line(0, 0, 4, 0)),
            new ClassifiedResource(
                crossingId,
                TrafficResourceKind.EXCLUSIVE,
                IsNodeResource: true,
                IsConflictPoint: true,
                HasOppositeDirections: false,
                new[] { node },
                Array.Empty<MapPoint>()),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2);

        var narrow = Assert.Single(conflicts, conflict => conflict.Kind == TrafficConflictKind.NarrowSection);
        Assert.Contains(crossingId, new[] { narrow.FirstResourceId, narrow.SecondResourceId });
        Assert.Contains(corridorId, new[] { narrow.FirstResourceId, narrow.SecondResourceId });
    }

    [Fact]
    public void Build_SameInput_GivesSameIdentifiers()
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var node = Guid.NewGuid();
        var resources = new[]
        {
            Corridor(firstId, TrafficResourceKind.DIRECTIONAL, hasOppositeDirections: true, node, Line(0, 0, 4, 0)),
            Corridor(secondId, TrafficResourceKind.DIRECTIONAL, hasOppositeDirections: true, node, Line(0, 0, 0, 4)),
        };

        var first = ConflictMatrix.Build(resources, MapVersionId, 1.2);
        var second = ConflictMatrix.Build(resources, MapVersionId, 1.2);

        Assert.Equal(first.Select(item => item.Id), second.Select(item => item.Id));
        Assert.Contains(first, item => item.Kind == TrafficConflictKind.OppositeFlows);
        Assert.Contains(first, item => item.Kind == TrafficConflictKind.NarrowSection);
    }

    [Fact]
    public void Build_EmptyMapVersionId_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ConflictMatrix.Build(Array.Empty<ClassifiedResource>(), Guid.Empty, 1.2));
    }

    [Fact]
    public void Build_NodePairsWithinRotationRadius_AreRotationZoneConflicts()
    {
        var first = Node(1);
        var second = Node(2);
        var far = Node(3);

        var resources = new[]
        {
            NodeResource(first, 0, 0),
            NodeResource(second, 0.8, 0),
            NodeResource(far, 5, 5),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2, rotationRadiusMeters: 1.2);

        var rotation = conflicts.Where(item => item.Kind == TrafficConflictKind.RotationZone).ToList();
        var pair = Assert.Single(rotation);
        Assert.Equal(new[] { first, second }.OrderBy(id => id), new[] { pair.FirstResourceId, pair.SecondResourceId }.OrderBy(id => id));
    }

    [Fact]
    public void Build_NodeNearEdgeWithinRotationRadius_IsRotationZoneConflict()
    {
        var node = Node(6);
        var edge = Node(7);

        var resources = new[]
        {
            NodeResource(node, 0, 0),
            new ClassifiedResource(
                edge,
                TrafficResourceKind.PARALLEL,
                IsNodeResource: false,
                IsConflictPoint: false,
                HasOppositeDirections: false,
                new[] { Node(8), Node(9) },
                Line(1, -2, 1, 2)),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2, rotationRadiusMeters: 1.2);

        // Узел в метре от траектории ребра: робот на ребре разворачивается и задевает стоящего на узле.
        Assert.Contains(conflicts, item =>
            item.Kind == TrafficConflictKind.RotationZone
            && (item.FirstResourceId == node || item.SecondResourceId == node)
            && (item.FirstResourceId == edge || item.SecondResourceId == edge));
    }

    [Fact]
    public void Build_NodeOwnEdge_IsNotRotationZoneConflict()
    {
        var node = Node(10);
        var edge = Node(11);

        var resources = new[]
        {
            NodeAt(node, Guid.NewGuid(), 0, 0),
            new ClassifiedResource(
                edge,
                TrafficResourceKind.PARALLEL,
                IsNodeResource: false,
                IsConflictPoint: false,
                HasOppositeDirections: false,
                new[] { Node(12) },
                Line(0, 0, 0, 2)),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2, rotationRadiusMeters: 1.2);

        // Свое ребро узла не дает зоны разворота: оно занимается эксклюзивно.
        var own = NodeAt(node, Node(12), 0, 0);
        var withOwn = ConflictMatrix.Build(
            [
                own,
                new ClassifiedResource(
                    edge,
                    TrafficResourceKind.PARALLEL,
                    IsNodeResource: false,
                    IsConflictPoint: false,
                    HasOppositeDirections: false,
                    new[] { Node(12) },
                    Line(0, 0, 0, 2)),
            ],
            MapVersionId,
            1.2,
            rotationRadiusMeters: 1.2);

        Assert.DoesNotContain(withOwn, item => item.Kind == TrafficConflictKind.RotationZone);
    }

    [Fact]
    public void Build_WithoutRotationRadius_NoRotationZoneConflicts()
    {
        var resources = new[]
        {
            NodeResource(Node(4), 0, 0),
            NodeResource(Node(5), 0.5, 0),
        };

        var conflicts = ConflictMatrix.Build(resources, MapVersionId, 1.2);

        Assert.DoesNotContain(conflicts, item => item.Kind == TrafficConflictKind.RotationZone);
    }

    private static ClassifiedResource NodeAt(Guid resourceId, Guid nodeId, double x, double y) =>
        new(
            resourceId,
            TrafficResourceKind.EXCLUSIVE,
            IsNodeResource: true,
            IsConflictPoint: false,
            HasOppositeDirections: false,
            new[] { nodeId },
            new[] { new MapPoint(x, y, null) });

    private static ClassifiedResource NodeResource(Guid resourceId, double x, double y) =>
        new(
            resourceId,
            TrafficResourceKind.EXCLUSIVE,
            IsNodeResource: true,
            IsConflictPoint: false,
            HasOppositeDirections: false,
            new[] { Guid.NewGuid() },
            new[] { new MapPoint(x, y, null) });

    private static ClassifiedResource Corridor(
        Guid resourceId,
        TrafficResourceKind kind,
        bool hasOppositeDirections,
        Guid nodeId,
        IReadOnlyList<MapPoint> points) =>
        new(
            resourceId,
            kind,
            IsNodeResource: false,
            IsConflictPoint: false,
            hasOppositeDirections,
            new[] { nodeId },
            points);

    private static Guid Node(byte discriminator) =>
        new(Enumerable.Repeat(discriminator, 16).ToArray());

    private static IReadOnlyList<MapPoint> Line(double fromX, double fromY, double toX, double toY)
    {
        // Траектория дискретизируется как в реальном графе: по точкам, а не только по концам.
        const double step = 0.5;
        var length = Math.Sqrt(((toX - fromX) * (toX - fromX)) + ((toY - fromY) * (toY - fromY)));
        var count = Math.Max(1, (int)Math.Ceiling(length / step));
        var points = new List<MapPoint>(count + 1);
        for (var i = 0; i <= count; i++)
        {
            var ratio = (double)i / count;
            points.Add(new MapPoint(fromX + ((toX - fromX) * ratio), fromY + ((toY - fromY) * ratio), null));
        }

        return points;
    }

    private static TrafficResourceBuilder CreateBuilder(Action<RoutePlannerOptions>? configure = null)
    {
        var options = new RoutePlannerOptions
        {
            WidthSource = WidthSource.Default,
            InflationRadius = 0.4,
            AgvProfiles = TestProfiles.Create(),
            DefaultAgvProfile = TestProfiles.Name,
        };
        configure?.Invoke(options);

        return new TrafficResourceBuilder(
            FakeMapRasterProvider.WithError(new InvalidOperationException("нет растра")),
            Options.Create(options),
            NullLogger<TrafficResourceBuilder>.Instance);
    }

    [Fact]
    public async Task BuildAsync_NarrowCorridor_MarksDirectionalAndWritesOppositeFlow()
    {
        var builder = CreateBuilder(options => options.DefaultCorridorWidth = 1.4);
        var graph = TwoNodeGraph();

        var set = Assert.Single(await builder.BuildAsync(graph, MapVersionId));

        var resource = Assert.Single(set.Resources, item => item.ResourceType == TrafficResourceType.DIRECTIONAL);
        Assert.Equal(1, resource.Capacity);

        // Одна строка на пару (ребро, профиль): встречное направление задаётся планом заказа.
        var forward = Assert.Single(set.ResourceEdges);
        Assert.Equal(TrafficDirections.Forward, forward.Direction);
        Assert.Equal(TrafficResourceKind.DIRECTIONAL, forward.Kind);
        Assert.Null(forward.ClearanceMeters);
        Assert.Equal("wa145", forward.WaitPointNodeId);
        Assert.Equal(0.0, forward.AxisDirection!.Value, 3);

        var opposite = Assert.Single(
            set.TrafficConflicts!,
            conflict => conflict.Kind == TrafficConflictKind.OppositeFlows);
        Assert.Equal(resource.Id, opposite.FirstResourceId);
        Assert.Equal(resource.Id, opposite.SecondResourceId);
    }

    [Fact]
    public async Task BuildAsync_NodeLinks_AreExclusiveWithWaitPoint()
    {
        var builder = CreateBuilder();
        var graph = TwoNodeGraph();

        var set = Assert.Single(await builder.BuildAsync(graph, MapVersionId));

        var nodeLinks = set.ResourceNodes;
        Assert.Equal(2, nodeLinks.Count);
        Assert.All(nodeLinks, link =>
        {
            Assert.Equal(TrafficResourceKind.EXCLUSIVE, link.Kind);
            Assert.Equal(1, link.Capacity);
            Assert.False(string.IsNullOrWhiteSpace(link.WaitPointNodeId));
        });
        Assert.Contains(nodeLinks, link => link.WaitPointNodeId == "wa145");
        Assert.Contains(nodeLinks, link => link.WaitPointNodeId == "wa146");
    }

    [Fact]
    public async Task BuildAsync_Crossroad_IsConflictPointInMatrix()
    {
        var builder = CreateBuilder();
        var center = GraphFixtures.Node("wa200", 1.0, 1.0);
        var left = GraphFixtures.Node("wa201", 0.0, 1.0);
        var right = GraphFixtures.Node("wa202", 2.0, 1.0);
        var top = GraphFixtures.Node("wa203", 1.0, 2.0);
        var graph = GraphFixtures.Graph(
            new[] { center, left, right, top },
            new[]
            {
                GraphFixtures.Edge(center, left, length: 1.0),
                GraphFixtures.Edge(center, right, length: 1.0),
                GraphFixtures.Edge(center, top, length: 1.0),
            });

        var set = Assert.Single(await builder.BuildAsync(graph, MapVersionId));

        var crossing = Assert.Single(set.Resources, item => item.ResourceType == TrafficResourceType.CONFLICT_ZONE);
        Assert.Contains(set.ResourceNodes, link => link.TrafficResourceId == crossing.Id
            && link.Kind == TrafficResourceKind.EXCLUSIVE
            && link.Capacity == 1);

        var narrow = set.TrafficConflicts!
            .Where(conflict => conflict.Kind == TrafficConflictKind.NarrowSection)
            .ToList();
        Assert.NotEmpty(narrow);

        // Перекрёсток конфликтует с каждым входящим в него коридором: узкое место на общем узле.
        var withCrossing = narrow
            .Where(conflict => conflict.FirstResourceId == crossing.Id || conflict.SecondResourceId == crossing.Id)
            .ToList();
        Assert.Equal(3, withCrossing.Count);
    }

    [Fact]
    public async Task BuildAsync_SameMapVersion_UsesCacheUntilInvalidated()
    {
        var builder = CreateBuilder();
        var graph = TwoNodeGraph();
        var edge = Assert.Single(graph.Edges.Values.SelectMany(items => items).DistinctBy(item => item.Id));
        var widths = new[]
        {
            new EdgeWidth(MapVersionId, edge.Id, 2.0, 1.0, 2, WidthSource.Default, null),
        };

        var first = await builder.BuildAsync(graph, widths, MapVersionId);
        var second = await builder.BuildAsync(graph, widths, MapVersionId);

        Assert.Same(first, second);

        builder.InvalidateCache(MapVersionId);
        var third = await builder.BuildAsync(graph, widths, MapVersionId);

        Assert.NotSame(first, third);
        Assert.Equal(
            first.SelectMany(set => set.Resources).Select(resource => resource.Code),
            third.SelectMany(set => set.Resources).Select(resource => resource.Code));
    }

    private static WarehouseGraph TwoNodeGraph()
    {
        var first = GraphFixtures.Node("wa145", 0.0, 1.0);
        var second = GraphFixtures.Node("wa146", 1.0, 1.0);
        var edge = GraphFixtures.Edge(first, second, bidirectional: true, length: 1.0);

        return GraphFixtures.Graph(new[] { first, second }, new[] { edge });
    }
}
