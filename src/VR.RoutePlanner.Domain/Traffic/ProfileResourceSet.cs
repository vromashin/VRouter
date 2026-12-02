using VR.RoutePlanner.Domain.Graph;

namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Полный набор ресурсов одного профиля робота: ресурсы, их связи с ребрами и узлами, конфликты.
/// Наборы разных профилей независимы: одно ребро или узел может принадлежать ресурсам разных профилей.
/// </summary>
/// <param name="Profile">Профиль робота, для которого построен набор.</param>
/// <param name="Resources">Ресурсы ребер и узлов.</param>
/// <param name="ResourceEdges">Связи с ребрами.</param>
/// <param name="ResourceNodes">Связи с узлами.</param>
/// <param name="Conflicts">Конфликты между коридорными ресурсами этого профиля.</param>
/// <param name="Passability">Проходимость всех активных рёбер карты для профиля.</param>
/// <param name="TrafficConflicts">Матрица конфликтов с направлениями и видами (таблица <c>vrt_TrafficConflict</c>).</param>
public sealed record ProfileResourceSet(
    AgvProfile Profile,
    IReadOnlyList<TrafficResource> Resources,
    IReadOnlyList<TrafficResourceEdge> ResourceEdges,
    IReadOnlyList<TrafficResourceNode> ResourceNodes,
    IReadOnlyList<ResourceConflict> Conflicts,
    IReadOnlyList<EdgePassability> Passability,
    IReadOnlyList<TrafficConflict>? TrafficConflicts = null)
{
    /// <summary>Имя профиля, дублирует <c>Profile.Name</c> для удобства запросов.</summary>
    public string AgvProfile => Profile.Name;
}
