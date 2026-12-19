using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Domain.Graph;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Детектор узких ребер и связных групп узкого коридора по готовым ширинам ребер.
/// Только чтение графа и ширин: ресурсы, резервы и поведение маршрутизации не меняются.
/// </summary>
public static class NarrowCorridorDetector
{
    /// <summary>Префикс кода группы коридора: <c>CORRIDOR:&lt;минимальный nodeId&gt;</c>.</summary>
    public const string CodePrefix = "CORRIDOR:";

    /// <summary>
    /// Порог узкого ребра: <c>2 * (InflationRadius + SafetyFieldMeters / 2)</c>.
    /// Повторяет формулу ширины проезда <c>TrafficResourceBuilder</c> (narrowest + InflationRadius).
    /// </summary>
    /// <param name="options">Параметры маршрутизации.</param>
    /// <returns>Ширина в метрах, меньше которой ребро считается узким.</returns>
    public static double NarrowWidthThresholdMeters(RoutePlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return 2.0 * (options.InflationRadius + (options.Traffic.SafetyFieldMeters / 2.0));
    }

    /// <summary>
    /// Признак узкого ребра по известной ширине. Неизвестная, нулевая или нечисловая ширина
    /// узкой не считается: поведение не меняется.
    /// </summary>
    /// <param name="widthMeters">Ширина проезда, метры; <c>null</c> - неизвестна.</param>
    /// <param name="options">Параметры маршрутизации.</param>
    /// <returns><c>true</c>, если ширина строго меньше порога.</returns>
    public static bool IsNarrowWidth(double? widthMeters, RoutePlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (widthMeters is not { } width || !double.IsFinite(width) || width <= 0)
        {
            return false;
        }

        return width < NarrowWidthThresholdMeters(options);
    }

    /// <summary>
    /// Строит связные компоненты узких ребер по общим узлам и их границы.
    /// Широкие ребра (и ребра с неизвестной шириной) рвут компоненту.
    /// Результат детерминирован: ребра и узлы отсортированы по коду (ordinal).
    /// </summary>
    /// <param name="graph">Граф карты.</param>
    /// <param name="widths">Ширины ребер версии карты.</param>
    /// <param name="options">Параметры маршрутизации.</param>
    /// <returns>Группы коридора в порядке возрастания кода.</returns>
    public static IReadOnlyList<NarrowCorridorGroup> Detect(
        WarehouseGraph graph,
        IReadOnlyList<EdgeWidth> widths,
        RoutePlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(widths);
        ArgumentNullException.ThrowIfNull(options);

        var widthByEdge = new Dictionary<Guid, (double Width, bool Known)>(widths.Count);
        foreach (var width in widths)
        {
            // Та же проверка известности, что в TrafficResourceBuilder: Default - не измерено.
            var known = width.WidthMeters > 0
                && double.IsFinite(width.WidthMeters)
                && width.WidthSource != Domain.Traffic.WidthSource.Default;
            widthByEdge[width.EdgeId] = (width.WidthMeters, known);
        }

        var allEdges = graph.Edges.Values
            .SelectMany(list => list)
            .DistinctBy(edge => edge.Id)
            .OrderBy(edge => edge.EdgeId, StringComparer.Ordinal)
            .ThenBy(edge => edge.Id)
            .ToList();

        var transitNodeIds = graph.Nodes
            .Where(pair => !IsNonTransitNode(pair.Value.NodeType))
            .Select(pair => pair.Key)
            .ToHashSet();

        var narrowEdges = new List<WarehouseEdge>();
        var narrowSet = new HashSet<Guid>();
        foreach (var edge in allEdges)
        {
            if (!widthByEdge.TryGetValue(edge.Id, out var width) || !width.Known)
            {
                continue;
            }

            if (!IsNarrowWidth(width.Width, options))
            {
                continue;
            }

            // Ветки к рабочим слотам, парковкам и зарядным станциям не входят в коридор:
            // иначе в одну группу попадают pa1 и wo-*, а стоянка на парковке начинает
            // считаться занятием коридора. Такие ребра считаются границами у транзитного узла.
            if (!transitNodeIds.Contains(edge.FromNodeId) || !transitNodeIds.Contains(edge.ToNodeId))
            {
                continue;
            }

            narrowEdges.Add(edge);
            narrowSet.Add(edge.Id);
        }

        if (narrowEdges.Count == 0)
        {
            return Array.Empty<NarrowCorridorGroup>();
        }

        var parent = new int[narrowEdges.Count];
        for (var i = 0; i < parent.Length; i++)
        {
            parent[i] = i;
        }

        int Find(int index)
        {
            while (parent[index] != index)
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }

            return index;
        }

        void Union(int left, int right)
        {
            var leftRoot = Find(left);
            var rightRoot = Find(right);
            if (leftRoot != rightRoot)
            {
                parent[Math.Max(leftRoot, rightRoot)] = Math.Min(leftRoot, rightRoot);
            }
        }

        var edgeIndexByNode = new Dictionary<Guid, int>();
        for (var i = 0; i < narrowEdges.Count; i++)
        {
            var edge = narrowEdges[i];
            foreach (var nodeId in new[] { edge.FromNodeId, edge.ToNodeId })
            {
                if (edgeIndexByNode.TryGetValue(nodeId, out var firstIndex))
                {
                    Union(firstIndex, i);
                }
                else
                {
                    edgeIndexByNode[nodeId] = i;
                }
            }
        }

        var edgesByRoot = new Dictionary<int, List<WarehouseEdge>>();
        for (var i = 0; i < narrowEdges.Count; i++)
        {
            var root = Find(i);
            if (!edgesByRoot.TryGetValue(root, out var list))
            {
                list = new List<WarehouseEdge>();
                edgesByRoot[root] = list;
            }

            list.Add(narrowEdges[i]);
        }

        var nodeCodeById = graph.Nodes.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.NodeId);

        var incidentEdgesByNode = new Dictionary<Guid, List<WarehouseEdge>>();
        foreach (var edge in allEdges)
        {
            AddIncident(incidentEdgesByNode, edge.FromNodeId, edge);
            if (edge.ToNodeId != edge.FromNodeId)
            {
                AddIncident(incidentEdgesByNode, edge.ToNodeId, edge);
            }
        }

        var groups = new List<NarrowCorridorGroup>(edgesByRoot.Count);
        foreach (var pair in edgesByRoot)
        {
            var groupEdges = pair.Value;
            var groupNodes = new HashSet<Guid>();
            foreach (var edge in groupEdges)
            {
                groupNodes.Add(edge.FromNodeId);
                groupNodes.Add(edge.ToNodeId);
            }

            var nodeCodes = groupNodes
                .Where(nodeCodeById.ContainsKey)
                .Select(nodeId => nodeCodeById[nodeId])
                .OrderBy(code => code, StringComparer.Ordinal)
                .ToList();

            if (nodeCodes.Count == 0)
            {
                continue;
            }

            var code = string.Concat(CodePrefix, nodeCodes[0]);
            var boundaryCodes = new List<string>();
            foreach (var nodeId in groupNodes)
            {
                if (!nodeCodeById.TryGetValue(nodeId, out var nodeCode))
                {
                    continue;
                }

                if (incidentEdgesByNode.TryGetValue(nodeId, out var incident)
                    && incident.Any(edge => !narrowSet.Contains(edge.Id)))
                {
                    boundaryCodes.Add(nodeCode);
                }
            }

            boundaryCodes.Sort(StringComparer.Ordinal);

            var resultEdges = groupEdges
                .Where(edge => nodeCodeById.ContainsKey(edge.FromNodeId) && nodeCodeById.ContainsKey(edge.ToNodeId))
                .OrderBy(edge => edge.EdgeId, StringComparer.Ordinal)
                .ThenBy(edge => edge.Id)
                .Select(edge => new NarrowCorridorEdge(
                    edge.EdgeId,
                    nodeCodeById[edge.FromNodeId],
                    nodeCodeById[edge.ToNodeId],
                    widthByEdge[edge.Id].Width))
                .ToList();

            groups.Add(new NarrowCorridorGroup(
                code,
                resultEdges,
                nodeCodes,
                boundaryCodes));
        }

        return groups
            .OrderBy(group => group.Code, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsNonTransitNode(string? nodeType) =>
        string.Equals(nodeType, "WORKING", StringComparison.OrdinalIgnoreCase)
        || string.Equals(nodeType, "PARKING", StringComparison.OrdinalIgnoreCase)
        || string.Equals(nodeType, "CHARGING", StringComparison.OrdinalIgnoreCase);

    private static void AddIncident(
        Dictionary<Guid, List<WarehouseEdge>> incidentEdgesByNode,
        Guid nodeId,
        WarehouseEdge edge)
    {
        if (!incidentEdgesByNode.TryGetValue(nodeId, out var list))
        {
            list = new List<WarehouseEdge>();
            incidentEdgesByNode[nodeId] = list;
        }

        list.Add(edge);
    }
}

/// <summary>Узкое ребро группы коридора.</summary>
/// <param name="EdgeId">Код ребра <c>Edges.EdgeId</c>.</param>
/// <param name="FromNodeId">Код начального узла.</param>
/// <param name="ToNodeId">Код конечного узла.</param>
/// <param name="WidthMeters">Ширина проезда, метры.</param>
public sealed record NarrowCorridorEdge(
    string EdgeId,
    string FromNodeId,
    string ToNodeId,
    double WidthMeters);

/// <summary>Связная группа узких ребер коридора.</summary>
/// <param name="Code">Код группы <c>CORRIDOR:&lt;минимальный nodeId&gt;</c>.</param>
/// <param name="Edges">Ребра группы в порядке кода ребра.</param>
/// <param name="NodeIds">Узлы группы в порядке кода узла.</param>
/// <param name="BoundaryNodeIds">Узлы группы с инцидентным широким ребром (входы-выходы).</param>
public sealed record NarrowCorridorGroup(
    string Code,
    IReadOnlyList<NarrowCorridorEdge> Edges,
    IReadOnlyList<string> NodeIds,
    IReadOnlyList<string> BoundaryNodeIds);
