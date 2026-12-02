using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Telemetry;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Хранилище суточных агрегатов в базе <c>vrp_telemetry</c>. Период задается днями UTC:
/// заказы читаются по <c>CreatedAt</c>, строки <c>vrt_TelemetryDaily</c> по <c>Day</c>.
/// Запись идет одной транзакцией: вставки, обновления и удаления применяются вместе.
/// </summary>
public sealed class TelemetryDailyStore : ITelemetryDailyStore
{
    private readonly IDbContextFactory<TelemetryDbContext> _contextFactory;

    /// <summary>Создает хранилище агрегатов.</summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>vrp_telemetry</c>.</param>
    public TelemetryDailyStore(IDbContextFactory<TelemetryDbContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);

        _contextFactory = contextFactory;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TelemetryOrderRecord>> ReadOrdersAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct)
    {
        var start = StartOfDay(from);
        var end = StartOfDay(to.AddDays(1));

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await context.Orders
            .AsNoTracking()
            .Where(order => order.CreatedAt >= start && order.CreatedAt < end)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TelemetryDailyRecord>> ReadDailyAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await context.Daily
            .AsNoTracking()
            .Where(record => record.Day >= from && record.Day <= to)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SaveAsync(
        IReadOnlyList<TelemetryDailyRecord> written,
        IReadOnlyList<Guid> removed,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(written);
        ArgumentNullException.ThrowIfNull(removed);

        if (written.Count == 0 && removed.Count == 0)
        {
            return;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (removed.Count > 0)
        {
            var ids = removed.ToList();
            await context.Daily
                .Where(record => ids.Contains(record.Id))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        foreach (var record in written)
        {
            var exists = await context.Daily
                .AsNoTracking()
                .AnyAsync(existing => existing.Id == record.Id, ct)
                .ConfigureAwait(false);

            if (exists)
            {
                context.Daily.Update(record);
            }
            else
            {
                context.Daily.Add(record);
            }
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static DateTimeOffset StartOfDay(DateOnly day) =>
        new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
