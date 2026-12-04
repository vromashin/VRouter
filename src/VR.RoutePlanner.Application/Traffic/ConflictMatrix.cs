using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Матрица конфликтов: для каждой пары соседних ресурсов определяет, конфликтуют ли они
/// встречными потоками, пересечением траекторий или узким местом.
/// Расчёт детерминированный: результат зависит только от геометрии и классификации ресурсов.
/// </summary>
public static class ConflictMatrix
{
    /// <summary>
    /// Строит матрицу конфликтов по классифицированным ресурсам одного профиля.
    /// </summary>
    /// <param name="resources">Ресурсы профиля с классификацией, узлами и точками траекторий.</param>
    /// <param name="mapVersionId">Идентификатор версии карты: входит в детерминированный идентификатор строки.</param>
    /// <param name="robotWidthMeters">Ширина робота: порог пересечения траекторий.</param>
    /// <param name="rotationRadiusMeters">Радиус разворота на месте: пары узлов ближе него конфликтуют.</param>
    /// <returns>Конфликты, упорядоченные по паре ресурсов и виду.</returns>
    public static IReadOnlyList<TrafficConflict> Build(
        IReadOnlyList<ClassifiedResource> resources,
        Guid mapVersionId,
        double robotWidthMeters,
        double rotationRadiusMeters = 0)
    {
        ArgumentNullException.ThrowIfNull(resources);

        if (mapVersionId == Guid.Empty)
        {
            throw new InvalidOperationException("Для матрицы конфликтов нужен идентификатор версии карты.");
        }

        if (robotWidthMeters <= 0)
        {
            throw new InvalidOperationException($"Ширина робота должна быть больше нуля, получено {robotWidthMeters}.");
        }

        var found = new HashSet<(Guid First, Guid Second, TrafficConflictKind Kind)>();

        // Встречные потоки: направленный ресурс с движением в обе стороны конфликтует сам с собой.
        foreach (var resource in resources)
        {
            if (resource.Kind == TrafficResourceKind.DIRECTIONAL && resource.HasOppositeDirections)
            {
                found.Add((resource.ResourceId, resource.ResourceId, TrafficConflictKind.OppositeFlows));
            }
        }

        AddSharedNodeConflicts(resources, found);
        AddIntersectionConflicts(resources, robotWidthMeters, found);
        AddCorridorChainConflicts(resources, found);
        AddRotationZoneConflicts(resources, rotationRadiusMeters, found);

        return found
            .OrderBy(item => item.First)
            .ThenBy(item => item.Second)
            .ThenBy(item => (int)item.Kind)
            .Select(item => new TrafficConflict(
                ConflictId(mapVersionId, item.First, item.Second, item.Kind),
                item.First,
                item.Second,
                item.Kind))
            .ToList();
    }

    /// <summary>
    /// Детерминированный идентификатор строки матрицы конфликтов.
    /// </summary>
    private static Guid ConflictId(Guid mapVersionId, Guid first, Guid second, TrafficConflictKind kind) =>
        DeterministicId.FromString(
            mapVersionId,
            $"CONFLICT-{(int)kind}-{first:N}-{second:N}");

    /// <summary>
    /// Пары «узел ↔ узел» и «узел ↔ ребро» ближе радиуса разворота: робот заметает круг
    /// и задевает соседа. Ребра, у которых узел является собственным концом, не учитываются:
    /// они и так занимаются эксклюзивно, а расстояние до них нулевое.
    /// </summary>
    /// <param name="resources">Ресурсы профиля: узловые с точкой центра и реберные с траекторией.</param>
    /// <param name="rotationRadiusMeters">Радиус разворота; ноль отключает проверку.</param>
    /// <param name="found">Накопитель пар конфликтов.</param>
    private static void AddRotationZoneConflicts(
        IReadOnlyList<ClassifiedResource> resources,
        double rotationRadiusMeters,
        HashSet<(Guid, Guid, TrafficConflictKind)> found)
    {
        if (rotationRadiusMeters <= 0)
        {
            return;
        }

        var nodes = resources
            .Where(resource => resource.IsNodeResource && resource.Points.Count > 0)
            .Select(resource => (resource.ResourceId, resource.NodeIds, Point: resource.Points[0]))
            .OrderBy(item => item.ResourceId)
            .ToList();

        var edges = resources
            .Where(resource => !resource.IsNodeResource && resource.Points.Count > 0)
            .Select(resource => (resource.ResourceId, resource.NodeIds, resource.Points))
            .OrderBy(item => item.ResourceId)
            .ToList();

        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = i + 1; j < nodes.Count; j++)
            {
                if (Distance(nodes[i].Point, nodes[j].Point) > rotationRadiusMeters)
                {
                    continue;
                }

                var pair = Order(nodes[i].ResourceId, nodes[j].ResourceId);
                found.Add((pair.First, pair.Second, TrafficConflictKind.RotationZone));
            }
        }

        foreach (var node in nodes)
        {
            foreach (var edge in edges)
            {
                // Свои ребра узла не в счет: они занимаются эксклюзивно и касаются узла.
                if (node.NodeIds.Any(id => edge.NodeIds.Contains(id)))
                {
                    continue;
                }

                if (MinDistance(node.Point, edge.Points) > rotationRadiusMeters)
                {
                    continue;
                }

                var pair = Order(node.ResourceId, edge.ResourceId);
                found.Add((pair.First, pair.Second, TrafficConflictKind.RotationZone));
            }
        }
    }

    /// <summary>Расстояние между точками.</summary>
    private static double Distance(MapPoint left, MapPoint right)
    {
        var deltaX = left.X - right.X;
        var deltaY = left.Y - right.Y;
        return Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
    }

    /// <summary>Наименьшее расстояние от точки до точек траектории ребра.</summary>
    private static double MinDistance(MapPoint point, IReadOnlyList<MapPoint> points)
    {
        var min = double.MaxValue;
        foreach (var candidate in points)
        {
            var distance = Distance(point, candidate);
            if (distance < min)
            {
                min = distance;
            }
        }

        return min;
    }

    private static void AddSharedNodeConflicts(
        IReadOnlyList<ClassifiedResource> resources,
        HashSet<(Guid, Guid, TrafficConflictKind)> found)
    {
        var byNode = new Dictionary<Guid, List<ClassifiedResource>>();
        foreach (var resource in resources)
        {
            foreach (var nodeId in resource.NodeIds)
            {
                if (!byNode.TryGetValue(nodeId, out var list))
                {
                    list = new List<ClassifiedResource>();
                    byNode[nodeId] = list;
                }

                list.Add(resource);
            }
        }

        var nodeIds = byNode.Keys.OrderBy(id => id).ToList();
        foreach (var nodeId in nodeIds)
        {
            var neighbours = byNode[nodeId];
            for (var i = 0; i < neighbours.Count; i++)
            {
                for (var j = i + 1; j < neighbours.Count; j++)
                {
                    var left = neighbours[i];
                    var right = neighbours[j];
                    if (left.ResourceId == right.ResourceId)
                    {
                        continue;
                    }

                    // Конфликт на общем узле есть, когда хотя бы одна сторона - узкое место:
                    // направленный коридор или перекрёсток. Два параллельных коридора
                    // на общем узле не конфликтуют: их можно занимать одновременно.
                    var narrow = left.Kind == TrafficResourceKind.DIRECTIONAL
                        || right.Kind == TrafficResourceKind.DIRECTIONAL
                        || (left.IsNodeResource && left.IsConflictPoint)
                        || (right.IsNodeResource && right.IsConflictPoint);
                    if (!narrow)
                    {
                        continue;
                    }

                    var pair = Order(left.ResourceId, right.ResourceId);
                    found.Add((pair.First, pair.Second, TrafficConflictKind.NarrowSection));
                }
            }
        }
    }

    private static void AddIntersectionConflicts(
        IReadOnlyList<ClassifiedResource> resources,
        double robotWidthMeters,
        HashSet<(Guid, Guid, TrafficConflictKind)> found)
    {
        var cellSize = Math.Max(robotWidthMeters, 0.1);
        var grid = new Dictionary<(int, int), Dictionary<int, List<MapPoint>>>();
        for (var index = 0; index < resources.Count; index++)
        {
            var resource = resources[index];
            if (resource.IsNodeResource)
            {
                continue;
            }

            foreach (var point in resource.Points)
            {
                var cell = ((int)Math.Floor(point.X / cellSize), (int)Math.Floor(point.Y / cellSize));
                if (!grid.TryGetValue(cell, out var inCell))
                {
                    inCell = new Dictionary<int, List<MapPoint>>();
                    grid[cell] = inCell;
                }

                if (!inCell.TryGetValue(index, out var points))
                {
                    points = new List<MapPoint>();
                    inCell[index] = points;
                }

                points.Add(point);
            }
        }

        var cells = grid.Keys.OrderBy(cell => cell.Item1).ThenBy(cell => cell.Item2).ToList();
        foreach (var cell in cells)
        {
            var vicinity = new Dictionary<int, List<MapPoint>>();
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (!grid.TryGetValue((cell.Item1 + dx, cell.Item2 + dy), out var neighbour))
                    {
                        continue;
                    }

                    foreach (var (index, points) in neighbour)
                    {
                        if (!vicinity.TryGetValue(index, out var merged))
                        {
                            merged = new List<MapPoint>();
                            vicinity[index] = merged;
                        }

                        merged.AddRange(points);
                    }
                }
            }

            if (vicinity.Count < 2)
            {
                continue;
            }

            var indexes = vicinity.Keys.OrderBy(index => index).ToList();
            for (var i = 0; i < indexes.Count; i++)
            {
                for (var j = i + 1; j < indexes.Count; j++)
                {
                    if (MinDistance(vicinity[indexes[i]], vicinity[indexes[j]]) >= robotWidthMeters)
                    {
                        continue;
                    }

                    var pair = Order(resources[indexes[i]].ResourceId, resources[indexes[j]].ResourceId);
                    if (pair.First == pair.Second)
                    {
                        continue;
                    }

                    found.Add((pair.First, pair.Second, TrafficConflictKind.Intersection));
                }
            }
        }
    }

    /// <summary>
    /// Соседние звенья коридора: рёбра, сходящиеся в проходном узле (в узле сходятся ровно
    /// два ребра). Занятое ребро держит и соседнее, поэтому второй робот ждет на входе
    /// в коридор, а не заезжает на соседнее звено внутрь защитного поля первого.
    /// </summary>
    /// <param name="resources">Классифицированные ресурсы карты.</param>
    /// <param name="found">Накопитель конфликтов.</param>
    private static void AddCorridorChainConflicts(
        IReadOnlyList<ClassifiedResource> resources,
        HashSet<(Guid, Guid, TrafficConflictKind)> found)
    {
        // Сначала сворачиваем ресурсы в ФИЗИЧЕСКИЕ рёбра: на одно ребро карты приходится
        // два ресурса (прямое и обратное направление), и без свертки в узле оказывалось
        // 4 ресурса вместо 2, из-за чего пар почти не появлялось.
        var physical = new Dictionary<(Guid A, Guid B), int>();
        for (var index = 0; index < resources.Count; index++)
        {
            var resource = resources[index];
            if (resource.IsNodeResource || resource.NodeIds.Count < 2)
            {
                continue;
            }

            var first = resource.NodeIds[0];
            var last = resource.NodeIds[^1];
            var key = first.CompareTo(last) <= 0 ? (first, last) : (last, first);

            // Из двух ресурсов одного ребра берем канонический: меньший ResourceId.
            if (physical.TryGetValue(key, out var existing))
            {
                if (resources[existing].ResourceId.CompareTo(resource.ResourceId) > 0)
                {
                    physical[key] = index;
                }
            }
            else
            {
                physical[key] = index;
            }
        }

        // Теперь группируем физические рёбра по концевым узлам.
        var byNode = new Dictionary<Guid, List<int>>();
        foreach (var (key, index) in physical)
        {
            foreach (var nodeId in new[] { key.A, key.B })
            {
                if (!byNode.TryGetValue(nodeId, out var list))
                {
                    list = new List<int>();
                    byNode[nodeId] = list;
                }

                if (!list.Contains(index))
                {
                    list.Add(index);
                }
            }
        }

        foreach (var (_, edges) in byNode.OrderBy(pair => pair.Key))
        {
            // Проходной узел: ровно два физических ребра. В перекрестке (3+) работают
            // другие виды конфликтов, иначе встанет весь перекресток.
            if (edges.Count != 2)
            {
                continue;
            }

            var pair = Order(resources[edges[0]].ResourceId, resources[edges[1]].ResourceId);
            if (pair.First == pair.Second)
            {
                continue;
            }

            found.Add((pair.First, pair.Second, TrafficConflictKind.CorridorBuffer));
        }
    }

    private static (Guid First, Guid Second) Order(Guid left, Guid right) =>
        left.CompareTo(right) <= 0 ? (left, right) : (right, left);

    private static double MinDistance(List<MapPoint> left, List<MapPoint> right)
    {
        var min = double.MaxValue;
        foreach (var first in left)
        {
            foreach (var second in right)
            {
                var dx = first.X - second.X;
                var dy = first.Y - second.Y;
                var distance = (dx * dx) + (dy * dy);
                if (distance < min)
                {
                    min = distance;
                }
            }
        }

        return Math.Sqrt(min);
    }
}

/// <summary>
/// Ресурс с результатом классификации для расчёта матрицы конфликтов.
/// </summary>
/// <param name="ResourceId">Идентификатор ресурса.</param>
/// <param name="Kind">Вид ресурса: <c>EXCLUSIVE</c>, <c>DIRECTIONAL</c> или <c>PARALLEL</c>.</param>
/// <param name="IsNodeResource">Признак узлового ресурса.</param>
/// <param name="IsConflictPoint">Признак перекрёстка для узлового ресурса.</param>
/// <param name="HasOppositeDirections">Признак движения в обе стороны.</param>
/// <param name="NodeIds">Узлы, входящие в ресурс.</param>
/// <param name="Points">Точки траекторий рёбер ресурса.</param>
public sealed record ClassifiedResource(
    Guid ResourceId,
    TrafficResourceKind Kind,
    bool IsNodeResource,
    bool IsConflictPoint,
    bool HasOppositeDirections,
    IReadOnlyList<Guid> NodeIds,
    IReadOnlyList<MapPoint> Points);
