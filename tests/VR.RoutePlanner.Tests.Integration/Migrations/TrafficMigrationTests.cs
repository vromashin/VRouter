using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Migrations;

/// <summary>
/// Миграция этапа 6 на реальном PostgreSQL: колонки классификации и таблица матрицы конфликтов
/// создаются идемпотентно, откат не удаляет данные непустых таблиц.
/// Без переменной окружения <c>VRP_RMS_CONNECTION</c> тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class TrafficMigrationTests
{
    private static readonly string[] AddedEdgeColumns =
    {
        "Kind",
        "Capacity",
        "AxisDirection",
        "ClearanceMeters",
        "WaitPointNodeId",
    };

    private static readonly string[] AddedNodeColumns =
    {
        "Kind",
        "Capacity",
        "WaitPointNodeId",
    };

    [SkippableFact]
    public async Task Up_CreatesColumnsAndConflictTable_Idempotently()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        await RunUpAsync(context);
        await RunUpAsync(context);

        foreach (var column in AddedEdgeColumns)
        {
            Assert.True(await ColumnExistsAsync(context, "vrt_TrafficResourceEdge", column), $"нет колонки {column}");
        }

        foreach (var column in AddedNodeColumns)
        {
            Assert.True(await ColumnExistsAsync(context, "vrt_TrafficResourceNode", column), $"нет колонки {column}");
        }

        Assert.True(await TableExistsAsync(context, "vrt_TrafficConflict"));
    }

    [SkippableFact]
    public async Task Down_ConflictTableHasRows_KeepsSchemaAndData()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await RunUpAsync(context);

        var id = Guid.NewGuid();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO public."vrt_TrafficConflict"
                ("Id", "FirstResourceId", "SecondResourceId", "Kind", "CreatedAt")
            VALUES
                ({id}, {Guid.NewGuid()}, {Guid.NewGuid()}, 2, now())
            """);

        try
        {
            await RunDownAsync(context);

            Assert.True(await TableExistsAsync(context, "vrt_TrafficConflict"), "таблица матрицы конфликтов удалена вместе с данными");
            foreach (var column in AddedEdgeColumns)
            {
                Assert.True(await ColumnExistsAsync(context, "vrt_TrafficResourceEdge", column), $"колонка {column} удалена вместе с данными");
            }

            var rows = await context.Database
                .SqlQueryRaw<int>(
                    """SELECT COUNT(*)::int AS "Value" FROM public."vrt_TrafficConflict" WHERE "Id" = {0}""",
                    id)
                .ToListAsync();
            Assert.Equal(1, rows.Single());
        }
        finally
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TrafficConflict" WHERE "Id" = {id}""");
            await RunUpAsync(context);
        }
    }

    [SkippableFact]
    public async Task Down_EmptyTables_DropsConflictTableAndColumns()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await RunUpAsync(context);

        if (await AnyRowsAsync(context))
        {
            // В таблицах ресурсов есть рабочие строки стенда: откат обязан их сохранить.
            return;
        }

        try
        {
            await RunDownAsync(context);

            Assert.False(await TableExistsAsync(context, "vrt_TrafficConflict"), "пустая таблица матрицы конфликтов не удалена");
            Assert.False(await ColumnExistsAsync(context, "vrt_TrafficResourceEdge", "ClearanceMeters"), "колонка ClearanceMeters не удалена");
        }
        finally
        {
            // Схема возвращается для остальных тестов: история миграции уже содержит запись.
            await RunUpAsync(context);
        }
    }

    private static async Task RunUpAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage6_Traffic.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task RunDownAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage6_Traffic.DownSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task<bool> AnyRowsAsync(RoutePlannerDbContext context)
    {
        foreach (var table in Stage6_Traffic.Tables)
        {
            var sql = "SELECT CASE WHEN EXISTS (SELECT 1 FROM public.\"" + table + "\") THEN 1 ELSE 0 END AS \"Value\"";
            var count = await context.Database.SqlQueryRaw<int>(sql).ToListAsync();

            if (count.Single() == 1)
            {
                return true;
            }
        }

        return false;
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

    private static async Task<bool> ColumnExistsAsync(RoutePlannerDbContext context, string table, string column)
    {
        var result = await context.Database
            .SqlQueryRaw<int>(
                """
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema = 'public' AND table_name = {0} AND column_name = {1})
                THEN 1 ELSE 0 END AS "Value"
                """,
                table,
                column)
            .ToListAsync();

        return result.Single() == 1;
    }
}
