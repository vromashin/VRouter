using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Что получилось из планирования с безопасными интервалами для заказа.
/// </summary>
public enum SegmentOrderPlanningOutcome
{
    /// <summary>Маршрут с временами ресурсов получен: окна резервов берутся из него.</summary>
    Planned,

    /// <summary>Времена не считаются (нет карты, ресурсов или ребер графа): работает прежний путь.</summary>
    Skipped,

    /// <summary>Маршрут заблокирован чужим резервом: заказ не выдается.</summary>
    Blocked,
}

/// <summary>
/// Итог планирования заказа с безопасными интервалами.
/// </summary>
/// <param name="Outcome">Что получилось.</param>
/// <param name="Timeline">Времена ресурсов маршрута, если <see cref="SegmentOrderPlanningOutcome.Planned"/>.</param>
/// <param name="RouteOutcome">Исход планировщика: свободный маршрут, ожидание или отказ.</param>
/// <param name="Waits">Ожидание по коду безопасной точки, секунды.</param>
/// <param name="BlockedResourceId">Ресурс, который не удалось получить, при отказе.</param>
/// <param name="BlockedResourceCode">Код ресурса, который не удалось получить, при отказе.</param>
/// <param name="BlockedByRobotId">Робот, удерживающий ресурс, при отказе.</param>
/// <param name="Segments">Участки выдачи движения по горизонту, если маршрут посчитан.</param>
/// <param name="Options">Рассмотренные варианты маршрута для телеметрии: выбранный первым.</param>
/// <param name="Legs">Выбранные ребра рассчитанного варианта, в том числе обхода.</param>
public sealed record SegmentOrderPlanningResult(
    SegmentOrderPlanningOutcome Outcome,
    RouteTimeline? Timeline = null,
    SegmentRouteOutcome RouteOutcome = SegmentRouteOutcome.Planned,
    IReadOnlyDictionary<string, double>? Waits = null,
    Guid BlockedResourceId = default,
    string? BlockedResourceCode = null,
    string? BlockedByRobotId = null,
    IReadOnlyList<RouteSegmentRange>? Segments = null,
    IReadOnlyList<RouteVariantOption>? Options = null,
    IReadOnlyList<RouteTimeLeg>? Legs = null)
{
    /// <summary>Времена ресурсов посчитаны: заказ выдается по окнам, а не по всему горизонту.</summary>
    public bool HasTimeline => Outcome == SegmentOrderPlanningOutcome.Planned && Timeline is not null;

    /// <summary>Маршрут заблокирован чужим резервом.</summary>
    public bool IsBlocked => Outcome == SegmentOrderPlanningOutcome.Blocked;

    /// <summary>Времена не считаются, работает прежний путь выдачи заказа.</summary>
    public static SegmentOrderPlanningResult Skipped() => new(SegmentOrderPlanningOutcome.Skipped);

    /// <summary>Маршрут с временами ресурсов.</summary>
    /// <param name="plan">Итог <see cref="SegmentRoutePlanner"/>.</param>
    /// <returns>Итог с временами и участками.</returns>
    public static SegmentOrderPlanningResult Planned(SegmentRoutePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return new(
            SegmentOrderPlanningOutcome.Planned,
            plan.Timeline,
            plan.Outcome,
            plan.Waits,
            Segments: plan.Segments,
            Options: plan.Options,
            Legs: plan.Legs);
    }

    /// <summary>Отказ: маршрут заблокирован чужим резервом.</summary>
    /// <param name="plan">Итог <see cref="SegmentRoutePlanner"/> с исходом <c>Blocked</c>.</param>
    /// <returns>Итог с ресурсом и владельцем отказа.</returns>
    public static SegmentOrderPlanningResult Blocked(SegmentRoutePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return new(
            SegmentOrderPlanningOutcome.Blocked,
            plan.Timeline,
            plan.Outcome,
            plan.Waits,
            plan.BlockedResourceId ?? Guid.Empty,
            plan.BlockedResourceCode,
            plan.BlockedByRobotId);
    }
}

/// <summary>
/// Вход планирования заказа с безопасными интервалами: маршрут A*, карта и время старта.
/// </summary>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="MapId">Внешний идентификатор карты из <c>state</c>, например <c>801</c>.</param>
/// <param name="OrderId">Заказ, к которому относится расчет: ключ расчета времен.</param>
/// <param name="Start">Время прибытия в первый узел маршрута, UTC.</param>
/// <param name="HasLoad">Робот с грузом: скорость умножается на <c>LoadSpeedFactor</c>.</param>
/// <param name="Route">Маршрут планера A*.</param>
/// <param name="Graph">Граф карты: источник кодов узлов и ребер.</param>
public sealed record SegmentOrderPlanningRequest(
    string RobotId,
    string MapId,
    string OrderId,
    DateTimeOffset Start,
    bool HasLoad,
    PlannedRoute Route,
    WarehouseGraph Graph);

/// <summary>
/// Планирование заказа с безопасными интервалами: адаптер маршрута, ожидание или отказ
/// и запись времен в <see cref="ISegmentTimelineCache"/> для окон резервов.
///
/// Если передан источник обхода (<see cref="IRouteDetourSource"/>), занятые ресурсы обходятся
/// маршрутом планера A* с запретом этих ресурсов; выбор между ожиданием и обходом делает
/// <see cref="SegmentRoutePlanner"/> по <c>Routing:Segments:DetourPenaltySeconds</c>.
/// </summary>
public sealed class SegmentOrderPlanner
{
    private readonly SegmentRoutePlanner _planner;
    private readonly ITrafficResourceLookup _lookup;
    private readonly ISegmentTimelineCache _cache;
    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly ILogger<SegmentOrderPlanner>? _logger;
    private readonly IRouteDetourSource? _detour;

    /// <summary>
    /// Создает планировщик заказа.
    /// </summary>
    /// <param name="planner">Планировщик с безопасными интервалами.</param>
    /// <param name="lookup">Разрешение ресурсов карты и профиля.</param>
    /// <param name="cache">Времена маршрута по роботу: вход окон резервов.</param>
    /// <param name="options">Параметры <c>Routing</c>: профиль робота по умолчанию.</param>
    /// <param name="logger">Журнал; необязателен, чтобы планировщик собирался в тестах без логгера.</param>
    /// <param name="detour">Источник обхода поверх <c>IPathPlanner</c>; <c>null</c> — обход не запрашивается.</param>
    public SegmentOrderPlanner(
        SegmentRoutePlanner planner,
        ITrafficResourceLookup lookup,
        ISegmentTimelineCache cache,
        IOptions<RoutePlannerOptions> options,
        ILogger<SegmentOrderPlanner>? logger = null,
        IRouteDetourSource? detour = null)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);

        _planner = planner;
        _lookup = lookup;
        _cache = cache;
        _options = options;
        _logger = logger;
        _detour = detour;
    }

    /// <summary>
    /// Считает времена ресурсов маршрута и проверяет их против активных резервов.
    /// </summary>
    /// <param name="request">Маршрут A*, карта, заказ и время старта.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Времена ресурсов, пропуск расчета либо отказ с ресурсом.</returns>
    public async Task<SegmentOrderPlanningResult> PlanAsync(
        SegmentOrderPlanningRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RobotId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OrderId);
        ArgumentNullException.ThrowIfNull(request.Route);
        ArgumentNullException.ThrowIfNull(request.Graph);

        var profile = _options.Value.DefaultAgvProfile;
        var map = await _lookup.GetAsync(request.MapId, profile, ct).ConfigureAwait(false);
        if (map is null)
        {
            _logger?.LogWarning(
                "Заказ {OrderId} робота {RobotId}: ресурсов трафика для карты {Map} и профиля {Profile} нет, времена не считаются",
                request.OrderId,
                request.RobotId,
                request.MapId,
                profile);
            return SegmentOrderPlanningResult.Skipped();
        }

        var legs = PlannedRouteLegAdapter.TryBuild(request.Route, request.Graph, map);
        if (legs is null)
        {
            _logger?.LogWarning(
                "Заказ {OrderId} робота {RobotId}: в графе карты {Map} нет ребер или узлов маршрута, времена не считаются",
                request.OrderId,
                request.RobotId,
                request.MapId);
            return SegmentOrderPlanningResult.Skipped();
        }

        var plan = await _planner
            .PlanAsync(
                new SegmentRoutePlanningRequest(
                    request.RobotId,
                    map.MapVersionId,
                    request.Start,
                    request.HasLoad,
                    legs,
                    request.MapId),
                _detour,
                ct)
            .ConfigureAwait(false);

        if (plan.IsBlocked)
        {
            _logger?.LogWarning(
                "Заказ {OrderId} робота {RobotId}: маршрут заблокирован ресурсом {Resource} робота {Owner}",
                request.OrderId,
                request.RobotId,
                plan.BlockedResourceCode,
                plan.BlockedByRobotId);
            return SegmentOrderPlanningResult.Blocked(plan);
        }

        // Времена хранятся по роботу: этим же ключом их читает диспетчер трафика при state.
        _cache.Store(new SegmentTimelineEntry(
            request.RobotId,
            request.OrderId,
            map.MapVersionId,
            plan.Timeline,
            request.Start));

        if (plan.Waits.Count > 0)
        {
            _logger?.LogInformation(
                "Заказ {OrderId} робота {RobotId}: ожидание в безопасных точках {Waits} с",
                request.OrderId,
                request.RobotId,
                string.Join(", ", plan.Waits.Select(pair => $"{pair.Key}={pair.Value:F1}")));
        }

        return SegmentOrderPlanningResult.Planned(plan);
    }
}
