using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Диспетчер трафика: считает горизонт робота по сохраненному плану и ведет резервы
/// в <see cref="IReservationEngine"/> (таблица <c>vrt_Reservation</c>).
///
/// Резерв ставится только по <c>vrt_TrafficResource.Id</c> и только на то, что робот держит
/// впереди себя: проеханное получает <c>PassedAt</c> и снимается через <c>ReleaseHorizonSeconds</c>.
/// Отказ трафика на <c>state</c> не меняет статус заказа: он только логируется.
/// </summary>
public sealed class TrafficCoordinator : ITrafficCoordinator
{
    /// <summary>Владелец в отказе, если движок не назвал робота-владельца ресурса.</summary>
    private const string UnknownOwner = "неизвестен";

    /// <summary>Префикс идентификатора задачи WMS: по нему определяется источник для приоритета.</summary>
    private const string WmsOrderPrefix = "TSK:";

    private readonly ITrafficResourceLookup _lookup;
    private readonly IReservationEngine _engine;
    private readonly IDirectionalQueue _queue;
    private readonly ITrafficWaitRegistry _waits;
    private readonly TrafficMetrics _metrics;
    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly IOptions<ReservationOptions> _reservation;
    private readonly IOptions<SegmentOptions> _segments;
    private readonly ISegmentTimelineCache _timelineCache;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficCoordinator> _logger;
    private readonly EvacuationCycleObserver? _evacuation;
    private readonly IRobotStateReader? _states;
    private readonly INarrowCorridorCatalog? _corridors;

    /// <summary>
    /// Создает диспетчер трафика.
    /// </summary>
    /// <param name="lookup">Разрешение ресурсов карты и профиля.</param>
    /// <param name="engine">Движок резервов на PostgreSQL.</param>
    /// <param name="queue">Очередь направленных ресурсов: арбитраж направления проезда.</param>
    /// <param name="waits">Реестр ожиданий трафика: вход детектора блокировок.</param>
    /// <param name="metrics">Метрики трафика: отказы, ожидания, блокировки.</param>
    /// <param name="options">Параметры <c>Routing</c>.</param>
    /// <param name="reservation">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="segments">Параметры <c>Routing:Segments</c>: выключатель посчитанных окон.</param>
    /// <param name="timelineCache">Посчитанные времена маршрута по роботу.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    /// <param name="evacuation">Граф ожиданий: ожидание направленной очереди и держатели.</param>
    /// <param name="states">Последние состояния роботов: положение держателей в диагностике.</param>
    /// <param name="corridors">Каталог групп узких коридоров; необязателен.</param>
    public TrafficCoordinator(
        ITrafficResourceLookup lookup,
        IReservationEngine engine,
        IDirectionalQueue queue,
        ITrafficWaitRegistry waits,
        TrafficMetrics metrics,
        IOptions<RoutePlannerOptions> options,
        IOptions<ReservationOptions> reservation,
        IOptions<SegmentOptions> segments,
        ISegmentTimelineCache timelineCache,
        TimeProvider time,
        ILogger<TrafficCoordinator> logger,
        EvacuationCycleObserver? evacuation = null,
        IRobotStateReader? states = null,
        INarrowCorridorCatalog? corridors = null)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(timelineCache);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _lookup = lookup;
        _engine = engine;
        _queue = queue;
        _waits = waits;
        _metrics = metrics;
        _options = options;
        _reservation = reservation;
        _segments = segments;
        _timelineCache = timelineCache;
        _time = time;
        _logger = logger;
        _evacuation = evacuation;
        _states = states;
        _corridors = corridors;
    }

    /// <inheritdoc />
    public async Task<TrafficReservationResult> TryReserveForOrderAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct,
        RouteTimeline? timeline = null,
        TrafficTaskPriority? priority = null,
        string? fullPlanJson = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var resolved = await ResolveAsync(snapshot, planJson, ct).ConfigureAwait(false);
        if (resolved is not { } value)
        {
            return TrafficReservationResult.NoResource(snapshot.MapId);
        }

        var now = _time.GetUtcNow();
        var built = BuildWindows(
            value.Horizon,
            value.Map,
            snapshot,
            fullPlanJson ?? planJson,
            now,
            timeline);
        if (built.Refusal is not null)
        {
            _metrics.Refused(built.Refusal.ReasonCode ?? TrafficReservationResult.ReasonNoResource);
            return built.Refusal;
        }

        var windows = built.Windows;
        if (windows.Count == 0)
        {
            return MissingEdges(snapshot, value.Horizon) ?? TrafficReservationResult.Accept();
        }

        // Направленные ресурсы проходят арбитраж очереди до резерва: пока разрешение не выдано,
        // окна в движок не уходят и робот получает отказ с местом в очереди направления.
        var directional = DirectionalWindows(windows);
        var directionRefusal = AskDirectionQueue(
            snapshot,
            value.Horizon,
            built.ResourceCodes,
            directional,
            now,
            priority);
        if (directionRefusal is not null)
        {
            // Владелец направленного ресурса из GrantedDirection не выводится: ожидание
            // относится к узлу очереди/Direction, а владельцев называют держатели и резервы.
            _waits.NoteBlocked(
                snapshot.SerialNumber,
                directionRefusal.BlockedResourceId,
                null,
                now,
                snapshot.LastNodeId);

            var refused = directional.FirstOrDefault(item =>
                item.Window.ResourceId == directionRefusal.BlockedResourceId);
            var refusedDirection = refused.Window is null ? (short?)null : refused.Direction;
            if (directionRefusal.BlockedResourceId is { } refusedId && refusedDirection is { } direction)
            {
                _evacuation?.RecordDirectionWait(
                    snapshot.SerialNumber,
                    refusedId,
                    directionRefusal.BlockedResourceCode,
                    direction,
                    directionRefusal.QueuePosition ?? 0,
                    priority?.TaskKey,
                    OrderId(snapshot),
                    snapshot.LastNodeId,
                    now);
            }

            await LogQueueDiagnosticsAsync(
                snapshot,
                directionRefusal.BlockedResourceId,
                directionRefusal.BlockedResourceCode,
                refusedDirection,
                directionRefusal.QueuePosition ?? 0,
                now,
                ct).ConfigureAwait(false);

            _metrics.Refused(directionRefusal.ReasonCode);
            return directionRefusal;
        }

        // Ресурсы узких коридоров проходят ту же очередь до резерва: один держатель,
        // остальные ждут с кодом corridor-queue. Окно коридора движок добавит сам.
        var corridorWindows = CorridorWindows(value.Map.MapVersionId, windows);
        var corridorRefusal = AskCorridorQueue(
            snapshot,
            value.Map.MapVersionId,
            corridorWindows,
            now,
            priority);
        if (corridorRefusal is not null)
        {
            _waits.NoteBlocked(
                snapshot.SerialNumber,
                corridorRefusal.BlockedResourceId,
                null,
                now,
                snapshot.LastNodeId);

            await LogQueueDiagnosticsAsync(
                snapshot,
                corridorRefusal.BlockedResourceId,
                corridorRefusal.BlockedResourceCode,
                null,
                corridorRefusal.QueuePosition ?? 0,
                now,
                ct).ConfigureAwait(false);

            _metrics.Refused(corridorRefusal.ReasonCode);
            return corridorRefusal;
        }

        var request = new ReservationRequest(
            snapshot.SerialNumber,
            OrderId(snapshot),
            value.Map.MapVersionId,
            windows);

        // Диагностика: сколько окон и какого вида уходит в резерв. Эксклюзивные это узлы,
        // направленные и параллельные - рёбра. Нужна, чтобы видеть, доходят ли рёбра до резерва.
        var exclusiveCount = windows.Count(window => window.Kind == TrafficResourceKind.EXCLUSIVE);
        var edgeCount = windows.Count - exclusiveCount;
        _logger.LogInformation(
            "Робот {Serial}: окна резерва {Total} (узлы {Nodes}, рёбра {Edges}), горизонт {Horizon}, расчет {Timeline}",
            snapshot.SerialNumber,
            windows.Count,
            exclusiveCount,
            edgeCount,
            value.Horizon.Entries.Count,
            timeline?.Entries.Count ?? 0);

        // Диагностика направлений: для каждого рёберного окна показать направление перегона,
        // ось ресурса и вычисленное направление резерва.
        foreach (var entry in value.Horizon.Entries.Where(item => item.Kind != TrafficResourceKind.EXCLUSIVE))
        {
            var window = windows.FirstOrDefault(item => item.ResourceId == entry.ResourceId);
            if (window is null)
            {
                continue;
            }

            _logger.LogInformation(
                "Робот {Serial}: ребро {Resource} вид {Kind} перегон {Leg} ось {Axis} направление резерва {Direction}",
                snapshot.SerialNumber,
                entry.ResourceCode,
                entry.Kind,
                entry.Direction?.ToString() ?? "нет",
                entry.AxisDirection?.ToString("F2") ?? "нет",
                window.Direction?.ToString() ?? "нет");
        }

        var result = await _engine.TryReserveAsync(request, ct).ConfigureAwait(false);
        if (!result.Accepted)
        {
            var resourceCode = CorridorCode(value.Map.MapVersionId, result.BlockedResourceId)
                ?? ResourceCode(value.Horizon, built.ResourceCodes, result.BlockedResourceId);
            _logger.LogInformation(
                "Робот {Serial}: заказ {Order} не выдан, трафик занят ресурсом {Resource} робота {Owner}",
                snapshot.SerialNumber,
                request.OrderId,
                resourceCode,
                result.BlockedRobotId);

            // Отказ резерва это ожидание робота: вход детектора блокировок.
            _waits.NoteBlocked(
                snapshot.SerialNumber,
                result.BlockedResourceId,
                result.BlockedRobotId,
                now,
                snapshot.LastNodeId);

            if (string.Equals(result.Reason, ReservationResult.ReasonCorridorQueue, StringComparison.Ordinal))
            {
                _metrics.Refused(TrafficReservationResult.ReasonCorridorQueue);
                return TrafficReservationResult.CorridorQueue(
                    result.BlockedResourceId ?? Guid.Empty,
                    resourceCode,
                    result.BlockedRobotId);
            }

            _metrics.Refused(TrafficReservationResult.ReasonBlocked);

            return TrafficReservationResult.Blocked(
                result.BlockedRobotId ?? UnknownOwner,
                result.BlockedResourceId ?? Guid.Empty,
                resourceCode);
        }

        // Резерв выдан: ожидание робота закрыто, его больше не надо разбирать как блокировку.
        FinishWait(snapshot.SerialNumber, now, snapshot.LastNodeId);
        _metrics.Reserved();

        // Резерв выдан: робот снят с очередей направлений и держит направление до освобождения.
        foreach (var (window, _) in directional)
        {
            _queue.Confirm(snapshot.SerialNumber, window.ResourceId, now);
            _evacuation?.RecordHolder(
                snapshot.SerialNumber,
                window.ResourceId,
                built.ResourceCodes is not null
                    && built.ResourceCodes.TryGetValue(window.ResourceId, out var confirmedCode)
                        ? confirmedCode
                        : null,
                EvacuationEdgeKind.DirectionalQueue,
                now);
        }

        foreach (var window in corridorWindows)
        {
            _queue.Confirm(snapshot.SerialNumber, window.ResourceId, now);
        }

        return MissingEdges(snapshot, value.Horizon) ?? TrafficReservationResult.Accept();
    }

    /// <inheritdoc />
    public async Task<TrafficReservationResult> OnStateAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var resolved = await ResolveAsync(snapshot, planJson, ct).ConfigureAwait(false);
        if (resolved is not { } value)
        {
            return TrafficReservationResult.NoResource(snapshot.MapId);
        }

        // Резервы робота двигаются по фактическому прогрессу: все ресурсы до последнего
        // достигнутого узла переходят в OCCUPIED либо RELEASED (ReservationProgress).
        // Ожидание подтверждается, пока робот стоит на узле, где ему отказали.
        _waits.Touch(snapshot.SerialNumber, snapshot.LastNodeId, _time.GetUtcNow());

        var changed = await _engine
            .MarkOccupiedAsync(snapshot.SerialNumber, snapshot.LastNodeSequenceId ?? 0, ct)
            .ConfigureAwait(false);

        if (changed > 0)
        {
            _logger.LogDebug(
                "Робот {Serial}: резервов переведено по state до узла {Sequence}: {Count}",
                snapshot.SerialNumber,
                snapshot.LastNodeSequenceId ?? 0,
                changed);
        }

        return MissingEdges(snapshot, value.Horizon) ?? TrafficReservationResult.Accept();
    }

    /// <summary>
    /// Закрывает ожидание робота: если он стоял в очереди, записывает метрику ожидания
    /// и признак превышения <c>MaxWaitSeconds</c>.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    private void FinishWait(string serialNumber, DateTimeOffset now, string? nodeId = null)
    {
        var wait = _waits
            .Snapshot(now, TimeSpan.FromHours(1))
            .FirstOrDefault(item => string.Equals(item.RobotId, serialNumber, StringComparison.Ordinal));

        if (wait is not null)
        {
            var waited = (now - wait.Since).TotalSeconds;
            _metrics.WaitFinished(waited, waited >= _options.Value.Traffic.MaxWaitSeconds);
        }

        // Стоящий на том же узле робот остается в ожидании: резерв ему выдали, но с места
        // он не тронулся, значит блокировка не снята.
        _waits.ClearUnlessStuck(serialNumber, nodeId);
    }

    /// <inheritdoc />
    public async Task<bool> HoldAsync(
        string serialNumber,
        string mapId,
        string nodeId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var options = _options.Value;
        var map = await _lookup
            .GetAsync(mapId, options.DefaultAgvProfile, ct)
            .ConfigureAwait(false);

        var node = map?.FindNode(nodeId);
        if (map is null || node is null)
        {
            _logger.LogDebug(
                "Стоянка робота {Serial}: узел {Node} не найден среди ресурсов карты {Map}",
                serialNumber,
                nodeId,
                mapId);
            return false;
        }

        var now = _time.GetUtcNow();

        // Стоянка уже закреплена на другом узле: устаревший снимок с покинутого узла не должен
        // переносить HOLD назад. Смена стоянки идет только через отмену/переезд.
        var active = await _engine.GetAllActiveAsync(ct).ConfigureAwait(false);
        var existingHold = active.FirstOrDefault(row => row.IsHold
            && row.IsActive
            && string.Equals(row.RobotId, serialNumber, StringComparison.Ordinal));
        if (existingHold is not null)
        {
            if (existingHold.ResourceId == node.ResourceId)
            {
                return true;
            }

            // Робот физически уже на новом узле: переносим стоянку атомарно через TryReserveAsync
            // ниже, он сам снимет собственный старый HOLD перед вставкой нового.
            _logger.LogInformation(
                "Стоянка робота {Serial}: перенос с ресурса {Old} на узел {Node}",
                serialNumber,
                existingHold.ResourceCode ?? existingHold.ResourceId.ToString("D"),
                nodeId);
        }

        // Стоянка держится час и обновляется свипом стоянок: за это время робот либо получит
        // заказ, либо оператор разберет ситуацию.
        var horizon = TimeSpan.FromHours(1);

        var result = await _engine.TryReserveAsync(
            new ReservationRequest(
                serialNumber,
                TrafficHold.OrderId(serialNumber),
                map.MapVersionId,
                [new ReservationWindow(node.ResourceId, now, now + horizon)]),
            ct).ConfigureAwait(false);

        if (!result.Accepted)
        {
            _logger.LogWarning(
                "Стоянка робота {Serial} на узле {Node} не закреплена: ресурс занят роботом {Owner}. "
                + "Узел выглядит свободным для других роботов, нужен разбор",
                serialNumber,
                nodeId,
                result.BlockedRobotId);
        }

        return result.Accepted;
    }

    /// <inheritdoc />
    public async Task<int> ReleaseAsync(string agvSerialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agvSerialNumber);

        // Очередь направления: выданные разрешения снимаются при завершении, отмене и отказе,
        // но ожидание сохраняется. Иначе повтор задачи каждые несколько секунд сбрасывал
        // время постановки, starvation не наступал и встречное направление не получало ход.
        var left = _queue.ReleaseHolders(agvSerialNumber);
        FinishWait(agvSerialNumber, _time.GetUtcNow());
        if (left > 0)
        {
            _logger.LogInformation(
                "Робот {Serial}: снят с очередей направлений, записей {Count}",
                agvSerialNumber,
                left);
        }

        // У интерфейса нет причины освобождения: любой вызов ReleaseAsync - это завершение
        // работы робота с заказом (терминальный статус, провал по таймауту, смена заказа).
        var released = await _engine
            .ReleaseAsync(agvSerialNumber, ReservationReleaseReason.Completed, ct)
            .ConfigureAwait(false);

        if (released > 0)
        {
            _logger.LogInformation("Робот {Serial}: снято резервов {Count}", agvSerialNumber, released);
        }

        return released;
    }

    /// <inheritdoc />
    public Task<int> SweepAsync(DateTimeOffset now, CancellationToken ct) =>
        _engine.SweepExpiredAsync(now, ct);

    /// <summary>
    /// Окна резервов по горизонту. В <c>PlanJson</c> нет отметок времени, поэтому точного времени
    /// прибытия на ресурс нет: окно считается по существующему горизонту - весь горизонт от
    /// текущего момента, длиной <c>Routing:ReservationHorizonSeconds</c>, плюс запас
    /// <c>Routing:Reservation:HeadwaySeconds</c> до и после окна.
    ///
    /// При включенном <c>Routing:Segments:Enabled</c> и наличии расчета
    /// (<see cref="SegmentRoutePlanner"/> и <see cref="ISegmentTimelineCache"/>) окна берутся
    /// по каждому ресурсу из <see cref="RouteTimeline"/>, а не одним интервалом на весь горизонт.
    /// </summary>
    /// <param name="horizon">Горизонт ресурсов впереди робота.</param>
    /// <param name="map">Разрешение ресурсов карты: версия карты для расчета.</param>
    /// <param name="snapshot">Снимок робота: ключ расчета и заказ.</param>
    /// <param name="planJson">Полный сохраненный план заказа: сверка прохождений и порядка.</param>
    /// <param name="now">Текущий момент: начало горизонта.</param>
    /// <param name="timeline">Времена ресурсов, посчитанные при выдаче заказа; <c>null</c> - взять из кэша.</param>
    /// <returns>Окна в порядке вставки, коды ресурсов либо отказ до движка.</returns>
    private BuiltWindows BuildWindows(
        TrafficHorizon horizon,
        ITrafficResourceMap map,
        RobotSnapshot snapshot,
        string? planJson,
        DateTimeOffset now,
        RouteTimeline? timeline)
    {
        ArgumentNullException.ThrowIfNull(horizon);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (horizon.Entries.Count == 0)
        {
            return new BuiltWindows([]);
        }

        if (!_segments.Value.Enabled)
        {
            return new BuiltWindows(WithRules(horizon, HorizonWindows(horizon, now)));
        }

        // Приоритет у расчета, переданного вызывающим: при выдаче заказа в state еще старый
        // orderId, поэтому ключ заказа в кэше с ним не совпадает.
        var fromCache = timeline is null;
        var timed = timeline ?? CachedTimeline(snapshot, map);
        if (timed is not null)
        {
            if (HasPassages(timed))
            {
                var options = _options.Value;
                var buffered = TrafficRouteBufferBuilder.Build(
                    horizon,
                    map,
                    timed,
                    planJson,
                    snapshot.LastNodeSequenceId,
                    options.ReleaseHorizonNodes,
                    now,
                    options.Traffic.SafetyFieldMeters,
                    options.Traffic.MaxBufferedEdges);
                foreach (var warning in buffered.Warnings)
                {
                    _logger.LogWarning(
                        "Робот {Serial}: {Warning}",
                        snapshot.SerialNumber,
                        warning);
                }

                if (buffered.FailureCode is not null)
                {
                    if (fromCache)
                    {
                        // Расчет из кэша мог остаться от прошлого маршрута: его не сверяем
                        // с новым планом и не останавливаем выдачу, работает резерв горизонта.
                        _logger.LogWarning(
                            "Робот {Serial}: кэш расчета не сопоставлен с планом, {Message}; применяется резерв горизонта без расчета времени",
                            snapshot.SerialNumber,
                            buffered.FailureMessage);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Робот {Serial}: выдача движения остановлена до резерва, {Message} (TRAFFIC_NO_RESOURCE)",
                            snapshot.SerialNumber,
                            buffered.FailureMessage);
                        return new BuiltWindows(
                            [],
                            buffered.ResourceCodes,
                            TrafficReservationResult.NoResource(buffered.FailureCode));
                    }
                }
                else if (buffered.Windows.Count > 0)
                {
                    return new BuiltWindows(buffered.Windows, buffered.ResourceCodes);
                }
                else
                {
                    // Все окна расчета истекли: прежний путь резервирует горизонт целиком.
                    // Буфер не строится, режим виден в журнале.
                    _logger.LogWarning(
                        "Робот {Serial}: окна расчета истекли, буфер не строится, применяется резерв горизонта без расчета времени",
                        snapshot.SerialNumber);
                }
            }
            else
            {
                var windows = BuildTimedWindows(horizon, timed, now);
                if (windows.Count > 0)
                {
                    return new BuiltWindows(WithRules(horizon, windows));
                }
            }
        }

        return new BuiltWindows(WithRules(horizon, HorizonWindows(horizon, now)));
    }

    /// <summary>
    /// Есть ли в расчете метаданные физических прохождений ребер: без них работает прежний путь.
    /// </summary>
    /// <param name="timeline">Времена ресурсов маршрута.</param>
    /// <returns><c>true</c>, если метаданные прохождений доступны.</returns>
    private static bool HasPassages(RouteTimeline timeline) =>
        timeline.EdgePassages.Count > 0
        || timeline.Entries.Any(entry => entry.EdgePassages.Count > 0);

    /// <summary>
    /// Окна направленных ресурсов: только они проходят арбитраж очереди направления. Окно без
    /// направления (направление перегона в плане не определилось) остается на усмотрение движка.
    /// </summary>
    /// <param name="windows">Окна резервов горизонта.</param>
    /// <returns>Пары «окно, направление» в порядке вставки.</returns>
    private static List<(ReservationWindow Window, short Direction)> DirectionalWindows(
        IReadOnlyList<ReservationWindow> windows)
    {
        var directional = new List<(ReservationWindow Window, short Direction)>();

        foreach (var window in windows)
        {
            if (window.Kind == TrafficResourceKind.DIRECTIONAL && window.Direction is { } direction)
            {
                directional.Add((window, direction));
            }
        }

        return directional;
    }

    /// <summary>
    /// Спрашивает очередь по каждому направленному окну: пока разрешение не выдано, резерв не ставится.
    /// </summary>
    /// <param name="snapshot">Снимок робота.</param>
    /// <param name="horizon">Горизонт ресурсов: коды ресурсов для журнала и отказа.</param>
    /// <param name="resourceCodes">Коды ресурсов фактического запроса: буфер и горизонт.</param>
    /// <param name="directional">Окна направленных ресурсов.</param>
    /// <param name="now">Текущий момент: время постановки в очередь и приоритет.</param>
    /// <param name="priority">
    /// Приоритет задачи от вызывающего: источник, бизнес-приоритет, <c>isHighestPriority</c>
    /// и ключ задачи. <c>null</c> - источник определяется по префиксу <c>OrderId</c>.
    /// </param>
    /// <returns>Отказ <c>direction-queue</c> с местом в очереди либо <c>null</c>, если проезд разрешен.</returns>
    private TrafficReservationResult? AskDirectionQueue(
        RobotSnapshot snapshot,
        TrafficHorizon horizon,
        IReadOnlyDictionary<Guid, string>? resourceCodes,
        IReadOnlyList<(ReservationWindow Window, short Direction)> directional,
        DateTimeOffset now,
        TrafficTaskPriority? priority)
    {
        if (directional.Count == 0)
        {
            return null;
        }

        // Источник, бизнес-приоритет и isHighestPriority приходят от источника задачи явно:
        // префикс OrderId остается только запасным путем для вызовов без приоритета.
        var source = priority?.Source ?? SourceOf(OrderId(snapshot));

        foreach (var (window, direction) in directional)
        {
            var decision = _queue.Acquire(
                new DirectionalQueueRequest(
                    window.ResourceId,
                    snapshot.SerialNumber,
                    direction,
                    source,
                    priority?.BusinessPriority ?? 0,
                    priority?.IsHighestPriority ?? false,
                    priority?.CreatedAt,
                    priority?.TaskKey),
                now);

            if (decision.Granted)
            {
                continue;
            }

            var code = ResourceCode(horizon, resourceCodes, window.ResourceId);

            _logger.LogInformation(
                "Робот {Serial}: разрешение по направленному ресурсу {Resource} не выдано, направление {Direction}, "
                + "позиция в очереди {Position}, источник {Source}, высший приоритет {Highest}",
                snapshot.SerialNumber,
                code,
                direction,
                decision.Position,
                source,
                priority?.IsHighestPriority ?? false);

            return TrafficReservationResult.DirectionQueue(window.ResourceId, code, decision.Position);
        }

        return null;
    }

    /// <summary>
    /// Окна синтетических ресурсов узких коридоров, которые нужно провести через очередь
    /// до резерва. Строятся по тем же правилам, что и окна в движке резервов.
    /// </summary>
    private IReadOnlyList<ReservationWindow> CorridorWindows(
        Guid mapVersionId,
        IReadOnlyList<ReservationWindow> windows)
    {
        if (_corridors is null || windows.Count == 0)
        {
            return [];
        }

        var existing = windows.Select(window => window.ResourceId).ToHashSet();
        var expanded = NarrowCorridorWindows.Expand(
            mapVersionId,
            windows,
            _corridors,
            _options.Value.Traffic.CorridorMarginSeconds);

        return expanded
            .Where(window => window.Kind == TrafficResourceKind.NARROW_CORRIDOR
                && !existing.Contains(window.ResourceId))
            .ToList();
    }

    /// <summary>
    /// Спрашивает у очереди разрешение на ресурсы узких коридоров. Один держатель,
    /// остальные получают отказ <c>corridor-queue</c> с местом в очереди.
    /// </summary>
    private TrafficReservationResult? AskCorridorQueue(
        RobotSnapshot snapshot,
        Guid mapVersionId,
        IReadOnlyList<ReservationWindow> corridorWindows,
        DateTimeOffset now,
        TrafficTaskPriority? priority)
    {
        if (corridorWindows.Count == 0)
        {
            return null;
        }

        var source = priority?.Source ?? SourceOf(OrderId(snapshot));

        foreach (var window in corridorWindows)
        {
            var decision = _queue.Acquire(
                new DirectionalQueueRequest(
                    window.ResourceId,
                    snapshot.SerialNumber,
                    ReservationDirections.AlongAxis,
                    source,
                    priority?.BusinessPriority ?? 0,
                    priority?.IsHighestPriority ?? false,
                    priority?.CreatedAt,
                    priority?.TaskKey),
                now);

            if (decision.Granted)
            {
                continue;
            }

            var code = CorridorCode(mapVersionId, window.ResourceId)
                ?? window.ResourceId.ToString("D");

            _logger.LogInformation(
                "Робот {Serial}: разрешение по ресурсу коридора {Resource} не выдано, "
                + "позиция в очереди {Position}, источник {Source}, высший приоритет {Highest}",
                snapshot.SerialNumber,
                code,
                decision.Position,
                source,
                priority?.IsHighestPriority ?? false);

            return TrafficReservationResult.CorridorQueue(
                window.ResourceId,
                code,
                position: decision.Position);
        }

        return null;
    }

    private string? CorridorCode(Guid mapVersionId, Guid? resourceId) =>
        resourceId is { } id
            && _corridors?.FindByResource(mapVersionId, id) is { } group
                ? group.Code
                : null;

    /// <summary>
    /// Диагностика долгого ожидания направленного ресурса (например <c>C1-7</c>): заказ,
    /// участок, ресурс, направление, позиция в очереди, держатели очереди, владельцы резервов
    /// и их физические положения. Вызывается на отказе очереди направления.
    /// </summary>
    private async Task LogQueueDiagnosticsAsync(
        RobotSnapshot snapshot,
        Guid? resourceId,
        string? resourceCode,
        short? direction,
        int position,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (resourceId is not { } id)
        {
            return;
        }

        var queue = _queue.Snapshot(now);
        var resource = queue.Resources.FirstOrDefault(item => item.ResourceId == id);
        var holders = resource?.Holders ?? [];
        var waiting = resource?.Waiting ?? [];
        var entry = waiting.FirstOrDefault(item => string.Equals(item.RobotId, snapshot.SerialNumber, StringComparison.Ordinal));

        if (_evacuation is not null)
        {
            foreach (var holder in holders)
            {
                _evacuation.RecordHolder(
                    holder.RobotId,
                    id,
                    resourceCode,
                    EvacuationEdgeKind.DirectionalQueue,
                    now);
            }
        }

        var plural = await queuedReservations(id).ConfigureAwait(false);
        _logger.LogInformation(
            "Очередь {Resource}: робот {Serial} (заказ {Order}, узел {Node}, позиция {Position}, ждет {Wait:F1} с, "
            + "направление {Direction}); granted {Granted}; держатели [{Holders}]; ожидают [{Waiting}]; "
            + "резервы [{Reservations}]",
            resourceCode ?? id.ToString("D"),
            snapshot.SerialNumber,
            OrderId(snapshot),
            snapshot.LastNodeId ?? "-",
            position,
            entry?.WaitSeconds ?? 0,
            direction?.ToString() ?? "-",
            resource?.GrantedDirection?.ToString() ?? "-",
            string.Join("; ", holders.Select(holder => $"{holder.RobotId}/d{holder.Direction}/{holder.AcquiredAt:O}")),
            string.Join("; ", waiting.Select(item =>
                $"{item.RobotId}/d{item.Direction}/p{item.Position}/wait{item.WaitSeconds:F1}/task{item.TaskKey ?? "-"}")),
            string.Join("; ", plural));

        async Task<IReadOnlyList<string>> queuedReservations(Guid resource)
        {
            var result = new List<string>();
            try
            {
                var active = await _engine.GetAllActiveAsync(ct).ConfigureAwait(false);
                foreach (var reservation in active.Where(item => item.IsActive && item.ResourceId == resource))
                {
                    var holderSnapshot = _states is null
                        ? null
                        : await _states.GetLatestAsync(reservation.RobotId, ct).ConfigureAwait(false);
                    result.Add(
                        $"{reservation.RobotId}/status={reservation.Status}/kind={reservation.Kind}/dir={reservation.Direction}/"
                        + $"window={reservation.StartTime:O}..{reservation.EndTime:O}/"
                        + $"node={holderSnapshot?.LastNodeId ?? "-"}/pos={holderSnapshot?.PositionX:F1},{holderSnapshot?.PositionY:F1}");
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogDebug(exception, "Очередь {Resource}: активные резервы недоступны для диагностики", resourceId);
            }

            return result;
        }
    }

    /// <summary>
    /// Запасной источник задачи для базы приоритета, если вызывающий не передал
    /// <see cref="TrafficTaskPriority"/>: задача WMS приходит с префиксом <c>TSK:</c>,
    /// остальные заказы считаются операторскими.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <returns>Источник задачи.</returns>
    private static RobotTaskSource SourceOf(string orderId) =>
        orderId.StartsWith(WmsOrderPrefix, StringComparison.Ordinal)
            ? RobotTaskSource.Wms
            : RobotTaskSource.Operator;

    /// <summary>
    /// Дополняет окна видом ресурса, вместимостью и направлением: без них движок не применит
    /// правила направленных и параллельных ресурсов. Если ресурс не найден в горизонте,
    /// применяется консервативное правило (направленный, вместимость 1) и выводится предупреждение.
    /// </summary>
    /// <param name="horizon">Горизонт ресурсов впереди робота.</param>
    /// <param name="windows">Окна ресурсов в порядке вставки.</param>
    /// <returns>Окна с правилами ресурса.</returns>
    private IReadOnlyList<ReservationWindow> WithRules(
        TrafficHorizon horizon,
        IReadOnlyList<ReservationWindow> windows)
    {
        if (windows.Count == 0)
        {
            return windows;
        }

        var entries = horizon.Entries.ToDictionary(entry => entry.ResourceId);

        return windows
            .Select(window =>
            {
                if (entries.TryGetValue(window.ResourceId, out var entry))
                {
                    return window with
                    {
                        Kind = entry.Kind,
                        Capacity = entry.Capacity,
                        Direction = ReservationDirections.Resolve(entry.Kind, entry.AxisDirection, entry.Direction),
                    };
                }

                _logger.LogWarning(
                    "Ресурс {ResourceId} не найден в горизонте: применяется консервативное правило (DIRECTIONAL, capacity=1)",
                    window.ResourceId);

                return window with
                {
                    Kind = TrafficResourceKind.DIRECTIONAL,
                    Capacity = 1,
                    Direction = window.Direction ?? ReservationDirections.AlongAxis,
                };
            })
            .ToList();
    }

    /// <summary>Расчет времен робота из кэша, если он относится к этой карте и этому заказу.</summary>
    /// <param name="snapshot">Снимок робота: ключ расчета и заказ.</param>
    /// <param name="map">Разрешение ресурсов карты.</param>
    /// <returns>Времена ресурсов либо <c>null</c>, если расчета нет.</returns>
    private RouteTimeline? CachedTimeline(RobotSnapshot snapshot, ITrafficResourceMap map) =>
        _timelineCache.TryGet(snapshot.SerialNumber, out var cached)
            && cached.MapVersionId == map.MapVersionId
            && string.Equals(cached.OrderId, OrderId(snapshot), StringComparison.Ordinal)
            ? cached.Timeline
            : null;

    /// <summary>Окна всего горизонта одним интервалом: прежний путь без расчета времен.</summary>
    /// <param name="horizon">Горизонт ресурсов впереди робота.</param>
    /// <param name="now">Текущий момент: начало горизонта.</param>
    /// <returns>Окна в порядке вставки.</returns>
    private IReadOnlyList<ReservationWindow> HorizonWindows(TrafficHorizon horizon, DateTimeOffset now)
    {
        var seconds = _options.Value.ReservationHorizonSeconds;
        var departure = now.AddSeconds(seconds > 0 ? seconds : 1);
        var sources = horizon.Entries
            .Select(entry => new ReservationWindowSource(
                entry.ResourceId,
                now,
                departure,
                entry.Kind,
                entry.Capacity,
                ReservationDirections.Resolve(entry.Kind, entry.AxisDirection, entry.Direction)));

        return ReservationWindows.Build(sources, _reservation.Value.HeadwaySeconds);
    }

    /// <summary>
    /// Окна по посчитанным временам: по одному интервалу на ресурс, только для ресурсов горизонта
    /// и только те, что ещё не закончились.
    /// </summary>
    /// <param name="horizon">Горизонт ресурсов впереди робота.</param>
    /// <param name="timeline">Времена ресурсов маршрута.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns>Окна в порядке вставки; пустой список, если ресурсы расчета кончились.</returns>
    private static IReadOnlyList<ReservationWindow> BuildTimedWindows(
        TrafficHorizon horizon,
        RouteTimeline timeline,
        DateTimeOffset now)
    {
        var resources = new HashSet<Guid>(horizon.Entries.Select(entry => entry.ResourceId));
        var byResource = horizon.Entries
            .GroupBy(entry => entry.ResourceId)
            .ToDictionary(group => group.Key, group => group.First());

        var windows = timeline.Entries
            .Where(entry => entry.ResourceId != Guid.Empty
                && resources.Contains(entry.ResourceId)
                && entry.WindowEnd > now
                && entry.WindowEnd > entry.WindowStart)
            .Select(entry =>
            {
                // Вид, вместимость и направление берутся из горизонта: рассчитанное время
                // не несёт этих полей, и без переноса резерв уходил эксклюзивным без направления.
                var source = byResource[entry.ResourceId];
                return new ReservationWindow(
                    entry.ResourceId,
                    entry.WindowStart,
                    entry.WindowEnd,
                    source.Kind,
                    source.Capacity,
                    ReservationDirections.Resolve(source.Kind, source.AxisDirection, source.Direction));
            })
            .ToList();

        return ReservationWindows.Sort(windows);
    }

    /// <summary>
    /// Заказ, к которому относится резерв: идентификатор из <c>state</c> либо серийный номер
    /// робота, пока заказ не выдан (резерв ставится до публикации заказа).
    /// </summary>
    /// <param name="snapshot">Снимок робота.</param>
    /// <returns>Идентификатор заказа для <c>vrt_Reservation.OrderId</c>.</returns>
    private static string OrderId(RobotSnapshot snapshot) =>
        string.IsNullOrWhiteSpace(snapshot.OrderId) ? snapshot.SerialNumber : snapshot.OrderId!;

    /// <summary>Код ресурса горизонта или буфера по его идентификатору: для журнала и текста отказа.</summary>
    /// <param name="horizon">Горизонт ресурсов.</param>
    /// <param name="resourceCodes">Коды ресурсов фактического запроса.</param>
    /// <param name="resourceId">Ресурс из отказа движка.</param>
    /// <returns>Код ресурса либо идентификатор строкой, если код не найден.</returns>
    private static string ResourceCode(
        TrafficHorizon horizon,
        IReadOnlyDictionary<Guid, string>? resourceCodes,
        Guid? resourceId)
    {
        if (resourceId is not { } id)
        {
            return UnknownOwner;
        }

        if (resourceCodes is not null && resourceCodes.TryGetValue(id, out var knownCode))
        {
            return knownCode;
        }

        var entry = horizon.Entries.FirstOrDefault(item => item.ResourceId == id);
        return entry?.ResourceCode ?? id.ToString();
    }

    /// <summary>
    /// Построенные окна запроса: либо готовый набор, либо отказ до вызова движка.
    /// </summary>
    /// <param name="Windows">Окна резервов.</param>
    /// <param name="ResourceCodes">Коды ресурсов фактического запроса.</param>
    /// <param name="Refusal">Отказ с диагностикой, если окна нельзя выдавать.</param>
    private sealed record BuiltWindows(
        IReadOnlyList<ReservationWindow> Windows,
        IReadOnlyDictionary<Guid, string>? ResourceCodes = null,
        TrafficReservationResult? Refusal = null);

    /// <summary>
    /// Ребра плана без ресурса: повод вернуть <c>TRAFFIC_NO_RESOURCE</c> и записать предупреждение,
    /// а не молча пускать (риск Р-5).
    /// </summary>
    private TrafficReservationResult? MissingEdges(RobotSnapshot snapshot, TrafficHorizon horizon)
    {
        if (horizon.MissingEdgeIds.Count == 0)
        {
            return null;
        }

        _logger.LogWarning(
            "Робот {Serial}: ресурс не найден для ребер {Edges} (TRAFFIC_NO_RESOURCE)",
            snapshot.SerialNumber,
            string.Join(", ", horizon.MissingEdgeIds));

        return TrafficReservationResult.NoResource(horizon.MissingEdgeIds[0]);
    }

    /// <summary>
    /// Разрешает ресурсы карты и считает горизонт по плану.
    /// </summary>
    /// <param name="snapshot">Снимок робота.</param>
    /// <param name="planJson">Сохраненный план заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Разрешение и горизонт, либо <c>null</c>, если плана, карты или ресурсов нет.</returns>
    private async Task<(ITrafficResourceMap Map, TrafficHorizon Horizon)?> ResolveAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planJson) || string.IsNullOrWhiteSpace(snapshot.MapId))
        {
            return null;
        }

        var options = _options.Value;
        var map = await _lookup
            .GetAsync(snapshot.MapId!, options.DefaultAgvProfile, ct)
            .ConfigureAwait(false);

        if (map is null)
        {
            _logger.LogWarning(
                "Робот {Serial}: ресурсов трафика для карты {Map} и профиля {Profile} нет (TRAFFIC_NO_RESOURCE)",
                snapshot.SerialNumber,
                snapshot.MapId,
                options.DefaultAgvProfile);
            return null;
        }

        var horizon = TrafficHorizonCalculator.Calculate(
            planJson,
            snapshot.LastNodeSequenceId,
            map,
            options);

        return (map, horizon);
    }
}
