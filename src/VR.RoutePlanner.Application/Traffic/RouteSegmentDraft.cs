namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Заявка на создание участка маршрута: границы участка и ключ выдачи.
/// </summary>
/// <param name="OrderId">Заказ робота.</param>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="Sequence">Номер участка в заказе, начиная с единицы.</param>
/// <param name="FirstNodeSequenceId">Номер первого узла участка в плане заказа.</param>
/// <param name="LastNodeSequenceId">Номер последнего узла участка в плане заказа.</param>
/// <param name="IdempotencyKey">Ключ выдачи: повторная выдача с тем же ключом не создает второй участок.</param>
public sealed record RouteSegmentDraft(
    string OrderId,
    string RobotId,
    int Sequence,
    int FirstNodeSequenceId,
    int LastNodeSequenceId,
    string IdempotencyKey);
