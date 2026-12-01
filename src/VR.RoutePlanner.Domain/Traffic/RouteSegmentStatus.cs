namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Статус участка маршрута (<c>vrt_RouteSegment.Status</c>): движение выдается участками по горизонту.
/// Числа совпадают со значениями колонки в базе, поэтому переименование константы требует миграции.
/// </summary>
public enum RouteSegmentStatus : short
{
    /// <summary>Участок построен, ресурсы участка еще не зарезервированы.</summary>
    Planned = 1,

    /// <summary>Ресурсы участка зарезервированы на его окна.</summary>
    Reserved = 2,

    /// <summary>Участок освобожден до начала движения: отмена или отказ.</summary>
    Released = 3,

    /// <summary>Робот подтвердил первый узел участка и едет по нему.</summary>
    InProgress = 4,

    /// <summary>Робот прошел последний узел участка.</summary>
    Completed = 5,

    /// <summary>Участок отменен вместе с заказом.</summary>
    Cancelled = 6,

    /// <summary>Участок провален: робот не прошел его по ошибке или таймауту.</summary>
    Failed = 7,
}

/// <summary>
/// Автомат статусов участка: разрешенные переходы и признак терминального статуса.
/// </summary>
public static class RouteSegmentTransitions
{
    /// <summary>
    /// Разрешен ли переход. Движение только вперед: из терминального статуса переходов нет,
    /// вернуть участок в движение (<c>COMPLETED</c> в <c>IN_PROGRESS</c>) нельзя.
    /// </summary>
    /// <param name="from">Текущий статус участка.</param>
    /// <param name="to">Запрашиваемый статус.</param>
    /// <returns><c>true</c>, если переход допустим.</returns>
    public static bool IsAllowed(RouteSegmentStatus from, RouteSegmentStatus to) => from switch
    {
        RouteSegmentStatus.Planned => to is RouteSegmentStatus.Reserved
            or RouteSegmentStatus.Released
            or RouteSegmentStatus.Cancelled
            or RouteSegmentStatus.Failed,
        RouteSegmentStatus.Reserved => to is RouteSegmentStatus.InProgress
            or RouteSegmentStatus.Released
            or RouteSegmentStatus.Cancelled
            or RouteSegmentStatus.Failed,
        RouteSegmentStatus.InProgress => to is RouteSegmentStatus.Completed
            or RouteSegmentStatus.Cancelled
            or RouteSegmentStatus.Failed,
        _ => false,
    };

    /// <summary>
    /// Терминальный ли статус: участок больше не меняется и резервы по нему не нужны.
    /// </summary>
    /// <param name="status">Статус участка.</param>
    /// <returns><c>true</c>, если переходов из статуса нет.</returns>
    public static bool IsTerminal(RouteSegmentStatus status) => status is RouteSegmentStatus.Completed
        or RouteSegmentStatus.Released
        or RouteSegmentStatus.Cancelled
        or RouteSegmentStatus.Failed;
}
