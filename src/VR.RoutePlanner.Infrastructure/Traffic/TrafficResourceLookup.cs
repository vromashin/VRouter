using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Startup;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Traffic;

/// <summary>
/// Разрешение ресурсов <c>vrt_*</c> в память процесса: ключ кэша — <c>(mapId, AgvProfile)</c>,
/// признак свежести — <c>WarehouseGraph.GraphVersion</c>. Смена версии графа (а значит и строки
/// <c>vrt_MapVersion</c>) пересобирает разрешение, поэтому отдельная инвалидация не нужна.
/// </summary>
public sealed class TrafficResourceLookup : ITrafficResourceLookup
{
    private readonly IDbContextFactory<RoutePlannerDbContext> _contextFactory;
    private readonly IWarehouseGraphRepository _graphs;
    private readonly IMapVersionRepository _mapVersions;
    private readonly ConcurrentDictionary<string, CachedMap> _cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Создает разрешение ресурсов.
    /// </summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>rms</c>.</param>
    /// <param name="graphs">Графы карт: нужны для перевода <c>Guid</c> узлов и ребер в VDA-идентификаторы.</param>
    /// <param name="mapVersions">Строки <c>vrt_MapVersion</c>.</param>
    public TrafficResourceLookup(
        IDbContextFactory<RoutePlannerDbContext> contextFactory,
        IWarehouseGraphRepository graphs,
        IMapVersionRepository mapVersions)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(graphs);
        ArgumentNullException.ThrowIfNull(mapVersions);

        _contextFactory = contextFactory;
        _graphs = graphs;
        _mapVersions = mapVersions;
    }

    /// <inheritdoc />
    public async Task<ITrafficResourceMap?> GetAsync(
        string mapId,
        string agvProfile,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agvProfile);

        var graph = await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
        if (graph is null)
        {
            return null;
        }

        var key = $"{mapId}|{agvProfile}";
        if (_cache.TryGetValue(key, out var cached)
            && string.Equals(cached.GraphVersion, graph.GraphVersion, StringComparison.Ordinal))
        {
            return cached.Map;
        }

        var mapVersionId = await _mapVersions
            .TryGetAsync(mapId, graph.GraphVersion, ct)
            .ConfigureAwait(false);
        if (mapVersionId is null)
        {
            // Прогрев карты не выполнен: строки vrt_MapVersion нет, резервировать нечего.
            return null;
        }

        var map = await BuildAsync(mapVersionId.Value, agvProfile, graph, ct).ConfigureAwait(false);
        if (map is null)
        {
            return null;
        }

        _cache[key] = new CachedMap(graph.GraphVersion, map);
        return map;
    }

    private async Task<ITrafficResourceMap?> BuildAsync(
        Guid mapVersionId,
        string agvProfile,
        WarehouseGraph graph,
        CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var resources = await context.TrafficResources
            .AsNoTracking()
            .Where(row => row.MapVersionId == mapVersionId && row.AgvProfile == agvProfile)
            .Select(row => new TrafficResourceRef(row.Id, row.Code, row.ResourceType, row.Capacity))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (resources.Count == 0)
        {
            return null;
        }

        var byId = resources.ToDictionary(resource => resource.ResourceId);
        var ids = byId.Keys.ToList();

        var nodeLinks = await context.TrafficResourceNodes
            .AsNoTracking()
            .Where(row => row.AgvProfile == agvProfile && ids.Contains(row.TrafficResourceId))
            .Select(row => new { row.TrafficResourceId, row.NodeId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var edgeLinks = await context.TrafficResourceEdges
            .AsNoTracking()
            .Where(row => row.AgvProfile == agvProfile && ids.Contains(row.TrafficResourceId))
            .Select(row => new { row.TrafficResourceId, row.EdgeId, row.Direction, row.Kind, row.AxisDirection })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var nodes = new Dictionary<string, TrafficResourceRef>(StringComparer.Ordinal);
        foreach (var link in nodeLinks)
        {
            if (!byId.TryGetValue(link.TrafficResourceId, out var resource)
                || !graph.Nodes.TryGetValue(link.NodeId, out var node))
            {
                continue;
            }

            nodes[node.NodeId] = resource;
        }

        var edgeById = new Dictionary<Guid, WarehouseEdge>();
        foreach (var edge in graph.Edges.Values.SelectMany(list => list))
        {
            edgeById.TryAdd(edge.Id, edge);
        }

        // Код узла по его Guid: в плане заказа ребро приходит с кодом узла входа (wa104),
        // а WarehouseEdge хранит только Guid. Без этого сопоставления направление
        // перегона определить нельзя.
        var nodeCodeById = graph.Nodes.Values
            .GroupBy(node => node.Id)
            .ToDictionary(group => group.Key, group => group.First().NodeId);

        var edges = new Dictionary<string, List<EdgeLink>>(StringComparer.Ordinal);
        foreach (var link in edgeLinks)
        {
            if (!byId.TryGetValue(link.TrafficResourceId, out var resource)
                || !edgeById.TryGetValue(link.EdgeId, out var edge))
            {
                continue;
            }

            // Старые строки без классификации (Kind = 0) считаются эксклюзивными, как в миграции.
            var kind = link.Kind is >= 1 and <= 3
                ? (TrafficResourceKind)link.Kind
                : TrafficResourceKind.EXCLUSIVE;

            // В таблице одна строка на пару (ребро, профиль): обратное направление
            // двустороннего ребра достраивается здесь, направление перегона задаёт план заказа.
            var stored = string.Equals(link.Direction, TrafficDirections.Backward, StringComparison.Ordinal)
                ? RouteEdgeDirection.Backward
                : RouteEdgeDirection.Forward;

            if (!edges.TryGetValue(edge.EdgeId, out var list))
            {
                list = [];
                edges[edge.EdgeId] = list;
            }

            AddLink(list, edge, resource, stored, kind, link.AxisDirection, nodeCodeById);

            if (stored == RouteEdgeDirection.Forward && edge.Bidirectional)
            {
                AddLink(list, edge, resource, RouteEdgeDirection.Backward, kind, link.AxisDirection, nodeCodeById);
            }
        }

        return new TrafficResourceMap(mapVersionId, agvProfile, nodes, edges);
    }

    /// <summary>
    /// Добавляет ребро ресурса в направлении проезда: направления двустороннего ребра
    /// отличаются только знаком, поэтому ось ребра хранится одна.
    /// </summary>
    private static void AddLink(
        List<EdgeLink> list,
        WarehouseEdge edge,
        TrafficResourceRef resource,
        RouteEdgeDirection direction,
        TrafficResourceKind kind,
        double? axisDirection,
        IReadOnlyDictionary<Guid, string> nodeCodeById)
    {
        if (list.Exists(existing => existing.Resource.Direction == direction))
        {
            return;
        }

        var fromCode = nodeCodeById.TryGetValue(edge.FromNodeId, out var code) ? code : null;
        var toCode = nodeCodeById.TryGetValue(edge.ToNodeId, out var toNodeCode) ? toNodeCode : null;

        list.Add(new EdgeLink(
            new TrafficEdgeResource(
                resource.ResourceId,
                resource.ResourceCode,
                resource.ResourceType,
                resource.Capacity,
                direction,
                kind,
                axisDirection),
            edge,
            fromCode,
            toCode));
    }

    private sealed record CachedMap(string GraphVersion, ITrafficResourceMap Map);

    private sealed record EdgeLink(
        TrafficEdgeResource Resource,
        WarehouseEdge Edge,
        string? FromNodeCode,
        string? ToNodeCode);

    private sealed class TrafficResourceMap(
        Guid mapVersionId,
        string agvProfile,
        IReadOnlyDictionary<string, TrafficResourceRef> nodes,
        IReadOnlyDictionary<string, List<EdgeLink>> edges) : ITrafficResourceMap
    {
        public Guid MapVersionId { get; } = mapVersionId;

        public string AgvProfile { get; } = agvProfile;

        public TrafficResourceRef? FindNode(string nodeId) =>
            nodes.TryGetValue(nodeId, out var resource) ? resource : null;

        public TrafficEdgeResource? FindEdge(string edgeId, string? startNodeId)
        {
            if (!edges.TryGetValue(edgeId, out var links) || links.Count == 0)
            {
                return null;
            }

            if (links.Count == 1)
            {
                return links[0].Resource;
            }

            // Направление перегона задает узел входа плана. Сравнение идет с кодом узла (wa104),
            // иначе оно всегда ложно. Вход со стороны начального узла - прямое направление,
            // со стороны конечного - обратное: только так встречные перегоны различаются.
            var forward = links.Find(link =>
                string.Equals(link.FromNodeCode, startNodeId, StringComparison.OrdinalIgnoreCase));
            if (forward is not null)
            {
                return forward.Resource;
            }

            var backward = links.Find(link =>
                string.Equals(link.ToNodeCode, startNodeId, StringComparison.OrdinalIgnoreCase)
                && link.Resource.Direction == RouteEdgeDirection.Backward);
            if (backward is not null)
            {
                return backward.Resource;
            }

            return links[0].Resource;
        }
    }
}
