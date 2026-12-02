using VR.RoutePlanner.Application.Tasks;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Коды причин очереди направленного ресурса: попадают в <see cref="TrafficReservationResult"/>.
/// </summary>
public static class DirectionalQueueReasons
{
    /// <summary>
    /// Разрешение проезда не выдано: ресурс держит противоположное направление либо впереди
    /// стоят роботы с большим приоритетом.
    /// </summary>
    public const string DirectionQueue = "direction-queue";
}

/// <summary>
/// Запрос на разрешение проезда по направленному ресурсу: робот, направление и данные приоритета.
/// </summary>
/// <param name="ResourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="Direction">Направление проезда 1 или 2 из <c>vrt_Reservation.Direction</c>.</param>
/// <param name="Source">Источник задачи: база приоритета 0 - WMS, 50 - авто, 100 - оператор.</param>
/// <param name="BusinessPriority">Приоритет задачи WMS: меньшее число важнее.</param>
/// <param name="IsHighestPriority">Признак <c>isHighestPriority</c> из задачи WMS.</param>
/// <param name="TaskCreatedAt">Момент создания задачи: возраст дает <c>P_deadline</c>.</param>
/// <param name="TaskKey">
/// Ключ задачи в очереди задач; по нему отмена снимает робота из очереди направления.
/// </param>
public sealed record DirectionalQueueRequest(
    Guid ResourceId,
    string RobotId,
    short Direction,
    RobotTaskSource Source = RobotTaskSource.Operator,
    int BusinessPriority = 0,
    bool IsHighestPriority = false,
    DateTimeOffset? TaskCreatedAt = null,
    string? TaskKey = null);

/// <summary>
/// Решение очереди: разрешение проезда либо место в очереди своего направления.
/// </summary>
/// <param name="Granted">Разрешение выдано: робот может резервировать ресурс.</param>
/// <param name="Direction">Направление проезда, по которому принято решение.</param>
/// <param name="Position">Место в очереди направления начиная с 1; 0 для выданного разрешения.</param>
/// <param name="Reason">Код причины отказа: <see cref="DirectionalQueueReasons.DirectionQueue"/>.</param>
public sealed record DirectionalQueueDecision(bool Granted, short Direction, int Position, string? Reason)
{
    /// <summary>Разрешение проезда выдано.</summary>
    /// <param name="direction">Направление проезда.</param>
    /// <returns>Решение с <c>Granted = true</c>.</returns>
    public static DirectionalQueueDecision Allowed(short direction) => new(true, direction, 0, null);

    /// <summary>Разрешение не выдано: робот поставлен в очередь направления.</summary>
    /// <param name="direction">Направление проезда.</param>
    /// <param name="position">Место в очереди направления начиная с 1.</param>
    /// <returns>Решение с причиной <see cref="DirectionalQueueReasons.DirectionQueue"/>.</returns>
    public static DirectionalQueueDecision Waiting(short direction, int position) =>
        new(false, direction, position, DirectionalQueueReasons.DirectionQueue);
}

/// <summary>
/// Строка снимка очереди: кто ждет, сколько уже и с каким приоритетом.
/// </summary>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="Direction">Направление проезда.</param>
/// <param name="Position">Место в очереди направления начиная с 1.</param>
/// <param name="WaitSeconds">Сколько секунд робот стоит в очереди.</param>
/// <param name="Priority">Значение <c>P</c> из формулы приоритета.</param>
public sealed record DirectionalQueueEntrySnapshot(
    string RobotId,
    short Direction,
    int Position,
    double WaitSeconds,
    double Priority);

/// <summary>
/// Снимок очереди одного направленного ресурса: выданное направление или ожидание.
/// </summary>
/// <param name="ResourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="GrantedDirection">Направление, которое держит разрешение; <c>null</c>, если ресурс свободен.</param>
/// <param name="Waiting">Ожидающие в порядке допуска: сначала голодающие, затем по приоритету.</param>
public sealed record DirectionalQueueResourceSnapshot(
    Guid ResourceId,
    short? GrantedDirection,
    IReadOnlyList<DirectionalQueueEntrySnapshot> Waiting);

/// <summary>
/// Снимок всех очередей направленных ресурсов: журнал и телеметрия этапа 6.
/// </summary>
/// <param name="TakenAt">Момент снимка.</param>
/// <param name="Resources">Ресурсы с ожидающими или выданным направлением.</param>
public sealed record DirectionalQueueSnapshot(
    DateTimeOffset TakenAt,
    IReadOnlyList<DirectionalQueueResourceSnapshot> Resources);

/// <summary>
/// Очередь направленного ресурса в памяти процесса: выдает разрешение одному направлению,
/// держит его, пока есть ожидающие, и не допускает голодания обратного направления.
/// </summary>
public interface IDirectionalQueue
{
    /// <summary>
    /// Спрашивает разрешение проезда: ставит робота в очередь направления и выдает разрешение,
    /// если он первый в своей очереди и направление допущено.
    /// </summary>
    /// <param name="request">Робот, ресурс, направление и данные приоритета.</param>
    /// <param name="now">Текущий момент: время постановки и расчет ожидания.</param>
    /// <returns>Разрешение либо место в очереди направления.</returns>
    DirectionalQueueDecision Acquire(DirectionalQueueRequest request, DateTimeOffset now);

    /// <summary>
    /// Подтверждает проезд после выданного резерва: робот снимается из очереди и держит направление.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="resourceId">Ресурс, разрешение по которому выдано.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns><c>true</c>, если робот стоял в очереди этого ресурса и снят из нее.</returns>
    bool Confirm(string robotId, Guid resourceId, DateTimeOffset now);

    /// <summary>
    /// Снимает робота со всех очередей и освобождает выданные ему направления: отмена заказа,
    /// завершение работы и освобождение резервов.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <returns>Сколько записей снято: ожидание и выданные разрешения.</returns>
    int Leave(string robotId);

    /// <summary>
    /// Снимает ожидание задачи со всех очередей направления: отмена задачи, которая еще не
    /// получила разрешение проезда. Выданные разрешения не трогаются.
    /// </summary>
    /// <param name="taskKey">Ключ задачи в очереди задач.</param>
    /// <returns>Сколько записей ожидания снято.</returns>
    int DropTask(string taskKey);

    /// <summary>
    /// Снимок очередей для журнала и телеметрии.
    /// </summary>
    /// <param name="now">Текущий момент: ожидание и приоритет на этот момент.</param>
    /// <returns>Снимок ресурсов, где кто-то ждет или выдано направление.</returns>
    DirectionalQueueSnapshot Snapshot(DateTimeOffset now);
}
