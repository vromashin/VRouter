using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Telemetry;

/// <summary>
/// Применение миграций телеметрии при старте: сервис старта накатывает схему <c>vrp_telemetry</c>
/// и записывает миграцию в свою историю, не трогая базу <c>rms</c>.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class TelemetryStartupServiceTests
{
    [SkippableFact]
    public async Task StartAsync_AppliesMigrationAndRecordsHistory()
    {
        var connectionString = TelemetryTestDatabase.RequireConnection();
        var contextOptions = TelemetryTestDatabase.BuildOptions(connectionString);
        var factory = new PooledDbContextFactory<TelemetryDbContext>(contextOptions);
        var service = new TelemetryStartupService(factory, NullLogger<TelemetryStartupService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        await using var context = new TelemetryDbContext(contextOptions);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync());

        var applied = await context.Database
            .SqlQueryRaw<int>(
                $"""
                 SELECT count(*)::int AS "Value" FROM public."{TelemetryMigrationRunner.HistoryTable}"
                 WHERE "MigrationId" = '{Stage45_Telemetry.MigrationId}'
                 """)
            .SingleAsync();

        Assert.Equal(1, applied);
    }
}
