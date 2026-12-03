using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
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
    public async Task GetAllActiveAsync_ReturnsReservationsWithKind()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var start = DateTimeOffset.UtcNow.AddMinutes(30);
        var robot = UniqueRobot("D");
        var node = Guid.NewGuid();
        var edge = Guid.NewGuid();

        try
        {
            Assert.True((await engine.TryReserveAsync(
                new ReservationRequest(
                    robot,
                    "TSK:D",
                    Guid.NewGuid(),
                    [
                        new ReservationWindow(node, start, start + Window),
                        new ReservationWindow(edge, start, start + Window, TrafficResourceKind.PARALLEL, 3, 1),
                    ]),
                CancellationToken.None)).Accepted);

            var active = await engine.GetAllActiveAsync(CancellationToken.None);

            var own = active.Where(row => string.Equals(row.RobotId, robot, StringComparison.Ordinal)).ToList();
            Assert.Equal(2, own.Count);
            Assert.Contains(own, row => row.ResourceId == node && row.Kind == TrafficResourceKind.EXCLUSIVE);
            Assert.Contains(own, row => row.ResourceId == edge && row.Kind == TrafficResourceKind.PARALLEL);

            await engine.ReleaseAsync(robot, ReservationReleaseReason.RobotOffline, CancellationToken.None);

            var after = await engine.GetAllActiveAsync(CancellationToken.None);
            Assert.DoesNotContain(after, row => string.Equals(row.RobotId, robot, StringComparison.Ordinal));
        }
        finally
        {
            await CleanupAsync(context, robot);
        }
    }

    [SkippableFact]
    public async Task GetActiveRobotIdsAsync_ReturnsOwnersOfActiveReservations()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var start = DateTimeOffset.UtcNow.AddMinutes(20);
        var robot = UniqueRobot("W");

        try
        {
            Assert.True((await engine.TryReserveAsync(
                new ReservationRequest(
                    robot,
                    "TSK:W",
                    Guid.NewGuid(),
                    [new ReservationWindow(Guid.NewGuid(), start, start + Window)]),
                CancellationToken.None)).Accepted);

            var owners = await engine.GetActiveRobotIdsAsync(CancellationToken.None);
            Assert.Contains(robot, owners);

            await engine.ReleaseAsync(robot, ReservationReleaseReason.RobotOffline, CancellationToken.None);

            var afterRelease = await engine.GetActiveRobotIdsAsync(CancellationToken.None);
            Assert.DoesNotContain(robot, afterRelease);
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

    [SkippableFact]
    public async Task TryReserveAsync_DirectionalOpposite_BlockedAndSame_Passes()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var resource = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(40);
        var map = Guid.NewGuid();
        var along = UniqueRobot("D1");
        var alongAgain = UniqueRobot("D2");
        var against = UniqueRobot("D3");

        ReservationWindow DirectionalWindow(short direction) => new(
            resource,
            start,
            start + Window,
            TrafficResourceKind.DIRECTIONAL,
            Capacity: 1,
            direction);

        try
        {
            var first = await engine.TryReserveAsync(
                new ReservationRequest(along, "TSK:D1", map, [DirectionalWindow(ReservationDirections.AlongAxis)]),
                CancellationToken.None);
            Assert.True(first.Accepted, $"Первый направленный резерв не выдан: {first.BlockedResourceId}.");

            // Коридор занимает один робот за раз: попутный вход тоже блокируется,
            // пока предыдущий не выехал (консервативный инвариант).
            var same = await engine.TryReserveAsync(
                new ReservationRequest(alongAgain, "TSK:D2", map, [DirectionalWindow(ReservationDirections.AlongAxis)]),
                CancellationToken.None);
            Assert.False(same.Accepted, "Попутное движение по занятому коридору должно блокироваться.");
            Assert.Equal(resource, same.BlockedResourceId);
            Assert.Equal(along, same.BlockedRobotId);

            var opposite = await engine.TryReserveAsync(
                new ReservationRequest(against, "TSK:D3", map, [DirectionalWindow(ReservationDirections.AgainstAxis)]),
                CancellationToken.None);

            Assert.False(opposite.Accepted);
            Assert.Equal(resource, opposite.BlockedResourceId);
            Assert.Contains(opposite.BlockedRobotId, new[] { along, alongAgain });

            var directions = await context.Reservations
                .Where(row => row.ResourceId == resource)
                .Select(row => row.Direction)
                .ToListAsync();
            Assert.Single(directions);
            Assert.Equal(ReservationDirections.AlongAxis, directions[0]);
        }
        finally
        {
            await CleanupAsync(context, along, alongAgain, against);
        }
    }

    [SkippableFact]
    public async Task TryReserveAsync_ParallelAtCapacity_BlocksNext()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var resource = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(50);
        var map = Guid.NewGuid();
        var first = UniqueRobot("P1");
        var second = UniqueRobot("P2");
        var third = UniqueRobot("P3");

        ReservationWindow ParallelWindow() => new(
            resource,
            start,
            start + Window,
            TrafficResourceKind.PARALLEL,
            Capacity: 2,
            ReservationDirections.AlongAxis);

        try
        {
            var accepted = await engine.TryReserveAsync(
                new ReservationRequest(first, "TSK:P1", map, [ParallelWindow()]), CancellationToken.None);
            Assert.True(accepted.Accepted, $"Первый параллельный резерв не выдан: {accepted.BlockedResourceId}.");

            // Коридор занимает один робот: второй блокируется сразу, вместимость не используется.
            var secondResult = await engine.TryReserveAsync(
                new ReservationRequest(second, "TSK:P2", map, [ParallelWindow()]), CancellationToken.None);
            Assert.False(secondResult.Accepted, "Второй робот не должен войти в занятый коридор.");
            Assert.Equal(resource, secondResult.BlockedResourceId);
            Assert.Equal(first, secondResult.BlockedRobotId);

            var thirdResult = await engine.TryReserveAsync(
                new ReservationRequest(third, "TSK:P3", map, [ParallelWindow()]), CancellationToken.None);

            Assert.False(thirdResult.Accepted);
            Assert.Equal(resource, thirdResult.BlockedResourceId);

            var owners = await context.Reservations
                .Where(row => row.ResourceId == resource)
                .Select(row => row.RobotId)
                .ToListAsync();
            Assert.Single(owners);
        }
        finally
        {
            await CleanupAsync(context, first, second, third);
        }
    }

    [SkippableFact]
    public async Task TryReserveAsync_ConflictMatrix_BlocksNeighbourResource()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var resource = Guid.NewGuid();
        var neighbour = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(60);
        var owner = UniqueRobot("N1");
        var neighbourOwner = UniqueRobot("N2");

        try
        {
            await context.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO public."vrt_TrafficConflict"
                     ("Id", "FirstResourceId", "SecondResourceId", "Kind", "CreatedAt")
                 VALUES ({Guid.NewGuid()}, {resource}, {neighbour}, {(short)TrafficConflictKind.Intersection}, {start})
                 """);

            var neighbourReserved = await engine.TryReserveAsync(
                new ReservationRequest(
                    neighbourOwner,
                    "TSK:N2",
                    Guid.NewGuid(),
                    [new ReservationWindow(neighbour, start, start + Window, TrafficResourceKind.DIRECTIONAL, 1, ReservationDirections.AlongAxis)]),
                CancellationToken.None);
            Assert.True(neighbourReserved.Accepted, $"Резерв соседнего ресурса не выдан: {neighbourReserved.BlockedResourceId}.");

            var blocked = await engine.TryReserveAsync(
                new ReservationRequest(
                    owner,
                    "TSK:N1",
                    Guid.NewGuid(),
                    [new ReservationWindow(resource, start, start + Window, TrafficResourceKind.DIRECTIONAL, 1, ReservationDirections.AlongAxis)]),
                CancellationToken.None);

            Assert.False(blocked.Accepted);
            Assert.Equal(neighbour, blocked.BlockedResourceId);
            Assert.Equal(neighbourOwner, blocked.BlockedRobotId);
        }
        finally
        {
            await context.Database.ExecuteSqlAsync(
                $"""DELETE FROM public."vrt_TrafficConflict" WHERE "FirstResourceId" = {resource} OR "SecondResourceId" = {resource}""");
            await CleanupAsync(context, owner, neighbourOwner);
        }
    }

    [SkippableFact]
    public async Task TryReserveAsync_ParallelThroughSharedNeighbour_OnlyOnePasses()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var engine = CreateEngine(connection);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(90);
        var firstRobot = UniqueRobot("S1");
        var secondRobot = UniqueRobot("S2");

        try
        {
            // Два ресурса конфликтуют между собой: проезд через один держит другой.
            // Без блокировки соседних строк оба процесса видят пустой снимок и выдают оба резерва.
            await context.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO public."vrt_TrafficConflict"
                     ("Id", "FirstResourceId", "SecondResourceId", "Kind", "CreatedAt")
                 VALUES ({Guid.NewGuid()}, {first}, {second}, {(short)TrafficConflictKind.Intersection}, {start})
                 """);

            using var barrier = new Barrier(2);

            Task<ReservationResult> Attempt(string robot, Guid resource) => Task.Run(
                async () =>
                {
                    barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                    return await engine.TryReserveAsync(
                        new ReservationRequest(
                            robot,
                            "TSK:" + robot,
                            Guid.NewGuid(),
                            [new ReservationWindow(resource, start, start + Window, TrafficResourceKind.DIRECTIONAL, 1, ReservationDirections.AlongAxis)]),
                        CancellationToken.None);
                });

            var results = await Task.WhenAll(Attempt(firstRobot, first), Attempt(secondRobot, second));

            Assert.Equal(1, results.Count(result => result.Accepted));

            var owners = await context.Reservations
                .Where(row => row.ResourceId == first || row.ResourceId == second)
                .Select(row => row.ResourceId)
                .ToListAsync();

            Assert.Single(owners);
        }
        finally
        {
            await context.Database.ExecuteSqlAsync(
                $"""DELETE FROM public."vrt_TrafficConflict" WHERE "FirstResourceId" = {first} OR "SecondResourceId" = {first}""");
            await CleanupAsync(context, firstRobot, secondRobot);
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

    [SkippableFact]
    public async Task GetActiveAsync_ReturnsOnlyActiveReservationsOfMapAndInterval()
    {
        var connection = TestDatabase.RequireConnection();
        await using var context = new RoutePlannerDbContext(TestDatabase.BuildOptions(connection));
        await context.Database.MigrateAsync();

        var map = Guid.NewGuid();
        var otherMap = Guid.NewGuid();
        var resource = Guid.NewGuid();
        var otherResource = Guid.NewGuid();
        var foreignResource = Guid.NewGuid();
        var releasedResource = Guid.NewGuid();
        var lateResource = Guid.NewGuid();
        var robot = UniqueRobot("G");
        var occupiedRobot = UniqueRobot("O");
        var foreignMapRobot = UniqueRobot("M");
        var releasedRobot = UniqueRobot("L");
        var lateRobot = UniqueRobot("T");
        var start = DateTimeOffset.UtcNow.AddMinutes(30);

        try
        {
            var engine = CreateEngine(connection);
            var reserved = await engine.TryReserveAsync(
                new ReservationRequest(robot, "TSK:G", map, [new ReservationWindow(resource, start, start + Window)]),
                CancellationToken.None);
            Assert.True(reserved.Accepted);

            // Второй активный статус на нужной карте.
            await InsertRawWithMapAsync(
                context, Guid.NewGuid(), occupiedRobot, map, otherResource, start, start + Window, status: 2);

            // Резерв другой карты, освобожденный резерв и резерв вне интервала в выборку не входят.
            await InsertRawWithMapAsync(
                context, Guid.NewGuid(), foreignMapRobot, otherMap, foreignResource, start, start + Window, status: 1);
            await InsertRawWithMapAsync(
                context, Guid.NewGuid(), releasedRobot, map, releasedResource, start, start + Window, status: 3);
            await InsertRawWithMapAsync(
                context, Guid.NewGuid(), lateRobot, map, lateResource, start.AddHours(4), start.AddHours(4) + Window, status: 1);

            var query = ActiveReservationQuery.ForResources(
                map,
                [resource, otherResource, foreignResource, releasedResource, lateResource],
                start.AddMinutes(-1),
                start.AddHours(1));

            var active = await engine.GetActiveAsync(query, CancellationToken.None);

            Assert.Equal(2, active.Count);
            Assert.All(active, reservation => Assert.True(reservation.IsActive));
            Assert.Contains(active, reservation => reservation.ResourceId == resource
                && reservation.Status == ReservationStatus.Reserved
                && reservation.RobotId == robot);
            Assert.Contains(active, reservation => reservation.ResourceId == otherResource
                && reservation.Status == ReservationStatus.Occupied
                && reservation.RobotId == occupiedRobot);

            // Пустой набор ресурсов не читает таблицу и возвращает пустую выборку.
            var empty = await engine.GetActiveAsync(
                ActiveReservationQuery.ForResources(map, [], start, start.AddHours(1)),
                CancellationToken.None);
            Assert.Empty(empty);
        }
        finally
        {
            await CleanupAsync(context, robot, occupiedRobot, foreignMapRobot, releasedRobot, lateRobot);
        }
    }

    private static Task<int> InsertRawWithMapAsync(
        RoutePlannerDbContext context,
        Guid id,
        string robotId,
        Guid mapVersionId,
        Guid resourceId,
        DateTimeOffset start,
        DateTimeOffset end,
        short status) =>
        context.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO public."vrt_Reservation"
                 ("Id", "RobotId", "OrderId", "MapVersionId", "ResourceId", "StartTime", "EndTime", "Status", "CreatedAt", "UpdatedAt")
             VALUES ({id}, {robotId}, {"TSK:RAW"}, {mapVersionId}, {resourceId}, {start}, {end}, {status}, {start}, {start})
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
