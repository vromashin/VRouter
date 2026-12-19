namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Итог попытки резервирования или продления горизонта.
/// </summary>
/// <param name="Accepted">Ресурсы свободны либо уже принадлежат этому роботу.</param>
/// <param name="ReasonCode">Код причины отказа: <see cref="ReasonBlocked"/> или <see cref="ReasonNoResource"/>.</param>
/// <param name="BlockedBySerial">Робот, который держит мешающий ресурс.</param>
/// <param name="BlockedResourceId">Мешающий ресурс <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="BlockedResourceCode">Код мешающего ресурса.</param>
/// <param name="QueuePosition">Место в очереди направления: только для <see cref="ReasonDirectionQueue"/>.</param>
public sealed record TrafficReservationResult(
    bool Accepted,
    string? ReasonCode = null,
    string? BlockedBySerial = null,
    Guid? BlockedResourceId = null,
    string? BlockedResourceCode = null,
    int? QueuePosition = null)
{
    /// <summary>Код причины: ресурс занят другим роботом.</summary>
    public const string ReasonBlocked = "TRAFFIC_BLOCKED";

    /// <summary>Код причины: ресурсов трафика для карты и профиля нет.</summary>
    public const string ReasonNoResource = "TRAFFIC_NO_RESOURCE";

    /// <summary>Код причины: очередь направленного ресурса не выдала разрешение проезда.</summary>
    public const string ReasonDirectionQueue = DirectionalQueueReasons.DirectionQueue;

    /// <summary>Код причины: коридор держит другой робот или робот ждет в очереди коридора.</summary>
    public const string ReasonCorridorQueue = DirectionalQueueReasons.CorridorQueue;

    /// <summary>Ресурсы свободны.</summary>
    /// <returns>Принятый итог.</returns>
    public static TrafficReservationResult Accept() => new(true);

    /// <summary>Ресурс занят другим роботом.</summary>
    /// <param name="blockedBySerial">Владелец мешающего ресурса.</param>
    /// <param name="resourceId">Мешающий ресурс.</param>
    /// <param name="resourceCode">Код мешающего ресурса.</param>
    /// <returns>Отказ с кодом <see cref="ReasonBlocked"/>.</returns>
    public static TrafficReservationResult Blocked(
        string blockedBySerial,
        Guid resourceId,
        string resourceCode) =>
        new(false, ReasonBlocked, blockedBySerial, resourceId, resourceCode);

    /// <summary>Ресурсов трафика нет: профиль робота не совпадает с <c>AgvProfile</c> либо ребро без ресурса.</summary>
    /// <param name="resourceCode">Код ребра или ресурса, который не разрешился.</param>
    /// <returns>Отказ с кодом <see cref="ReasonNoResource"/>.</returns>
    public static TrafficReservationResult NoResource(string? resourceCode = null) =>
        new(false, ReasonNoResource, null, null, resourceCode);

    /// <summary>
    /// Очередь направления не выдала разрешение: робот ждет проезда по направленному ресурсу.
    /// </summary>
    /// <param name="resourceId">Направленный ресурс, на котором ждет робот.</param>
    /// <param name="resourceCode">Код ресурса для журнала и текста отказа.</param>
    /// <param name="position">Место в очереди направления начиная с 1.</param>
    /// <returns>Отказ с кодом <see cref="ReasonDirectionQueue"/>.</returns>
    public static TrafficReservationResult DirectionQueue(Guid resourceId, string resourceCode, int position) =>
        new(false, ReasonDirectionQueue, null, resourceId, resourceCode, position);

    /// <summary>
    /// Коридор занят другим роботом либо робот ждет в очереди коридора.
    /// </summary>
    /// <param name="resourceId">Ресурс коридора <c>NARROW_CORRIDOR</c>.</param>
    /// <param name="resourceCode">Код ресурса <c>CORRIDOR:...</c>.</param>
    /// <param name="blockedBySerial">Владелец активного окна, если известен.</param>
    /// <param name="position">Место в очереди коридора начиная с 1, если известно.</param>
    /// <returns>Отказ с кодом <see cref="ReasonCorridorQueue"/>.</returns>
    public static TrafficReservationResult CorridorQueue(
        Guid resourceId,
        string resourceCode,
        string? blockedBySerial = null,
        int? position = null) =>
        new(false, ReasonCorridorQueue, blockedBySerial, resourceId, resourceCode, position);
}
