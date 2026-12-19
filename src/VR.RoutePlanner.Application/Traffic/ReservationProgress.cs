namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Резерв робота с порядком в плане заказа: используется для перевода в <c>OCCUPIED</c>.
/// </summary>
/// <param name="ReservationId">Идентификатор резерва.</param>
/// <param name="OrderPosition">Порядок узла в заказе; <c>null</c>, если порядок неизвестен.</param>
/// <param name="StartTime">Начало окна.</param>
/// <param name="EndTime">Конец окна.</param>
/// <param name="IsEdge">Признак реберного ресурса.</param>
public sealed record ReservationProgressItem(
    Guid ReservationId,
    int? OrderPosition,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    bool IsEdge = false);

/// <summary>
/// Решение по одному резерву: новый статус и причина для истории.
/// </summary>
/// <param name="ReservationId">Идентификатор резерва.</param>
/// <param name="Status">Новый статус.</param>
/// <param name="Reason">Причина перехода.</param>
public sealed record ReservationProgressDecision(
    Guid ReservationId,
    ReservationStatus Status,
    string Reason);

/// <summary>
/// Правило перевода резервов робота по пройденному узлу: пройденные освобождаются,
/// текущий переходит в <c>OCCUPIED</c>. Порядок берется из плана заказа, а если его нет -
/// по времени окна.
/// </summary>
public static class ReservationProgress
{
    /// <summary>Причина: узел пройден, резерв освобожден.</summary>
    public const string ReasonPassed = "узел пройден, резерв освобождён";

    /// <summary>Причина: робот на ресурсе, резерв занят.</summary>
    public const string ReasonOccupied = "робот на ресурсе, резерв занят";

    /// <summary>
    /// Считает переходы для резервов робота.
    /// </summary>
    /// <param name="items">Активные резервы робота.</param>
    /// <param name="lastNodeSequenceId">Номер последнего пройденного узла в плане заказа.</param>
    /// <param name="now">Текущий момент для режима без порядка.</param>
    /// <returns>Переходы: пройденные в <c>RELEASED</c>, текущий в <c>OCCUPIED</c>.</returns>
    public static IReadOnlyList<ReservationProgressDecision> Resolve(
        IReadOnlyList<ReservationProgressItem> items,
        int lastNodeSequenceId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0)
        {
            return [];
        }

        // Пройденные ребра и просроченные будущие ребра буфера освобождаются. Будущее ребро
        // дальше следующего (последовательность > lastNode + 1) робот физически не мог начать,
        // а его просроченное окно иначе навсегда блокирует встречных роботов. Текущее следующее
        // ребро (lastNode + 1) не освобождается по времени: по нему уже могла уйти команда.
        // Ребро с неизвестной позицией в плане (OrderPosition == null) не освобождается:
        // fail-closed, иначе открывается физически занятый роботом ресурс. Такой резерв
        // снимается только явной отменой или завершением заказа.
        var edgeDecisions = items
            .Where(item => item.IsEdge
                && item.OrderPosition.HasValue
                && (item.OrderPosition.Value < lastNodeSequenceId
                    || (item.OrderPosition.Value > lastNodeSequenceId + 1
                        && item.EndTime <= now)))
            .Select(item => new ReservationProgressDecision(item.ReservationId, ReservationStatus.Released, ReasonPassed))
            .ToList();
        var progressItems = items.Where(item => !item.IsEdge).ToList();
        if (progressItems.Count == 0)
        {
            return edgeDecisions;
        }

        var hasOrder = progressItems.Any(item => item.OrderPosition.HasValue);

        // С порядком: сначала по номеру узла, иначе сравнение бессмысленно. Без порядка - по времени.
        var ordered = hasOrder
            ? progressItems.OrderBy(item => item.OrderPosition ?? int.MaxValue).ThenBy(item => item.StartTime).ToList()
            : progressItems.OrderBy(item => item.StartTime).ToList();

        var current = hasOrder
            ? ordered.FindIndex(item => item.OrderPosition >= lastNodeSequenceId)
            : ordered.FindIndex(item => item.EndTime > now);

        if (current < 0)
        {
            // Все узлы плана пройдены: текущим считается последний резерв.
            current = ordered.Count - 1;
        }

        var decisions = new List<ReservationProgressDecision>(ordered.Count + edgeDecisions.Count);
        decisions.AddRange(edgeDecisions);
        for (var index = 0; index < ordered.Count; index++)
        {
            if (index < current)
            {
                decisions.Add(new ReservationProgressDecision(
                    ordered[index].ReservationId,
                    ReservationStatus.Released,
                    ReasonPassed));
            }
            else if (index == current)
            {
                decisions.Add(new ReservationProgressDecision(
                    ordered[index].ReservationId,
                    ReservationStatus.Occupied,
                    ReasonOccupied));
            }
        }

        return decisions;
    }
}
