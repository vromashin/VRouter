using System.Text.Json.Nodes;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Infrastructure.Mqtt;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Концы траекторий ребер совпадают с узлами заказа: у рабочего узла робот останавливается
/// на точке перед стеллажом, и кривая ребра не должна начинаться в узле карты.
///
/// Стенд: слот <c>wo-3-1</c> стоит в карте на <c>(8.48, 34.73)</c>, точка остановки —
/// <c>(7.005, 34.73)</c>. Ребро <c>801-wo-3-1-wa104</c> начиналось в узле карты, робот
/// ездил вперед-назад между точкой остановки и узлом.
/// </summary>
public sealed class VdaOrderTrajectoryAlignTests
{
    /// <summary>Слот карты: <c>wo-3-1</c> на <c>(8.48, 34.73)</c>, смещение 1.475 м по -X.</summary>
    private const double SlotX = 8.48;

    private const double SlotY = 34.73;

    private const double ApproachX = 6.93;

    private const double StopX = SlotX - WorkingNodeGeometry.WrkLength;

    [Fact]
    public void Build_EdgeLeavingShiftedWorkingNode_StartsAtOrderNodeCoordinates()
    {
        var (graph, _, leaving) = SlotGraphWithFarNode(out var planned);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(planned, graph));

        var slotNode = order["nodes"]![1]!;
        Assert.Equal("wo-3-1", slotNode["nodeId"]!.GetValue<string>());
        Assert.Equal(StopX, slotNode["nodePosition"]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(SlotY, slotNode["nodePosition"]!["y"]!.GetValue<double>(), 9);

        var edge = order["edges"]![1]!;
        Assert.Equal(leaving.EdgeId, edge["edgeId"]!.GetValue<string>());
        var points = edge["trajectory"]!["controlPoints"]!.AsArray();

        // Первая точка — координаты узла плана (точка остановки), а не узла карты.
        Assert.Equal(StopX, points[0]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(SlotY, points[0]!["y"]!.GetValue<double>(), 9);

        // Второй конец ведет к обычному узлу и не двигается.
        Assert.Equal(SlotX, points[^1]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(37.5, points[^1]!["y"]!.GetValue<double>(), 9);
    }

    [Fact]
    public void Build_EdgeEnteringShiftedWorkingNode_EndsAtOrderNodeCoordinates()
    {
        var (graph, entering, _) = SlotGraphWithFarNode(out var planned);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(planned, graph));

        var edge = order["edges"]![0]!;
        Assert.Equal(entering.EdgeId, edge["edgeId"]!.GetValue<string>());
        var points = edge["trajectory"]!["controlPoints"]!.AsArray();

        // Начало — обычный узел карты: без правок.
        Assert.Equal(ApproachX, points[0]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(SlotY, points[0]!["y"]!.GetValue<double>(), 9);

        // Конец — точка остановки узла плана.
        Assert.Equal(StopX, points[^1]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(SlotY, points[^1]!["y"]!.GetValue<double>(), 9);
    }

    [Fact]
    public void Build_EdgeBetweenWaypoints_KeepsMapControlPoints()
    {
        var (graph, edges) = OrderFixtures.LineGraph(storedBackwards: false);
        var route = OrderFixtures.Route(
        [
            (edges[0].EdgeId, RouteEdgeDirection.Forward),
            (edges[1].EdgeId, RouteEdgeDirection.Forward),
        ]);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(route, graph));

        // Узлы без смещения: контрольные точки остаются координатами карты.
        var first = order["edges"]![0]!["trajectory"]!["controlPoints"]!.AsArray();
        Assert.Equal([0.0, 0.0], [first[0]!["x"]!.GetValue<double>(), first[0]!["y"]!.GetValue<double>()]);
        Assert.Equal([2.0, 0.0], [first[^1]!["x"]!.GetValue<double>(), first[^1]!["y"]!.GetValue<double>()]);

        var second = order["edges"]![1]!["trajectory"]!["controlPoints"]!.AsArray();
        Assert.Equal([2.0, 0.0], [second[0]!["x"]!.GetValue<double>(), second[0]!["y"]!.GetValue<double>()]);
        Assert.Equal([4.0, 0.0], [second[^1]!["x"]!.GetValue<double>(), second[^1]!["y"]!.GetValue<double>()]);
    }

    [Fact]
    public void Build_CurvedEdgeLeavingShiftedWorkingNode_KeepsDegreeAndPointCount()
    {
        var (graph, _, _) = SlotGraphWithFarNode(out var planned, curvedLeavingEdge: true);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(planned, graph));

        var trajectory = order["edges"]![1]!["trajectory"]!;
        Assert.Equal(3, trajectory["degree"]!.GetValue<int>());
        Assert.Equal(8, trajectory["knotVector"]!.AsArray().Count);

        var points = trajectory["controlPoints"]!.AsArray();
        Assert.Equal(4, points.Count);
        Assert.Equal(StopX, points[0]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(SlotY, points[0]!["y"]!.GetValue<double>(), 9);
        Assert.Equal(1, points[0]!["weight"]!.GetValue<double>(), 6);

        // Внутренние точки и дальний конец кривой не меняются.
        Assert.Equal(8.6, points[1]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(35.6, points[1]!["y"]!.GetValue<double>(), 9);
        Assert.Equal(8.6, points[2]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(36.8, points[2]!["y"]!.GetValue<double>(), 9);
        Assert.Equal(SlotX, points[^1]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(37.5, points[^1]!["y"]!.GetValue<double>(), 9);
    }

    /// <summary>
    /// Граф стенда: подход <c>wa104</c> (6.93, 34.73) → слот <c>wo-3-1</c> (8.48, 34.73)
    /// → обычный узел <c>wa105</c> (8.48, 37.5). Маршрут идет через слот.
    /// </summary>
    /// <param name="planned">Маршрут по обоим ребрам.</param>
    /// <param name="curvedLeavingEdge">Задать ребру от слота кубическую траекторию карты.</param>
    private static (WarehouseGraph Graph, WarehouseEdge Entering, WarehouseEdge Leaving)
        SlotGraphWithFarNode(out PlannedRoute planned, bool curvedLeavingEdge = false)
    {
        var approach = OrderFixtures.Node("wa104", ApproachX, SlotY);
        var slot = OrderFixtures.Node("wo-3-1", SlotX, SlotY, "WORKING");
        var far = OrderFixtures.Node("wa105", SlotX, 37.5);

        var entering = OrderFixtures.Edge(approach, slot, "801-wa104-wo-3-1");
        var leaving = OrderFixtures.Edge(slot, far, "801-wo-3-1-wa105");
        if (curvedLeavingEdge)
        {
            leaving = leaving with { TrajectoryRaw = CurvedTrajectory };
        }

        planned = OrderFixtures.Route(
        [
            (entering.EdgeId, RouteEdgeDirection.Forward),
            (leaving.EdgeId, RouteEdgeDirection.Forward),
        ]);

        return (OrderFixtures.Graph([approach, slot, far], [entering, leaving]), entering, leaving);
    }

    /// <summary>Кубическая траектория от слота к <c>wa105</c>, как у ребер карты 801.</summary>
    private const string CurvedTrajectory =
        "{\"degree\":3.0,\"knotVector\":[0.0,0.0,0.0,0.0,1.0,1.0,1.0,1.0],\"controlPoints\":[" +
        "{\"x\":8.48,\"y\":34.73,\"weight\":1},{\"x\":8.6,\"y\":35.6,\"weight\":1}," +
        "{\"x\":8.6,\"y\":36.8,\"weight\":1},{\"x\":8.48,\"y\":37.5,\"weight\":1}]}";
}
