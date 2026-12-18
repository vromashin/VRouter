using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Migrations;

/// <summary>
/// Миграция этапа 6 (эвакуация) на реальном PostgreSQL: таблица инцидентов и индексы
/// создаются идемпотентно, откат непустой таблицы сохраняет строки. Без переменной
/// окружения <c>VRP_RMS_CONNECTION</c> тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class EvacuationMigrationTests
{
    [SkippableFact]
    public async Task Up_CreatesIncidentTableIdempotently()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        await RunUpAsync(context);
        await RunUpAsync(context);

        Assert.True(await TableExistsAsync(context, "vrt_EvacuationIncident"), "таблица vrt_EvacuationIncident не создана");
        Assert.True(await IndexExistsAsync(context, "UQ_vrt_EvacuationIncident_Key"), "нет уникального индекса ключа инцидента");
        Assert.True(await IndexExistsAsync(context, "IX_vrt_EvacuationIncident_Robot"), "нет индекса робота");
        Assert.True(await IndexExistsAsync(context, "IX_vrt_EvacuationIncident_Map"), "нет индекса карты");
    }

    [SkippableFact]
    public async Task Down_IncidentTableHasRows_KeepsSchemaAndData()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await RunUpAsync(context);

        var id = Guid.NewGuid();
        var key = "test-" + id.ToString("N");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO public."vrt_EvacuationIncident"
                ("Id", "IncidentKey", "MapId", "RobotId", "Status", "Attempts", "WindowStartedAt", "CreatedAt", "UpdatedAt")
            VALUES
                ({id}, {key}, {"801"}, {"98001"}, {"OPEN"}, 1, now(), now(), now())
            """);

        try
        {
            await RunDownAsync(context);

            Assert.True(await TableExistsAsync(context, "vrt_EvacuationIncident"), "таблица инцидентов удалена вместе с данными");
            var rows = await context.Database
                .SqlQueryRaw<int>(
                    """SELECT COUNT(*)::int AS "Value" FROM public."vrt_EvacuationIncident" WHERE "Id" = {0}""",
                    id)
                .ToListAsync();
            Assert.Equal(1, rows.Single());
        }
        finally
        {
            if (await TableExistsAsync(context, "vrt_EvacuationIncident"))
            {
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"""DELETE FROM public."vrt_EvacuationIncident" WHERE "Id" = {id}""");
            }

            await RunUpAsync(context);
        }
    }

    private static async Task RunUpAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage6_Evacuation.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task RunDownAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage6_Evacuation.DownSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task<bool> TableExistsAsync(RoutePlannerDbContext context, string table)
    {
        var result = await context.Database
            .SqlQueryRaw<int>(
                "SELECT CASE WHEN to_regclass({0}) IS NULL THEN 0 ELSE 1 END AS \"Value\"",
                "public.\"" + table + "\"")
            .ToListAsync();
        return result.Single() == 1;
    }

    private static async Task<bool> IndexExistsAsync(RoutePlannerDbContext context, string index)
    {
        var result = await context.Database
            .SqlQueryRaw<int>(
                "SELECT CASE WHEN to_regclass({0}) IS NULL THEN 0 ELSE 1 END AS \"Value\"",
                "public.\"" + index + "\"")
            .ToListAsync();
        return result.Single() == 1;
    }
}
