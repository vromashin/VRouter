using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Хранилище инцидентов эвакуации в <c>public."vrt_EvacuationIncident"</c>. Upsert по
/// устойчивому ключу переживает рестарт и конкурентную вставку.
/// </summary>
public sealed class EvacuationIncidentStore : IEvacuationIncidentStore
{
    private readonly IDbContextFactory<RoutePlannerDbContext> _contextFactory;

    /// <summary>Создает хранилище.</summary>
    /// <param name="contextFactory">Фабрика контекста <c>rms</c>.</param>
    public EvacuationIncidentStore(IDbContextFactory<RoutePlannerDbContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        _contextFactory = contextFactory;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EvacuationIncident>> LoadActiveAsync(string mapId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await context.EvacuationIncidents
            .AsNoTracking()
            .Where(row => row.MapId == mapId
                && row.Status != EvacuationIncidentStatuses.Resolved
                && row.Status != EvacuationIncidentStatuses.Arrived)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows
            .OrderBy(row => row.UpdatedAt)
            .ThenBy(row => row.IncidentKey, StringComparer.Ordinal)
            .Select(Map)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EvacuationIncident>> LoadAwaitingArrivalAsync(CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await context.EvacuationIncidents
            .AsNoTracking()
            .Where(row => row.Status == EvacuationIncidentStatuses.Ordered)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows
            .OrderBy(row => row.OrderedAt)
            .ThenBy(row => row.IncidentKey, StringComparer.Ordinal)
            .Select(Map)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<EvacuationIncident?> FindAsync(string incidentKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(incidentKey);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await context.EvacuationIncidents
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.IncidentKey == incidentKey, ct)
            .ConfigureAwait(false);
        return row is null ? null : Map(row);
    }

    /// <inheritdoc />
    public async Task SaveAsync(EvacuationIncident incident, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incident);
        ArgumentException.ThrowIfNullOrWhiteSpace(incident.IncidentKey);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            var row = await context.EvacuationIncidents
                .FirstOrDefaultAsync(item => item.IncidentKey == incident.IncidentKey, ct)
                .ConfigureAwait(false);
            if (row is null)
            {
                row = new EvacuationIncidentRecord { Id = incident.Id };
                Apply(incident, row);
                context.EvacuationIncidents.Add(row);
            }
            else
            {
                Apply(incident, row);
            }

            try
            {
                await context.SaveChangesAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Конкурентная вставка тем же ключом: повтор читает строку и обновляет.
                context.ChangeTracker.Clear();
            }
        }
    }

    private static EvacuationIncident Map(EvacuationIncidentRecord row) => new()
    {
        Id = row.Id,
        IncidentKey = row.IncidentKey,
        MapId = row.MapId,
        RobotId = row.RobotId,
        CycleKey = row.IncidentCycleKey,
        Participants = row.Participants,
        Resources = row.Resources,
        FromNodeId = row.FromNodeId,
        TargetNodeId = row.TargetNodeId,
        OrderId = row.OrderId,
        Status = row.Status,
        Reason = row.Reason,
        Attempts = row.Attempts,
        WindowStartedAt = row.WindowStartedAt,
        LastAttemptAt = row.LastAttemptAt,
        PauseUntil = row.PauseUntil,
        TargetBannedUntil = row.TargetBannedUntil,
        OrderedAt = row.OrderedAt,
        ArrivedAt = row.ArrivedAt,
        ForbiddenTargets = row.ForbiddenTargets,
        OperatorResolution = row.OperatorResolution,
        CreatedAt = row.CreatedAt,
        UpdatedAt = row.UpdatedAt,
    };

    private static void Apply(EvacuationIncident incident, EvacuationIncidentRecord row)
    {
        row.IncidentKey = incident.IncidentKey;
        row.MapId = incident.MapId;
        row.RobotId = incident.RobotId;
        row.IncidentCycleKey = incident.CycleKey;
        row.Participants = incident.Participants;
        row.Resources = incident.Resources;
        row.FromNodeId = incident.FromNodeId;
        row.TargetNodeId = incident.TargetNodeId;
        row.OrderId = incident.OrderId;
        row.Status = incident.Status;
        row.Reason = incident.Reason;
        row.Attempts = incident.Attempts;
        row.WindowStartedAt = incident.WindowStartedAt;
        row.LastAttemptAt = incident.LastAttemptAt;
        row.PauseUntil = incident.PauseUntil;
        row.TargetBannedUntil = incident.TargetBannedUntil;
        row.OrderedAt = incident.OrderedAt;
        row.ArrivedAt = incident.ArrivedAt;
        row.ForbiddenTargets = incident.ForbiddenTargets;
        row.OperatorResolution = incident.OperatorResolution;
        row.CreatedAt = incident.CreatedAt;
        row.UpdatedAt = incident.UpdatedAt;
    }
}
