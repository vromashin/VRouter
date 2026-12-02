using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Чтение реберных ресурсов профиля: строки <c>vrt_TrafficResourceEdge</c> выбранной версии карты.
/// </summary>
public sealed class ResourceEdgeRepository : IResourceEdgeRepository
{
    private readonly IDbContextFactory<RoutePlannerDbContext> _contextFactory;

    /// <summary>
    /// Создает репозиторий ресурсов ребер.
    /// </summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>rms</c>.</param>
    public ResourceEdgeRepository(IDbContextFactory<RoutePlannerDbContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);

        _contextFactory = contextFactory;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TrafficResourceEdge>> GetAsync(
        Guid mapVersionId,
        string profile,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);

        if (mapVersionId == Guid.Empty)
        {
            throw new InvalidOperationException("Не задан идентификатор версии карты.");
        }

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await context.TrafficResourceEdges
            .AsNoTracking()
            .Where(edge => edge.AgvProfile == profile)
            .Join(
                context.TrafficResources
                    .AsNoTracking()
                    .Where(resource => resource.MapVersionId == mapVersionId && resource.AgvProfile == profile),
                edge => edge.TrafficResourceId,
                resource => resource.Id,
                (edge, _) => edge)
            .Select(edge => new
            {
                edge.TrafficResourceId,
                edge.EdgeId,
                edge.Direction,
                edge.Sequence,
                edge.AgvProfile,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return [];
        }

        var edgeIds = rows.Select(row => row.EdgeId).Distinct().ToList();
        var bidirectional = await context.Edges
            .AsNoTracking()
            .Where(edge => edgeIds.Contains(edge.Id) && edge.Bidirectional)
            .Select(edge => edge.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var bothWays = bidirectional.ToHashSet();
        var stored = rows
            .Select(row => (row.EdgeId, row.Direction))
            .ToHashSet();

        var result = new List<TrafficResourceEdge>(rows.Count * 2);
        foreach (var row in rows)
        {
            result.Add(new TrafficResourceEdge(
                row.TrafficResourceId,
                row.EdgeId,
                row.Direction,
                row.Sequence,
                row.AgvProfile));

            // В таблице одна строка на пару (ребро, профиль): обратное направление
            // двустороннего ребра достраивается здесь, направление перегона задаёт план заказа.
            if (bothWays.Contains(row.EdgeId)
                && string.Equals(row.Direction, TrafficDirections.Forward, StringComparison.Ordinal)
                && !stored.Contains((row.EdgeId, TrafficDirections.Backward)))
            {
                result.Add(new TrafficResourceEdge(
                    row.TrafficResourceId,
                    row.EdgeId,
                    TrafficDirections.Backward,
                    row.Sequence,
                    row.AgvProfile));
            }
        }

        return result;
    }
}
