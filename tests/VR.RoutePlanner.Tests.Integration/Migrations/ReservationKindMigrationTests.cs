using Microsoft.EntityFrameworkCore;
using Npgsql;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Migrations;

/// <summary>
/// Этап 6, шаг 2 на реальном PostgreSQL: колонка <c>vrt_Reservation.Kind</c>, частичное
/// ограничение расписания и индекс <c>(ResourceId, Kind)</c>. Откат не удаляет резервы.
/// Без переменной окружения <c>VRP_RMS_CONNECTION</c> тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class ReservationKindMigrationTests
{
    [SkippableFact]
    public async Task Up_CreatesPartitionedConstraintAndIndex_Idempotently()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        await RunUpAsync(context);
        await RunUpAsync(context);

        Assert.True(await ColumnExistsAsync(context, "vrt_Reservation", "Kind"), "нет колонки Kind");

        var definition = await ConstraintDefinitionAsync(context);
        Assert.Contains("\"Kind\" = 1", definition, StringComparison.Ordinal);

        var indexes = await context.Database
            .SqlQueryRaw<string>(
                """SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'vrt_Reservation'""")
            .ToListAsync();

        Assert.Contains(Stage6_ReservationKinds.ResourceKindIndex, indexes);
    }

    [SkippableFact]
    public async Task Constraint_AllowsOverlappingDirectionalRows_AndRejectsExclusive()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await RunUpAsync(context);

        var resource = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(70);
        var directionalRobot = UniqueRobot("KD");
        var exclusiveRobot = UniqueRobot("KE");

        try
        {
            // Направленные строки пересекаются: их правила проверяет движок, а не ограничение.
            await InsertAsync(context, directionalRobot, resource, start, start.AddMinutes(1), kind: 2, direction: 1);
            await InsertAsync(context, directionalRobot, resource, start.AddSeconds(5), start.AddMinutes(1), kind: 2, direction: 2);

            Assert.Equal(2, await CountAsync(context, directionalRobot));

            // Эксклюзивные строки по-прежнему не пересекаются.
            await InsertAsync(context, exclusiveRobot, resource, start, start.AddMinutes(1), kind: 1);
            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertAsync(context, exclusiveRobot, resource, start.AddSeconds(5), start.AddMinutes(1), kind: 1));

            Assert.Equal("23P01", exception.SqlState);
        }
        finally
        {
            await CleanupAsync(context, directionalRobot, exclusiveRobot);
        }
    }

    [SkippableFact]
    public async Task Down_KeepsReservationRows()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();
        await RunUpAsync(context);

        var resource = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(80);
        var robot = UniqueRobot("KR");

        try
        {
            await InsertAsync(context, robot, resource, start, start.AddMinutes(1), kind: 2, direction: 1);
            await InsertAsync(context, robot, resource, start.AddSeconds(5), start.AddMinutes(1), kind: 2, direction: 2);

            await RunDownAsync(context);

            // Откат не удаляет резервы и не падает на пересечениях направленных строк.
            Assert.Equal(2, await CountAsync(context, robot));
        }
        finally
        {
            await CleanupAsync(context, robot);
            await RunUpAsync(context);
        }
    }

    private static async Task RunUpAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage6_ReservationKinds.UpSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task RunDownAsync(RoutePlannerDbContext context)
    {
        foreach (var statement in Stage6_ReservationKinds.DownSql)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }

    private static async Task<string> ConstraintDefinitionAsync(RoutePlannerDbContext context) =>
        (await context.Database
            .SqlQuery<string>(
                $"""SELECT pg_get_constraintdef(oid) AS "Value" FROM pg_constraint WHERE conname = {Stage6_ReservationKinds.ExclusionConstraint}""")
            .ToListAsync())
        .Single();

    private static async Task<bool> ColumnExistsAsync(
        RoutePlannerDbContext context,
        string table,
        string column) =>
        (await context.Database
            .SqlQuery<int>(
                $"""
                 SELECT CASE WHEN EXISTS (
                     SELECT 1 FROM information_schema.columns
                     WHERE table_schema = 'public' AND table_name = {table} AND column_name = {column}
                 ) THEN 1 ELSE 0 END AS "Value"
                 """)
            .ToListAsync())
        .Single() == 1;

    private static async Task<int> CountAsync(RoutePlannerDbContext context, string robotId) =>
        (await context.Database
            .SqlQuery<int>(
                $"""SELECT count(*)::int AS "Value" FROM public."vrt_Reservation" WHERE "RobotId" = {robotId}""")
            .ToListAsync())
        .Single();

    private static Task<int> InsertAsync(
        RoutePlannerDbContext context,
        string robotId,
        Guid resourceId,
        DateTimeOffset start,
        DateTimeOffset end,
        short kind,
        short? direction = null) =>
        context.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO public."vrt_Reservation"
                 ("Id", "RobotId", "OrderId", "MapVersionId", "ResourceId", "StartTime", "EndTime", "Direction", "Kind", "Status", "CreatedAt", "UpdatedAt")
             VALUES ({Guid.NewGuid()}, {robotId}, {"TSK:KIND"}, {Guid.Empty}, {resourceId}, {start}, {end}, {direction}, {kind}, {1}, {start}, {start})
             """);

    private static async Task CleanupAsync(RoutePlannerDbContext context, params string[] robotIds)
    {
        foreach (var robotId in robotIds)
        {
            await context.Database.ExecuteSqlAsync(
                $"""DELETE FROM public."vrt_ReservationHistory" WHERE "RobotId" = {robotId}""");
            await context.Database.ExecuteSqlAsync(
                $"""DELETE FROM public."vrt_Reservation" WHERE "RobotId" = {robotId}""");
        }
    }

    private static string UniqueRobot(string prefix) => $"TEST-{prefix}-{Guid.NewGuid():N}";
}
