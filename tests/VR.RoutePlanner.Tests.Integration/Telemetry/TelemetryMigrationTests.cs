using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Telemetry;

/// <summary>
/// Миграции базы <c>vrp_telemetry</c> на реальном PostgreSQL: накат создает шесть таблиц и свою
/// историю <c>__EFMigrationsHistory_Telemetry</c>, откат не удаляет таблицы с данными, пустые
/// таблицы удаляет и накатывается повторно. Без стендовой строки подключения тесты пропускаются.
/// Тесты меняют схему живой базы, поэтому идут в последовательной коллекции.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class TelemetryMigrationTests
{
    private const string TestOrderPrefix = "TELEMETRY-TEST-";

    [SkippableFact]
    public async Task Apply_OnCleanDatabase_CreatesTablesAndOwnHistory()
    {
        await using var context = CreateContext();

        await TelemetryMigrationRunner.ApplyAsync(context, NullLogger.Instance, CancellationToken.None);

        foreach (var table in Stage45_Telemetry.Tables)
        {
            Assert.True(await TableExistsAsync(context, table), $"таблица {table} не создана");
        }

        Assert.True(
            await TableExistsAsync(context, TelemetryMigrationRunner.HistoryTable),
            "таблица истории миграций телеметрии не создана");

        Assert.Equal(1, await ScalarAsync(
            context,
            $"""
             SELECT count(*)::int AS "Value" FROM public."{TelemetryMigrationRunner.HistoryTable}"
             WHERE "MigrationId" = '{Stage45_Telemetry.MigrationId}'
             """));

        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [SkippableFact]
    public async Task Down_WithRows_KeepsTablesAndData()
    {
        await using var context = CreateContext();
        await EnsureTablesAsync(context);

        var id = Guid.NewGuid();
        var orderId = $"{TestOrderPrefix}{id:N}";
        var mapVersionId = Guid.NewGuid();

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO public."vrt_TelemetryOrder"
                 ("Id", "OrderId", "RobotId", "MapVersionId", "StartNodeId", "TargetNodeId",
                  "PlannedDistanceMeters", "PlannedDurationSeconds", "PlannedWaitingSeconds",
                  "CalculationTimeMs", "Replans", "Conflicts", "Status", "AlgorithmVersion",
                  "ParametersHash", "CreatedAt")
             VALUES
                 ({id}, {orderId}, '98001', {mapVersionId}, 'N1', 'N2', 0, 0, 0, 0, 0, 0,
                  'Completed', 'test', 'hash', now())
             """);

        try
        {
            // Откат непустых таблиц не падает и не удаляет сырую телеметрию: пишется предупреждение,
            // миграция считается откатанной, таблицы остаются на месте.
            await RunDownAsync(context);

            Assert.True(await TableExistsAsync(context, "vrt_TelemetryOrder"), "таблица заказов удалена с данными");
            Assert.Equal(1, await ScalarAsync(
                context,
                $"""SELECT count(*)::int AS "Value" FROM public."vrt_TelemetryOrder" WHERE "Id" = '{id}'"""));

            // Повторный откат ведет себя так же: данные не теряются и ошибок нет.
            await RunDownAsync(context);
            Assert.Equal(1, await ScalarAsync(
                context,
                $"""SELECT count(*)::int AS "Value" FROM public."vrt_TelemetryOrder" WHERE "Id" = '{id}'"""));
        }
        finally
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TelemetryOrder" WHERE "Id" = {id}""");
        }
    }

    [SkippableFact]
    public async Task Down_WithEmptyTables_DropsAndUpRestores()
    {
        await using var context = CreateContext();
        await EnsureTablesAsync(context);

        await context.Database.ExecuteSqlRawAsync(
            $"""DELETE FROM public."vrt_TelemetryOrder" WHERE "OrderId" LIKE '{TestOrderPrefix}%'""");

        if (await HasRowsAsync(context))
        {
            // На стенде уже есть рабочие данные: пустой откат здесь не проверить.
            return;
        }

        await RunDownAsync(context);

        foreach (var table in Stage45_Telemetry.Tables)
        {
            Assert.False(await TableExistsAsync(context, table), $"таблица {table} не удалена");
        }

        // Таблицы возвращаются для остальных прогонов: строка истории уже есть, накат идет
        // теми же идемпотентными операторами.
        foreach (var statement in Stage45_Telemetry.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }

        foreach (var table in Stage45_Telemetry.Tables)
        {
            Assert.True(await TableExistsAsync(context, table), $"таблица {table} не восстановлена");
        }

        // Представления снимаются вместе с таблицами, поэтому возвращаются тем же накатом.
        foreach (var statement in Stage45_TelemetryViews.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }

        Assert.True(
            await TableExistsAsync(context, "vw_TelemetryScenarioSummary"),
            "представление vw_TelemetryScenarioSummary не восстановлено");
    }

    private static TelemetryDbContext CreateContext() => new(
        TelemetryTestDatabase.BuildOptions(TelemetryTestDatabase.RequireConnection()));

    private static async Task RunDownAsync(TelemetryDbContext context)
    {
        foreach (var statement in Stage45_Telemetry.DownSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    /// <summary>
    /// Таблицы есть: миграция записана в историю, поэтому <c>MigrateAsync</c> их не создает,
    /// если строка истории осталась от прошлого прогона. Накат идет идемпотентными операторами.
    /// </summary>
    private static async Task EnsureTablesAsync(TelemetryDbContext context)
    {
        if (await TableExistsAsync(context, Stage45_Telemetry.Tables[0]))
        {
            return;
        }

        foreach (var statement in Stage45_Telemetry.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task<bool> HasRowsAsync(TelemetryDbContext context)
    {
        var checks = Stage45_Telemetry.Tables
            .Select(table => $"EXISTS (SELECT 1 FROM public.\"{table}\")");

        return await ScalarAsync(
            context,
            $"SELECT (CASE WHEN {string.Join(" OR ", checks)} THEN 1 ELSE 0 END)::int AS \"Value\"") == 1;
    }

    private static async Task<bool> TableExistsAsync(TelemetryDbContext context, string table) =>
        await ScalarAsync(
            context,
            $"""SELECT (CASE WHEN to_regclass('public."{table}"') IS NULL THEN 0 ELSE 1 END)::int AS "Value" """) == 1;

    private static async Task<int> ScalarAsync(TelemetryDbContext context, string sql) =>
        (await context.Database.SqlQueryRaw<int>(sql).ToListAsync()).Single();
}
