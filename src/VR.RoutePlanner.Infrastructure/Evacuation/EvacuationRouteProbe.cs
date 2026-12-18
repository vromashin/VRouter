using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;

namespace VR.RoutePlanner.Infrastructure.Evacuation;

/// <summary>
/// Проверка реального маршрута эвакуации: A* до узла стоянки, сборка участков по
/// ограничениям карты и <see cref="SegmentOrderPlanner"/> с проверкой резервов, матрицы,
/// буфера и очереди направлений. Диагностическое исключение применяет
/// <see cref="SegmentOrderPlanner"/>/движок правил только к стоянке кандидата.
/// </summary>
public sealed class EvacuationRouteProbe : IEvacuationRouteProbe
{
    private readonly IPathPlanner _paths;
    private readonly SegmentOrderPlanner _segments;
    private readonly IWarehouseGraphRepository _graphs;
    private readonly ITrafficResourceLookup _lookup;
    private readonly IOptions<RoutePlannerOptions> _options;

    /// <summary>Создает проверку маршрута.</summary>
    /// <param name="paths">Планировщик A*.</param>
    /// <param name="segments">Планировщик участков и резервов.</param>
    /// <param name="graphs">Графы карт.</param>
    /// <param name="lookup">Ресурсы трафика карты.</param>
    /// <param name="options">Параметры маршрутизации.</param>
    public EvacuationRouteProbe(
        IPathPlanner paths,
        SegmentOrderPlanner segments,
        IWarehouseGraphRepository graphs,
        ITrafficResourceLookup lookup,
        IOptions<RoutePlannerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(graphs);
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(options);
        _paths = paths;
        _segments = segments;
        _graphs = graphs;
        _lookup = lookup;
        _options = options;
    }

    /// <inheritdoc />
    public async Task<EvacuationRouteProbeResult> ProbeAsync(
        EvacuationRouteProbeRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        WarehouseGraph graph;
        try
        {
            graph = await _graphs.LoadAsync(request.MapId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
        {
            return EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.NoRoute, "граф карты не прогрет");
        }

        var from = graph.Nodes.Values.FirstOrDefault(node =>
            string.Equals(node.NodeId, request.FromNodeId, StringComparison.Ordinal));
        var to = graph.Nodes.Values.FirstOrDefault(node =>
            string.Equals(node.NodeId, request.ToNodeId, StringComparison.Ordinal));
        if (from is null || to is null)
        {
            return EvacuationRouteProbeResult.Denied(
                EvacuationReasonCodes.NoRoute,
                from is null ? "исходный узел не найден" : "целевой узел не найден");
        }

        var profile = _options.Value.DefaultAgvProfile;
        var map = await _lookup.GetAsync(request.MapId, profile, ct).ConfigureAwait(false);
        if (map is null)
        {
            return EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.NoRoute, "нет ресурсов трафика");
        }

        var plan = await _paths.PlanAsync(
            new RoutePlanRequest(request.MapId, profile, from.Id, to.Id, HasLoad: false),
            ct).ConfigureAwait(false);
        if (!plan.Found || plan.Route is null)
        {
            return EvacuationRouteProbeResult.Denied(
                EvacuationReasonCodes.NoRoute,
                plan.Reason ?? "маршрут не найден");
        }

        var legs = PlannedRouteLegAdapter.TryBuild(plan.Route, graph, map);
        if (legs is null || legs.Count == 0)
        {
            return EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.NoRoute, "маршрут не разложен в участки");
        }

        var planned = await _segments.PlanAsync(
            new SegmentOrderPlanningRequest(
                request.RobotId,
                request.MapId,
                "EVAC_PROBE",
                request.Start,
                HasLoad: false,
                plan.Route,
                graph),
            ct).ConfigureAwait(false);
        if (planned.IsBlocked)
        {
            return EvacuationRouteProbeResult.Denied(
                EvacuationReasonCodes.ReservationBlocked,
                planned.BlockedResourceCode is null
                    ? "маршрут заблокирован ограничениями"
                    : $"ресурс {planned.BlockedResourceCode} занят роботом {planned.BlockedByRobotId ?? "неизвестно"}",
                planned.BlockedResourceCode,
                planned.BlockedByRobotId);
        }

        if (!planned.HasTimeline)
        {
            return EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.NoRoute, "маршрут не рассчитан");
        }

        return EvacuationRouteProbeResult.Ok();
    }
}
