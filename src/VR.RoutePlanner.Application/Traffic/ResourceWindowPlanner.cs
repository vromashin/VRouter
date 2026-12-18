using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Активный резерв чужого робота из <c>vrt_Reservation</c>: <c>RESERVED</c> либо <c>OCCUPIED</c>.
/// </summary>
/// <param name="ResourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="RobotId">Серийный номер робота-владельца резерва.</param>
/// <param name="Status">Статус резерва.</param>
/// <param name="StartTime">Начало чужого окна.</param>
/// <param name="EndTime">Конец чужого окна.</param>
/// <param name="Kind">Вид ресурса из <c>vrt_Reservation.Kind</c>.</param>
/// <param name="Direction">Направление резерва 1 или 2 для направленного ресурса.</param>
/// <param name="OrderId">Заказ резерва: HOLD отличается по префиксу <c>HOLD:</c>.</param>
/// <param name="ResourceCode">Код ресурса <c>vrt_TrafficResource.Code</c> либо <c>null</c>.</param>
public sealed record ActiveReservation(
    Guid ResourceId,
    string RobotId,
    ReservationStatus Status,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    TrafficResourceKind Kind = TrafficResourceKind.EXCLUSIVE,
    short? Direction = null,
    string? OrderId = null,
    string? ResourceCode = null)
{
    /// <summary>Резерв является закреплением стоянки робота (HOLD), а не заказом.</summary>
    public bool IsHold => OrderId?.StartsWith("HOLD:", StringComparison.Ordinal) ?? false;

    /// <summary>Резерв держит ресурс: учитывается при проверке безопасного интервала.</summary>
    public bool IsActive => Status is ReservationStatus.Reserved or ReservationStatus.Occupied;
}

/// <summary>
/// Решение по ресурсу маршрута: свободен, ожидание в безопасной точке, обход или отказ.
/// </summary>
public enum ResourceWindowOutcome
{
    /// <summary>Окно не пересекается с активными резервами.</summary>
    Free,

    /// <summary>Окно сдвигается ожиданием в безопасной точке.</summary>
    Wait,

    /// <summary>Обход дешевле ожидания: ресурс берется другим маршрутом.</summary>
    Detour,

    /// <summary>Ждать негде, обхода нет: маршрут заблокирован.</summary>
    Blocked,
}

/// <summary>
/// Решение по одному ресурсу маршрута.
/// </summary>
/// <param name="Outcome">Что делать с ресурсом.</param>
/// <param name="Resource">Ресурс маршрута с окном резерва.</param>
/// <param name="Wait">Сдвиг окна по времени, секунды; ноль без конфликта.</param>
/// <param name="BlockedByRobotId">Робот, удерживающий ресурс.</param>
/// <param name="WaitAtNodeCode">Код безопасной точки ожидания.</param>
public sealed record ResourceWindowDecision(
    ResourceWindowOutcome Outcome,
    RouteResourceTime Resource,
    TimeSpan Wait,
    string? BlockedByRobotId = null,
    string? WaitAtNodeCode = null)
{
    /// <summary>Ресурс допустим: свободен, со сдвигом или в обход.</summary>
    public bool Allowed => Outcome != ResourceWindowOutcome.Blocked;

    /// <summary>Ресурс свободен.</summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <returns>Решение <see cref="ResourceWindowOutcome.Free"/>.</returns>
    public static ResourceWindowDecision NoConflict(RouteResourceTime resource) =>
        new(ResourceWindowOutcome.Free, resource, TimeSpan.Zero);

    /// <summary>Окно сдвигается ожиданием в безопасной точке.</summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <param name="wait">Сдвиг окна.</param>
    /// <param name="nodeCode">Код безопасной точки ожидания.</param>
    /// <param name="blockedByRobotId">Робот, удерживающий ресурс.</param>
    /// <returns>Решение <see cref="ResourceWindowOutcome.Wait"/>.</returns>
    public static ResourceWindowDecision WaitAt(
        RouteResourceTime resource,
        TimeSpan wait,
        string nodeCode,
        string? blockedByRobotId) =>
        new(ResourceWindowOutcome.Wait, resource, wait, blockedByRobotId, nodeCode);

    /// <summary>Обход дешевле ожидания.</summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <param name="blockedByRobotId">Робот, удерживающий ресурс.</param>
    /// <returns>Решение <see cref="ResourceWindowOutcome.Detour"/>.</returns>
    public static ResourceWindowDecision UseDetour(RouteResourceTime resource, string? blockedByRobotId) =>
        new(ResourceWindowOutcome.Detour, resource, TimeSpan.Zero, blockedByRobotId);

    /// <summary>Ждать негде, обхода нет.</summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <param name="blockedByRobotId">Робот, удерживающий ресурс.</param>
    /// <returns>Решение <see cref="ResourceWindowOutcome.Blocked"/>.</returns>
    public static ResourceWindowDecision Blocked(RouteResourceTime resource, string? blockedByRobotId) =>
        new(ResourceWindowOutcome.Blocked, resource, TimeSpan.Zero, blockedByRobotId);
}

/// <summary>
/// Безопасные интервалы: проверка окна ресурса против активных резервов, сдвиг по времени
/// ожиданием в безопасной точке и выбор обхода, если он дешевле ожидания.
/// </summary>
public sealed class ResourceWindowPlanner
{
    private readonly double _detourPenaltySeconds;

    /// <param name="segments">Параметры <c>Routing:Segments</c>: порог сравнения обхода с ожиданием.</param>
    public ResourceWindowPlanner(SegmentOptions segments)
        : this((segments ?? throw new ArgumentNullException(nameof(segments))).DetourPenaltySeconds)
    {
    }

    /// <param name="detourPenaltySeconds">Порог сравнения обхода с ожиданием, секунды.</param>
    public ResourceWindowPlanner(double detourPenaltySeconds = 0)
    {
        if (detourPenaltySeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(detourPenaltySeconds),
                detourPenaltySeconds,
                "Порог сравнения обхода с ожиданием не может быть отрицательным.");
        }

        _detourPenaltySeconds = detourPenaltySeconds;
    }

    /// <summary>
    /// Свободно ли окно ресурса: не пересекается ни с одним активным резервом.
    /// </summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <param name="active">Активные резервы по всем ресурсам.</param>
    /// <returns><c>true</c>, если пересечений нет.</returns>
    public static bool IsFree(RouteResourceTime resource, IReadOnlyCollection<ActiveReservation> active)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(active);

        return FirstConflict(resource, active) is null;
    }

    /// <summary>
    /// Ближайший сдвиг окна, при котором оно не пересекается с активными резервами.
    /// </summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <param name="active">Активные резервы по всем ресурсам.</param>
    /// <returns>Сдвиг окна; <see cref="TimeSpan.Zero"/>, если окно свободно.</returns>
    public static TimeSpan FindShift(RouteResourceTime resource, IReadOnlyCollection<ActiveReservation> active)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(active);

        var length = resource.WindowLength;
        var start = resource.WindowStart;

        // Сдвигаем окно за конец каждого мешающего резерва; резервов конечное число,
        // поэтому цикл завершается не более чем за число пересечений.
        for (var guard = 0; guard <= active.Count; guard++)
        {
            var moved = false;
            foreach (var reservation in active)
            {
                if (!reservation.IsActive || reservation.ResourceId != resource.ResourceId)
                {
                    continue;
                }

                if (start < reservation.EndTime && reservation.StartTime < start + length)
                {
                    start = reservation.EndTime;
                    moved = true;
                }
            }

            if (!moved)
            {
                break;
            }
        }

        var shift = start - resource.WindowStart;
        return shift < TimeSpan.Zero ? TimeSpan.Zero : shift;
    }

    /// <summary>
    /// Обход дешевле ожидания: дополнительное время обхода с порогом меньше сдвига ожидания.
    /// </summary>
    /// <param name="wait">Сдвиг окна ожиданием.</param>
    /// <param name="detourSeconds">Дополнительное время обхода, секунды.</param>
    /// <param name="detourPenaltySeconds">Порог из <c>Routing:Segments:DetourPenaltySeconds</c>.</param>
    /// <returns><c>true</c>, если выбирается обход.</returns>
    public static bool PreferDetour(TimeSpan wait, double detourSeconds, double detourPenaltySeconds) =>
        detourSeconds + detourPenaltySeconds < wait.TotalSeconds;

    /// <summary>
    /// Решает судьбу ресурса: свободен, ожидание в безопасной точке, обход или отказ.
    /// </summary>
    /// <param name="resource">Ресурс маршрута.</param>
    /// <param name="active">Активные резервы по всем ресурсам.</param>
    /// <param name="detourSeconds">Дополнительное время обхода; <c>null</c>, если обхода нет.</param>
    /// <returns>Решение по ресурсу.</returns>
    public ResourceWindowDecision Decide(
        RouteResourceTime resource,
        IReadOnlyCollection<ActiveReservation> active,
        double? detourSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(active);

        var conflict = FirstConflict(resource, active);
        if (conflict is null)
        {
            return ResourceWindowDecision.NoConflict(resource);
        }

        var blockedBy = conflict.RobotId;
        var waitPoint = resource.WaitPoint;
        var shift = FindShift(resource, active);

        if (waitPoint is null || shift <= TimeSpan.Zero)
        {
            // Ждать негде или сдвиг ничего не дает: остается обход либо отказ.
            return detourSeconds is not null
                ? ResourceWindowDecision.UseDetour(resource, blockedBy)
                : ResourceWindowDecision.Blocked(resource, blockedBy);
        }

        if (detourSeconds is { } detour && PreferDetour(shift, detour, _detourPenaltySeconds))
        {
            return ResourceWindowDecision.UseDetour(resource, blockedBy);
        }

        return ResourceWindowDecision.WaitAt(resource, shift, waitPoint.NodeCode, blockedBy);
    }

    /// <summary>Первый активный резерв, пересекающийся с окном ресурса.</summary>
    private static ActiveReservation? FirstConflict(
        RouteResourceTime resource,
        IReadOnlyCollection<ActiveReservation> active)
    {
        ActiveReservation? found = null;
        foreach (var reservation in active)
        {
            if (!reservation.IsActive || reservation.ResourceId != resource.ResourceId)
            {
                continue;
            }

            if (!resource.Overlaps(reservation.StartTime, reservation.EndTime))
            {
                continue;
            }

            if (found is null
                || reservation.StartTime < found.StartTime
                || (reservation.StartTime == found.StartTime
                    && string.CompareOrdinal(reservation.RobotId, found.RobotId) < 0))
            {
                found = reservation;
            }
        }

        return found;
    }
}
