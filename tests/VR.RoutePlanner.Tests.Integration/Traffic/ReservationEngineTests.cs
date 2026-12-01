using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Traffic;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Traffic;

/// <summary>
/// Резервы на реальном PostgreSQL: ограничение <c>EX_vrt_Reservation_Resource_Time</c>,
/// параллельные вставки на один ресурс, повторы после освобождения и история переходов.
/// Без переменной окружения <c>VRP_RMS_CONNECTION</c> тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class ReservationEngineTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    [SkippableFact]
    public async Task TryReserveAsync_ParallelOnSameResource_OnlyOnePasses()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var resourceId = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(5);
        var windows = new[] { new ReservationWindow(resourceId, start, start + Window) };
        var first = UniqueRobot("A");
        var second = UniqueRobot("B");

        try
        {
            var firstEngine = CreateEngine(connection);
            var secondEngine = CreateEngine(connection);

            var results = await Task.WhenAll(
                firstEngine.TryReserveAsync(
                    new ReservationRequest(first, "TSK:A", Guid.NewGuid(), windows), CancellationToken.None),
                secondEngine.TryReserveAsync(
                    new ReservationRequest(second, "TSK:B", Guid.NewGuid(), windows), CancellationToken.None));

            var accepted = results.Where(result => result.Accepted).ToList();
            var blocked = results.Where(result => !result.Accepted).ToList();

            Assert.Single(accepted);
            var conflict = Assert.Single(blocked);
            Assert.Equal(resourceId, conflict.BlockedResourceId);
            Assert.NotNull(conflict.BlockedRobotId);
            Assert.Contains(conflict.BlockedRobotId, new[] { first, second });
            Assert.NotEqual(conflict.BlockedRobotId, accepted[0].BlockedRobotId);

            var owners = await context.Reservations
                .Where(row => row.ResourceId == resourceId)
                .Select(row => row.RobotId)
                .ToListAsync();
            Assert.Single(owners);
        }
        finally
        {
            await CleanupAsync(context, first, second);
        }
    }

    [SkippableFact]
    public async Task TryReserveAsync_AfterRelease_Succeeds()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var resourceId = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(10);
        var robot = UniqueRobot("R");
        var windows = new[] { new ReservationWindow(resourceId, start, start + Window) };

        try
        {
            var firstAttempt = await engine.TryReserveAsync(
                new ReservationRequest(robot, "TSK:R", Guid.NewGuid(), windows), CancellationToken.None);
            Assert.True(firstAttempt.Accepted, $"Первый резерв не выдан: {firstAttempt.BlockedResourceId}.");

            var released = await engine.ReleaseAsync(robot, ReservationReleaseReason.Completed, CancellationToken.None);
            Assert.Equal(1, released);

            var secondAttempt = await engine.TryReserveAsync(
                new ReservationRequest(robot, "TSK:R", Guid.NewGuid(), windows), CancellationToken.None);
            Assert.True(secondAttempt.Accepted, $"Повторный резерв после освобождения не выдан: {secondAttempt.BlockedResourceId}.");

            var releasedAgain = await engine.ReleaseAsync(robot, ReservationReleaseReason.Completed, CancellationToken.None);
            Assert.Equal(1, releasedAgain);
        }
        finally
        {
            await CleanupAsync(context, robot);
        }
    }

    [SkippableFact]
    public async Task History_ContainsAllTransitions()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var resourceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var robot = UniqueRobot("H");

        // Окно вокруг текущего момента: без данных плана порядок восстанавливается по времени.
        var windows = new[] { new ReservationWindow(resourceId, now.AddSeconds(-10), now.AddMinutes(5)) };

        try
        {
            Assert.True((await engine.TryReserveAsync(
                new ReservationRequest(robot, "TSK:H", Guid.NewGuid(), windows), CancellationToken.None)).Accepted);

            var occupied = await engine.MarkOccupiedAsync(robot, lastNodeSequenceId: 1, CancellationToken.None);
            Assert.Equal(1, occupied);

            var released = await engine.ReleaseAsync(robot, ReservationReleaseReason.Cancelled, CancellationToken.None);
            Assert.Equal(1, released);

            var history = await context.ReservationHistory
                .Where(row => row.RobotId == robot)
                .OrderBy(row => row.ChangedAt)
                .ToListAsync();

            Assert.Equal(3, history.Count);
            Assert.Equal(
                new short?[] { null, (short)ReservationStatus.Reserved, (short)ReservationStatus.Occupied },
                history.Select(row => row.FromStatus).ToArray());
            Assert.Equal(
                new short[] { (short)ReservationStatus.Reserved, (short)ReservationStatus.Occupied, (short)ReservationStatus.Released },
                history.Select(row => row.ToStatus).ToArray());
        }
        finally
        {
            await CleanupAsync(context, robot);
        }
    }

    [SkippableFact]
    public async Task Migration_CreatesExclusionConstraintAndIndexes()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var constraints = await context.Database
            .SqlQueryRaw<string>(
                """SELECT conname AS "Value" FROM pg_constraint WHERE conname = 'EX_vrt_Reservation_Resource_Time'""")
            .ToListAsync();
        Assert.Single(constraints);

        var indexes = await context.Database
            .SqlQueryRaw<string>(
                """SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = 'public' AND tablename IN ('vrt_Reservation', 'vrt_ReservationHistory')""")
            .ToListAsync();

        Assert.Contains("IX_vrt_Reservation_Robot_Status", indexes);
        Assert.Contains("IX_vrt_Reservation_OrderId", indexes);
        Assert.Contains("IX_vrt_Reservation_EndTime", indexes);
        Assert.Contains("IX_vrt_ReservationHistory_ReservationId", indexes);
    }

    [SkippableFact]
    public async Task ReservationTable_RejectsOverlappingIntervals()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var resourceId = Guid.NewGuid();
        var robot = UniqueRobot("X");
        var start = DateTimeOffset.UtcNow.AddMinutes(20);

        try
        {
            await InsertRawAsync(context, Guid.NewGuid(), robot, resourceId, start, start + Window, status: 1);

            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertRawAsync(context, Guid.NewGuid(), robot, resourceId, start.AddSeconds(5), start + Window, status: 1));

            Assert.Equal(ReservationConflictDetector.ExclusionViolationSqlState, exception.SqlState);
        }
        finally
        {
            await CleanupAsync(context, robot);
        }
    }

    private static ReservationEngine CreateEngine(string connection, Action<ReservationOptions>? configure = null)
    {
        var options = new ReservationOptions();
        configure?.Invoke(options);

        return new ReservationEngine(
            new TestDbContextFactory(TestDatabase.BuildOptions(connection)),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<ReservationEngine>.Instance);
    }

    private static string UniqueRobot(string prefix) => $"TEST-{prefix}-{Guid.NewGuid():N}";

    private static Task<int> InsertRawAsync(
        RoutePlannerDbContext context,
        Guid id,
        string robotId,
        Guid resourceId,
        DateTimeOffset start,
        DateTimeOffset end,
        short status) =>
        context.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO public."vrt_Reservation"
                 ("Id", "RobotId", "OrderId", "MapVersionId", "ResourceId", "StartTime", "EndTime", "Status", "CreatedAt", "UpdatedAt")
             VALUES ({id}, {robotId}, {"TSK:RAW"}, {Guid.Empty}, {resourceId}, {start}, {end}, {status}, {start}, {start})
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
}
