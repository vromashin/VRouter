using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Автоматическая эвакуация свободного робота из цикла ожидания отказов
/// <c>CAPACITY_BLOCKED</c> на свободную стоянку <c>PARKING</c>. Состояние инцидентов и
/// лимиты хранятся в таблице <c>vrt_EvacuationIncident</c>, переживают рестарт процесса.
/// </summary>
public sealed class EvacuationService
{
    /// <summary>Префикс идентификатора заказа-эвакуации.</summary>
    public const string OrderIdPrefix = "EVAC_";

    /// <summary>Префикс ключа цикла инцидента, заведенного terminal-провалом заказа.</summary>
    public const string FailureCyclePrefix = "FAILURE:";

    /// <summary>Допуск прибытия на цель, метры.</summary>
    public const double ArrivalToleranceMeters = 1.0;

    /// <summary>Допуск положения робота у узла при выборе исходного узла, метры.</summary>
    private const double NodeToleranceMeters = 1.5;

    private static readonly TimeSpan RobotLockWait = TimeSpan.FromSeconds(1);

    private readonly IEvacuationIncidentStore _store;
    private readonly EvacuationCycleObserver _observer;
    private readonly IRobotStateReader _states;
    private readonly IRobotOrderRepository _orders;
    private readonly IWarehouseGraphRepository _graphs;
    private readonly IEvacuationLoadReader _loads;
    private readonly IEvacuationRouteProbe _probe;
    private readonly IEvacuationOrderGateway _gateway;
    private readonly ITrafficCoordinator _traffic;
    private readonly IRobotOperationLock _robotLock;
    private readonly RobotQuarantine _quarantine;
    private readonly EvacuationMetrics _metrics;
    private readonly EvacuationLimits _limits;
    private readonly IReservationEngine? _reservations;
    private readonly ITrafficResourceLookup? _lookup;
    private readonly IOptions<RoutePlannerOptions>? _routing;
    private readonly TimeProvider _time;
    private readonly ILogger<EvacuationService> _logger;

    /// <summary>Создает сервис эвакуации.</summary>
    /// <param name="store">Хранилище инцидентов.</param>
    /// <param name="observer">Граф актуальных отказов.</param>
    /// <param name="states">Последние состояния роботов.</param>
    /// <param name="orders">Заказы роботов.</param>
    /// <param name="graphs">Графы карт.</param>
    /// <param name="loads">Признаки груза роботов.</param>
    /// <param name="probe">Проверка реального маршрута.</param>
    /// <param name="gateway">Создание заказа-эвакуации.</param>
    /// <param name="traffic">Диспетчер трафика: стоянка цели после прибытия.</param>
    /// <param name="robotLock">Общая сериализация операций по роботу.</param>
    /// <param name="quarantine">Карантин роботов.</param>
    /// <param name="metrics">Метрики эвакуации.</param>
    /// <param name="time">Провайдер времени.</param>
    /// <param name="logger">Логгер.</param>
    /// <param name="limits">Лимиты эвакуации.</param>
    /// <param name="reservations">Движок резервов: чтение активных стоянок и резервов.</param>
    /// <param name="lookup">Разрешение узлов в ресурсы трафика.</param>
    /// <param name="routing">Параметры маршрутизации: профиль робота.</param>
    public EvacuationService(
        IEvacuationIncidentStore store,
        EvacuationCycleObserver observer,
        IRobotStateReader states,
        IRobotOrderRepository orders,
        IWarehouseGraphRepository graphs,
        IEvacuationLoadReader loads,
        IEvacuationRouteProbe probe,
        IEvacuationOrderGateway gateway,
        ITrafficCoordinator traffic,
        IRobotOperationLock robotLock,
        RobotQuarantine quarantine,
        EvacuationMetrics metrics,
        TimeProvider time,
        ILogger<EvacuationService> logger,
        EvacuationLimits? limits = null,
        IReservationEngine? reservations = null,
        ITrafficResourceLookup? lookup = null,
        IOptions<RoutePlannerOptions>? routing = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _orders = orders ?? throw new ArgumentNullException(nameof(orders));
        _graphs = graphs ?? throw new ArgumentNullException(nameof(graphs));
        _loads = loads ?? throw new ArgumentNullException(nameof(loads));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _traffic = traffic ?? throw new ArgumentNullException(nameof(traffic));
        _robotLock = robotLock ?? throw new ArgumentNullException(nameof(robotLock));
        _quarantine = quarantine ?? throw new ArgumentNullException(nameof(quarantine));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _limits = limits ?? EvacuationLimits.Default;
        _reservations = reservations;
        _lookup = lookup;
        _routing = routing;
    }

    /// <summary>
    /// Один тик: подтверждение прибытий, живой пересчет циклов, обработка кандидатов.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог тика для метрик и тестов.</returns>
    public async Task<EvacuationTickResult> TickAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var result = EvacuationTickResult.Empty;

        result = result.Add(await CheckArrivalsAsync(now, ct).ConfigureAwait(false));

        var edgeMaxAge = TimeSpan.FromSeconds(_limits.EdgeFreshSeconds);
        var snapshots = (await _states.GetAllAsync(ct).ConfigureAwait(false))
            .ToDictionary(state => state.SerialNumber, StringComparer.Ordinal);
        var activeOrders = await _orders.GetActiveAsync(ct).ConfigureAwait(false);
        var activeReservations = await LoadReservationsAsync(ct).ConfigureAwait(false);

        // Сверка подтвержденных наблюдений с резервами, заказами и состояниями на тике.
        _observer.Reconcile(snapshots.Values, activeOrders, activeReservations, now);

        // Terminal-провалы заказов: безопасная эвакуация до применения карантина либо
        // операторский инцидент при неопределенности.
        result = result.Add(await ProcessFailuresAsync(
            snapshots,
            activeOrders,
            activeReservations,
            now,
            ct).ConfigureAwait(false));

        var edges = _observer.Snapshot(now, edgeMaxAge);
        var cycles = EvacuationCycleDetector.FindCycles(edges);
        result = result with { CyclesFound = result.CyclesFound + cycles.Count };

        if (edges.Count > 0 || cycles.Count > 0)
        {
            _logger.LogInformation(
                "Эвакуация: наблюдение ребер {Edges}, циклов {Cycles}: {EdgesText}",
                edges.Count,
                cycles.Count,
                string.Join("; ", edges.Select(edge =>
                    $"{edge.FromRobotId}->{edge.ToRobotId}:{edge.ResourceCode ?? "-"}")));
        }

        if (cycles.Count == 0)
        {
            _metrics.Record(result);
            return result;
        }

        var graphs = new Dictionary<string, WarehouseGraph?>(StringComparer.Ordinal);
        var occupiedByMap = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var drafts = new Dictionary<string, EvacuationIncident>(StringComparer.Ordinal);
        IReadOnlySet<string>? loadedRobots = null;
        foreach (var cycle in cycles)
        {
            foreach (var robotId in cycle.Robots)
            {
                ct.ThrowIfCancellationRequested();
                snapshots.TryGetValue(robotId, out var snapshot);
                var mapId = snapshot?.MapId;
                if (string.IsNullOrWhiteSpace(mapId))
                {
                    _logger.LogInformation(
                        "Эвакуация: робот {RobotId} из цикла {Cycle} пропущен: снимок {HasSnapshot}, карта {MapId}",
                        robotId,
                        cycle.Key,
                        snapshot is not null,
                        mapId ?? "-");
                    continue;
                }

                var key = IncidentKey(mapId, cycle.Key, robotId);
                if (!drafts.TryGetValue(key, out var incident))
                {
                    incident = await _store.FindAsync(key, ct).ConfigureAwait(false);
                }

                if (incident is not null && incident.IsTerminal)
                {
                    drafts[key] = incident;
                    continue;
                }

                if (incident?.OperatorResolution is not null and not "" && incident.IsEscalated)
                {
                    drafts[key] = incident;
                    continue;
                }

                if (incident is not null && string.Equals(incident.Status, EvacuationIncidentStatuses.Ordered, StringComparison.Ordinal))
                {
                    drafts[key] = incident;
                    continue;
                }

                if (incident is not null && string.Equals(incident.Status, EvacuationIncidentStatuses.Escalated, StringComparison.Ordinal))
                {
                    drafts[key] = incident;
                    continue;
                }

                if (incident is not null && incident.PauseUntil is { } pause && pause > now)
                {
                    drafts[key] = incident;
                    result = result with { Paused = result.Paused + 1 };
                    continue;
                }

                result = result with { CandidatesChecked = result.CandidatesChecked + 1 };

                if (!graphs.TryGetValue(mapId, out var graph))
                {
                    try
                    {
                        graph = await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
                    {
                        _logger.LogDebug(exception, "Эвакуация: граф карты {MapId} не прогрет", mapId);
                        graph = null;
                    }

                    graphs[mapId] = graph;
                }

                if (graph is null)
                {
                    continue;
                }

                if (loadedRobots is null)
                {
                    try
                    {
                        loadedRobots = await _loads.GetLoadedRobotsAsync(now, ct).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        _logger.LogError(exception, "Эвакуация: признак груза неизвестен, автоэвакуация приостановлена");
                        continue;
                    }
                }
                var hasActiveOrder = activeOrders.Any(order =>
                    string.Equals(order.AgvSerialNumber, robotId, StringComparison.Ordinal));
                var admission = EvacuationAdmission.Evaluate(
                    snapshot,
                    hasActiveOrder,
                    loadedRobots.Contains(robotId),
                    _quarantine.IsHardQuarantined(robotId, now),
                    now,
                    TimeSpan.FromSeconds(_limits.StateFreshSeconds),
                    ignoreSnapshotOrderId: true,
                    allowStaleStopped: !string.IsNullOrWhiteSpace(snapshot?.OrderId));
                if (!admission.Admitted)
                {
                    _logger.LogInformation(
                        "Эвакуация: робот {RobotId} карты {MapId} не допущен: {Reason}; "
                        + "активный заказ {HasActiveOrder}, snapshot order {SnapshotOrder}, driving {Driving}, "
                        + "нагрузка {HasLoad}, действия {Actions}",
                        robotId,
                        mapId,
                        admission.Reason,
                        hasActiveOrder,
                        snapshot?.OrderId ?? "-",
                        snapshot?.Driving,
                        loadedRobots.Contains(robotId),
                        string.Join(",", snapshot?.ActionStates?.Select(action => $"{action.ActionType}:{action.ActionStatus}") ?? []));
                    continue;
                }

                incident ??= NewIncident(key, mapId, cycle, robotId, snapshot, now);

                if (incident.Attempts > 0 && now - incident.WindowStartedAt >= _limits.Window)
                {
                    incident.Attempts = 0;
                    incident.WindowStartedAt = now;
                }

                if (incident.Attempts >= Math.Max(1, _limits.MaxAttempts))
                {
                    incident.Status = EvacuationIncidentStatuses.Escalated;
                    incident.Reason = EvacuationReasonCodes.AttemptsExhausted;
                    incident.UpdatedAt = now;
                    await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                    drafts[key] = incident;
                    result = result with { Escalated = result.Escalated + 1 };
                    _logger.LogWarning(
                        "Эвакуация: инцидент {Key} робота {RobotId} эскалирован: попыток {Attempts} за окно",
                        key,
                        robotId,
                        incident.Attempts);
                    continue;
                }

                var candidateOutcome = await ProcessCandidateAsync(
                    incident,
                    cycle,
                    robotId,
                    mapId,
                    snapshot!,
                    graph,
                    snapshots,
                    activeOrders,
                    activeReservations,
                    occupiedByMap,
                    now,
                    ct).ConfigureAwait(false);
                result = result.Add(candidateOutcome);
                _logger.LogInformation(
                    "Эвакуация: кандидат {RobotId} цикла {Cycle}: заказов {Orders}, пауза {Paused}, "
                    + "эскалация {Escalated}, диагностика {Diagnostics}, инцидент {Status}/{Reason}",
                    robotId,
                    cycle.Key,
                    candidateOutcome.OrdersCreated,
                    candidateOutcome.Paused,
                    candidateOutcome.Escalated,
                    candidateOutcome.Diagnostics,
                    incident.Status,
                    incident.Reason);
                drafts[key] = incident;
            }
        }

        _metrics.Record(result);
        return result;
    }

    /// <summary>
    /// Записывает инструкцию оператора по инциденту.
    /// </summary>
    /// <param name="incidentKey">Ключ инцидента.</param>
    /// <param name="resolution">
    /// Инструкция: <c>RESOLVE</c> или <c>CANCEL</c> закрывает инцидент; <c>RESUME</c> сбрасывает
    /// окно попыток и паузу; <c>CLEAR</c> дополнительно снимает запреты целей; иное пишется
    /// как инструкция и удерживает автоматические попытки.
    /// </param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если инцидент найден и сохранен.</returns>
    public async Task<bool> ApplyOperatorResolutionAsync(string incidentKey, string resolution, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(incidentKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolution);

        var incident = await _store.FindAsync(incidentKey, ct).ConfigureAwait(false);
        if (incident is null)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        var command = resolution.Trim().ToUpperInvariant();
        incident.OperatorResolution = resolution.Trim();
        incident.UpdatedAt = now;

        switch (command)
        {
            case "RESOLVE":
            case "CANCEL":
            case "CONFIRM":
                incident.Status = EvacuationIncidentStatuses.Resolved;
                incident.Reason = "OPERATOR_" + command;
                break;
            case "RESUME":
                incident.Status = EvacuationIncidentStatuses.Open;
                incident.Attempts = 0;
                incident.WindowStartedAt = now;
                incident.PauseUntil = null;
                incident.TargetBannedUntil = null;
                incident.ForbiddenTargets = null;
                incident.Reason = "OPERATOR_RESUME";
                break;
            case "CLEAR":
                incident.Status = EvacuationIncidentStatuses.Open;
                incident.Attempts = 0;
                incident.WindowStartedAt = now;
                incident.PauseUntil = null;
                incident.TargetBannedUntil = null;
                incident.ForbiddenTargets = null;
                incident.Reason = "OPERATOR_CLEAR";
                break;
            default:
                incident.Reason = EvacuationReasonCodes.OperatorRequired;
                break;
        }

        await _store.SaveAsync(incident, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Эвакуация: оператор по инциденту {Key}: {Resolution} -> {Status}",
            incidentKey,
            resolution,
            incident.Status);
        return true;
    }

    private async Task<EvacuationTickResult> CheckArrivalsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var result = EvacuationTickResult.Empty;
        var awaiting = await _store.LoadAwaitingArrivalAsync(ct).ConfigureAwait(false);
        foreach (var incident in awaiting)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(incident.TargetNodeId) || string.IsNullOrWhiteSpace(incident.MapId))
            {
                continue;
            }

            if (incident.PauseUntil is { } pause && pause > now)
            {
                continue;
            }

            if (incident.OrderedAt is { } orderedAt
                && now - orderedAt >= _limits.ArrivalTimeout)
            {
                await TimeoutOrderAsync(incident, now, ct).ConfigureAwait(false);
                continue;
            }

            var snapshot = await _states.GetLatestAsync(incident.RobotId, ct).ConfigureAwait(false);
            if (snapshot is null
                || !string.Equals(snapshot.ConnectionState, "ONLINE", StringComparison.OrdinalIgnoreCase)
                || now - snapshot.ReceivedAt > TimeSpan.FromSeconds(_limits.StateFreshSeconds))
            {
                continue;
            }

            WarehouseGraph graph;
            try
            {
                graph = await _graphs.LoadAsync(incident.MapId, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
            {
                continue;
            }

            var target = graph.Nodes.Values.FirstOrDefault(node =>
                string.Equals(node.NodeId, incident.TargetNodeId, StringComparison.Ordinal));
            if (target is null
                || snapshot.Driving
                || !Near(snapshot, target, ArrivalToleranceMeters))
            {
                continue;
            }

            // Прибывший эвакуационный заказ больше не держит старых резервов: снимаем все
            // его резервы и закрепляем цель. Устаревший LastNodeId из симулятора после
            // target-only заказа больше не возвращает HOLD на покинутый узел.
            await _traffic.ReleaseAsync(incident.RobotId, ct).ConfigureAwait(false);
            var held = await _traffic.HoldAsync(incident.RobotId, incident.MapId, incident.TargetNodeId, ct)
                .ConfigureAwait(false);
            if (held)
            {
                // Карантин после terminal-провала навешивается только после подтвержденного
                // прибытия и закрепления стоянки.
                if (incident.IsFailureOrigin)
                {
                    ApplyArrivalQuarantine(incident.RobotId, incident.TargetNodeId, now);
                    _observer.ClearFailure(incident.RobotId);
                }

                incident.Status = EvacuationIncidentStatuses.Arrived;
                incident.ArrivedAt = now;
                incident.Reason = EvacuationReasonCodes.Arrived;
                incident.PauseUntil = null;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                result = result with { Arrived = result.Arrived + 1 };
                _logger.LogInformation(
                    "Эвакуация: робот {RobotId} прибыл на стоянку {Target}, стоянка закреплена (инцидент {Key})",
                    incident.RobotId,
                    incident.TargetNodeId,
                    incident.IncidentKey);
            }
            else
            {
                incident.PauseUntil = now + _limits.Pause;
                incident.Reason = EvacuationReasonCodes.ReservationBlocked;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                result = result with { Paused = result.Paused + 1 };
                _logger.LogWarning(
                    "Эвакуация: робот {RobotId} на стоянке {Target}, но закрепить место не удалось (инцидент {Key})",
                    incident.RobotId,
                    incident.TargetNodeId,
                    incident.IncidentKey);
            }
        }

        return result;
    }

    private async Task TimeoutOrderAsync(EvacuationIncident incident, DateTimeOffset now, CancellationToken ct)
    {
        // Ожидание прибытия истекло, но отправленный заказ мог выполняться. Резервы и защита
        // последнего достоверного положения не освобождаются по таймеру: нужен разбор оператором.
        var target = incident.TargetNodeId;
        if (incident.IsFailureOrigin)
        {
            // Неопределенное завершение заказа-эвакуации после провала: робота не двигаем
            // повторно, оставляем на подтвержденном карантине и эскалируем оператору.
            ApplyHardQuarantine(incident.RobotId, null, now);
            incident.Status = EvacuationIncidentStatuses.Escalated;
            incident.Reason = EvacuationReasonCodes.OperatorRequired;
            incident.UpdatedAt = now;
            await _store.SaveAsync(incident, ct).ConfigureAwait(false);
            _logger.LogWarning(
                "Эвакуация: таймаут ожидания прибытия заказа {OrderId} робота {RobotId} после провала, "
                + "робот оставлен в карантине, инцидент эскалирован",
                incident.OrderId,
                incident.RobotId);
            return;
        }

        incident.Status = EvacuationIncidentStatuses.Open;
        incident.PauseUntil = now + _limits.Pause;
        incident.Reason = EvacuationReasonCodes.OrderNotAccepted;
        if (!string.IsNullOrWhiteSpace(target))
        {
            incident.BanTarget(target, now, _limits.TargetBan);
        }

        if (now - incident.WindowStartedAt >= _limits.Window)
        {
            incident.Attempts = 1;
            incident.WindowStartedAt = now;
        }

        incident.UpdatedAt = now;
        await _store.SaveAsync(incident, ct).ConfigureAwait(false);
        _logger.LogWarning(
            "Эвакуация: таймаут ожидания прибытия заказа {OrderId} робота {RobotId}, цель {Target} запрещена",
            incident.OrderId,
            incident.RobotId,
            target);
    }

    private async Task<EvacuationTickResult> ProcessFailuresAsync(
        IReadOnlyDictionary<string, RobotSnapshot> snapshots,
        IReadOnlyList<RobotOrder> activeOrders,
        IReadOnlyList<ActiveReservation>? activeReservations,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var result = EvacuationTickResult.Empty;
        var failures = _observer.SnapshotFailures(now, TimeSpan.FromSeconds(_limits.EdgeFreshSeconds));
        if (failures.Count == 0)
        {
            return result;
        }

        var graphs = new Dictionary<string, WarehouseGraph?>(StringComparer.Ordinal);
        var occupiedByMap = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var failure in failures)
        {
            ct.ThrowIfCancellationRequested();
            snapshots.TryGetValue(failure.RobotId, out var snapshot);
            var mapId = snapshot?.MapId ?? failure.MapId;
            if (string.IsNullOrWhiteSpace(mapId))
            {
                continue;
            }

            var key = IncidentKey(mapId, FailureCyclePrefix + failure.Reason, failure.RobotId);
            var incident = await _store.FindAsync(key, ct).ConfigureAwait(false);
            if (incident is not null
                && (incident.IsTerminal
                    || string.Equals(incident.Status, EvacuationIncidentStatuses.Ordered, StringComparison.Ordinal)
                    || string.Equals(incident.Status, EvacuationIncidentStatuses.Escalated, StringComparison.Ordinal)))
            {
                continue;
            }

            if (incident is not null && incident.PauseUntil is { } pause && pause > now)
            {
                result = result with { Paused = result.Paused + 1 };
                continue;
            }

            result = result with { CandidatesChecked = result.CandidatesChecked + 1 };
            var cycle = new EvacuationCycle([failure.RobotId], []);

            IReadOnlySet<string>? loaded = null;
            var loadKnown = failure.Safe && snapshot is not null;
            if (loadKnown)
            {
                try
                {
                    loaded = await _loads.GetLoadedRobotsAsync(now, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogError(
                        exception,
                        "Эвакуация: признак груза робота {RobotId} после провала неизвестен",
                        failure.RobotId);
                    loadKnown = false;
                }
            }

            var hasActiveOrder = activeOrders.Any(order =>
                string.Equals(order.AgvSerialNumber, failure.RobotId, StringComparison.Ordinal));
            var admission = EvacuationAdmission.Evaluate(
                snapshot,
                hasActiveOrder,
                loadKnown && loaded is not null && loaded.Contains(failure.RobotId),
                _quarantine.IsHardQuarantined(failure.RobotId, now),
                now,
                TimeSpan.FromSeconds(_limits.StateFreshSeconds),
                loadKnown: loadKnown,
                ignoreSnapshotOrderId: true);

            if (snapshot is null || !failure.Safe || !admission.Admitted)
            {
                // Неопределенность: робота не двигаем, оставляем в подтвержденном карантине
                // и заводим (эскалируем) операторский инцидент.
                ApplyHardQuarantine(failure.RobotId, snapshot?.LastNodeId ?? failure.NodeId, now);
                _observer.ClearFailure(failure.RobotId);
                incident ??= NewIncident(key, mapId, cycle, failure.RobotId, snapshot, now);
                incident.CycleKey = string.Concat(FailureCyclePrefix, failure.Reason);
                incident.Participants = failure.RobotId;
                if (incident.IsTerminal)
                {
                    continue;
                }

                incident.Status = EvacuationIncidentStatuses.Escalated;
                incident.Reason = failure.Safe
                    ? admission.Reason ?? EvacuationReasonCodes.OperatorRequired
                    : EvacuationReasonCodes.OperatorRequired;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                result = result with { Escalated = result.Escalated + 1 };
                _logger.LogWarning(
                    "Эвакуация: робот {RobotId} после провала {FailureReason} не эвакуируется ({Reason}), "
                    + "оставлен в карантине, инцидент {Key} эскалирован",
                    failure.RobotId,
                    failure.Reason,
                    incident.Reason,
                    key);
                continue;
            }

            if (!graphs.TryGetValue(mapId, out var graph))
            {
                try
                {
                    graph = await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
                {
                    _logger.LogDebug(exception, "Эвакуация: граф карты {MapId} не прогрет", mapId);
                    graph = null;
                }

                graphs[mapId] = graph;
            }

            if (graph is null)
            {
                continue;
            }

            incident ??= NewIncident(key, mapId, cycle, failure.RobotId, snapshot, now);
            incident.CycleKey = string.Concat(FailureCyclePrefix, failure.Reason);
            incident.Participants = failure.RobotId;
            incident.Reason = failure.Reason;

            // Пауза между попытками эвакуации после провала: ждем освобождения трафика
            // и не расходуем лимит чаще, чем раз в Pause.
            if (incident.PauseUntil is { } failurePause && failurePause > now)
            {
                result = result with { Paused = result.Paused + 1 };
                continue;
            }

            if (incident.Attempts > 0 && now - incident.WindowStartedAt >= _limits.Window)
            {
                incident.Attempts = 0;
                incident.WindowStartedAt = now;
            }

            if (incident.Attempts >= Math.Max(1, _limits.MaxAttempts))
            {
                ApplyHardQuarantine(failure.RobotId, snapshot.LastNodeId, now);
                _observer.ClearFailure(failure.RobotId);
                incident.Status = EvacuationIncidentStatuses.Escalated;
                incident.Reason = EvacuationReasonCodes.AttemptsExhausted;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                result = result with { Escalated = result.Escalated + 1 };
                continue;
            }

            result = result.Add(await ProcessCandidateAsync(
                incident,
                cycle,
                failure.RobotId,
                mapId,
                snapshot,
                graph,
                snapshots,
                activeOrders,
                activeReservations,
                occupiedByMap,
                now,
                ct).ConfigureAwait(false));
        }

        return result;
    }

    /// <summary>Срок карантина после провала из <c>Routing:Order:QuarantineSeconds</c>.</summary>
    private TimeSpan QuarantineDuration
    {
        get
        {
            var seconds = _routing?.Value.Order.QuarantineSeconds ?? 300;
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        }
    }

    private void ApplyHardQuarantine(string robotId, string? nodeId, DateTimeOffset now)
    {
        var duration = QuarantineDuration;
        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        if (_quarantine.PromotePendingToHard(robotId, now, duration))
        {
            return;
        }

        if (!_quarantine.IsHardQuarantined(robotId, now))
        {
            _quarantine.Mark(robotId, nodeId, now, duration);
        }
    }

    private void ApplyArrivalQuarantine(string robotId, string? nodeId, DateTimeOffset now)
    {
        var duration = QuarantineDuration;
        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        if (!_quarantine.ConfirmPending(robotId, nodeId, now, duration)
            && !_quarantine.IsHardQuarantined(robotId, now))
        {
            _quarantine.Mark(robotId, nodeId, now, duration);
        }
    }

    private async Task<EvacuationTickResult> ProcessCandidateAsync(
        EvacuationIncident incident,
        EvacuationCycle cycle,
        string robotId,
        string mapId,
        RobotSnapshot snapshot,
        WarehouseGraph graph,
        IReadOnlyDictionary<string, RobotSnapshot> snapshots,
        IReadOnlyList<RobotOrder> activeOrders,
        IReadOnlyList<ActiveReservation>? activeReservations,
        Dictionary<string, Dictionary<string, string>> occupiedByMap,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var fromNodeId = ResolveFromNode(graph, snapshot);
        var occupied = await BuildOccupiedAsync(
            mapId,
            graph,
            snapshots,
            activeOrders,
            activeReservations,
            occupiedByMap,
            ct).ConfigureAwait(false);
        // Владелец разрешил временную перестановку на свободный транзитный WAYPOINT,
        // если PARKING недостижим или занят: на карте 801 это единственный PARKING pa1,
        // который сам оказывается за взаимной блокировкой. Слоты WORKING и CHARGING не цели.
        var candidates = graph.Nodes.Values
            .Where(node => node.IsActive
                && !string.IsNullOrWhiteSpace(node.NodeId)
                && (string.Equals(node.NodeType, "PARKING", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.NodeType, "WAYPOINT", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(node => node.NodeId, StringComparer.Ordinal)
            .Select(node => new EvacuationTargetCandidate(node.NodeId, node.X, node.Y))
            .ToList();

        var banned = new HashSet<string>(StringComparer.Ordinal);
        if (incident.TargetBannedUntil is { } until && until > now)
        {
            banned = new HashSet<string>(incident.ForbiddenTargetSet(), StringComparer.Ordinal);
        }

        var context = new EvacuationTargetContext(
            robotId,
            mapId,
            now,
            fromNodeId ?? string.Empty,
            snapshot.PositionX,
            snapshot.PositionY,
            candidates,
            occupied,
            new HashSet<string>(incident.ForbiddenTargetSet(), StringComparer.Ordinal),
            banned);
        var choice = await EvacuationTargetSelector.SelectAsync(context, _probe, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(choice.TargetNodeId))
        {
            var attempts = incident.Attempts + 1;
            incident.Attempts = attempts;
            incident.LastAttemptAt = now;
            incident.PauseUntil = now + _limits.Pause;
            incident.Reason = EvacuationReasonCodes.NoRoute;
            if (incident.WindowStartedAt == default)
            {
                incident.WindowStartedAt = now;
            }

            var forbidden = incident.ForbiddenTargetSet().ToList();
            foreach (var diagnostic in choice.Diagnostics
                .Where(item => item.Excluded
                    && item.Reason is EvacuationReasonCodes.NoRoute or EvacuationReasonCodes.ReservationBlocked))
            {
                if (!forbidden.Contains(diagnostic.NodeId, StringComparer.Ordinal))
                {
                    forbidden.Add(diagnostic.NodeId);
                }
            }

            if (forbidden.Count > 0)
            {
                incident.ForbiddenTargets = string.Join(",", forbidden.OrderBy(value => value, StringComparer.Ordinal));
                incident.TargetBannedUntil = now + _limits.TargetBan;
            }

            incident.UpdatedAt = now;
            await _store.SaveAsync(incident, ct).ConfigureAwait(false);
            _logger.LogWarning(
                "Эвакуация: робот {RobotId} (карта {MapId}) не получил цель: {Reason}; диагностика: {Diagnostics}",
                robotId,
                mapId,
                incident.Reason,
                string.Join("; ", choice.Diagnostics
                    .Where(item => item.Excluded)
                    .Select(item => $"{item.NodeId}={item.Reason}{(item.Detail is null ? string.Empty : "(" + item.Detail + ")")}")));
            return new EvacuationTickResult(Diagnostics: choice.Diagnostics.Count);
        }

        var targetNodeId = choice.TargetNodeId;
        var held = await _robotLock.TryEnterAsync(robotId, RobotLockWait, ct).ConfigureAwait(false);
        if (held is null)
        {
            _logger.LogInformation(
                "Эвакуация: робот {RobotId} занят блокировкой операции, попытка не расходуется",
                robotId);
            return EvacuationTickResult.Empty;
        }

        await using (held.ConfigureAwait(false))
        {
            IReadOnlySet<string> freshLoaded;
            var loadKnown = true;
            try
            {
                freshLoaded = await _loads.GetLoadedRobotsAsync(now, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Эвакуация: признак груза робота {RobotId} неизвестен перед заказом, заказ не выдается", robotId);
                freshLoaded = new HashSet<string>(StringComparer.Ordinal);
                loadKnown = false;
            }

            var fresh = await _states.GetLatestAsync(robotId, ct).ConfigureAwait(false);
            var hasActiveOrderNow = activeOrders.Any(order =>
                string.Equals(order.AgvSerialNumber, robotId, StringComparison.Ordinal));
            var admission = EvacuationAdmission.Evaluate(
                fresh,
                hasActiveOrderNow,
                loadKnown && freshLoaded.Contains(robotId),
                _quarantine.IsHardQuarantined(robotId, now),
                now,
                TimeSpan.FromSeconds(_limits.StateFreshSeconds),
                loadKnown: loadKnown,
                // Активного заказа в базе нет: номер в старом state после cancelOrder не владелец.
                ignoreSnapshotOrderId: !hasActiveOrderNow,
                allowStaleStopped: !string.IsNullOrWhiteSpace(fresh?.OrderId));
            if (!admission.Admitted)
            {
                _logger.LogInformation(
                    "Эвакуация: робот {RobotId} перед выдачей заказа не допущен: {Reason}; driving {Driving}, "
                    + "нагрузка {HasLoad}, действия {Actions}",
                    robotId,
                    admission.Reason,
                    fresh?.Driving,
                    freshLoaded.Contains(robotId),
                    string.Join(",", fresh?.ActionStates?.Select(action => $"{action.ActionType}:{action.ActionStatus}") ?? []));
                if (incident.IsFailureOrigin)
                {
                    // Неопределенность перед публикацией: робота не двигаем, оставляем
                    // на подтвержденном карантине и эскалируем оператору.
                    ApplyHardQuarantine(robotId, fresh?.LastNodeId, now);
                    _observer.ClearFailure(robotId);
                    incident.Status = EvacuationIncidentStatuses.Escalated;
                    incident.Reason = admission.Reason ?? EvacuationReasonCodes.OperatorRequired;
                    incident.UpdatedAt = now;
                    await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                    return new EvacuationTickResult(Escalated: 1);
                }

                return EvacuationTickResult.Empty;
            }

            incident.TargetNodeId = targetNodeId;
            incident.Attempts += 1;
            incident.LastAttemptAt = now;
            incident.Reason = EvacuationReasonCodes.AwaitingArrival;
            incident.UpdatedAt = now;
            await _store.SaveAsync(incident, ct).ConfigureAwait(false);

            var orderId = string.Concat(OrderIdPrefix, incident.Id.ToString("N")[..12], "_", incident.Attempts);
            var outcome = await _gateway.CreateAsync(
                new EvacuationOrderRequest(mapId, robotId, targetNodeId, orderId, fromNodeId ?? string.Empty),
                ct).ConfigureAwait(false);

            if (outcome.Created)
            {
                incident.OrderId = orderId;
                incident.Status = EvacuationIncidentStatuses.Ordered;
                incident.OrderedAt = now;
                incident.PauseUntil = null;
                incident.Reason = EvacuationReasonCodes.AwaitingArrival;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                _observer.ClearRobot(robotId);
                if (incident.IsFailureOrigin)
                {
                    _observer.ClearFailure(robotId);
                }

                _logger.LogInformation(
                    "Эвакуация: робот {RobotId} карты {MapId} из цикла {Cycle}: заказ {OrderId} на стоянку {Target}",
                    robotId,
                    mapId,
                    cycle.Key,
                    orderId,
                    targetNodeId);
                return new EvacuationTickResult(OrdersCreated: 1, Diagnostics: choice.Diagnostics.Count);
            }

            if (string.Equals(outcome.Reason, EvacuationReasonCodes.CorridorQueue, StringComparison.Ordinal))
            {
                // Очередь узкого коридора: это пауза, а не отказ заказа. Попытка не расходуется,
                // робот остается на прежнем удержании, цель не запрещается, эскалации нет.
                if (incident.Attempts > 0)
                {
                    incident.Attempts -= 1;
                }

                incident.Status = EvacuationIncidentStatuses.Open;
                incident.Reason = outcome.Reason;
                incident.PauseUntil = now + _limits.Pause;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                _logger.LogWarning(
                    "Эвакуация: заказ {OrderId} роботу {RobotId} на {Target} ждет узкого коридора: {Reason} ({Detail}), "
                    + "пауза, попытка не расходуется",
                    orderId,
                    robotId,
                    targetNodeId,
                    outcome.Reason,
                    outcome.Detail);
                return new EvacuationTickResult(Paused: 1, Diagnostics: choice.Diagnostics.Count);
            }

            if (incident.IsFailureOrigin)
            {
                if (string.Equals(outcome.Reason, EvacuationReasonCodes.ReservationBlocked, StringComparison.Ordinal))
                {
                    // Детерминированный отказ до публикации: трафик занят или очередь направления.
                    // Робота не переводим в жесткий карантин сразу, сохраняем HOLD и ожидание
                    // до следующей попытки в пределах лимита; цель не запрещаем, она может освободиться.
                    incident.Status = EvacuationIncidentStatuses.Open;
                    incident.Reason = outcome.Reason;
                    incident.PauseUntil = now + _limits.Pause;
                    incident.UpdatedAt = now;
                    await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                    _logger.LogWarning(
                        "Эвакуация: заказ {OrderId} роботу {RobotId} на {Target} ждет трафика: {Reason} ({Detail}), попытка {Attempt}/{Max}",
                        orderId,
                        robotId,
                        targetNodeId,
                        outcome.Reason,
                        outcome.Detail,
                        incident.Attempts,
                        _limits.MaxAttempts);
                    return new EvacuationTickResult(Paused: 1, Diagnostics: choice.Diagnostics.Count);
                }

                // Неопределенная публикация заказа-эвакуации после terminal-провала: робота
                // не двигаем, переводим ожидание в подтвержденный карантин и эскалируем.
                ApplyHardQuarantine(robotId, fresh?.LastNodeId, now);
                _observer.ClearFailure(robotId);
                incident.Status = EvacuationIncidentStatuses.Escalated;
                incident.Reason = outcome.Reason ?? EvacuationReasonCodes.OrderRejected;
                incident.PauseUntil = null;
                incident.UpdatedAt = now;
                await _store.SaveAsync(incident, ct).ConfigureAwait(false);
                _logger.LogWarning(
                    "Эвакуация: заказ {OrderId} роботу {RobotId} на {Target} не создан после провала: {Reason} ({Detail}), "
                    + "робот оставлен в карантине, инцидент эскалирован",
                    orderId,
                    robotId,
                    targetNodeId,
                    incident.Reason,
                    outcome.Detail);
                return new EvacuationTickResult(Escalated: 1, Diagnostics: choice.Diagnostics.Count);
            }

            incident.Status = EvacuationIncidentStatuses.Open;
            incident.Reason = outcome.Reason ?? EvacuationReasonCodes.OrderRejected;
            incident.PauseUntil = now + _limits.Pause;
            incident.BanTarget(targetNodeId, now, _limits.TargetBan);
            incident.UpdatedAt = now;
            await _store.SaveAsync(incident, ct).ConfigureAwait(false);
            _logger.LogWarning(
                "Эвакуация: заказ {OrderId} роботу {RobotId} на {Target} не создан: {Reason} ({Detail}), попытка {Attempt}/{Max}",
                orderId,
                robotId,
                targetNodeId,
                incident.Reason,
                outcome.Detail,
                incident.Attempts,
                _limits.MaxAttempts);
            return new EvacuationTickResult(Paused: 1, Diagnostics: choice.Diagnostics.Count);
        }
    }

    private async Task<IReadOnlyList<ActiveReservation>?> LoadReservationsAsync(CancellationToken ct)
    {
        if (_reservations is null)
        {
            return null;
        }

        try
        {
            return await _reservations.GetAllActiveAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Эвакуация: не удалось прочитать активные резервы");
            return null;
        }
    }

    private async Task<Dictionary<string, string>> BuildOccupiedAsync(
        string mapId,
        WarehouseGraph graph,
        IReadOnlyDictionary<string, RobotSnapshot> snapshots,
        IReadOnlyList<RobotOrder> activeOrders,
        IReadOnlyList<ActiveReservation>? reservations,
        Dictionary<string, Dictionary<string, string>> cache,
        CancellationToken ct)
    {
        if (cache.TryGetValue(mapId, out var existing))
        {
            return existing;
        }

        var occupied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots.Values)
        {
            if (string.Equals(snapshot.MapId, mapId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(snapshot.LastNodeId))
            {
                occupied[snapshot.LastNodeId] = snapshot.SerialNumber;
            }

            var near = graph.Nodes.Values.FirstOrDefault(node => Near(snapshot, node, ArrivalToleranceMeters));
            if (near is not null && !string.IsNullOrWhiteSpace(near.NodeId))
            {
                occupied.TryAdd(near.NodeId, snapshot.SerialNumber);
            }
        }

        foreach (var order in activeOrders)
        {
            if (!string.IsNullOrWhiteSpace(order.TargetNodeId)
                && !string.IsNullOrWhiteSpace(order.AgvSerialNumber))
            {
                occupied[order.TargetNodeId] = order.AgvSerialNumber;
            }
        }

        if (reservations is { Count: > 0 } && _lookup is not null && _routing is not null)
        {
            var resourceMap = await _lookup
                .GetAsync(mapId, _routing.Value.DefaultAgvProfile, ct)
                .ConfigureAwait(false);
            if (resourceMap is not null)
            {
                var byResource = reservations
                    .Where(reservation => reservation.IsActive)
                    .GroupBy(reservation => reservation.ResourceId)
                    .ToDictionary(group => group.Key, group => group.First().RobotId);
                foreach (var node in graph.Nodes.Values)
                {
                    if (string.IsNullOrWhiteSpace(node.NodeId))
                    {
                        continue;
                    }

                    var resource = resourceMap.FindNode(node.NodeId);
                    if (resource is not null && byResource.TryGetValue(resource.ResourceId, out var owner))
                    {
                        occupied[node.NodeId] = owner;
                    }
                }
            }
        }

        cache[mapId] = occupied;
        return occupied;
    }

    private static EvacuationIncident NewIncident(
        string key,
        string mapId,
        EvacuationCycle cycle,
        string robotId,
        RobotSnapshot? snapshot,
        DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        IncidentKey = key,
        MapId = mapId,
        RobotId = robotId,
        CycleKey = cycle.Key,
        Participants = string.Join(",", cycle.Robots),
        Resources = string.Join(",", cycle.Edges
            .Select(edge => edge.ResourceCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(code => code, StringComparer.Ordinal)),
        FromNodeId = snapshot?.LastNodeId,
        Status = EvacuationIncidentStatuses.Open,
        Attempts = 0,
        WindowStartedAt = now,
        CreatedAt = now,
        UpdatedAt = now,
    };

    /// <summary>Устойчивый ключ инцидента: карта, цикл и кандидат в SHA-256.</summary>
    /// <param name="mapId">Карта.</param>
    /// <param name="cycleKey">Ключ цикла.</param>
    /// <param name="robotId">Робот-кандидат.</param>
    /// <returns>Ключ длиной 64 символа.</returns>
    public static string IncidentKey(string mapId, string cycleKey, string robotId)
    {
        var source = string.Join('|', mapId, cycleKey, robotId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    }

    private static string? ResolveFromNode(WarehouseGraph graph, RobotSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.LastNodeId))
        {
            return snapshot.LastNodeId;
        }

        var near = graph.Nodes.Values
            .Where(node => node.IsActive && !string.IsNullOrWhiteSpace(node.NodeId))
            .Select(node => (Node: node, Distance: Distance(node, snapshot)))
            .Where(pair => pair.Distance <= NodeToleranceMeters)
            .OrderBy(pair => pair.Distance)
            .ThenBy(pair => pair.Node.NodeId, StringComparer.Ordinal)
            .FirstOrDefault();
        return near.Node?.NodeId;
    }

    private static bool Near(RobotSnapshot snapshot, WarehouseNode node, double tolerance) =>
        Distance(node, snapshot) <= tolerance;

    private static double Distance(WarehouseNode node, RobotSnapshot snapshot)
    {
        var dx = node.X - snapshot.PositionX;
        var dy = node.Y - snapshot.PositionY;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
