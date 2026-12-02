using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Traffic;

/// <summary>
/// Правила вида ресурса, которые ограничение <c>EX_vrt_Reservation_Resource_Time</c> не выражает:
/// встречные направления на направленном ресурсе, вместимость параллельного ресурса и конфликты
/// соседних ресурсов из <c>vrt_TrafficConflict</c>. Проверка идет в транзакции выдачи резервов
/// после <c>SELECT ... FOR UPDATE</c> по строке ресурса, поэтому видит чужие зафиксированные окна.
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

        if (window.Kind == TrafficResourceKind.EXCLUSIVE)
        {
            return null;
        }

        // Встречное движение запрещено на любом реберном ресурсе и проверяется без учета
        // пересечения окон: робот, который уже занял коридор, держит его до фактического выезда.
        // Иначе два робота с разными прогнозами времени оба получают разрешение и встречаются.
        var onResource = active
            .Where(row => row.ResourceId == window.ResourceId
                && IsActive(row)
                && !IsOwn(row, robotId, orderId))
            .ToList();

        var opposite = Opposite(window, onResource);
        if (opposite.Count > 0)
        {
            return Earliest(opposite);
        }

        var candidates = active
            .Where(row => IsActive(row)
                && !IsOwn(row, robotId, orderId)
                && Overlaps(window, row))
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        return window.Kind switch
        {
            TrafficResourceKind.DIRECTIONAL => DirectionalConflict(window, candidates, conflicts),
            TrafficResourceKind.PARALLEL => CapacityConflict(window, candidates),
            _ => null,
        };
    }

    /// <summary>Активные резервы на том же ресурсе с другим направлением проезда.</summary>
    private static List<ReservationRecord> Opposite(
        ReservationWindow window,
        IReadOnlyList<ReservationRecord> candidates)
    {
        var opposite = new List<ReservationRecord>();

        foreach (var row in candidates)
        {
            if (row.ResourceId == window.ResourceId && IsOpposite(row.Direction, window.Direction))
            {
                opposite.Add(row);
            }
        }

        return opposite;
    }

    /// <summary>Делит строку <c>FirstResourceId</c>/<c>SecondResourceId</c> на пару.</summary>
    /// <param name="conflict">Строка <c>vrt_TrafficConflict</c>.</param>
    /// <returns>Пара ресурсов в порядке хранения.</returns>
    public static (Guid First, Guid Second) Pair(TrafficConflictRecord conflict)
    {
        ArgumentNullException.ThrowIfNull(conflict);

        return (conflict.FirstResourceId, conflict.SecondResourceId);
    }

    /// <summary>Занятый конфликтующий ресурс из матрицы <c>vrt_TrafficConflict</c>.</summary>
    private static ReservationRecord? DirectionalConflict(
        ReservationWindow window,
        IReadOnlyList<ReservationRecord> candidates,
        IReadOnlyList<TrafficConflictRecord> conflicts)
    {
        var neighbours = Neighbours(window.ResourceId, conflicts);
        if (neighbours.Count == 0)
        {
            return null;
        }

        return Earliest(candidates
            .Where(row => neighbours.Contains(row.ResourceId))
            .ToList());
    }

    /// <summary>
    /// Параллельный ресурс уже занят <c>Capacity</c> роботами того же направления: встречные
    /// проверены раньше, поэтому здесь считаются только попутные резервы.
    /// </summary>
    private static ReservationRecord? CapacityConflict(
        ReservationWindow window,
        IReadOnlyList<ReservationRecord> candidates)
    {
        var capacity = window.Capacity > 0 ? window.Capacity : 1;
        var onResource = candidates
            .Where(row => row.ResourceId == window.ResourceId && !IsOpposite(row.Direction, window.Direction))
            .ToList();

        return onResource.Count < capacity ? null : Earliest(onResource);
    }

    /// <summary>Ресурсы, конфликтующие с заданным по матрице <c>vrt_TrafficConflict</c>.</summary>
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
    private static ReservationRecord? Earliest(IReadOnlyList<ReservationRecord> rows)
    {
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

    /// <summary>Направление резерва-владельца не совпадает с направлением запроса.</summary>
    private static bool IsOpposite(short? existing, short? requested) =>
        existing is null || requested is null || existing != requested;

    private static bool IsActive(ReservationRecord row) =>
        row.Status == (short)ReservationStatus.Reserved
        || row.Status == (short)ReservationStatus.Occupied;

    private static bool IsOwn(ReservationRecord row, string robotId, string orderId) =>
        string.Equals(row.RobotId, robotId, StringComparison.Ordinal)
        && string.Equals(row.OrderId, orderId, StringComparison.Ordinal);

    private static bool Overlaps(ReservationWindow window, ReservationRecord row) =>
        window.Overlaps(row.StartTime, row.EndTime);
}
