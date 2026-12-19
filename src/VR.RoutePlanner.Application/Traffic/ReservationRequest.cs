using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Запрос на резерв: робот, заказ, версия карты и окна ресурсов по маршруту.
/// </summary>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="OrderId">Заказ, к которому относится резерв (<c>TSK:</c>/<c>ORD_</c>).</param>
/// <param name="MapVersionId">Версия карты из <c>vrt_MapVersion.Id</c>.</param>
/// <param name="Windows">Окна ресурсов, посчитанные с запасом <c>HeadwaySeconds</c>.</param>
public sealed record ReservationRequest(
    string RobotId,
    string OrderId,
    Guid MapVersionId,
    IReadOnlyList<ReservationWindow> Windows);

/// <summary>
/// Окно резерва одного ресурса: интервал <c>[StartTime, EndTime)</c>.
/// </summary>
/// <param name="ResourceId">Ресурс из <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="StartTime">Начало интервала: время прибытия минус запас.</param>
/// <param name="EndTime">Конец интервала: время убытия плюс запас.</param>
/// <param name="Kind">Вид ресурса: правило допуска других владельцев (<c>vrt_Reservation.Kind</c>).</param>
/// <param name="Capacity">Сколько роботов одновременно допускает параллельный ресурс.</param>
/// <param name="Direction">Направление проезда 1 или 2 для направленного ресурса.</param>
public sealed record ReservationWindow(
    Guid ResourceId,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    TrafficResourceKind Kind = TrafficResourceKind.EXCLUSIVE,
    int Capacity = 1,
    short? Direction = null)
{
    /// <summary>Пересекается ли окно с другим интервалом.</summary>
    /// <param name="otherStart">Начало чужого интервала.</param>
    /// <param name="otherEnd">Конец чужого интервала.</param>
    /// <returns><c>true</c>, если интервалы перекрываются.</returns>
    public bool Overlaps(DateTimeOffset otherStart, DateTimeOffset otherEnd) =>
        StartTime < otherEnd && otherStart < EndTime;
}

/// <summary>
/// Окно ресурса, посчитанное вызывающим кодом из маршрута: прибытие и убытие.
/// </summary>
/// <param name="ResourceId">Ресурс из <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="Arrival">Время прибытия на ресурс.</param>
/// <param name="Departure">Время убытия с ресурса.</param>
/// <param name="Kind">Вид ресурса: правило допуска других владельцев.</param>
/// <param name="Capacity">Сколько роботов одновременно допускает параллельный ресурс.</param>
/// <param name="Direction">Направление проезда 1 или 2 для направленного ресурса.</param>
public sealed record ReservationWindowSource(
    Guid ResourceId,
    DateTimeOffset Arrival,
    DateTimeOffset Departure,
    TrafficResourceKind Kind = TrafficResourceKind.EXCLUSIVE,
    int Capacity = 1,
    short? Direction = null);

/// <summary>
/// Статус резерва в <c>vrt_Reservation.Status</c>.
/// </summary>
public enum ReservationStatus : short
{
    /// <summary>Резерв выдан, робот еще не на ресурсе.</summary>
    Reserved = 1,

    /// <summary>Робот на ресурсе.</summary>
    Occupied = 2,

    /// <summary>Освобожден по состоянию робота.</summary>
    Released = 3,

    /// <summary>Отменен вместе с заказом.</summary>
    Cancelled = 4,

    /// <summary>Истек по таймауту, требуется разбор.</summary>
    Expired = 5,
}

/// <summary>
/// Причина освобождения резервов робота.
/// </summary>
public enum ReservationReleaseReason
{
    /// <summary>Заказ завершен.</summary>
    Completed,

    /// <summary>Заказ отменен.</summary>
    Cancelled,

    /// <summary>Робот переведен на другой заказ.</summary>
    OrderChanged,

    /// <summary>Робот молчит дольше срока сторожа офлайна: резервы сняты принудительно.</summary>
    RobotOffline,
}

/// <summary>
/// Текстовые причины для истории и журнала: <c>vrt_ReservationHistory.Reason</c>.
/// </summary>
public static class ReservationReasons
{
    /// <summary>Причина: резерв выдан.</summary>
    public const string Reserved = "резерв выдан";

    /// <summary>Причина: истечение срока, нужен разбор.</summary>
    public const string Expired = "резерв истёк, требуется разбор";

    /// <summary>Текст причины освобождения для <see cref="ReservationReleaseReason"/>.</summary>
    /// <param name="reason">Причина освобождения.</param>
    /// <returns>Причина для истории.</returns>
    public static string Describe(ReservationReleaseReason reason) => reason switch
    {
        ReservationReleaseReason.Completed => "заказ завершён, резерв освобождён",
        ReservationReleaseReason.Cancelled => "заказ отменён, резерв освобождён",
        ReservationReleaseReason.OrderChanged => "смена заказа, резерв освобождён",
        ReservationReleaseReason.RobotOffline => "робот молчит, резерв снят сторожем офлайна",
        _ => "резерв освобождён",
    };
}

/// <summary>
/// Результат выдачи резервов.
/// </summary>
/// <param name="Accepted">Все окна зарезервированы за роботом.</param>
/// <param name="BlockedResourceId">Ресурс, на котором возник конфликт.</param>
/// <param name="BlockedRobotId">Робот, удерживающий ресурс.</param>
/// <param name="BlockedOrderId">Заказ владельца ресурса.</param>
/// <param name="BlockedStartTime">Начало чужого окна.</param>
/// <param name="BlockedEndTime">Конец чужого окна.</param>
/// <param name="Reason">Код причины отказа, если отказ пришел не по ограничению расписания.</param>
public sealed record ReservationResult(
    bool Accepted,
    Guid? BlockedResourceId = null,
    string? BlockedRobotId = null,
    string? BlockedOrderId = null,
    DateTimeOffset? BlockedStartTime = null,
    DateTimeOffset? BlockedEndTime = null,
    string? Reason = null)
{
    /// <summary>Причина отказа: повторы после <c>deadlock detected</c> исчерпаны.</summary>
    public const string ReasonDeadlock = "deadlock";

    /// <summary>Причина отказа: ресурс узкого коридора занят другим роботом.</summary>
    public const string ReasonCorridorQueue = DirectionalQueueReasons.CorridorQueue;

    /// <summary>Резервы выданы.</summary>
    /// <returns>Успешный результат.</returns>
    public static ReservationResult Reserved() => new(true);

    /// <summary>Конфликт на ресурсе: резерв не выдан.</summary>
    /// <param name="resourceId">Ресурс, на котором возник конфликт.</param>
    /// <param name="robotId">Робот-владелец.</param>
    /// <param name="orderId">Заказ владельца.</param>
    /// <param name="start">Начало чужого окна.</param>
    /// <param name="end">Конец чужого окна.</param>
    /// <param name="reason">Код причины отказа, если он известен.</param>
    /// <returns>Результат <c>Blocked</c>.</returns>
    public static ReservationResult Blocked(
        Guid resourceId,
        string? robotId,
        string? orderId,
        DateTimeOffset start,
        DateTimeOffset end,
        string? reason = null) =>
        new(false, resourceId, robotId, orderId, start, end, reason);
}
