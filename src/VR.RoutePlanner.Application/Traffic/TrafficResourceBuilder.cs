using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Детерминированный вывод транспортных ресурсов и конфликтов по графу карты.
/// </summary>
public sealed class TrafficResourceBuilder : ITrafficResourceBuilder
{
    private const double LengthTolerancePercent = 5.0;

    private readonly IMapRasterProvider _rasterProvider;
    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly ILogger<TrafficResourceBuilder> _logger;
    private readonly INarrowCorridorCatalog? _corridors;
    private readonly object _cacheLock = new();
    private readonly Dictionary<Guid, IReadOnlyList<ProfileResourceSet>> _rasterCache = new();
    private readonly Dictionary<Guid, IReadOnlyList<ProfileResourceSet>> _widthCache = new();

    /// <summary>
    /// Создает построитель ресурсов.
    /// </summary>
    /// <param name="rasterProvider">Поставщик растра инфлированной карты.</param>
    /// <param name="options">Параметры маршрутизации.</param>
    /// <param name="logger">Логгер.</param>
    /// <param name="corridors">Каталог групп узких коридоров; необязателен.</param>
    public TrafficResourceBuilder(
        IMapRasterProvider rasterProvider,
        IOptions<RoutePlannerOptions> options,
        ILogger<TrafficResourceBuilder> logger,
        INarrowCorridorCatalog? corridors = null)
    {
        ArgumentNullException.ThrowIfNull(rasterProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _rasterProvider = rasterProvider;
        _options = options;
        _logger = logger;
        _corridors = corridors;
    }

    /// <summary>
    /// Строит ресурсы ребер, ресурсы узлов и конфликты между ними.
    /// </summary>
    /// <param name="graph">Загруженный граф карты.</param>
    /// <param name="mapVersionId">Идентификатор строки <c>vrt_MapVersion</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Набор ресурсов, связей и конфликтов.</returns>
    /// <exception cref="InvalidOperationException">Ребро или узел попали в два ресурса, либо нарушены параметры.</exception>
    public async Task<IReadOnlyList<ProfileResourceSet>> BuildAsync(
        WarehouseGraph graph,
        Guid mapVersionId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);

        if (mapVersionId == Guid.Empty)
        {
            throw new InvalidOperationException(
                "Для построения ресурсов нужен идентификатор версии карты vrt_MapVersion.Id.");
        }

        var options = _options.Value;
        var configError = options.Validate();
        if (configError is not null)
        {
            throw new InvalidOperationException(configError);
        }

        if (TryGetCached(_rasterCache, mapVersionId, out var cached))
        {
            return cached;
        }

        var raster = await LoadRasterAsync(graph.MapId, options, ct).ConfigureAwait(false);
        WarnAboutInflationRadius(raster, options);

        var profiles = CreateProfiles(options);
        var sets = new List<ProfileResourceSet>(profiles.Count);
        _corridors?.Clear(mapVersionId);
        foreach (var profile in profiles)
        {
            sets.Add(BuildProfileSet(graph, mapVersionId, options, profile, raster));
        }

        StoreCached(_rasterCache, mapVersionId, sets);
        return sets;
    }

    /// <summary>
    /// Строит ресурсы по готовому набору ширин: растр не читается, ширина берется из набора.
    /// Путь используется в сервисе, где ширины уже посчитаны и сохранены в <c>vrt_EdgeWidth</c>.
    /// </summary>
    /// <param name="graph">Загруженный граф карты.</param>
    /// <param name="widths">Ширины ребер версии карты.</param>
    /// <param name="mapVersionId">Идентификатор строки <c>vrt_MapVersion</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Набор ресурсов на каждый профиль из конфигурации.</returns>
    public Task<IReadOnlyList<ProfileResourceSet>> BuildAsync(
        WarehouseGraph graph,
        IReadOnlyList<EdgeWidth> widths,
        Guid mapVersionId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(widths);

        if (mapVersionId == Guid.Empty)
        {
            throw new InvalidOperationException(
                "Для построения ресурсов нужен идентификатор версии карты vrt_MapVersion.Id.");
        }

        var options = _options.Value;
        var configError = options.Validate();
        if (configError is not null)
        {
            throw new InvalidOperationException(configError);
        }

        var widthByEdge = new Dictionary<Guid, (double Width, bool Known)>(widths.Count);
        foreach (var width in widths)
        {
            // Ширина, посчитанная в режиме Default, не измерена по карте: ресурс остаётся узким.
            var known = width.WidthMeters > 0 && width.WidthSource != Domain.Traffic.WidthSource.Default;
            widthByEdge[width.EdgeId] = (width.WidthMeters, known);
        }

        if (TryGetCached(_widthCache, mapVersionId, out var cached))
        {
            return Task.FromResult(cached);
        }

        var profiles = CreateProfiles(options);
        var sets = new List<ProfileResourceSet>(profiles.Count);
        _corridors?.Clear(mapVersionId);
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            sets.Add(BuildProfileSet(graph, mapVersionId, options, profile, raster: null, widthByEdge));
        }

        StoreCached(_widthCache, mapVersionId, sets);
        return Task.FromResult<IReadOnlyList<ProfileResourceSet>>(sets);
    }

    /// <summary>
    /// Сбрасывает кэш ресурсов версии карты: вызывается, когда состав карты пересчитан заново.
    /// </summary>
    /// <param name="mapVersionId">Идентификатор версии карты.</param>
    public void InvalidateCache(Guid mapVersionId)
    {
        lock (_cacheLock)
        {
            _rasterCache.Remove(mapVersionId);
            _widthCache.Remove(mapVersionId);
        }
    }

    private bool TryGetCached(
        Dictionary<Guid, IReadOnlyList<ProfileResourceSet>> cache,
        Guid mapVersionId,
        out IReadOnlyList<ProfileResourceSet> sets)
    {
        lock (_cacheLock)
        {
            return cache.TryGetValue(mapVersionId, out sets!);
        }
    }

    private void StoreCached(
        Dictionary<Guid, IReadOnlyList<ProfileResourceSet>> cache,
        Guid mapVersionId,
        IReadOnlyList<ProfileResourceSet> sets)
    {
        lock (_cacheLock)
        {
            cache[mapVersionId] = sets;
        }
    }

    /// <summary>
    /// Профили из конфигурации в стабильном порядке: по имени.
    /// </summary>
    private static List<AgvProfile> CreateProfiles(RoutePlannerOptions options)
    {
        return options.AgvProfiles
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new AgvProfile(
                pair.Key,
                pair.Value.WidthMeters,
                pair.Value.LengthMeters,
                pair.Value.HeightMeters))
            .ToList();
    }

    private ProfileResourceSet BuildProfileSet(
        WarehouseGraph graph,
        Guid mapVersionId,
        RoutePlannerOptions options,
        AgvProfile profile,
        MapRaster? raster,
        IReadOnlyDictionary<Guid, (double Width, bool Known)>? widthByEdge = null)
    {

        var edges = EdgesOf(graph);

        var nodes = graph.Nodes.Values
            .OrderBy(node => node.NodeId, StringComparer.Ordinal)
            .ThenBy(node => node.Id)
            .ToList();

        var edgeInfos = edges
            .Select(edge => BuildEdgeInfo(graph, edge, raster, options, widthByEdge))
            .Select(info =>
            {
                // Ширина не измерена по данным карты: класс не шире C1, коридор считается узким.
                if (!info.WidthKnown)
                {
                    return info with { Nmax = 1, Class = CorridorClass.C1 };
                }

                var nmax = CorridorClassifier.ComputeNmax(info.Width, profile.WidthMeters, options.SideMargin);
                var corridorClass = CorridorClassifier.Classify(nmax, options.CorridorClassThresholds);
                return info with { Nmax = nmax, Class = corridorClass };
            })
            .ToList();

        var resources = new List<TrafficResource>();
        var resourceEdges = new List<TrafficResourceEdge>();
        var resourceByEdge = new Dictionary<Guid, Guid>();

        var passableInfos = new List<EdgeInfo>(edgeInfos.Count);
        var passability = new List<EdgePassability>(edgeInfos.Count);
        foreach (var info in edgeInfos)
        {
            // Паритет со старым AGVControl: ширина не запрещает проезд, если явно не включено.
            var passable = !options.RequirePhysicalWidth
                || CorridorClassifier.IsPassable(info.Width, profile, options.MinPhysicalClearanceMeters);
            passability.Add(new EdgePassability(
                mapVersionId,
                info.Edge.Id,
                profile.Name,
                passable,
                info.Class,
                passable ? null : "WIDTH_LIMIT"));

            if (passable)
            {
                passableInfos.Add(info);
            }
        }

        var groups = GroupEdges(passableInfos);

        var traffic = options.Traffic;
        var classified = new List<ClassifiedResource>();
        var sequenceByClass = new Dictionary<CorridorClass, int>();
        foreach (var group in groups)
        {
            var corridorClass = group[0].Class;
            var number = sequenceByClass.TryGetValue(corridorClass, out var current) ? current + 1 : 1;
            sequenceByClass[corridorClass] = number;

            var code = string.Create(
                CultureInfo.InvariantCulture,
                $"{graph.MapId}-{profile.Name}-{corridorClass}-{number}");

            var resourceId = DeterministicId.FromString(mapVersionId, code);

            // Ширина проезда ресурса - самая узкая точка его ребер: классификация идет по ней.
            // Если ширина хотя бы одного ребра не измерена, ресурс считается узким.
            double? passageWidth = group.All(info => info.WidthKnown) ? group.Min(info => info.Width) : null;
            var kind = ResourceClassifier.ClassifyCorridor(passageWidth, traffic, out var capacity);

            resources.Add(new TrafficResource(
                resourceId,
                mapVersionId,
                code,
                profile.Name,
                kind == TrafficResourceKind.DIRECTIONAL
                    ? TrafficResourceType.DIRECTIONAL
                    : TrafficResourceType.PARALLEL,
                capacity,
                MinEntryInterval: 0,
                MaxOccupancyTime: 0,
                IsActive: true));

            var sequence = 0;
            var hasOppositeDirections = false;
            var memberNodeIds = new List<Guid>();
            var memberPoints = new List<MapPoint>();
            foreach (var info in group)
            {
                sequence++;
                resourceByEdge[info.Edge.Id] = resourceId;
                var axis = ResourceClassifier.AxisDirection(info.Points);

                // Одна строка на пару (ребро, профиль): направление обхода по ребру выводится
                // из плана заказа, вторая строка BACKWARD дублирует ту же пару.
                resourceEdges.Add(new TrafficResourceEdge(
                    resourceId,
                    info.Edge.Id,
                    TrafficDirections.Forward,
                    sequence,
                    profile.Name,
                    kind,
                    capacity,
                    axis,
                    info.WidthKnown ? info.Width : null,
                    NodeCode(graph, info.Edge.FromNodeId)));
                if (info.Edge.Bidirectional)
                {
                    hasOppositeDirections = true;
                }

                AddNodeId(memberNodeIds, info.Edge.FromNodeId);
                AddNodeId(memberNodeIds, info.Edge.ToNodeId);
                memberPoints.AddRange(info.Points);
            }

            classified.Add(new ClassifiedResource(
                resourceId,
                kind,
                IsNodeResource: false,
                IsConflictPoint: false,
                hasOppositeDirections,
                memberNodeIds,
                memberPoints));
        }

        var resourceNodes = new List<TrafficResourceNode>();
        var degreeByNode = CountDegrees(edges);
        foreach (var node in nodes)
        {
            var degree = degreeByNode.TryGetValue(node.Id, out var value) ? value : 0;
            var nodeClassification = ResourceClassifier.ClassifyNode(node.NodeType, degree);

            // Узел принадлежит ровно одному ресурсу на профиль
            // (UQ_vrt_TrafficResourceNode_Node_Profile), поэтому узел со степенью больше двух
            // получает только CONFLICT_ZONE и не получает NODE-ресурс.
            var isConflictZone = nodeClassification.IsConflictPoint;
            var kind = isConflictZone ? "CZ" : "NODE";

            var code = string.Create(
                CultureInfo.InvariantCulture,
                $"{graph.MapId}-{profile.Name}-{kind}-{node.NodeId}");

            var resourceId = DeterministicId.FromString(mapVersionId, code);

            // Рабочие точки, парковка, зарядка и перекрёстки всегда эксклюзивны с вместимостью 1.
            resources.Add(new TrafficResource(
                resourceId,
                mapVersionId,
                code,
                profile.Name,
                isConflictZone ? TrafficResourceType.CONFLICT_ZONE : TrafficResourceType.EXCLUSIVE,
                nodeClassification.Capacity,
                MinEntryInterval: 0,
                MaxOccupancyTime: 0,
                IsActive: true));
            resourceNodes.Add(new TrafficResourceNode(
                resourceId,
                node.Id,
                profile.Name,
                nodeClassification.Kind,
                nodeClassification.Capacity,
                node.NodeId));
            classified.Add(new ClassifiedResource(
                resourceId,
                nodeClassification.Kind,
                IsNodeResource: true,
                nodeClassification.IsConflictPoint,
                HasOppositeDirections: false,
                new[] { node.Id },
                new[] { new MapPoint(node.X, node.Y, null) }));
        }

        EnsureUniqueMembership(resourceEdges, resourceNodes);

        var nodeResourceIds = resourceNodes
            .GroupBy(link => link.NodeId)
            .ToDictionary(group => group.Key, group => group.First().TrafficResourceId);

        AddNarrowCorridorResources(
            graph,
            mapVersionId,
            options,
            profile,
            edgeInfos,
            resourceByEdge,
            nodeResourceIds,
            resources);

        var conflicts = BuildConflicts(passableInfos, edges, resourceByEdge, profile, nodeResourceIds);

        // Зона разворота должна покрывать защитное поле: иначе соседние узел и рабочая точка
        // ближе поля остаются без конфликта, и второй робот заезжает внутрь поля первого.
        var conflictRadius = Math.Max(traffic.EffectiveRotationRadiusMeters, traffic.SafetyFieldMeters);
        var trafficConflicts = ConflictMatrix.Build(
            classified,
            mapVersionId,
            traffic.RobotWidthMeters,
            conflictRadius);

        resources.Sort((left, right) => string.CompareOrdinal(left.Code, right.Code));
        resourceEdges.Sort(CompareResourceEdges);
        resourceNodes.Sort(CompareResourceNodes);

        _logger.LogInformation(
            "Ресурсы карты {MapId} для профиля {AgvProfile} построены: {ResourceCount} ресурсов, "
            + "{EdgeLinkCount} связей с ребрами, {NodeLinkCount} связей с узлами, {ConflictCount} конфликтов, "
            + "{TrafficConflictCount} строк матрицы конфликтов.",
            graph.MapId,
            profile.Name,
            resources.Count,
            resourceEdges.Count,
            resourceNodes.Count,
            conflicts.Count,
            trafficConflicts.Count);

        return new ProfileResourceSet(
            profile,
            resources,
            resourceEdges,
            resourceNodes,
            conflicts,
            passability,
            trafficConflicts);
    }

    private static void AddNodeId(List<Guid> nodeIds, Guid nodeId)
    {
        if (!nodeIds.Contains(nodeId))
        {
            nodeIds.Add(nodeId);
        }
    }

    private static string? NodeCode(WarehouseGraph graph, Guid nodeId) =>
        graph.Nodes.TryGetValue(nodeId, out var node) ? node.NodeId : null;

    private async Task<MapRaster?> LoadRasterAsync(string mapId, RoutePlannerOptions options, CancellationToken ct)
    {
        if (options.WidthSource == Domain.Traffic.WidthSource.Manual)
        {
            return null;
        }

        try
        {
            return await _rasterProvider.GetAsync(mapId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (options.WidthSource == Domain.Traffic.WidthSource.Default)
        {
            _logger.LogWarning(
                exception,
                "Растр карты {MapId} недоступен, режим WidthSource=Default использует ширину по умолчанию {Width}.",
                mapId,
                options.DefaultCorridorWidth);
            return null;
        }
    }

    private void WarnAboutInflationRadius(MapRaster? raster, RoutePlannerOptions options)
    {
        if (raster is null || string.IsNullOrEmpty(raster.SourceName))
        {
            return;
        }

        var inflation = RasterNameParser.TryReadInflationCentimeters(raster.SourceName);
        if (inflation is null)
        {
            return;
        }

        var robotCentimeters = 2.0 * options.InflationRadius * 100.0;
        if (robotCentimeters <= 0)
        {
            return;
        }

        var deviation = Math.Abs(inflation.Value - robotCentimeters) / robotCentimeters;
        if (deviation > 0.10)
        {
            // Шаг инфляции в имени файла расходится с 2 * InflationRadius: ширина коридора считается по растру.
            _logger.LogWarning(
                "Имя растра {FileName} содержит инфляцию {InflationCm} см, а 2 * Routing:InflationRadius = {RobotCm} см: "
                + "расхождение более 10 процентов, ширина коридора и Nmax считаются по инфляции растра. Проверьте Routing:InflationRadius.",
                raster.SourceName,
                inflation.Value,
                robotCentimeters);
        }
    }

    /// <summary>Настроенный источник ширины: по нему проверяется годность сохраненных строк.</summary>
    public WidthSource WidthSource => _options.Value.WidthSource;

    /// <summary>
    /// Считает ширины и длины ребер по расту: одна и та же величина для всех профилей,
    /// поэтому результат пишется в <c>vrt_EdgeWidth</c> на версию карты.
    /// </summary>
    public async Task<IReadOnlyList<EdgeWidth>> ComputeWidthsAsync(
        WarehouseGraph graph,
        Guid mapVersionId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var options = _options.Value;
        var configError = options.Validate();
        if (configError is not null)
        {
            throw new InvalidOperationException(configError);
        }

        var raster = await LoadRasterAsync(graph.MapId, options, ct).ConfigureAwait(false);
        var detail = options.WidthSource == Domain.Traffic.WidthSource.Raster ? raster?.SourceName : null;

        return EdgesOf(graph)
            .Select(edge => BuildEdgeInfo(graph, edge, raster, options))
            .Select(info => new EdgeWidth(
                mapVersionId,
                info.Edge.Id,
                info.Width,
                info.LengthMeters,
                info.Points.Count,
                options.WidthSource,
                detail))
            .ToList();
    }

    private static List<WarehouseEdge> EdgesOf(WarehouseGraph graph)
    {
        return graph.Edges.Values
            .SelectMany(list => list)
            .DistinctBy(edge => edge.Id)
            .OrderBy(edge => edge.EdgeId, StringComparer.Ordinal)
            .ThenBy(edge => edge.Id)
            .ToList();
    }

    private EdgeInfo BuildEdgeInfo(
        WarehouseGraph graph,
        WarehouseEdge edge,
        MapRaster? raster,
        RoutePlannerOptions options,
        IReadOnlyDictionary<Guid, (double Width, bool Known)>? widthByEdge = null)
    {
        var points = edge.TrajectoryPoints;
        var resolved = widthByEdge is not null && widthByEdge.TryGetValue(edge.Id, out var presetWidth)
            ? presetWidth
            : ResolveWidth(edge, points, raster, options);
        var width = resolved.Width;

        var lengthMeters = points.Count > 0
            ? NurbsDiscretizer.PolylineLength(points)
            : DistanceByNodes(graph, edge);

        var declared = edge.Length * 100.0;
        if (declared > 0 && lengthMeters > 0)
        {
            var deviation = Math.Abs(lengthMeters - declared) / declared * 100.0;
            if (deviation > LengthTolerancePercent)
            {
                _logger.LogWarning(
                    "Длина ребра {EdgeId} расходится с Edges.Length * 100: получено {Computed} м, объявлено {Declared} м, расхождение {Deviation} процентов.",
                    edge.EdgeId,
                    lengthMeters,
                    declared,
                    deviation);
            }
        }

        return new EdgeInfo(edge, width, resolved.Known, lengthMeters, points);
    }

    /// <summary>
    /// Ширина проезда ребра и признак того, что она измерена по данным карты. Режимы, где ширина
    /// берётся из настройки по умолчанию, дают <c>Known = false</c>: классифицировать такой проезд
    /// как широкий нельзя.
    /// </summary>
    private (double Width, bool Known) ResolveWidth(
        WarehouseEdge edge,
        IReadOnlyList<MapPoint> points,
        MapRaster? raster,
        RoutePlannerOptions options)
    {
        switch (options.WidthSource)
        {
            case Domain.Traffic.WidthSource.Raster:
                if (raster is null)
                {
                    throw new InvalidOperationException(
                        $"Режим WidthSource=Raster требует растр карты, ребро {edge.EdgeId} осталось без ширины.");
                }

                return WidthFromRaster(edge, points, raster, options);

            case Domain.Traffic.WidthSource.Manual:
                var corridor = edge.Corridor;
                if (!string.IsNullOrWhiteSpace(corridor)
                    && options.ManualCorridorWidths.TryGetValue(corridor, out var manualWidth)
                    && manualWidth > 0)
                {
                    return (manualWidth, true);
                }

                if (!string.IsNullOrWhiteSpace(corridor))
                {
                    _logger.LogWarning(
                        "Ширина коридора {Corridor} ребра {EdgeId} не найдена в Routing:ManualCorridorWidths, применена ManualCorridorWidth {Width}.",
                        corridor,
                        edge.EdgeId,
                        options.ManualCorridorWidth);
                }

                return (options.ManualCorridorWidth, false);

            case Domain.Traffic.WidthSource.Default:
                return (options.DefaultCorridorWidth, false);

            default:
                throw new InvalidOperationException($"Неизвестный WidthSource: {options.WidthSource}.");
        }
    }

    private (double Width, bool Known) WidthFromRaster(
        WarehouseEdge edge,
        IReadOnlyList<MapPoint> points,
        MapRaster raster,
        RoutePlannerOptions options)
    {
        if (points.Count == 0)
        {
            _logger.LogWarning(
                "Траектория ребра {EdgeId} недоступна, ширина коридора взята из Routing:DefaultCorridorWidth {Width}.",
                edge.EdgeId,
                options.DefaultCorridorWidth);
            return (options.DefaultCorridorWidth, false);
        }

        var narrowest = double.MaxValue;
        foreach (var point in points)
        {
            var distance = raster.GetObstacleDistanceMeters(point.X, point.Y);
            if (distance < narrowest)
            {
                narrowest = distance;
            }
        }

        if (narrowest == double.MaxValue)
        {
            return (options.DefaultCorridorWidth, false);
        }

        return (2.0 * (narrowest + options.InflationRadius), true);
    }

    private static double DistanceByNodes(WarehouseGraph graph, WarehouseEdge edge)
    {
        if (!graph.Nodes.TryGetValue(edge.FromNodeId, out var from) || !graph.Nodes.TryGetValue(edge.ToNodeId, out var to))
        {
            return 0;
        }

        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static List<List<EdgeInfo>> GroupEdges(List<EdgeInfo> edgeInfos)
    {
        var parent = new int[edgeInfos.Count];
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

        var byNode = new Dictionary<Guid, List<int>>();
        for (var i = 0; i < edgeInfos.Count; i++)
        {
            foreach (var nodeId in new[] { edgeInfos[i].Edge.FromNodeId, edgeInfos[i].Edge.ToNodeId })
            {
                if (!byNode.TryGetValue(nodeId, out var list))
                {
                    list = new List<int>();
                    byNode[nodeId] = list;
                }

                list.Add(i);
            }
        }

        foreach (var nodeEdges in byNode.Values)
        {
            // Объединение разрешено только через узел степени 2: перекресток, тупик
            // и узел без ребер разрывают ресурс.
            if (nodeEdges.Count != 2)
            {
                continue;
            }

            var left = edgeInfos[nodeEdges[0]];
            var right = edgeInfos[nodeEdges[1]];

            // Стык версий карты и разный класс коридора тоже разрывают ресурс.
            if (left.Class != right.Class || left.Edge.MapKey != right.Edge.MapKey)
            {
                continue;
            }

            Union(nodeEdges[0], nodeEdges[1]);
        }

        var groups = new Dictionary<int, List<EdgeInfo>>();
        for (var i = 0; i < edgeInfos.Count; i++)
        {
            var root = Find(i);
            if (!groups.TryGetValue(root, out var list))
            {
                list = new List<EdgeInfo>();
                groups[root] = list;
            }

            list.Add(edgeInfos[i]);
        }

        var ordered = groups.Values
            .Select(group => group
                .OrderBy(info => info.Edge.EdgeId, StringComparer.Ordinal)
                .ThenBy(info => info.Edge.Id)
                .ToList())
            .OrderBy(group => group[0].Edge.EdgeId, StringComparer.Ordinal)
            .ThenBy(group => group[0].Edge.Id)
            .ToList();

        return ordered;
    }

    private static Dictionary<Guid, int> CountDegrees(List<WarehouseEdge> edges)
    {
        var degrees = new Dictionary<Guid, int>();
        foreach (var edge in edges)
        {
            degrees[edge.FromNodeId] = degrees.TryGetValue(edge.FromNodeId, out var from) ? from + 1 : 1;
            if (edge.ToNodeId != edge.FromNodeId)
            {
                degrees[edge.ToNodeId] = degrees.TryGetValue(edge.ToNodeId, out var to) ? to + 1 : 1;
            }
        }

        return degrees;
    }

    private static void EnsureUniqueMembership(
        List<TrafficResourceEdge> resourceEdges,
        List<TrafficResourceNode> resourceNodes)
    {
        var duplicateEdges = resourceEdges
            .GroupBy(link => link.EdgeId)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}/{group.First().AgvProfile}")
            .OrderBy(text => text, StringComparer.Ordinal)
            .ToList();

        if (duplicateEdges.Count > 0)
        {
            throw new InvalidOperationException(
                "На ребро и профиль построено больше одной строки ресурса: " + string.Join(", ", duplicateEdges) + ".");
        }

        // Узел с степенью больше двух получает и NODE-ресурс, и CONFLICT_ZONE,
        // больше двух связей на узел недопустимо.
        var overloadedNodes = resourceNodes
            .GroupBy(link => link.NodeId)
            .Where(group => group.Count() > 2)
            .Select(group => group.Key)
            .OrderBy(id => id)
            .ToList();

        if (overloadedNodes.Count > 0)
        {
            throw new InvalidOperationException(
                "Узел попал более чем в два ресурса: "
                + string.Join(", ", overloadedNodes.Select(id => id.ToString())) + ".");
        }
    }

    private void AddNarrowCorridorResources(
        WarehouseGraph graph,
        Guid mapVersionId,
        RoutePlannerOptions options,
        AgvProfile profile,
        List<EdgeInfo> edgeInfos,
        Dictionary<Guid, Guid> resourceByEdge,
        Dictionary<Guid, Guid> nodeResourceIds,
        List<TrafficResource> resources)
    {
        var widths = edgeInfos
            .Select(info => new EdgeWidth(
                mapVersionId,
                info.Edge.Id,
                info.Width,
                info.LengthMeters,
                info.Points.Count,
                info.WidthKnown ? WidthSource.Manual : WidthSource.Default,
                null))
            .ToList();

        var groups = NarrowCorridorDetector.Detect(graph, widths, options);
        if (groups.Count == 0)
        {
            return;
        }

        var edgeById = edgeInfos
            .GroupBy(info => info.Edge.EdgeId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Edge, StringComparer.Ordinal);
        var nodeById = graph.Nodes.Values
            .GroupBy(node => node.NodeId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var members = new HashSet<Guid>();
            foreach (var groupEdge in group.Edges)
            {
                if (edgeById.TryGetValue(groupEdge.EdgeId, out var edge)
                    && resourceByEdge.TryGetValue(edge.Id, out var resourceId))
                {
                    members.Add(resourceId);
                }
            }

            foreach (var nodeCode in group.NodeIds)
            {
                if (nodeById.TryGetValue(nodeCode, out var node)
                    && nodeResourceIds.TryGetValue(node.Id, out var resourceId))
                {
                    members.Add(resourceId);
                }
            }

            var composition = string.Join(
                ",",
                group.Edges.Select(edge => edge.EdgeId).OrderBy(id => id, StringComparer.Ordinal));
            var key = string.Create(
                CultureInfo.InvariantCulture,
                $"{profile.Name}:{group.Code}:{composition}");
            var resourceIdCorridor = DeterministicId.FromString(mapVersionId, key);

            resources.Add(new TrafficResource(
                resourceIdCorridor,
                mapVersionId,
                group.Code,
                profile.Name,
                TrafficResourceType.NARROW_CORRIDOR,
                Capacity: 1,
                MinEntryInterval: 0,
                MaxOccupancyTime: 0,
                IsActive: true));

            _corridors?.Register(
                mapVersionId,
                profile.Name,
                group.Code,
                resourceIdCorridor,
                members,
                group.NodeIds,
                group.BoundaryNodeIds);
        }
    }

    private static List<ResourceConflict> BuildConflicts(
        List<EdgeInfo> edgeInfos,
        List<WarehouseEdge> edges,
        Dictionary<Guid, Guid> resourceByEdge,
        AgvProfile profile,
        IReadOnlyDictionary<Guid, Guid> nodeResourceIds)
    {
        var conflicts = new HashSet<(Guid, Guid)>();
        var sharedNodePairs = new HashSet<(Guid, Guid)>();

        var nodeOwners = new Dictionary<Guid, List<Guid>>();
        foreach (var edge in edges)
        {
            if (!resourceByEdge.TryGetValue(edge.Id, out var resourceId))
            {
                continue;
            }

            foreach (var nodeId in new[] { edge.FromNodeId, edge.ToNodeId })
            {
                if (!nodeOwners.TryGetValue(nodeId, out var list))
                {
                    list = new List<Guid>();
                    nodeOwners[nodeId] = list;
                }

                if (!list.Contains(resourceId))
                {
                    list.Add(resourceId);
                }
            }
        }

        foreach (var ownersList in nodeOwners.Values)
        {
            ownersList.Sort();
            for (var i = 0; i < ownersList.Count; i++)
            {
                for (var j = i + 1; j < ownersList.Count; j++)
                {
                    var pair = Order(ownersList[i], ownersList[j]);
                    sharedNodePairs.Add(pair);
                    conflicts.Add(pair);
                }
            }
        }

        var cellSize = Math.Max(profile.WidthMeters, 0.1);
        var grid = new Dictionary<(int, int), Dictionary<Guid, List<MapPoint>>>();
        foreach (var info in edgeInfos)
        {
            if (!resourceByEdge.TryGetValue(info.Edge.Id, out var resourceId))
            {
                continue;
            }

            foreach (var point in info.Points)
            {
                var cell = ((int)Math.Floor(point.X / cellSize), (int)Math.Floor(point.Y / cellSize));
                if (!grid.TryGetValue(cell, out var inCell))
                {
                    inCell = new Dictionary<Guid, List<MapPoint>>();
                    grid[cell] = inCell;
                }

                if (!inCell.TryGetValue(resourceId, out var points))
                {
                    points = new List<MapPoint>();
                    inCell[resourceId] = points;
                }

                points.Add(point);
            }
        }

        var geometric = new HashSet<(Guid, Guid)>();

        // Пары ресурсов проверяются по ячейке и восьми ее соседям: точки двух ресурсов
        // могут оказаться в разных ячейках, но ближе ширины робота.
        var cellKeys = grid.Keys
            .OrderBy(cell => cell.Item1)
            .ThenBy(cell => cell.Item2)
            .ToList();

        foreach (var cell in cellKeys)
        {
            var vicinity = new Dictionary<Guid, List<MapPoint>>();
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (!grid.TryGetValue((cell.Item1 + dx, cell.Item2 + dy), out var neighbour))
                    {
                        continue;
                    }

                    foreach (var (resourceId, points) in neighbour)
                    {
                        if (!vicinity.TryGetValue(resourceId, out var merged))
                        {
                            merged = new List<MapPoint>();
                            vicinity[resourceId] = merged;
                        }

                        merged.AddRange(points);
                    }
                }
            }

            if (vicinity.Count < 2)
            {
                continue;
            }

            var ids = vicinity.Keys.ToList();
            ids.Sort();
            for (var i = 0; i < ids.Count; i++)
            {
                for (var j = i + 1; j < ids.Count; j++)
                {
                    var pair = (ids[i], ids[j]);
                    if (sharedNodePairs.Contains(pair) || geometric.Contains(pair))
                    {
                        continue;
                    }

                    if (MinDistance(vicinity[ids[i]], vicinity[ids[j]]) < profile.WidthMeters)
                    {
                        geometric.Add(pair);
                    }
                }
            }
        }

        foreach (var pair in geometric)
        {
            conflicts.Add(pair);
        }

        // Узловой ресурс конфликтует с коридором, в который входит инцидентное узлу ребро:
        // один робот не должен держать узел, пока другой едет по этому коридору.
        var nodeInCorridor = new HashSet<(Guid, Guid)>();
        foreach (var edge in edges)
        {
            if (!resourceByEdge.TryGetValue(edge.Id, out var corridorResourceId))
            {
                continue;
            }

            foreach (var nodeId in new[] { edge.FromNodeId, edge.ToNodeId })
            {
                if (!nodeResourceIds.TryGetValue(nodeId, out var nodeResourceId)
                    || nodeResourceId == corridorResourceId)
                {
                    continue;
                }

                nodeInCorridor.Add((nodeResourceId, corridorResourceId));
                nodeInCorridor.Add((corridorResourceId, nodeResourceId));
            }
        }

        var result = conflicts
            .Select(pair => new ResourceConflict(
                pair.Item1,
                pair.Item2,
                sharedNodePairs.Contains(pair) ? "SHARED_NODE" : "GEOMETRIC_OVERLAP"))
            .Concat(nodeInCorridor.Select(pair => new ResourceConflict(pair.Item1, pair.Item2, "NODE_IN_CORRIDOR")))
            .OrderBy(conflict => conflict.ResourceId)
            .ThenBy(conflict => conflict.ConflictingResourceId)
            .ToList();

        return result;
    }

    private static (Guid, Guid) Order(Guid left, Guid right) =>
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
                var distance = Math.Sqrt((dx * dx) + (dy * dy));
                if (distance < min)
                {
                    min = distance;
                }
            }
        }

        return min;
    }

    private static int CompareResourceEdges(TrafficResourceEdge left, TrafficResourceEdge right)
    {
        var byResource = left.TrafficResourceId.CompareTo(right.TrafficResourceId);
        if (byResource != 0)
        {
            return byResource;
        }

        var byEdge = left.EdgeId.CompareTo(right.EdgeId);
        return byEdge != 0 ? byEdge : string.CompareOrdinal(left.Direction, right.Direction);
    }

    private static int CompareResourceNodes(TrafficResourceNode left, TrafficResourceNode right)
    {
        var byResource = left.TrafficResourceId.CompareTo(right.TrafficResourceId);
        return byResource != 0 ? byResource : left.NodeId.CompareTo(right.NodeId);
    }

    private sealed record EdgeInfo(
        WarehouseEdge Edge,
        double Width,
        bool WidthKnown,
        double LengthMeters,
        IReadOnlyList<MapPoint> Points)
    {
        public int Nmax { get; init; }

        public CorridorClass Class { get; init; } = CorridorClass.C1;
    }
}

/// <summary>
/// Значения направлений обхода ребра.
/// </summary>
public static class TrafficDirections
{
    /// <summary>Прямое направление от <c>FromNodeId</c> к <c>ToNodeId</c>.</summary>
    public const string Forward = "FORWARD";

    /// <summary>Обратное направление от <c>ToNodeId</c> к <c>FromNodeId</c>.</summary>
    public const string Backward = "BACKWARD";
}

/// <summary>
/// Детерминированные идентификаторы ресурсов: GUID выводится из кода ресурса,
/// поэтому повторный расчет на той же карте дает те же значения.
/// </summary>
public static class DeterministicId
{
    /// <summary>
    /// Считает GUID из ключа версии карты и кода ресурса: две версии одной карты
    /// с одинаковым кодом получают разные идентификаторы.
    /// </summary>
    /// <param name="mapVersionId">Идентификатор версии карты (<c>vrt_MapVersion."Id"</c>).</param>
    /// <param name="value">Ключ ресурса, например <c>801-C1-1</c>.</param>
    /// <returns>Детерминированный GUID.</returns>
    public static Guid FromString(Guid mapVersionId, string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"{mapVersionId:N}:{value}");

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}

/// <summary>
/// Разбор имени файла растра на величину инфляции в сантиметрах, например <c>H80</c>.
/// </summary>
public static class RasterNameParser
{
    /// <summary>
    /// Ищет в имени файла метку <c>H&lt;число&gt;</c>.
    /// </summary>
    /// <param name="fileName">Имя файла растра.</param>
    /// <returns>Величина инфляции в сантиметрах либо <c>null</c>.</returns>
    public static double? TryReadInflationCentimeters(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        foreach (var part in name.Split('_', '-', '.'))
        {
            if (part.Length < 2 || part[0] is not ('H' or 'h'))
            {
                continue;
            }

            if (double.TryParse(part[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0)
            {
                return value;
            }
        }

        return null;
    }
}
