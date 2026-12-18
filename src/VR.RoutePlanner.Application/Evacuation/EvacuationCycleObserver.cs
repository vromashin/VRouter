using System.Collections.Concurrent;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Граф актуальных ожиданий: ребра <c>CAPACITY_BLOCKED</c>, ожидание направленной очереди,
/// резерва, HOLD, активного заказа, участка, физического узла и действия. Владелец ресурса
/// может быть не назван: тогда ребро идет к типизированному узлу ресурса, а не к
/// robot-to-robot по <c>null</c>. Ребра живут в памяти процесса и истекают по возрасту.
/// </summary>
public sealed class EvacuationCycleObserver
{
    private readonly ConcurrentDictionary<string, EvacuationEdge> _edges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EvacuationFailureRequest> _failures = new(StringComparer.Ordinal);

    /// <summary>Число сохраненных ребер.</summary>
    public int Count => _edges.Count;

    /// <summary>Число заявок на эвакуацию после terminal-провала.</summary>
    public int FailureCount => _failures.Count;

    /// <summary>
    /// Записывает отказ <c>CAPACITY_BLOCKED</c>: робот не получил задачу из-за другого робота.
    /// </summary>
    /// <param name="blockedRobotId">Робот, которому отказано.</param>
    /// <param name="blockingRobotId">Робот-владелец блокирующего ресурса.</param>
    /// <param name="resourceCode">Код ресурса либо <c>null</c>.</param>
    /// <param name="fromNodeId">Узел заблокированного робота.</param>
    /// <param name="now">Момент отказа.</param>
    /// <returns><c>true</c>, если ребро принято.</returns>
    public bool RecordBlocked(
        string blockedRobotId,
        string? blockingRobotId,
        string? resourceCode,
        string? fromNodeId,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(blockedRobotId)
            || string.IsNullOrWhiteSpace(blockingRobotId)
            || string.Equals(blockedRobotId, blockingRobotId, StringComparison.Ordinal))
        {
            return false;
        }

        _edges[Key(blockedRobotId, blockingRobotId)] = new EvacuationEdge(
            blockedRobotId,
            blockingRobotId,
            resourceCode,
            fromNodeId,
            now,
            EvacuationEdgeKind.CapacityBlocked,
            Evidence: "CAPACITY_BLOCKED owner=" + blockingRobotId);
        return true;
    }

    /// <summary>
    /// Записывает отказ <c>CAPACITY_BLOCKED</c> без названного владельца: ребро идет к
    /// типизированному узлу (очередь направления, HOLD, физический узел) с кодом ресурса,
    /// направлением и ключом задачи. Robot-to-robot по <c>null</c> не строится.
    /// </summary>
    /// <param name="blockedRobotId">Робот, которому отказано.</param>
    /// <param name="kind">Вид ожидаемого узла.</param>
    /// <param name="resourceCode">Код ресурса либо <c>null</c>.</param>
    /// <param name="resourceId">Ресурс <c>vrt_TrafficResource.Id</c> либо <c>null</c>.</param>
    /// <param name="direction">Направление проезда либо <c>null</c>.</param>
    /// <param name="taskKey">Ключ неопубликованной задачи либо <c>null</c>.</param>
    /// <param name="orderId">Заказ ожидания либо <c>null</c>.</param>
    /// <param name="fromNodeId">Узел заблокированного робота.</param>
    /// <param name="now">Момент отказа.</param>
    /// <returns><c>true</c>, если ребро принято.</returns>
    public bool RecordBlockedUnknownOwner(
        string blockedRobotId,
        EvacuationEdgeKind kind,
        string? resourceCode,
        Guid? resourceId,
        short? direction,
        string? taskKey,
        string? orderId,
        string? fromNodeId,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(blockedRobotId))
        {
            return false;
        }

        var target = kind == EvacuationEdgeKind.DirectionalQueue && resourceId is { } id && id != Guid.Empty
            ? EvacuationEdge.QueueNode(id)
            : kind == EvacuationEdgeKind.Hold && !string.IsNullOrWhiteSpace(resourceCode)
                ? string.Concat("HOLD:", resourceCode)
                : !string.IsNullOrWhiteSpace(resourceCode)
                    ? EvacuationEdge.PhysicalNode(resourceCode!)
                    : null;
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var edge = new EvacuationEdge(
            blockedRobotId,
            string.Empty,
            resourceCode,
            fromNodeId,
            now,
            kind,
            resourceId,
            direction,
            orderId,
            taskKey,
            ToNodeKey: target,
            Evidence: "CAPACITY_BLOCKED null-owner target=" + target);
        _edges[string.Join('|', "W", blockedRobotId, target, taskKey ?? string.Empty)] = edge;
        return true;
    }

    /// <summary>
    /// Записывает ожидание направленной очереди: робот ждет ресурс направления, владелец
    /// не выводится из <c>GrantedDirection</c>. Ребро идет к типизированному узлу очереди.
    /// </summary>
    /// <param name="robotId">Робот, ожидающий разрешение.</param>
    /// <param name="resourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
    /// <param name="resourceCode">Код ресурса либо <c>null</c>.</param>
    /// <param name="direction">Направление проезда.</param>
    /// <param name="position">Место в очереди направления.</param>
    /// <param name="taskKey">Ключ задачи либо <c>null</c>.</param>
    /// <param name="orderId">Заказ либо <c>null</c>.</param>
    /// <param name="fromNodeId">Узел робота либо <c>null</c>.</param>
    /// <param name="now">Момент отказа.</param>
    /// <returns><c>true</c>, если ребро принято.</returns>
    public bool RecordDirectionWait(
        string robotId,
        Guid resourceId,
        string? resourceCode,
        short direction,
        int position,
        string? taskKey,
        string? orderId,
        string? fromNodeId,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(robotId) || resourceId == Guid.Empty)
        {
            return false;
        }

        var target = EvacuationEdge.QueueNode(resourceId);
        var edge = new EvacuationEdge(
            robotId,
            string.Empty,
            resourceCode,
            fromNodeId,
            now,
            EvacuationEdgeKind.DirectionalQueue,
            resourceId,
            direction,
            orderId,
            taskKey,
            ToNodeKey: target,
            Evidence: $"direction-queue position={position} direction={direction} resource={resourceCode ?? resourceId.ToString("D")}");
        _edges[string.Join('|', "W", robotId, target, taskKey ?? string.Empty)] = edge;
        return true;
    }

    /// <summary>
    /// Записывает держателя направленного ресурса или резерва: ребро от типизированного
    /// узла ресурса к роботу-держателю. Нужно для замыкания цикла через активный заказ/очередь.
    /// </summary>
    /// <param name="robotId">Робот-держатель.</param>
    /// <param name="resourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
    /// <param name="resourceCode">Код ресурса либо <c>null</c>.</param>
    /// <param name="kind">Вид узла-держателя.</param>
    /// <param name="now">Момент подтверждения.</param>
    /// <returns><c>true</c>, если ребро принято.</returns>
    public bool RecordHolder(
        string robotId,
        Guid resourceId,
        string? resourceCode,
        EvacuationEdgeKind kind,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(robotId) || resourceId == Guid.Empty)
        {
            return false;
        }

        var from = EvacuationEdge.QueueNode(resourceId);
        var edge = new EvacuationEdge(
            string.Empty,
            robotId,
            resourceCode,
            null,
            now,
            kind,
            resourceId,
            null,
            null,
            null,
            FromNodeKey: from,
            Evidence: "holder " + robotId);
        _edges[string.Join('|', "H", from, robotId)] = edge;
        return true;
    }

    /// <summary>Записывает произвольное типизированное ребро ожидания (тесты и диагностика).</summary>
    /// <param name="edge">Ребро.</param>
    /// <returns><c>true</c>, если ребро принято.</returns>
    public bool Record(EvacuationEdge edge)
    {
        ArgumentNullException.ThrowIfNull(edge);
        if (string.IsNullOrWhiteSpace(edge.FromRobotId)
            && string.IsNullOrWhiteSpace(edge.FromNodeKey))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(edge.ToRobotId)
            && string.IsNullOrWhiteSpace(edge.ToNodeKey))
        {
            return false;
        }

        var key = string.Join(
            '|',
            "E",
            edge.FromRobotId,
            edge.ToRobotId,
            edge.FromNodeKey ?? string.Empty,
            edge.ToNodeKey ?? string.Empty,
            edge.Kind.ToString());
        _edges[key] = edge;
        return true;
    }

    /// <summary>
    /// Регистрирует заявку на эвакуацию после terminal-провала заказа. Повтор обновляет
    /// момент наблюдения и признак безопасности, но не сдвигает остальное.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="mapId">Карта либо <c>null</c>.</param>
    /// <param name="nodeId">Узел стоянки либо <c>null</c>.</param>
    /// <param name="reason">Причина провала заказа.</param>
    /// <param name="safe">Предварительная проверка безопасности пройдена.</param>
    /// <param name="now">Момент провала.</param>
    public void RecordFailure(
        string robotId,
        string? mapId,
        string? nodeId,
        string reason,
        bool safe,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(robotId))
        {
            return;
        }

        _failures[robotId] = new EvacuationFailureRequest(
            robotId,
            mapId,
            nodeId,
            reason,
            safe,
            now);
    }

    /// <summary>Заявки на эвакуацию после провала, не старше допустимого возраста.</summary>
    /// <param name="now">Текущий момент.</param>
    /// <param name="maxAge">Максимальный возраст заявки.</param>
    /// <returns>Актуальные заявки в детерминированном порядке.</returns>
    public IReadOnlyList<EvacuationFailureRequest> SnapshotFailures(DateTimeOffset now, TimeSpan maxAge)
    {
        var cutoff = now - maxAge;
        var result = new List<EvacuationFailureRequest>();
        foreach (var pair in _failures)
        {
            if (pair.Value.ObservedAt < cutoff)
            {
                _failures.TryRemove(pair.Key, out _);
                continue;
            }

            result.Add(pair.Value);
        }

        result.Sort((left, right) => string.CompareOrdinal(left.RobotId, right.RobotId));
        return result;
    }

    /// <summary>Снимает заявку на эвакуацию робота.</summary>
    /// <param name="robotId">Серийный номер робота.</param>
    public void ClearFailure(string robotId)
    {
        if (!string.IsNullOrWhiteSpace(robotId))
        {
            _failures.TryRemove(robotId, out _);
        }
    }

    /// <summary>
    /// Сбрасывает живые ребра робота после публикации его задачи: отказы задаче больше не актуальны.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    public void ClearRobot(string robotId)
    {
        if (string.IsNullOrWhiteSpace(robotId))
        {
            return;
        }

        foreach (var pair in _edges)
        {
            if (string.Equals(pair.Value.FromRobotId, robotId, StringComparison.Ordinal))
            {
                _edges.TryRemove(pair.Key, out _);
            }
        }
    }

    /// <summary>Удаляет ребра старше допустимого возраста.</summary>
    /// <param name="now">Текущий момент.</param>
    /// <param name="maxAge">Максимальный возраст ребра.</param>
    public void Expire(DateTimeOffset now, TimeSpan maxAge)
    {
        var cutoff = now - maxAge;
        foreach (var pair in _edges)
        {
            if (pair.Value.ObservedAt < cutoff)
            {
                _edges.TryRemove(pair.Key, out _);
            }
        }
    }

    /// <summary>Возвращает актуальные ребра в детерминированном порядке.</summary>
    /// <param name="now">Текущий момент.</param>
    /// <param name="maxAge">Максимальный возраст ребра.</param>
    /// <returns>Актуальные ребра.</returns>
    public IReadOnlyList<EvacuationEdge> Snapshot(DateTimeOffset now, TimeSpan maxAge)
    {
        Expire(now, maxAge);
        return EvacuationCycleDetector.LiveEdges(_edges.Values, now, maxAge);
    }

    /// <summary>
    /// Сверяет наблюдения на тике с подтвержденными активными резервами, заказами и
    /// состояниями: устаревшие ребра держателей снимаются, актуальные обновляются.
    /// Отсутствие резервов не означает отсутствие блокировки: ребра ожиданий не удаляются.
    /// </summary>
    /// <param name="snapshots">Подтвержденные состояния роботов.</param>
    /// <param name="activeOrders">Активные заказы из базы.</param>
    /// <param name="reservations">Активные резервы либо <c>null</c>, если их прочитать не удалось.</param>
    /// <param name="now">Текущий момент сверки.</param>
    public void Reconcile(
        IEnumerable<RobotSnapshot> snapshots,
        IEnumerable<RobotOrder> activeOrders,
        IReadOnlyList<ActiveReservation>? reservations,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(activeOrders);

        var orderRobots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var order in activeOrders)
        {
            if (string.IsNullOrWhiteSpace(order.AgvSerialNumber) || string.IsNullOrWhiteSpace(order.OrderId))
            {
                continue;
            }

            orderRobots.Add(order.AgvSerialNumber);
            var target = string.Concat("ORD:", order.OrderId);
            Record(new EvacuationEdge(
                order.AgvSerialNumber,
                string.Empty,
                null,
                null,
                now,
                EvacuationEdgeKind.ActiveOrder,
                OrderId: order.OrderId,
                ToNodeKey: target,
                Evidence: "active-order " + order.Status));
        }

        if (reservations is null)
        {
            // Движок недоступен: подтвержденных резервов нет, но и снимать ребра нельзя.
            return;
        }

        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reservation in reservations)
        {
            if (!reservation.IsActive
                || string.IsNullOrWhiteSpace(reservation.RobotId)
                || reservation.ResourceId == Guid.Empty)
            {
                continue;
            }

            current.Add(string.Join('|', EvacuationEdge.QueueNode(reservation.ResourceId), reservation.RobotId));
            var kind = reservation.IsHold
                ? EvacuationEdgeKind.Hold
                : reservation.Kind == Domain.Traffic.TrafficResourceKind.DIRECTIONAL
                    ? EvacuationEdgeKind.DirectionalQueue
                    : EvacuationEdgeKind.Reservation;
            _edges[string.Join('|', "H", EvacuationEdge.QueueNode(reservation.ResourceId), reservation.RobotId)] =
                new EvacuationEdge(
                    string.Empty,
                    reservation.RobotId,
                    reservation.ResourceCode,
                    null,
                    now,
                    kind,
                    reservation.ResourceId,
                    reservation.Direction,
                    reservation.OrderId,
                    null,
                    FromNodeKey: EvacuationEdge.QueueNode(reservation.ResourceId),
                    Evidence: $"reservation status={reservation.Status} order={reservation.OrderId ?? "-"}");
        }

        foreach (var pair in _edges)
        {
            var edge = pair.Value;
            if (!string.IsNullOrWhiteSpace(edge.FromRobotId)
                || string.IsNullOrWhiteSpace(edge.FromNodeKey)
                || string.IsNullOrWhiteSpace(edge.ToRobotId))
            {
                continue;
            }

            var key = string.Join('|', edge.FromNodeKey, edge.ToRobotId);
            if (!current.Contains(key))
            {
                _edges.TryRemove(pair.Key, out _);
            }
        }

        // Активные заказы без ребра ожидания не считаются освобождением: ребра ожиданий
        // (DirectionalQueue/Reservation/Hold/CapacityBlocked) остаются до истечения возраста.
        _ = snapshots;
        _ = orderRobots;
    }

    /// <summary>Очищает все ребра и заявки: нужно тестам и смене карты.</summary>
    public void Reset()
    {
        _edges.Clear();
        _failures.Clear();
    }

    private static string Key(string from, string to) => string.Concat(from, "|", to);
}
