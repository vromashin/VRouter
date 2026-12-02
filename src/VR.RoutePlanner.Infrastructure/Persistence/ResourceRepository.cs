using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Запись ресурсов в таблицы <c>vrt_*</c>.
/// </summary>
public sealed class ResourceRepository : IResourceRepository
{
    private readonly IDbContextFactory<RoutePlannerDbContext> _contextFactory;

    /// <summary>
    /// Создает репозиторий ресурсов.
    /// </summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>rms</c>.</param>
    public ResourceRepository(IDbContextFactory<RoutePlannerDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    /// <summary>
    /// Строит строки связей ресурса с ребрами.
    /// Связи без ресурса (<see cref="Guid.Empty"/>) отбрасываются: иначе нарушится FK
    /// <c>vrt_TrafficResourceEdge.TrafficResourceId</c>. Такие связи остаются только в памяти
    /// как отметка «ребро непроходимо для профиля».
    /// </summary>
    /// <param name="sets">Наборы ресурсов по профилям.</param>
    /// <returns>Строки для таблицы <c>vrt_TrafficResourceEdge</c>.</returns>
    internal static List<TrafficResourceEdgeRecord> MapEdges(IEnumerable<ProfileResourceSet> sets)
    {
        ArgumentNullException.ThrowIfNull(sets);

        var rows = new List<TrafficResourceEdgeRecord>();
        foreach (var set in sets)
        {
            foreach (var link in set.ResourceEdges)
            {
                if (link.TrafficResourceId == Guid.Empty)
                {
                    continue;
                }

                rows.Add(new TrafficResourceEdgeRecord
                {
                    TrafficResourceId = link.TrafficResourceId,
                    AgvProfile = link.AgvProfile,
                    EdgeId = link.EdgeId,
                    Direction = link.Direction,
                    Sequence = link.Sequence,
                    Kind = (short)link.Kind,
                    Capacity = link.Capacity,
                    AxisDirection = link.AxisDirection,
                    ClearanceMeters = link.ClearanceMeters,
                    WaitPointNodeId = link.WaitPointNodeId,
                });
            }
        }

        return rows;
    }

    /// <inheritdoc />
    public async Task SaveAsync(Guid mapVersionId, IReadOnlyList<ProfileResourceSet> sets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sets);

        if (mapVersionId == Guid.Empty)
        {
            throw new InvalidOperationException("Для сохранения ресурсов нужен идентификатор версии карты.");
        }

        var edges = MapEdges(sets);

        var ids = sets
            .SelectMany(set => set.Resources)
            .Select(resource => resource.Id)
            .ToList();

        var savedIds = ids.ToHashSet();
        var conflicts = sets.SelectMany(set => set.Conflicts).ToList();
        var orphans = conflicts
            .Where(conflict => !savedIds.Contains(conflict.ResourceId)
                || !savedIds.Contains(conflict.ConflictingResourceId))
            .ToList();

        if (orphans.Count > 0)
        {
            var sample = orphans[0];
            throw new InvalidOperationException(
                $"Конфликты ссылаются на несохраняемые ресурсы: {orphans.Count} из {conflicts.Count}; "
                + $"ресурсов в наборах {ids.Count}, уникальных {savedIds.Count}; пример "
                + $"{sample.ConflictType}: {sample.ResourceId} -> {sample.ConflictingResourceId}.");
        }

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var mapVersionExists = await context.MapVersions
            .AsNoTracking()
            .AnyAsync(row => row.Id == mapVersionId, ct)
            .ConfigureAwait(false);

        if (!mapVersionExists)
        {
            throw new InvalidOperationException(
                $"Версия карты {mapVersionId} отсутствует в public.\"vrt_MapVersion\": сохранять ресурсы некуда.");
        }

        await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Удаление строго от дочерних строк к родительским: внешние ключи без каскада.
        // Отбор по версии карты и профилям из набора: после смены формулы DeterministicId старые
        // строки этих профилей иначе останутся и заблокируют удаление, а строки остальных профилей
        // той же версии должны пережить сохранение (добавление профиля не меняет существующие данные).
        var profiles = sets
            .Select(set => set.AgvProfile)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var versionResourceIds = context.TrafficResources
            .Where(row => row.MapVersionId == mapVersionId && profiles.Contains(row.AgvProfile))
            .Select(row => row.Id);

        // Матрица конфликтов пересчитывается на всю версию карты: при удалении только по профилям
        // из набора в таблице остаются пары от другого профиля, которого нет в пересчете.
        var mapResourceIds = context.TrafficResources
            .Where(row => row.MapVersionId == mapVersionId)
            .Select(row => row.Id);

        await context.ResourceConflicts
            .Where(row => versionResourceIds.Contains(row.ResourceId)
                || versionResourceIds.Contains(row.ConflictingResourceId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await context.TrafficConflicts
            .Where(row => mapResourceIds.Contains(row.FirstResourceId)
                || mapResourceIds.Contains(row.SecondResourceId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await context.TrafficResourceEdges
            .Where(row => versionResourceIds.Contains(row.TrafficResourceId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await context.TrafficResourceNodes
            .Where(row => versionResourceIds.Contains(row.TrafficResourceId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await context.EdgePassabilities
            .Where(row => row.MapVersionId == mapVersionId && profiles.Contains(row.AgvProfile))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await context.TrafficResources
            .Where(row => row.MapVersionId == mapVersionId && profiles.Contains(row.AgvProfile))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);

        foreach (var set in sets)
        {
            foreach (var resource in set.Resources)
            {
                context.TrafficResources.Add(new TrafficResourceRecord
                {
                    Id = resource.Id,
                    MapVersionId = mapVersionId,
                    AgvProfile = set.AgvProfile,
                    Code = resource.Code,
                    ResourceType = resource.ResourceType,
                    Capacity = resource.Capacity,
                    MinEntryInterval = resource.MinEntryInterval,
                    MaxOccupancyTime = resource.MaxOccupancyTime,
                    IsActive = resource.IsActive,
                });
            }
        }

        // Связи ресурсов и конфликты ссылаются на vrt_TrafficResource, а EF Core не знает об этих FK
        // (в модели связи не настроены) и вставляет их в том же батче, что и ресурсы, из-за чего
        // PostgreSQL отвечает 23503. Поэтому ресурсы сохраняются отдельным шагом.
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        foreach (var set in sets)
        {
            foreach (var node in set.ResourceNodes)
            {
                context.TrafficResourceNodes.Add(new TrafficResourceNodeRecord
                {
                    TrafficResourceId = node.TrafficResourceId,
                    NodeId = node.NodeId,
                    AgvProfile = set.AgvProfile,
                    Kind = (short)node.Kind,
                    Capacity = node.Capacity,
                    WaitPointNodeId = node.WaitPointNodeId,
                });
            }

            foreach (var conflict in set.Conflicts)
            {
                context.ResourceConflicts.Add(new ResourceConflictRecord
                {
                    ResourceId = conflict.ResourceId,
                    ConflictingResourceId = conflict.ConflictingResourceId,
                    ConflictType = conflict.ConflictType,
                });
            }

            foreach (var conflict in set.TrafficConflicts ?? Array.Empty<TrafficConflict>())
            {
                context.TrafficConflicts.Add(new TrafficConflictRecord
                {
                    Id = conflict.Id,
                    FirstResourceId = conflict.FirstResourceId,
                    SecondResourceId = conflict.SecondResourceId,
                    Kind = (short)conflict.Kind,
                    CreatedAt = conflict.CreatedAt ?? DateTimeOffset.UtcNow,
                });
            }
        }

        context.TrafficResourceEdges.AddRange(edges);

        foreach (var set in sets)
        {
            foreach (var pass in set.Passability)
            {
                context.EdgePassabilities.Add(new EdgePassabilityRecord
                {
                    MapVersionId = pass.MapVersionId,
                    EdgeId = pass.EdgeId,
                    AgvProfile = pass.AgvProfile,
                    IsPassable = pass.IsPassable,
                    CorridorClass = pass.Class.ToString(),
                    Reason = pass.Reason,
                });
            }
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
