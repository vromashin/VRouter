namespace VR.RoutePlanner.Application.Telemetry;

/// <summary>
/// Счетчики состояния склада на расчет маршрута: активные роботы, занятые и зарезервированные
/// ресурсы карты, глубина очереди задач.
/// </summary>
/// <param name="ActiveRobots">Число роботов с известным последним состоянием.</param>
/// <param name="OccupiedResources">Число ресурсов в статусе <c>OCCUPIED</c>.</param>
/// <param name="ReservedResources">Число ресурсов в статусе <c>RESERVED</c>.</param>
/// <param name="QueuedTasks">Глубина очереди задач робота.</param>
public sealed record TelemetryWarehouseCounts(
    int ActiveRobots,
    int OccupiedResources,
    int ReservedResources,
    int QueuedTasks)
{
    /// <summary>
    /// Пустые счетчики: источников нет либо они не ответили. Снимок пишется нулями,
    /// чтобы поток заказа не зависел от телеметрии.
    /// </summary>
    public static TelemetryWarehouseCounts Empty { get; } = new(0, 0, 0, 0);
}

/// <summary>
/// Что спросить у склада для снимка: версия карты, ресурсы маршрута и интервал интереса.
/// </summary>
/// <param name="MapVersionId">
/// Версия карты <c>vrt_Reservation.MapVersionId</c>: чужие карты на снимок не влияют.
/// </param>
/// <param name="ResourceIds">
/// Ресурсы маршрута <c>vrt_TrafficResource.Id</c>; пустой набор означает, что ресурсы не читаются.
/// </param>
/// <param name="From">Начало интервала интереса: окно резерва кончается не раньше.</param>
/// <param name="To">Конец интервала интереса: окно резерва начинается не позже.</param>
public sealed record TelemetryWarehouseQuery(
    Guid MapVersionId,
    IReadOnlyCollection<Guid> ResourceIds,
    DateTimeOffset From,
    DateTimeOffset To);

/// <summary>
/// Источник счетчиков склада для телеметрии этапа 4.5: активные роботы, активные резервы
/// (<c>RESERVED</c>, <c>OCCUPIED</c>) и очередь задач. Работает только на чтение.
/// </summary>
public interface ITelemetryWarehouseState
{
    /// <summary>
    /// Снимает счетчики склада.
    /// </summary>
    /// <param name="query">Версия карты, ресурсы маршрута и интервал интереса.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>
    /// Счетчики склада; отсутствующий источник дает ноль по своему показателю. Ошибка источника
    /// пробрасывается: решение «пишем нули» принимает вызывающий, для которого снимок необязателен.
    /// </returns>
    Task<TelemetryWarehouseCounts> GetAsync(TelemetryWarehouseQuery query, CancellationToken ct);
}
