using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Migrations;

/// <summary>
/// Откат миграции <c>vrt_RouteSegment</c> на реальном PostgreSQL: непустая таблица не удаляется,
/// пустая удаляется. Без переменной окружения <c>VRP_RMS_CONNECTION</c> тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class RouteSegmentMigrationDownTests
{
    [SkippableFact]
    public async Task Down_TableHasRows_ThrowsAndKeepsHistory()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await EnsureTableAsync(context);

        var id = Guid.NewGuid();
        var orderId = $"DOWN-{id:N}";

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO public."vrt_RouteSegment"
                ("Id", "OrderId", "RobotId", "Sequence", "FirstNodeSequenceId", "LastNodeSequenceId",
                 "Status", "IdempotencyKey", "PlannedAt", "CreatedAt", "UpdatedAt")
            VALUES
                ({id}, {orderId}, '98001', 1, 0, 2, 1, {orderId + ":1"}, now(), now(), now())
            """);

        try
        {
            // Откат непустой таблицы прерывается: история участков не удаляется.
            var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => RunDownAsync(context));
            Assert.Contains("vrt_RouteSegment", error.MessageText, StringComparison.Ordinal);

            Assert.True(await TableExistsAsync(context), "таблица vrt_RouteSegment удалена вместе с данными");
        }
        finally
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_RouteSegment" WHERE "Id" = {id}""");
        }
    }

    [SkippableFact]
    public async Task Down_TableIsEmpty_DropsTable()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await EnsureTableAsync(context);

        await context.Database.ExecuteSqlRawAsync(
            """DELETE FROM public."vrt_RouteSegment" WHERE "OrderId" LIKE 'DOWN-%'""");

        if (await HasRowsAsync(context))
        {
            // В таблице есть рабочие строки стенда: пустой откат здесь не проверить.
            return;
        }

        await RunDownAsync(context);
        Assert.False(await TableExistsAsync(context), "пустая таблица vrt_RouteSegment не удалена");

        // Таблица возвращается для остальных тестов набора: строка истории миграций уже есть,
        // поэтому MigrateAsync ее не создаст - накат идет теми же идемпотентными операторами.
        foreach (var statement in Stage4_RouteSegment.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task RunDownAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage4_RouteSegment.DownSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    /// <summary>
    /// Таблица участков есть: миграция записана в историю, поэтому <c>MigrateAsync</c> ее не создает,
    /// если строка истории осталась от прошлого прогона. Накат идет идемпотентными операторами.
    /// </summary>
    private static async Task EnsureTableAsync(RoutePlannerDbContext context)
    {
        if (await TableExistsAsync(context))
        {
            return;
        }

        foreach (var statement in Stage4_RouteSegment.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task<bool> HasRowsAsync(RoutePlannerDbContext context) =>
        (await context.Database
            .SqlQueryRaw<int>(
                """
                SELECT CASE WHEN EXISTS (SELECT 1 FROM public."vrt_RouteSegment") THEN 1 ELSE 0 END AS "Value"
                """)
            .ToListAsync())
        .Single() == 1;

    private static async Task<bool> TableExistsAsync(RoutePlannerDbContext context) =>
        (await context.Database
            .SqlQueryRaw<int>(
                """
                SELECT CASE WHEN to_regclass('public."vrt_RouteSegment"') IS NULL THEN 0 ELSE 1 END AS "Value"
                """)
            .ToListAsync())
        .Single() == 1;
}
