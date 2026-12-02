using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Адаптер маршрута планера A* к временам ресурсов: в <see cref="PlannedRoute"/> нет кодов узлов,
/// поэтому они восстанавливаются по ребрам графа, как это делает <c>VdaOrderBuilder</c>.
///
/// Результат пригоден и для <see cref="SegmentRoutePlanner"/>, и для окон резервов: у каждого ребра
/// есть код VDA, ресурс ребра, узлы с ресурсами и типом, геометрия и угол поворота на входе.
/// </summary>
public static class PlannedRouteLegAdapter
{
    /// <summary>
    /// Превращает сегменты маршрута в ребра с узлами и ресурсами.
    /// </summary>
    /// <param name="route">Маршрут планера A*.</param>
    /// <param name="graph">Граф карты, по которому строился маршрут: источник кодов и типов узлов.</param>
    /// <param name="map">Разрешение ресурсов версии карты для профиля робота.</param>
    /// <returns>
    /// Ребра по порядку движения; пустой список для маршрута без движения либо <c>null</c>,
    /// если ребра или узла нет в графе (тогда времена ресурсов не считаются).
    /// </returns>
    public static IReadOnlyList<RouteTimeLeg>? TryBuild(
        PlannedRoute route,
        WarehouseGraph graph,
        ITrafficResourceMap map)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(map);

        if (route.Segments.Count == 0)
        {
            return [];
        }

        var edges = IndexEdges(graph);
        var legs = new List<RouteTimeLeg>(route.Segments.Count);

        WarehouseEdge? previous = null;
        var previousDirection = RouteEdgeDirection.Forward;

        foreach (var segment in route.Segments)
        {
            if (!edges.TryGetValue(segment.EdgeCode, out var edge))
            {
                return null;
            }

            var (fromKey, toKey) = segment.Direction == RouteEdgeDirection.Forward
                ? (edge.FromNodeId, edge.ToNodeId)
                : (edge.ToNodeId, edge.FromNodeId);

            if (!graph.Nodes.TryGetValue(fromKey, out var fromNode)
                || !graph.Nodes.TryGetValue(toKey, out var toNode))
            {
                return null;
            }

            // Поворот считается по геометрии траекторий ровно так же, как в RouteAssembler:
            // иначе время проезда в расчете не совпадет с ценой маршрута планера.
            var turnDegrees = previous is null
                ? 0
                : EdgeGeometry.TurnDegrees(previous, previousDirection, edge, segment.Direction);

            var edgeResourceId = segment.TrafficResourceId != Guid.Empty
                ? segment.TrafficResourceId
                : map.FindEdge(segment.EdgeCode, fromNode.NodeId)?.ResourceId ?? Guid.Empty;

            legs.Add(new RouteTimeLeg(
                segment.EdgeCode,
                edgeResourceId,
                Resource(fromNode, map),
                Resource(toNode, map),
                segment.LengthMeters,
                segment.ClearanceMeters,
                turnDegrees,
                WaitSeconds: 0));

            previous = edge;
            previousDirection = segment.Direction;
        }

        return legs;
    }

    /// <summary>Ребра графа по коду VDA: один код - одно ребро, как в плане заказа.</summary>
    private static Dictionary<string, WarehouseEdge> IndexEdges(WarehouseGraph graph)
    {
        var edges = new Dictionary<string, WarehouseEdge>(StringComparer.Ordinal);
        foreach (var list in graph.Edges.Values)
        {
            foreach (var edge in list)
            {
                edges.TryAdd(edge.EdgeId, edge);
            }
        }

        return edges;
    }

    /// <summary>Узел маршрута: код VDA, ресурс трафика и тип узла.</summary>
    private static RouteTimeNode Resource(WarehouseNode node, ITrafficResourceMap map) =>
        new(node.NodeId, map.FindNode(node.NodeId)?.ResourceId ?? Guid.Empty, node.NodeType);
}
