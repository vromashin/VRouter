using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Traffic;

/// <summary>
/// Правила вида ресурса, которые ограничение <c>EX_vrt_Reservation_Resource_Time</c> не выражает.
/// Для рёберных ресурсов принят консервативный инвариант: в коридоре находится один робот,
/// направление и вместимость не учитываются, пока вычисление направления не станет достоверным.
/// Проверка идет в транзакции выдачи резервов после <c>SELECT ... FOR UPDATE</c> по строке ресурса,
/// поэтому видит чужие зафиксированные окна. Соседи из <c>vrt_TrafficConflict</c> тоже блокируют.
/// Рёберные резервы не истекают по времени: их освобождает прогресс проезда или отмена заказа.
/// </summary>
public static class ReservationRules
{
    /// <summary>
    /// Ищет активный резерв, мешающий выдать окно. Эксклюзивные окна проверяет ограничение БД,
    /// поэтому для них правил здесь нет.
    /// </summary>
    /// <param name="window">Проверяемое окно с видом ресурса, вместимостью и направлением.</param>
    /// <param name="active">Активные резервы (<c>RESERVED</c>, <c>OCCUPIED</c>) по интересным ресурсам.</param>
    /// <param name="conflicts">Пары конфликтующих ресурсов из <c>vrt_TrafficConflict</c>.</param>
    /// <param name="robotId">Робот, запрашивающий резерв: свои резервы не мешают.</param>
    /// <param name="orderId">Заказ, запрашивающий резерв.</param>
    /// <returns>Резерв-владелец либо <c>null</c>, если окно допустимо.</returns>
    public static ReservationRecord? Evaluate(
        ReservationWindow window,
        IReadOnlyList<ReservationRecord> active,
        IReadOnlyList<TrafficConflictRecord> conflicts,
        string robotId,
        string orderId)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(conflicts);

        // Стоянка стоящего робота проверяется только по своему ресурсу: робот не разворачивается,
        // поэтому соседи по матрице ему не мешают. Иначе два робота, стоящие рядом (например,
        // в зоне разворота друг друга), не смогли бы оба закрепить место, и узел выглядел бы
        // свободным для планировщика.
        if (IsHold(orderId))
        {
            return Earliest(active
                .Where(row => row.ResourceId == window.ResourceId
                    && IsActive(row)
                    && !IsOwn(row, robotId))
                .ToList());
        }

        // Синтетический ресурс узкого коридора: один робот на весь проезд. В отличие от
        // направленных и параллельных ребер, окно коридора сравнивается по времени: робот,
        // проехавший коридор раньше, не должен блокировать следующий проход вне своего окна.
        if (window.Kind == TrafficResourceKind.NARROW_CORRIDOR)
        {
            var corridorBlocked = active
                .Where(row => row.ResourceId == window.ResourceId
                    && IsActive(row)
                    && !IsOwn(row, robotId)
                    && window.Overlaps(row.StartTime, row.EndTime))
                .ToList();

            return Earliest(corridorBlocked);
        }

        // Узловой ресурс тоже проверяется по матрице: соседний узел ближе радиуса разворота
        // мешает вращению на месте. Одинаковый ресурс для узлов ловит ограничение базы,
        // поэтому здесь проверяются только соседи.
        if (window.Kind == TrafficResourceKind.EXCLUSIVE)
        {
            var nodeNeighbours = Neighbours(window.ResourceId, conflicts);
            if (nodeNeighbours.Count == 0)
            {
                return null;
            }

            var nodeBlocked = active
                .Where(row => nodeNeighbours.Contains(row.ResourceId)
                    && IsActive(row)
                    && !IsOwn(row, robotId))
                .ToList();

            return Earliest(nodeBlocked);
        }

        // Встречное движение запрещено на любом реберном ресурсе и проверяется без учета
        // пересечения окон: робот, который уже занял коридор, держит его до фактического выезда.
        // Направленные и параллельные ресурсы занимаются по одному роботу за раз,
        // независимо от направления и без учета пересечения окон. Приоритет - безопасность:
        // вычисленное направление может ошибаться, а робот, занявший коридор, должен
        // освободить его только по факту выезда. Вместимость больше единицы так не работает,
        // это осознанное упрощение до появления достоверного направления.
        var occupied = active
            .Where(row => row.ResourceId == window.ResourceId
                && IsActive(row)
                && !IsOwn(row, robotId))
            .ToList();

        if (occupied.Count > 0)
        {
            return Earliest(occupied);
        }

        // Соседние ресурсы из матрицы конфликтов тоже держат коридор: занятый сосед
        // означает, что проезд через пересечение или узкое место невозможен.
        var neighbours = Neighbours(window.ResourceId, conflicts);
        if (neighbours.Count > 0)
        {
            var blocked = active
                .Where(row => neighbours.Contains(row.ResourceId)
                    && IsActive(row)
                    && !IsOwn(row, robotId))
                .ToList();

            if (blocked.Count > 0)
            {
                return Earliest(blocked);
            }
        }

        return null;
    }

    /// <summary>Занятый конфликтующий ресурс из матрицы <c>vrt_TrafficConflict</c>.</summary>
    private static HashSet<Guid> Neighbours(Guid resourceId, IReadOnlyList<TrafficConflictRecord> conflicts)
    {
        var neighbours = new HashSet<Guid>();

        foreach (var conflict in conflicts)
        {
            if (conflict.FirstResourceId == resourceId)
            {
                neighbours.Add(conflict.SecondResourceId);
            }
            else if (conflict.SecondResourceId == resourceId)
            {
                neighbours.Add(conflict.FirstResourceId);
            }
        }

        return neighbours;
    }

    /// <summary>Резерв с наименьшим началом окна: он и называется владельцем в отказе.</summary>
    private static ReservationRecord? Earliest(IReadOnlyList<ReservationRecord> rows)    {
        ReservationRecord? found = null;

        foreach (var row in rows)
        {
            if (found is null
                || row.StartTime < found.StartTime
                || (row.StartTime == found.StartTime
                    && string.CompareOrdinal(row.RobotId, found.RobotId) < 0))
            {
                found = row;
            }
        }

        return found;
    }

    private static bool IsActive(ReservationRecord row) =>
        row.Status == (short)ReservationStatus.Reserved
        || row.Status == (short)ReservationStatus.Occupied;

    /// <summary>
    /// Свои резервы не мешают: сравнение идет по роботу. Заказ не учитывается намеренно,
    /// иначе робот блокирует сам себя при перепланировании в новый заказ.
    /// </summary>
    private static bool IsOwn(ReservationRecord row, string robotId) =>
        string.Equals(row.RobotId, robotId, StringComparison.Ordinal);

    /// <summary>Признак резерва-стоянки по идентификатору заказа.</summary>
    private static bool IsHold(string orderId) =>
        orderId.StartsWith("HOLD:", StringComparison.Ordinal);
}
