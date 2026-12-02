using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Telemetry;

/// <summary>
/// Чистка по сроку хранения на реальной базе <c>vrp_telemetry</c>: строки старше границы
/// удаляются, свежие остаются, агрегаты <c>vrt_TelemetryDaily</c> и справочник
/// <c>vrt_TelemetryScenario</c> не трогаются, большая таблица чистится за несколько пачек.
/// Границы срока в тестах далеки от текущей даты, чтобы не задеть данные стенда.
/// Без стендовой строки подключения тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class TelemetryCleanupTests
{
    private const string OrderPrefix = "TELEMETRY-CLEAN-";

    [SkippableFact]
    public async Task DeleteOlderThan_RemovesStaleRowsAndKeepsFreshDailyAndScenario()
    {
        var connectionString = TelemetryTestDatabase.RequireConnection();
        var contextOptions = TelemetryTestDatabase.BuildOptions(connectionString);
        var factory = new PooledDbContextFactory<TelemetryDbContext>(contextOptions);
        await using (var migration = new TelemetryDbContext(contextOptions))
        {
            await TelemetryMigrationRunner.ApplyAsync(migration, NullLogger.Instance, CancellationToken.None);
        }

        var scenarioId = Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N");
        var staleOrderId = $"{OrderPrefix}{suffix}-STALE";
        var freshOrderId = $"{OrderPrefix}{suffix}-FRESH";
        var staleCreated = new DateTimeOffset(1999, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var freshCreated = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var cutoff = new DateTimeOffset(1999, 9, 1, 0, 0, 0, TimeSpan.Zero);

        try
        {
            await SeedPairAsync(contextOptions, scenarioId, staleOrderId, freshOrderId, staleCreated, freshCreated);

            var service = new TelemetryCleanupService(
                factory,
                Options.Create(new TelemetryOptions { RawRetentionDays = 90 }),
                TimeProvider.System,
                NullLogger<TelemetryCleanupService>.Instance);

            var result = await service.DeleteOlderThanAsync(cutoff, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(cutoff, result.Cutoff);
            Assert.True(result.Orders >= 1, $"заказов удалено {result.Orders}");
            Assert.True(result.Segments >= 1, $"участков удалено {result.Segments}");
            Assert.True(result.Alternatives >= 1, $"альтернатив удалено {result.Alternatives}");
            Assert.True(result.Snapshots >= 1, $"снимков удалено {result.Snapshots}");
            Assert.True(result.Batches >= 1, $"пачек {result.Batches}");

            await using var context = new TelemetryDbContext(contextOptions);

            // Старый набор удален целиком: заказ, участок, альтернатива, снимок.
            Assert.False(await context.Orders.AnyAsync(row => row.OrderId == staleOrderId));
            Assert.False(await context.Segments.AnyAsync(row => row.OrderId == staleOrderId));
            Assert.False(await context.Alternatives.AnyAsync(row => row.OrderId == staleOrderId));
            Assert.False(await context.Snapshots.AnyAsync(row => row.OrderId == staleOrderId));

            // Свежий набор на месте.
            Assert.True(await context.Orders.AnyAsync(row => row.OrderId == freshOrderId));
            Assert.True(await context.Segments.AnyAsync(row => row.OrderId == freshOrderId));
            Assert.True(await context.Alternatives.AnyAsync(row => row.OrderId == freshOrderId));
            Assert.True(await context.Snapshots.AnyAsync(row => row.OrderId == freshOrderId));

            // Агрегаты и сценарии не чистятся никогда.
            Assert.True(await context.Daily.AnyAsync(row => row.ScenarioId == scenarioId));
            Assert.True(await context.Scenarios.AnyAsync(row => row.Id == scenarioId));
        }
        finally
        {
            await DeleteAsync(contextOptions, scenarioId, OrderPrefix + suffix);
        }
    }

    [SkippableFact]
    public async Task DeleteOlderThan_LargeTable_DeletedInSeveralBatches()
    {
        var connectionString = TelemetryTestDatabase.RequireConnection();
        var contextOptions = TelemetryTestDatabase.BuildOptions(connectionString);
        var factory = new PooledDbContextFactory<TelemetryDbContext>(contextOptions);
        await using (var migration = new TelemetryDbContext(contextOptions))
        {
            await TelemetryMigrationRunner.ApplyAsync(migration, NullLogger.Instance, CancellationToken.None);
        }

        var suffix = Guid.NewGuid().ToString("N");
        var prefix = $"{OrderPrefix}{suffix}-BATCH-";
        var freshOrderId = $"{OrderPrefix}{suffix}-FRESH";
        var mapPrefix = "map-" + prefix;
        var parametersHash = new string('c', 64);
        var staleCreated = new DateTimeOffset(1998, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var freshCreated = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var cutoff = new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero);
        const int staleOrders = 2500;

        try
        {
            await using (var context = new TelemetryDbContext(contextOptions))
            {
                // 2500 строк пачкой SQL: проверяется, что чистка идет несколькими транзакциями
                // по TelemetryCleanupService.BatchSize строк, а не одной блокировкой.
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     INSERT INTO public."vrt_TelemetryOrder"
                         ("Id", "OrderId", "RobotId", "ScenarioId", "MapVersionId",
                          "StartNodeId", "TargetNodeId", "PlannedDistanceMeters",
                          "PlannedDurationSeconds", "PlannedWaitingSeconds", "CalculationTimeMs",
                          "Replans", "Conflicts", "Status", "AlgorithmVersion", "ParametersHash",
                          "CreatedAt")
                     SELECT md5({prefix} || g::text)::uuid, {prefix} || g::text, '98001', NULL,
                            md5({mapPrefix} || g::text)::uuid, 'N1', 'N2', 10, 10, 0, 1, 0, 0,
                            'Completed', 'test', {parametersHash}, {staleCreated}
                     FROM generate_series(1, {staleOrders}) AS g
                     """);

                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     INSERT INTO public."vrt_TelemetryOrder"
                         ("Id", "OrderId", "RobotId", "MapVersionId", "StartNodeId", "TargetNodeId",
                          "PlannedDistanceMeters", "PlannedDurationSeconds", "PlannedWaitingSeconds",
                          "CalculationTimeMs", "Replans", "Conflicts", "Status", "AlgorithmVersion",
                          "ParametersHash", "CreatedAt")
                     VALUES (md5({freshOrderId})::uuid, {freshOrderId}, '98001', md5({prefix})::uuid,
                             'N1', 'N2', 10, 10, 0, 1, 0, 0, 'Completed', 'test', {parametersHash},
                             {freshCreated})
                     """);
            }

            var service = new TelemetryCleanupService(
                factory,
                Options.Create(new TelemetryOptions { RawRetentionDays = 90 }),
                TimeProvider.System,
                NullLogger<TelemetryCleanupService>.Instance);

            var result = await service.DeleteOlderThanAsync(cutoff, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(staleOrders, result.Orders);

            // 2500 строк по 1000 в пачке: три транзакции удаления заказов.
            Assert.True(
                result.Batches >= 3,
                $"ожидалось не меньше 3 пачек на {staleOrders} строк, получено {result.Batches}");

            await using var check = new TelemetryDbContext(contextOptions);
            Assert.False(await check.Orders.AnyAsync(row => row.OrderId.StartsWith(prefix)));
            Assert.True(await check.Orders.AnyAsync(row => row.OrderId == freshOrderId));
        }
        finally
        {
            await DeleteAsync(contextOptions, Guid.Empty, prefix);
            await DeleteAsync(contextOptions, Guid.Empty, freshOrderId);
        }
    }

    private static async Task SeedPairAsync(
        DbContextOptions<TelemetryDbContext> options,
        Guid scenarioId,
        string staleOrderId,
        string freshOrderId,
        DateTimeOffset staleCreated,
        DateTimeOffset freshCreated)
    {
        await using var context = new TelemetryDbContext(options);

        context.Scenarios.Add(new TelemetryScenarioRecord
        {
            Id = scenarioId,
            Name = OrderPrefix + scenarioId.ToString("N"),
            MapId = "801",
            RobotCount = 1,
            StartPoses = "[]",
            Parameters = "{}",
            ParametersHash = new string('a', 64),
            AlgorithmVersion = "test",
            CreatedAt = staleCreated,
        });

        context.Daily.Add(new TelemetryDailyRecord
        {
            Id = Guid.NewGuid(),
            Day = DateOnly.FromDateTime(staleCreated.UtcDateTime),
            ScenarioId = scenarioId,
            OrdersCompleted = 1,
            ThroughputPerHour = 1,
            CreatedAt = staleCreated,
        });

        context.Orders.Add(Order(staleOrderId, scenarioId, staleCreated));
        context.Orders.Add(Order(freshOrderId, scenarioId, freshCreated));

        foreach (var (orderId, createdAt) in new[] { (staleOrderId, staleCreated), (freshOrderId, freshCreated) })
        {
            context.Segments.Add(new TelemetrySegmentRecord
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                RobotId = "98001",
                Sequence = 1,
                FirstNodeSequenceId = 0,
                LastNodeSequenceId = 5,
                PlannedStart = createdAt,
                PlannedEnd = createdAt.AddSeconds(10),
                WaitSeconds = 0,
                ResourceCount = 1,
                Status = "Completed",
            });

            context.Alternatives.Add(new TelemetryAlternativeRecord
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                Rank = 1,
                DistanceMeters = 10,
                DurationSeconds = 10,
                WaitingSeconds = 0,
                Score = 20,
                Chosen = true,
                Reason = "Main",
            });

            context.Snapshots.Add(new TelemetrySnapshotRecord
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                RobotId = "98001",
                TakenAt = createdAt,
                ActiveRobots = 1,
            });
        }

        await context.SaveChangesAsync();
    }

    private static TelemetryOrderRecord Order(string orderId, Guid scenarioId, DateTimeOffset created) => new()
    {
        Id = Guid.NewGuid(),
        OrderId = orderId,
        RobotId = "98001",
        ScenarioId = scenarioId,
        MapVersionId = Guid.NewGuid(),
        StartNodeId = "N1",
        TargetNodeId = "N2",
        PlannedDistanceMeters = 10,
        PlannedDurationSeconds = 10,
        Status = "Completed",
        AlgorithmVersion = "test",
        ParametersHash = new string('a', 64),
        CreatedAt = created,
        CompletedAt = created.AddSeconds(10),
        ActualDurationSeconds = 10,
        ActualDistanceMeters = 10,
    };

    private static async Task DeleteAsync(
        DbContextOptions<TelemetryDbContext> options,
        Guid scenarioId,
        string orderPrefix)
    {
        await using var context = new TelemetryDbContext(options);
        var pattern = orderPrefix + "%";

        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.\"vrt_TelemetrySegment\" WHERE \"OrderId\" LIKE {0}",
            pattern);
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.\"vrt_TelemetryAlternative\" WHERE \"OrderId\" LIKE {0}",
            pattern);
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.\"vrt_TelemetrySnapshot\" WHERE \"OrderId\" LIKE {0}",
            pattern);
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.\"vrt_TelemetryOrder\" WHERE \"OrderId\" LIKE {0}",
            pattern);

        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.\"vrt_TelemetryDaily\" WHERE \"ScenarioId\" = {0}",
            scenarioId);

        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM public.\"vrt_TelemetryScenario\" WHERE \"Id\" = {0}",
            scenarioId);
    }
}
