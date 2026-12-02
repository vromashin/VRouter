using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Хранилище участков маршрута на PostgreSQL: таблица <c>vrt_RouteSegment</c>.
///
/// Дубль ключа идемпотентности не является ошибкой: вставка идет через
/// <c>ON CONFLICT DO NOTHING</c>, поэтому повторная выдача возвращает уже созданный участок.
/// </summary>
public sealed class RouteSegmentRepository : IRouteSegmentRepository
{
    private readonly IDbContextFactory<RoutePlannerDbContext> _factory;

    /// <summary>
    /// Создает хранилище участков.
    /// </summary>
    /// <param name="factory">Фабрика контекста базы <c>rms</c>.</param>
    public RouteSegmentRepository(IDbContextFactory<RoutePlannerDbContext> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factory = factory;
    }

    /// <inheritdoc />
    public async Task<RouteSegmentEntry?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await context.RouteSegments
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == id, ct)
            .ConfigureAwait(false);

        return record is null ? null : Map(record);
    }

    /// <inheritdoc />
    public async Task<RouteSegmentEntry?> GetByKeyAsync(string idempotencyKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        await using var context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await context.RouteSegments
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.IdempotencyKey == idempotencyKey, ct)
            .ConfigureAwait(false);

        return record is null ? null : Map(record);
    }

    /// <inheritdoc />
    public async Task<RouteSegmentEntry?> AddAsync(RouteSegmentEntry segment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segment);

        await using var context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // ON CONFLICT DO NOTHING: гонка двух выдач с одним ключом не роняет вставку.
        var inserted = await context.Database
            .ExecuteSqlAsync(
                $"""
                 INSERT INTO public."vrt_RouteSegment" (
                     "Id", "OrderId", "RobotId", "Sequence", "FirstNodeSequenceId", "LastNodeSequenceId",
                     "Status", "IdempotencyKey", "PlannedAt", "StartedAt", "CompletedAt", "CreatedAt", "UpdatedAt")
                 VALUES (
                     {segment.Id}, {segment.OrderId}, {segment.RobotId}, {segment.Sequence},
                     {segment.FirstNodeSequenceId}, {segment.LastNodeSequenceId}, {(short)segment.Status},
                     {segment.IdempotencyKey}, {segment.PlannedAt}, {segment.StartedAt},
                     {segment.CompletedAt}, {segment.CreatedAt}, {segment.UpdatedAt})
                 ON CONFLICT ("IdempotencyKey") DO NOTHING
                 """,
                ct)
            .ConfigureAwait(false);

        if (inserted > 0)
        {
            return null;
        }

        var existing = await context.RouteSegments
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.IdempotencyKey == segment.IdempotencyKey, ct)
            .ConfigureAwait(false);

        return existing is null ? null : Map(existing);
    }

    /// <inheritdoc />
    public async Task<bool> TryChangeStatusAsync(
        RouteSegmentEntry segment,
        RouteSegmentStatus expectedStatus,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segment);

        await using var context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var expected = (short)expectedStatus;

        // Статус меняется только из ожидаемого: параллельная смена не затирается.
        var changed = await context.RouteSegments
            .Where(row => row.Id == segment.Id && row.Status == expected)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.Status, (short)segment.Status)
                    .SetProperty(row => row.StartedAt, segment.StartedAt)
                    .SetProperty(row => row.CompletedAt, segment.CompletedAt)
                    .SetProperty(row => row.UpdatedAt, segment.UpdatedAt),
                ct)
            .ConfigureAwait(false);

        return changed > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RouteSegmentEntry>> GetByOrderAsync(string orderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        await using var context = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await context.RouteSegments
            .AsNoTracking()
            .Where(row => row.OrderId == orderId)
            .OrderBy(row => row.Sequence)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return records.Select(Map).ToList();
    }

    /// <summary>Строка базы в модель приложения.</summary>
    private static RouteSegmentEntry Map(RouteSegmentRecord record) =>
        new(
            record.Id,
            record.OrderId,
            record.RobotId,
            record.Sequence,
            record.FirstNodeSequenceId,
            record.LastNodeSequenceId,
            (RouteSegmentStatus)record.Status,
            record.IdempotencyKey,
            record.PlannedAt,
            record.StartedAt,
            record.CompletedAt,
            record.CreatedAt,
            record.UpdatedAt);
}
