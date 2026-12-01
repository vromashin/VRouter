using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Planning;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Обход занятых ресурсов поверх планера A*: запрос строится с
/// <see cref="RoutePlanRequest.ExcludedResourceIds"/>, поэтому планер ищет маршрут без ресурсов,
/// которые мешают роботу. Дополнительное время обхода считается тем же расчетом
/// (<see cref="RouteTimelineCalculator"/>), что и у исходного маршрута: по нему
/// <see cref="SegmentRoutePlanner"/> выбирает между ожиданием и обходом.
/// </summary>
public sealed class PlannerRouteDetourSource : IRouteDetourSource
{
    private readonly IPathPlanner _planner;
    private readonly IWarehouseGraphRepository _graphs;
    private readonly ITrafficResourceLookup _lookup;
    private readonly RouteTimelineCalculator _timelines;
    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly ILogger<PlannerRouteDetourSource>? _logger;

    /// <summary>
    /// Создает источник обхода.
    /// </summary>
    /// <param name="planner">Планер A*: маршрут с запретом ресурсов.</param>
    /// <param name="graphs">Граф карты: коды узлов и ребер для адаптера маршрута.</param>
    /// <param name="lookup">Ресурсы версии карты для профиля робота.</param>
    /// <param name="timelines">Расчет времени обхода.</param>
    /// <param name="options">Параметры <c>Routing</c>: профиль робота по умолчанию.</param>
    /// <param name="logger">Журнал; необязателен, чтобы источник собирался в тестах без логгера.</param>
    public PlannerRouteDetourSource(
        IPathPlanner planner,
        IWarehouseGraphRepository graphs,
        ITrafficResourceLookup lookup,
        RouteTimelineCalculator timelines,
        IOptions<RoutePlannerOptions> options,
        ILogger<PlannerRouteDetourSource>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(graphs);
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(timelines);
        ArgumentNullException.ThrowIfNull(options);

        _planner = planner;
        _graphs = graphs;
        _lookup = lookup;
        _timelines = timelines;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<RouteDetourResult?> DetourAsync(RouteDetourRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.MapId)
            || string.IsNullOrWhiteSpace(request.FromNodeCode)
            || string.IsNullOrWhiteSpace(request.ToNodeCode))
        {
            return null;
        }

        var mapId = request.MapId!;
        var profile = _options.Value.DefaultAgvProfile;

        var graph = await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
        if (graph is null)
        {
            _logger?.LogWarning("Обход робота {RobotId}: граф карты {Map} не найден", request.RobotId, mapId);
            return null;
        }

        var map = await _lookup.GetAsync(mapId, profile, ct).ConfigureAwait(false);
        if (map is null)
        {
            _logger?.LogWarning(
                "Обход робота {RobotId}: ресурсов трафика карты {Map} нет",
                request.RobotId,
                mapId);
            return null;
        }

        var from = FindNode(graph, request.FromNodeCode!);
        var to = FindNode(graph, request.ToNodeCode!);
        if (from is null || to is null || from.Id == to.Id)
        {
            return null;
        }

        var excluded = new HashSet<Guid>(request.BannedResourceIds);
        var plan = await _planner
            .PlanAsync(
                new RoutePlanRequest(mapId, profile, from.Id, to.Id, request.HasLoad, excluded),
                ct)
            .ConfigureAwait(false);

        if (!plan.Found || plan.Route is null)
        {
            _logger?.LogInformation(
                "Обход робота {RobotId} {From} -> {To}: пути без ресурсов {Resources} нет ({Reason})",
                request.RobotId,
                request.FromNodeCode,
                request.ToNodeCode,
                string.Join(", ", excluded),
                plan.Reason);
            return null;
        }

        var legs = PlannedRouteLegAdapter.TryBuild(plan.Route, graph, map);
        if (legs is null || legs.Count == 0)
        {
            return null;
        }

        var timeline = _timelines.Calculate(legs, request.Start, request.HasLoad);
        var extra = timeline.TotalSeconds - request.BaseSeconds;

        _logger?.LogInformation(
            "Обход робота {RobotId} {From} -> {To}: длина {Length:F2} м, длительность {Total:F1} с, дороже на {Extra:F1} с",
            request.RobotId,
            request.FromNodeCode,
            request.ToNodeCode,
            plan.Route.TotalLengthMeters,
            timeline.TotalSeconds,
            extra);

        return new RouteDetourResult(legs, Math.Max(0, extra), excluded);
    }

    /// <summary>Узел графа по коду VDA.</summary>
    private static Domain.Graph.WarehouseNode? FindNode(Domain.Graph.WarehouseGraph graph, string nodeCode) =>
        graph.Nodes.Values.FirstOrDefault(node => string.Equals(node.NodeId, nodeCode, StringComparison.Ordinal));
}
