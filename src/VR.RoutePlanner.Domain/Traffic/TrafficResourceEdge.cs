namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Связь ресурса с ребром графа в одном направлении обхода.
/// </summary>
/// <param name="TrafficResourceId">Идентификатор ресурса.</param>
/// <param name="EdgeId">Значение <c>public."Edges"."Id"</c>.</param>
/// <param name="Direction">Направление обхода: <c>FORWARD</c> или <c>BACKWARD</c>.</param>
/// <param name="Sequence">Порядковый номер ребра внутри ресурса, начиная с 1.</param>
/// <param name="AgvProfile">Имя профиля робота, для которого построен ресурс.</param>
/// <param name="Kind">Вид ресурса: <c>DIRECTIONAL</c> для узкого проезда, иначе <c>PARALLEL</c>.</param>
/// <param name="Capacity">Сколько роботов одновременно допускает ребро.</param>
/// <param name="AxisDirection">Направление оси ребра в градусах, 0..360, от <c>FromNodeId</c> к <c>ToNodeId</c>.</param>
/// <param name="ClearanceMeters">Фактическая ширина проезда по траектории ребра, метры.</param>
/// <param name="WaitPointNodeId">Узел, в котором робот ждёт перед входом на ребро в этом направлении.</param>
public sealed record TrafficResourceEdge(
    Guid TrafficResourceId,
    Guid EdgeId,
    string Direction,
    int Sequence,
    string AgvProfile,
    TrafficResourceKind Kind = TrafficResourceKind.EXCLUSIVE,
    int Capacity = 1,
    double? AxisDirection = null,
    double? ClearanceMeters = null,
    string? WaitPointNodeId = null);
