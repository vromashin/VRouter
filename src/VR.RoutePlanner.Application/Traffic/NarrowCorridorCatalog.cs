namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Группа узкого коридора, связанная с синтетическим ресурсом <c>NARROW_CORRIDOR</c>.
/// Хранит состав группы в виде идентификаторов реберных и узловых ресурсов,
/// чтобы движок резервов и координатор могли связать окно ресурса с группой.
/// </summary>
/// <param name="ResourceId">Идентификатор ресурса коридора.</param>
/// <param name="MapVersionId">Версия карты.</param>
/// <param name="AgvProfile">Профиль робота.</param>
/// <param name="Code">Код ресурса <c>CORRIDOR:&lt;минимальный nodeId&gt;</c>.</param>
/// <param name="MemberResourceIds">Ресурсы ребер и узлов, входящих в группу.</param>
/// <param name="NodeCodes">Коды узлов группы (включая границы).</param>
/// <param name="BoundaryNodeCodes">Коды узлов группы с инцидентным широким ребром (входы-выходы).</param>
public sealed record NarrowCorridorResource(
    Guid ResourceId,
    Guid MapVersionId,
    string AgvProfile,
    string Code,
    IReadOnlySet<Guid> MemberResourceIds,
    IReadOnlySet<string> NodeCodes,
    IReadOnlySet<string> BoundaryNodeCodes);

/// <summary>
/// Каталог групп узких коридоров в памяти процесса. Заполняется при построении ресурсов
/// карты и очищается при пересчете версии карты.
/// </summary>
public interface INarrowCorridorCatalog
{
    /// <summary>Запоминает группу и ее ресурс.</summary>
    /// <param name="mapVersionId">Версия карты.</param>
    /// <param name="agvProfile">Профиль робота.</param>
    /// <param name="code">Код ресурса.</param>
    /// <param name="resourceId">Идентификатор ресурса коридора.</param>
    /// <param name="memberResourceIds">Ресурсы ребер и узлов группы.</param>
    /// <param name="nodeCodes">Коды узлов группы; необязательны для старых вызовов.</param>
    /// <param name="boundaryNodeCodes">Коды граничных узлов группы; необязательны для старых вызовов.</param>
    void Register(
        Guid mapVersionId,
        string agvProfile,
        string code,
        Guid resourceId,
        IReadOnlyCollection<Guid> memberResourceIds,
        IReadOnlyCollection<string>? nodeCodes = null,
        IReadOnlyCollection<string>? boundaryNodeCodes = null);

    /// <summary>Очищает группы версии карты перед повторным построением ресурсов.</summary>
    /// <param name="mapVersionId">Версия карты.</param>
    void Clear(Guid mapVersionId);

    /// <summary>Ищет группу, в которую входит ресурс ребра или узла.</summary>
    /// <param name="mapVersionId">Версия карты.</param>
    /// <param name="memberResourceId">Ресурс ребра или узла.</param>
    /// <returns>Группа либо <c>null</c>, если ресурс не входит в узкий коридор.</returns>
    NarrowCorridorResource? FindByMember(Guid mapVersionId, Guid memberResourceId);

    /// <summary>Ищет группу по идентификатору ресурса коридора.</summary>
    /// <param name="mapVersionId">Версия карты.</param>
    /// <param name="resourceId">Идентификатор ресурса коридора.</param>
    /// <returns>Группа либо <c>null</c>.</returns>
    NarrowCorridorResource? FindByResource(Guid mapVersionId, Guid resourceId);

    /// <summary>Ищет группу по коду узла маршрута.</summary>
    /// <param name="mapVersionId">Версия карты.</param>
    /// <param name="nodeCode">Код узла, например <c>wa140</c>.</param>
    /// <returns>Группа либо <c>null</c>, если узел не входит в узкий коридор.</returns>
    NarrowCorridorResource? FindByNodeCode(Guid mapVersionId, string nodeCode);
}

/// <summary>Потокобезопасный каталог групп узких коридоров.</summary>
public sealed class NarrowCorridorCatalog : INarrowCorridorCatalog
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, MapGroups> _maps = [];

    /// <inheritdoc />
    public void Register(
        Guid mapVersionId,
        string agvProfile,
        string code,
        Guid resourceId,
        IReadOnlyCollection<Guid> memberResourceIds,
        IReadOnlyCollection<string>? nodeCodes = null,
        IReadOnlyCollection<string>? boundaryNodeCodes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agvProfile);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(memberResourceIds);

        var entry = new NarrowCorridorResource(
            resourceId,
            mapVersionId,
            agvProfile,
            code,
            new HashSet<Guid>(memberResourceIds),
            nodeCodes is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(nodeCodes, StringComparer.Ordinal),
            boundaryNodeCodes is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(boundaryNodeCodes, StringComparer.Ordinal));

        lock (_sync)
        {
            if (!_maps.TryGetValue(mapVersionId, out var map))
            {
                map = new MapGroups();
                _maps[mapVersionId] = map;
            }

            map.Remove(resourceId);

            foreach (var member in entry.MemberResourceIds)
            {
                map.ByMember[member] = entry;
            }

            foreach (var nodeCode in entry.NodeCodes)
            {
                map.ByNodeCode[nodeCode] = entry;
            }

            map.ByResource[resourceId] = entry;
        }
    }

    /// <inheritdoc />
    public void Clear(Guid mapVersionId)
    {
        lock (_sync)
        {
            _maps.Remove(mapVersionId);
        }
    }

    /// <inheritdoc />
    public NarrowCorridorResource? FindByMember(Guid mapVersionId, Guid memberResourceId)
    {
        lock (_sync)
        {
            return _maps.TryGetValue(mapVersionId, out var map)
                && map.ByMember.TryGetValue(memberResourceId, out var group)
                    ? group
                    : null;
        }
    }

    /// <inheritdoc />
    public NarrowCorridorResource? FindByResource(Guid mapVersionId, Guid resourceId)
    {
        lock (_sync)
        {
            return _maps.TryGetValue(mapVersionId, out var map)
                && map.ByResource.TryGetValue(resourceId, out var group)
                    ? group
                    : null;
        }
    }

    /// <inheritdoc />
    public NarrowCorridorResource? FindByNodeCode(Guid mapVersionId, string nodeCode)
    {
        if (string.IsNullOrWhiteSpace(nodeCode))
        {
            return null;
        }

        lock (_sync)
        {
            return _maps.TryGetValue(mapVersionId, out var map)
                && map.ByNodeCode.TryGetValue(nodeCode, out var group)
                    ? group
                    : null;
        }
    }

    private sealed class MapGroups
    {
        public Dictionary<Guid, NarrowCorridorResource> ByMember { get; } = [];

        public Dictionary<Guid, NarrowCorridorResource> ByResource { get; } = [];

        public Dictionary<string, NarrowCorridorResource> ByNodeCode { get; } = new(StringComparer.Ordinal);

        public void Remove(Guid resourceId)
        {
            if (!ByResource.Remove(resourceId, out var old))
            {
                return;
            }

            foreach (var member in old.MemberResourceIds)
            {
                if (ByMember.TryGetValue(member, out var current) && current.ResourceId == resourceId)
                {
                    ByMember.Remove(member);
                }
            }

            foreach (var nodeCode in old.NodeCodes)
            {
                if (ByNodeCode.TryGetValue(nodeCode, out var current) && current.ResourceId == resourceId)
                {
                    ByNodeCode.Remove(nodeCode);
                }
            }
        }
    }
}
