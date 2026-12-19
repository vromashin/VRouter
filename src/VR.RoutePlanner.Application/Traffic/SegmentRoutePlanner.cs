using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Итог планирования с безопасными интервалами.
/// </summary>
public enum SegmentRouteOutcome
{
    /// <summary>Окна ресурсов свободны: маршрут выдается как есть.</summary>
    Planned,

    /// <summary>Маршрут сдвинут ожиданием в безопасной точке.</summary>
    Wait,

    /// <summary>Маршрут перестроен обходом занятых ресурсов.</summary>
    Detour,

    /// <summary>Ни сдвиг, ни обход невозможны.</summary>
    Blocked,
}

/// <summary>
/// Рассмотренный вариант маршрута: главный, ожидание в безопасной точке или обход.
/// Служит источником строк <c>vrt_TelemetryAlternative</c>.
/// </summary>
/// <param name="DistanceMeters">Длина варианта, метры.</param>
/// <param name="DurationSeconds">Время варианта, секунды.</param>
/// <param name="WaitingSeconds">Ожидание в безопасных точках, секунды.</param>
/// <param name="Score">Оценка варианта; 0, пока метрика <c>J</c> не посчитана.</param>
/// <param name="Chosen">Вариант выбран к исполнению.</param>
/// <param name="Reason">Причина выбора или отказа.</param>
public sealed record RouteVariantOption(
    double DistanceMeters,
    double DurationSeconds,
    double WaitingSeconds,
    double Score,
    bool Chosen,
    string? Reason);

/// <summary>
/// Маршрут с временами и точками ожидания либо отказ <see cref="SegmentRouteOutcome.Blocked"/>.
/// </summary>
/// <param name="Outcome">Что получилось: свободный маршрут, ожидание, обход или отказ.</param>
/// <param name="Timeline">Времена ресурсов последнего варианта маршрута.</param>
/// <param name="Waits">Ожидание по коду безопасной точки, секунды.</param>
/// <param name="BlockedResourceId">Ресурс, который не удалось получить, при отказе.</param>
/// <param name="BlockedResourceCode">Код ресурса, который не удалось получить, при отказе.</param>
/// <param name="BlockedByRobotId">Робот, удерживающий ресурс, при отказе.</param>
/// <param name="BannedResourceIds">Ресурсы, запрещенные обходом.</param>
/// <param name="Segments">Участки выдачи движения по горизонту; пусто при отказе.</param>
/// <param name="Options">Рассмотренные варианты: выбранный первым, затем отклоненные.</param>
/// <param name="Legs">Выбранные ребра рассчитанного варианта, в том числе обхода.</param>
public sealed record SegmentRoutePlan(
    SegmentRouteOutcome Outcome,
    RouteTimeline Timeline,
    IReadOnlyDictionary<string, double> Waits,
    Guid? BlockedResourceId = null,
    string? BlockedResourceCode = null,
    string? BlockedByRobotId = null,
    IReadOnlyCollection<Guid>? BannedResourceIds = null,
    IReadOnlyList<RouteSegmentRange>? Segments = null,
    IReadOnlyList<RouteVariantOption>? Options = null,
    IReadOnlyList<RouteTimeLeg>? Legs = null)
{
    /// <summary>Маршрут заблокирован: ни сдвиг, ни обход не помогли.</summary>
    public bool IsBlocked => Outcome == SegmentRouteOutcome.Blocked;

    /// <summary>Отказ с ресурсом и владельцем.</summary>
    /// <param name="timeline">Времена последнего варианта маршрута.</param>
    /// <param name="resourceId">Ресурс из решения.</param>
    /// <param name="resourceCode">Код ресурса.</param>
    /// <param name="blockedByRobotId">Владелец резерва.</param>
    /// <returns>План с исходом <see cref="SegmentRouteOutcome.Blocked"/>.</returns>
    public static SegmentRoutePlan Blocked(
        RouteTimeline timeline,
        Guid resourceId,
        string? resourceCode,
        string? blockedByRobotId) =>
        new(SegmentRouteOutcome.Blocked, timeline, new Dictionary<string, double>(StringComparer.Ordinal),
            resourceId, resourceCode, blockedByRobotId);
}

/// <summary>
/// Вход планирования с безопасными интервалами: маршрут планера A* и текущий момент.
/// </summary>
/// <param name="RobotId">Серийный номер робота: свои резервы в конфликтах не учитываются.</param>
/// <param name="MapVersionId">Версия карты <c>vrt_Reservation.MapVersionId</c>.</param>
/// <param name="Start">Время прибытия в первый узел маршрута, UTC.</param>
/// <param name="HasLoad">Робот с грузом: скорость умножается на <c>LoadSpeedFactor</c>.</param>
/// <param name="Legs">Ребра маршрута A* по порядку движения.</param>
/// <param name="MapId">
/// Внешний идентификатор карты, например <c>801</c>: по нему источник обхода
/// (<see cref="IRouteDetourSource"/>) строит маршрут планером A*. <c>null</c> — обход не запрашивается.
/// </param>
public sealed record SegmentRoutePlanningRequest(
    string RobotId,
    Guid MapVersionId,
    DateTimeOffset Start,
    bool HasLoad,
    IReadOnlyList<RouteTimeLeg> Legs,
    string? MapId = null);

/// <summary>
/// Запрос обхода у планера A*: построить маршрут без запрещенных ресурсов.
/// </summary>
/// <param name="RobotId">Робот, для которого строится обход.</param>
/// <param name="MapVersionId">Версия карты.</param>
/// <param name="BannedResourceIds">Ресурсы, которые обход должен обойти.</param>
/// <param name="MapId">Внешний идентификатор карты для <c>IPathPlanner</c>.</param>
/// <param name="FromNodeCode">Код узла старта обхода, например <c>wa152</c>.</param>
/// <param name="ToNodeCode">Код узла цели обхода.</param>
/// <param name="HasLoad">Робот с грузом: скорость умножается на <c>LoadSpeedFactor</c>.</param>
/// <param name="Start">Время прибытия в первый узел маршрута, UTC.</param>
/// <param name="BaseSeconds">Время текущего маршрута, секунды: база сравнения обхода с ожиданием.</param>
public sealed record RouteDetourRequest(
    string RobotId,
    Guid MapVersionId,
    IReadOnlyCollection<Guid> BannedResourceIds,
    string? MapId = null,
    string? FromNodeCode = null,
    string? ToNodeCode = null,
    bool HasLoad = false,
    DateTimeOffset Start = default,
    double BaseSeconds = 0);

/// <summary>
/// Обход от планера A*: маршрут без запрещенных ресурсов и его дополнительное время.
/// </summary>
/// <param name="Legs">Ребра обхода по порядку движения.</param>
/// <param name="ExtraSeconds">Дополнительное время обхода относительно исходного маршрута, секунды.</param>
/// <param name="BannedResourceIds">Ресурсы, которые планер запретил при поиске обхода.</param>
public sealed record RouteDetourResult(
    IReadOnlyList<RouteTimeLeg> Legs,
    double ExtraSeconds,
    IReadOnlyCollection<Guid> BannedResourceIds);

/// <summary>
/// Источник обхода: поиск маршрута с запретом мешающих ресурсов.
/// Реализация поверх <c>IPathPlanner</c> подключается на шаге выдачи участками.
/// </summary>
public interface IRouteDetourSource
{
    /// <summary>
    /// Строит обход без запрещенных ресурсов.
    /// </summary>
    /// <param name="request">Робот, версия карты и запрещенные ресурсы.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Обход либо <c>null</c>, если пути без занятых ресурсов нет.</returns>
    Task<RouteDetourResult?> DetourAsync(RouteDetourRequest request, CancellationToken ct);
}

/// <summary>
/// Планирование с безопасными интервалами: считает времена ресурсов, сверяет окна с активными
/// резервами и либо сдвигает маршрут ожиданием в безопасной точке, либо берет обход, если он
/// короче ожидания с учетом <c>Routing:Segments:DetourPenaltySeconds</c>.
/// </summary>
public sealed class SegmentRoutePlanner
{
    /// <summary>Предельное число обходов на один маршрут.</summary>
    private const int MaxDetours = 2;

    private readonly RouteTimelineCalculator _timelines;
    private readonly ResourceWindowPlanner _windows;
    private readonly IReservationEngine _engine;
    private readonly SegmentOptions _segments;
    private readonly INarrowCorridorCatalog? _corridors;
    private readonly ILogger<SegmentRoutePlanner>? _logger;

    /// <summary>
    /// Создает планировщик с безопасными интервалами.
    /// </summary>
    /// <param name="timelines">Расчет времени прибытия и убытия.</param>
    /// <param name="windows">Проверка окон против активных резервов.</param>
    /// <param name="engine">Чтение активных резервов.</param>
    /// <param name="segments">Параметры <c>Routing:Segments</c>.</param>
    /// <param name="corridors">Каталог групп узких коридоров; необязателен в тестах без коридоров.</param>
    /// <param name="logger">Журнал; необязателен, чтобы планировщик собирался в тестах без логгера.</param>
    public SegmentRoutePlanner(
        RouteTimelineCalculator timelines,
        ResourceWindowPlanner windows,
        IReservationEngine engine,
        IOptions<SegmentOptions> segments,
        INarrowCorridorCatalog? corridors = null,
        ILogger<SegmentRoutePlanner>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(timelines);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(segments);

        _timelines = timelines;
        _windows = windows;
        _engine = engine;
        _segments = segments.Value;
        _corridors = corridors;
        _logger = logger;
    }

    /// <summary>
    /// Планирует маршрут с временами и точками ожидания.
    /// </summary>
    /// <param name="request">Маршрут A*, время старта и версия карты.</param>
    /// <param name="detour">Источник обхода; <c>null</c>, если обход не поддерживается.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Маршрут с временами либо отказ с ресурсом и владельцем.</returns>
    public async Task<SegmentRoutePlan> PlanAsync(
        SegmentRoutePlanningRequest request,
        IRouteDetourSource? detour,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RobotId);
        ArgumentNullException.ThrowIfNull(request.Legs);

        var legs = request.Legs;
        var banned = new List<Guid>();
        var detours = 0;
        var waited = false;
        var timeline = _timelines.Calculate(legs, request.Start, request.HasLoad);

        // Рассмотренные и отклоненные варианты: попадают в телеметрию альтернатив вместе
        // с выбранным маршрутом (он всегда первый, ранг 1).
        var considered = new List<RouteVariantOption>();

        SegmentRoutePlan Result(SegmentRouteOutcome outcome, bool withBanned) => new(
            outcome,
            timeline,
            CollectWaits(legs),
            BannedResourceIds: withBanned ? banned : null,
            Segments: Split(legs, request),
            Options: WithChosen(legs, timeline, outcome, considered),
            Legs: legs);

        // Каждый шаг либо снимает одно ожидание, либо берет один обход: число шагов ограничено
        // числом ресурсов и предельным числом обходов.
        var maxRounds = timeline.Entries.Count + MaxDetours + 2;
        ResourceWindowDecision? lastConflict = null;

        for (var round = 0; round < maxRounds; round++)
        {
            if (timeline.Entries.Count == 0)
            {
                return Result(SegmentRouteOutcome.Planned, withBanned: false);
            }

            var active = await LoadActiveAsync(request, timeline, ct).ConfigureAwait(false);
            var conflict = FindConflict(timeline, active);
            if (conflict is { Outcome: ResourceWindowOutcome.Wait })
            {
                // Точка ожидания внутри узкого коридора запрещена: робот ждет снаружи,
                // у границы либо в ближайшей безопасной точке вне группы.
                conflict = RestrictWaitPoint(conflict, legs, request.MapVersionId);
            }

            if (conflict is not null)
            {
                lastConflict = conflict;
            }

            if (conflict is null)
            {
                var outcome = detours > 0
                    ? SegmentRouteOutcome.Detour
                    : waited ? SegmentRouteOutcome.Wait : SegmentRouteOutcome.Planned;
                return Result(outcome, withBanned: true);
            }

            if (conflict.Outcome == ResourceWindowOutcome.Wait && detour is not null && detours < MaxDetours)
            {
                var alternative = await TryDetourAsync(request, detour, banned, conflict, legs, timeline, considered, ct)
                    .ConfigureAwait(false);
                if (alternative is not null)
                {
                    detours++;
                    legs = alternative.Legs;
                    banned.AddRange(alternative.BannedResourceIds.Where(id => !banned.Contains(id)));
                    timeline = _timelines.Calculate(legs, request.Start, request.HasLoad);
                    continue;
                }
            }

            if (conflict.Outcome == ResourceWindowOutcome.Wait)
            {
                var shifted = ApplyWait(legs, conflict);
                if (shifted is not null)
                {
                    waited = true;
                    legs = shifted;
                    timeline = _timelines.Calculate(legs, request.Start, request.HasLoad);
                    continue;
                }
            }

            // Ждать негде либо ожидание не помогает: остается обход, иначе отказ.
            if (detour is not null && detours < MaxDetours && conflict.Outcome != ResourceWindowOutcome.Wait)
            {
                var alternative = await TryDetourAsync(request, detour, banned, conflict, legs, timeline, considered, ct)
                    .ConfigureAwait(false);
                if (alternative is not null)
                {
                    detours++;
                    legs = alternative.Legs;
                    banned.AddRange(alternative.BannedResourceIds.Where(id => !banned.Contains(id)));
                    timeline = _timelines.Calculate(legs, request.Start, request.HasLoad);
                    continue;
                }
            }

            _logger?.LogWarning(
                "Робот {RobotId}: маршрут заблокирован ресурсом {ResourceCode} робота {OwnerRobotId}",
                request.RobotId,
                conflict.Resource.ResourceCode,
                conflict.BlockedByRobotId);

            return SegmentRoutePlan.Blocked(
                timeline,
                conflict.Resource.ResourceId,
                conflict.Resource.ResourceCode,
                conflict.BlockedByRobotId);
        }

        // Раунды исчерпаны без сходимости: возвращаем последний реальный конфликт, а не
        // последний ресурс маршрута. Раньше диагностика показывала конечный узел и владельца
        // (null), по ней нельзя было понять, какой резерв мешал и кого ждать.
        if (lastConflict is not null)
        {
            return SegmentRoutePlan.Blocked(
                timeline,
                lastConflict.Resource.ResourceId,
                lastConflict.Resource.ResourceCode,
                lastConflict.BlockedByRobotId);
        }

        var last = timeline.Entries[^1];
        return SegmentRoutePlan.Blocked(timeline, last.ResourceId, last.ResourceCode, blockedByRobotId: null);
    }

    /// <summary>Активные резервы чужих роботов по ресурсам маршрута и интервалу его прохождения.</summary>
    private async Task<IReadOnlyList<ActiveReservation>> LoadActiveAsync(
        SegmentRoutePlanningRequest request,
        RouteTimeline timeline,
        CancellationToken ct)
    {
        var from = timeline.Entries.Min(entry => entry.WindowStart);
        var to = timeline.Entries.Max(entry => entry.WindowEnd);

        var query = ActiveReservationQuery.ForResources(
            request.MapVersionId,
            timeline.Entries.Select(entry => entry.ResourceId),
            from,
            to);

        var active = await _engine.GetActiveAsync(query, ct).ConfigureAwait(false);
        if (active.Count == 0)
        {
            return active;
        }

        // Свои резервы по этому же заказу не мешают: робот пересчитывает свой же маршрут.
        return active
            .Where(reservation => !string.Equals(reservation.RobotId, request.RobotId, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>Первое решение по ресурсу, которое требует действий: ожидание или отказ.</summary>
    private ResourceWindowDecision? FindConflict(RouteTimeline timeline, IReadOnlyList<ActiveReservation> active)
    {
        foreach (var entry in timeline.Entries)
        {
            var decision = _windows.Decide(entry, active);
            if (decision.Outcome != ResourceWindowOutcome.Free)
            {
                return decision;
            }
        }

        return null;
    }

    /// <summary>
    /// Обход, если он дешевле ожидания с учетом <c>DetourPenaltySeconds</c>; при отказе без ожидания
    /// обход берется без сравнения.
    /// </summary>
    private async Task<RouteDetourResult?> TryDetourAsync(
        SegmentRoutePlanningRequest request,
        IRouteDetourSource detour,
        IReadOnlyCollection<Guid> banned,
        ResourceWindowDecision conflict,
        IReadOnlyList<RouteTimeLeg> legs,
        RouteTimeline timeline,
        List<RouteVariantOption> considered,
        CancellationToken ct)
    {
        var resources = new HashSet<Guid>(banned) { conflict.Resource.ResourceId };
        var result = await detour
            .DetourAsync(
                new RouteDetourRequest(
                    request.RobotId,
                    request.MapVersionId,
                    resources,
                    request.MapId,
                    legs[0].FromNode.NodeCode,
                    legs[^1].ToNode.NodeCode,
                    request.HasLoad,
                    request.Start,
                    timeline.TotalSeconds),
                ct)
            .ConfigureAwait(false);

        if (result is null || result.Legs.Count == 0)
        {
            return null;
        }

        if (conflict.Outcome != ResourceWindowOutcome.Wait)
        {
            return result;
        }

        if (ResourceWindowPlanner.PreferDetour(conflict.Wait, result.ExtraSeconds, _segments.DetourPenaltySeconds))
        {
            return result;
        }

        // Обход дороже ожидания: вариант отклонен, но в телеметрию попадает с причиной.
        var candidate = _timelines.Calculate(result.Legs, request.Start, request.HasLoad);
        considered.Add(new RouteVariantOption(
            result.Legs.Sum(leg => leg.LengthMeters),
            candidate.TotalSeconds,
            result.Legs.Sum(leg => leg.WaitSeconds),
            0,
            false,
            "DETOUR_TOO_EXPENSIVE"));

        return null;
    }

    /// <summary>
    /// Варианты для телеметрии: выбранный маршрут первым (ранг 1), затем отклоненные обходы.
    /// </summary>
    private static IReadOnlyList<RouteVariantOption> WithChosen(
        IReadOnlyList<RouteTimeLeg> legs,
        RouteTimeline timeline,
        SegmentRouteOutcome outcome,
        List<RouteVariantOption> considered)
    {
        var options = new List<RouteVariantOption>(considered.Count + 1)
        {
            new(
                legs.Sum(leg => leg.LengthMeters),
                timeline.TotalSeconds,
                legs.Sum(leg => leg.WaitSeconds),
                0,
                true,
                outcome.ToString()),
        };

        options.AddRange(considered);
        return options;
    }

    /// <summary>
    /// Сдвигает ожидание в безопасной точке: ребро, выходящее из этой точки, получает добавку.
    /// Возвращает <c>null</c>, если ожидать негде (точки нет на маршруте как начала ребра).
    /// </summary>
    private static IReadOnlyList<RouteTimeLeg>? ApplyWait(
        IReadOnlyList<RouteTimeLeg> legs,
        ResourceWindowDecision conflict)
    {
        var nodeCode = conflict.WaitAtNodeCode;
        if (string.IsNullOrWhiteSpace(nodeCode) || conflict.Wait <= TimeSpan.Zero)
        {
            return null;
        }

        for (var index = 0; index < legs.Count; index++)
        {
            if (!string.Equals(legs[index].FromNode.NodeCode, nodeCode, StringComparison.Ordinal))
            {
                continue;
            }

            var updated = legs.ToList();
            updated[index] = legs[index] with { WaitSeconds = legs[index].WaitSeconds + conflict.Wait.TotalSeconds };
            return updated;
        }

        return null;
    }

    /// <summary>Ожидание по коду точки из маршрута.</summary>
    private static IReadOnlyDictionary<string, double> CollectWaits(IReadOnlyList<RouteTimeLeg> legs)
    {
        var waits = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var leg in legs)
        {
            if (leg.WaitSeconds <= 0 || !SafeWaitPoint.IsSafe(leg.FromNode.NodeType))
            {
                continue;
            }

            waits[leg.FromNode.NodeCode] = waits.GetValueOrDefault(leg.FromNode.NodeCode) + leg.WaitSeconds;
        }

        return waits;
    }

    /// <summary>
    /// Участки выдачи движения по горизонту: границы по времени узлов последнего варианта маршрута
    /// (после ожидания и обхода), поэтому участок заканчивается там, где робот сможет ждать.
    /// </summary>
    private IReadOnlyList<RouteSegmentRange> Split(
        IReadOnlyList<RouteTimeLeg> legs,
        SegmentRoutePlanningRequest request)
    {
        if (legs.Count == 0)
        {
            return [];
        }

        var arrivals = _timelines.NodeArrivals(legs, request.Start, request.HasLoad);
        var cuts = CorridorCuts(legs, request.MapVersionId);
        return RouteSegmentSplitter.Split(
            legs,
            arrivals,
            _segments.HorizonSeconds,
            _segments.MaxSegmentsPerOrder,
            cuts.Required,
            cuts.Prohibited);
    }

    /// <summary>
    /// Границы участков по группам узких коридоров: обязательные вход и выход на граничных
    /// узлах группы и запрет границ на внутренних узлах. Маршрут, начинающийся или
    /// заканчивающийся внутри группы, границы внутри не получает: первый участок ведет
    /// до выхода, последний заканчивается целью.
    /// </summary>
    private (HashSet<int> Required, HashSet<int> Prohibited) CorridorCuts(
        IReadOnlyList<RouteTimeLeg> legs,
        Guid mapVersionId)
    {
        var required = new HashSet<int>();
        var prohibited = new HashSet<int>();
        if (_corridors is null || legs.Count == 0)
        {
            return (required, prohibited);
        }

        // Все внутренние узлы группы на маршруте: на них нельзя ни ждать, ни резать участок.
        for (var index = 0; index <= legs.Count; index++)
        {
            var node = index < legs.Count ? legs[index].FromNode : legs[^1].ToNode;
            var group = FindNodeGroup(mapVersionId, node);
            if (group is not null && !IsBoundary(group, node.NodeCode))
            {
                prohibited.Add(index);
            }
        }

        // Проезд через группу — непрерывная серия ребер одного ресурса коридора. Границы
        // ставятся на узле входа (до первого ребра группы) и на узле выхода (после последнего).
        var position = 0;
        while (position < legs.Count)
        {
            var group = FindEdgeGroup(mapVersionId, legs[position]);
            if (group is null)
            {
                position++;
                continue;
            }

            var runStart = position;
            var runEnd = position;
            while (runEnd + 1 < legs.Count)
            {
                var next = FindEdgeGroup(mapVersionId, legs[runEnd + 1]);
                if (next is null || next.ResourceId != group.ResourceId)
                {
                    break;
                }

                runEnd++;
            }

            if (runStart > 0 && IsBoundary(group, legs[runStart].FromNode.NodeCode))
            {
                required.Add(runStart);
            }

            var exitIndex = runEnd + 1;
            if (exitIndex < legs.Count && IsBoundary(group, legs[runEnd].ToNode.NodeCode))
            {
                required.Add(exitIndex);
            }

            position = runEnd + 1;
        }

        return (required, prohibited);
    }

    /// <summary>
    /// Переносит ожидание с внутреннего узла коридора наружу: в ближайшую безопасную точку
    /// вне группы, а если ее нет — на границу группы. Если ждать негде, ожидание отменяется.
    /// </summary>
    private ResourceWindowDecision RestrictWaitPoint(
        ResourceWindowDecision conflict,
        IReadOnlyList<RouteTimeLeg> legs,
        Guid mapVersionId)
    {
        if (_corridors is null || string.IsNullOrWhiteSpace(conflict.WaitAtNodeCode))
        {
            return conflict;
        }

        var waitCode = conflict.WaitAtNodeCode;
        var waitIndex = -1;
        RouteTimeNode? waitNode = null;
        for (var index = 0; index < legs.Count; index++)
        {
            if (string.Equals(legs[index].FromNode.NodeCode, waitCode, StringComparison.Ordinal))
            {
                waitIndex = index;
                waitNode = legs[index].FromNode;
                break;
            }
        }

        var group = _corridors.FindByNodeCode(mapVersionId, waitCode);
        if (group is null && waitNode is not null)
        {
            group = FindNodeGroup(mapVersionId, waitNode);
        }

        // Граница группы — допустимая точка ожидания; запрещен только внутренний узел.
        if (group is null || IsBoundary(group, waitCode))
        {
            return conflict;
        }

        string? boundaryFallback = null;
        for (var index = waitIndex - 1; index >= 0; index--)
        {
            var candidate = legs[index].FromNode;
            if (!SafeWaitPoint.IsSafe(candidate.NodeType))
            {
                continue;
            }

            var candidateGroup = FindNodeGroup(mapVersionId, candidate);
            if (candidateGroup is null)
            {
                return ResourceWindowDecision.WaitAt(
                    conflict.Resource,
                    conflict.Wait,
                    candidate.NodeCode,
                    conflict.BlockedByRobotId);
            }

            if (boundaryFallback is null && IsBoundary(candidateGroup, candidate.NodeCode))
            {
                boundaryFallback = candidate.NodeCode;
            }
        }

        for (var index = waitIndex + 1; index < legs.Count; index++)
        {
            var candidate = legs[index].FromNode;
            if (!SafeWaitPoint.IsSafe(candidate.NodeType))
            {
                continue;
            }

            var candidateGroup = FindNodeGroup(mapVersionId, candidate);
            if (candidateGroup is null)
            {
                return ResourceWindowDecision.WaitAt(
                    conflict.Resource,
                    conflict.Wait,
                    candidate.NodeCode,
                    conflict.BlockedByRobotId);
            }

            if (boundaryFallback is null && IsBoundary(candidateGroup, candidate.NodeCode))
            {
                boundaryFallback = candidate.NodeCode;
            }
        }

        if (boundaryFallback is not null)
        {
            return ResourceWindowDecision.WaitAt(
                conflict.Resource,
                conflict.Wait,
                boundaryFallback,
                conflict.BlockedByRobotId);
        }

        // Вне коридора и на его границе ждать негде: ожидание в группе недопустимо.
        return ResourceWindowDecision.Blocked(conflict.Resource, conflict.BlockedByRobotId);
    }

    private NarrowCorridorResource? FindNodeGroup(Guid mapVersionId, RouteTimeNode node) =>
        _corridors?.FindByNodeCode(mapVersionId, node.NodeCode)
        ?? (_corridors is not null && node.ResourceId != Guid.Empty
            ? _corridors.FindByMember(mapVersionId, node.ResourceId)
            : null);

    private NarrowCorridorResource? FindEdgeGroup(Guid mapVersionId, RouteTimeLeg leg) =>
        _corridors is not null && leg.EdgeResourceId != Guid.Empty
            ? _corridors.FindByMember(mapVersionId, leg.EdgeResourceId)
            : null;

    private static bool IsBoundary(NarrowCorridorResource group, string nodeCode) =>
        group.BoundaryNodeCodes.Contains(nodeCode);
}
