using Microsoft.EntityFrameworkCore;

namespace VR.RoutePlanner.Infrastructure.Legacy;

/// <summary>
/// Чтение legacy-таблицы <c>Agvs</c>. Репозиторий — синглтон, поэтому контекст создается
/// фабрикой на каждый вызов: держать scoped-контекст в синглтоне нельзя, а вызывают его
/// и контроллер Api, и фоновые воркеры.
/// </summary>
public sealed class LegacyAgvRepository(IDbContextFactory<LegacyReadDbContext> contextFactory) : ILegacyAgvRepository
{
    public async Task<IReadOnlyList<LegacyAgvRecord>> ListAsync(CancellationToken ct)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await context.Agvs
            .AsNoTracking()
            .OrderBy(record => record.SerialNumber)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<LegacyAgvRecord?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await context.Agvs
            .AsNoTracking()
            .FirstOrDefaultAsync(record => record.Id == id, ct)
            .ConfigureAwait(false);
    }
}
