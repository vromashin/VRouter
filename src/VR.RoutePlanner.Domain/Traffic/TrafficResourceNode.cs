namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Связь ресурса с узлом графа. Узловые ресурсы всегда эксклюзивные с вместимостью 1:
/// рабочие точки, парковка, зарядка и перекрёстки не допускают двух роботов.
/// </summary>
/// <param name="TrafficResourceId">Идентификатор ресурса.</param>
/// <param name="NodeId">Значение <c>public."Nodes"."Id"</c>.</param>
/// <param name="AgvProfile">Имя профиля робота, для которого построен ресурс.</param>
/// <param name="Kind">Вид ресурса: для узлов всегда <c>EXCLUSIVE</c>.</param>
/// <param name="Capacity">Вместимость: для узлов всегда 1.</param>
/// <param name="WaitPointNodeId">Узел ожидания перед входом на ресурс: для узла это он сам.</param>
public sealed record TrafficResourceNode(
    Guid TrafficResourceId,
    Guid NodeId,
    string AgvProfile,
    TrafficResourceKind Kind = TrafficResourceKind.EXCLUSIVE,
    int Capacity = 1,
    string? WaitPointNodeId = null);
