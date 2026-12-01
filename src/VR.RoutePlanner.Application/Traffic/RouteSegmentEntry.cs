using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Участок маршрута в выдаче участками: одна строка <c>vrt_RouteSegment</c>.
/// </summary>
/// <param name="Id">Идентификатор участка.</param>
/// <param name="OrderId">Заказ робота, к которому относится участок.</param>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="Sequence">Номер участка в заказе, начиная с единицы.</param>
/// <param name="FirstNodeSequenceId">Номер первого узла участка в плане заказа.</param>
/// <param name="LastNodeSequenceId">Номер последнего узла участка в плане заказа.</param>
/// <param name="Status">Текущий статус участка.</param>
/// <param name="IdempotencyKey">Ключ выдачи: повторная выдача не создает второй участок.</param>
/// <param name="PlannedAt">Момент построения участка, UTC.</param>
/// <param name="StartedAt">Момент начала движения по участку, UTC; <c>null</c>, пока не начат.</param>
/// <param name="CompletedAt">Момент прохода последнего узла участка, UTC; <c>null</c>, пока не закончен.</param>
/// <param name="CreatedAt">Момент создания строки, UTC.</param>
/// <param name="UpdatedAt">Момент последнего изменения строки, UTC.</param>
public sealed record RouteSegmentEntry(
    Guid Id,
    string OrderId,
    string RobotId,
    int Sequence,
    int FirstNodeSequenceId,
    int LastNodeSequenceId,
    RouteSegmentStatus Status,
    string IdempotencyKey,
    DateTimeOffset PlannedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>
    /// Новый участок в статусе <see cref="RouteSegmentStatus.Planned"/>.
    /// </summary>
    /// <param name="id">Идентификатор участка.</param>
    /// <param name="orderId">Заказ робота.</param>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="sequence">Номер участка в заказе.</param>
    /// <param name="firstNodeSequenceId">Номер первого узла участка.</param>
    /// <param name="lastNodeSequenceId">Номер последнего узла участка.</param>
    /// <param name="idempotencyKey">Ключ выдачи.</param>
    /// <param name="now">Текущий момент, UTC.</param>
    /// <returns>Участок в статусе <c>PLANNED</c>.</returns>
    public static RouteSegmentEntry Planned(
        Guid id,
        string orderId,
        string robotId,
        int sequence,
        int firstNodeSequenceId,
        int lastNodeSequenceId,
        string idempotencyKey,
        DateTimeOffset now) =>
        new(
            id,
            orderId,
            robotId,
            sequence,
            firstNodeSequenceId,
            lastNodeSequenceId,
            RouteSegmentStatus.Planned,
            idempotencyKey,
            now,
            null,
            null,
            now,
            now);
}
