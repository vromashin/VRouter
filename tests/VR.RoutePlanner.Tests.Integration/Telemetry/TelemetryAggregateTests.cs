using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Telemetry;

/// <summary>
/// Суточные агрегаты и представления на реальной базе <c>vrp_telemetry</c>: повторный расчет
/// обновляет строку <c>vrt_TelemetryDaily</c>, а <c>vw_TelemetryOrder</c>,
/// <c>vw_TelemetrySegment</c>, <c>vw_TelemetryScenarioSummary</c> и <c>vw_TelemetryMetric</c>
/// отдают посчитанные значения. Без стендовой строки подключения тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class TelemetryAggregateTests
{
    private const string OrderPrefix = "TELEMETRY-AGG-";

    private static readonly DateOnly Day = new(2026, 12, 1);

    [SkippableFact]
    public async Task Recalculate_Twice_UpdatesDailyRowAndViewsReturnAggregates()
    {
        var connectionString = TelemetryTestDatabase.RequireConnection();
        var contextOptions = TelemetryTestDatabase.BuildOptions(connectionString);
        var factory = new PooledDbContextFactory<TelemetryDbContext>(contextOptions);

        await using (var migration = new TelemetryDbContext(contextOptions))
        {
            await TelemetryMigrationRunner.ApplyAsync(migration, NullLogger.Instance, CancellationToken.None);

            // Представления создаются идемпотентно: тест не зависит от порядка тестов,
            // которые снимают схему телеметрии вместе с представлениями.
            foreach (var statement in Stage45_TelemetryViews.UpSql)
            {
                await migration.Database.ExecuteSqlRawAsync(statement);
            }
        }

        var scenarioId = Guid.NewGuid();
        var orderPrefix = $"{OrderPrefix}{Guid.NewGuid():N}-";
        var created = new DateTimeOffset(Day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        try
        {
            await SeedAsync(contextOptions, scenarioId, orderPrefix, created);

            var recalculator = new TelemetryDailyRecalculator(
                new TelemetryDailyStore(factory),
                TimeProvider.System);

            await recalculator.RecalculateAsync(Day, Day, CancellationToken.None);
            var first = await DailyRowAsync(contextOptions, scenarioId);

            Assert.Equal(4, first.OrdersCompleted);
            Assert.Equal(0, first.OrdersFailed);
            Assert.Equal(25, first.AverageDurationSeconds, 6);
            Assert.Equal(25, first.MedianDurationSeconds, 6);
            Assert.Equal(38.5, first.P95DurationSeconds, 6);
            Assert.Equal(39.7, first.P99DurationSeconds, 6);
            Assert.Equal(2.5, first.AverageWaitingSeconds, 6);
            Assert.Equal(40, first.DistanceMeters, 6);
            Assert.Equal(1, first.Replans);
            Assert.Equal(0, first.Conflicts);

            // Заказы созданы в 12:00:00, последний завершился за 40 с: период не меньше минуты,
            // поэтому 4 / (60 / 3600) в час, а не 4 / 24.
            Assert.Equal(240, first.ThroughputPerHour, 6);

            // Второй расчет того же дня: строка обновляется, а не дублируется.
            await using (var context = new TelemetryDbContext(contextOptions))
            {
                context.Orders.Add(Order($"{orderPrefix}5", scenarioId, created, 50, 5));
                await context.SaveChangesAsync();
            }

            await recalculator.RecalculateAsync(Day, Day, CancellationToken.None);
            var second = await DailyRowAsync(contextOptions, scenarioId);

            Assert.Equal(first.Id, second.Id);
            Assert.Equal(5, second.OrdersCompleted);
            Assert.Equal(300, second.ThroughputPerHour, 6);
            Assert.Equal(
                1d,
                await ScalarAsync(
                    contextOptions,
                    $"""
                     SELECT count(*)::int FROM public."vrt_TelemetryDaily"
                     WHERE "ScenarioId" = '{scenarioId:D}'::uuid AND "Day" = DATE '{Day:yyyy-MM-dd}'
                     """),
                6);

            // vw_TelemetryOrder: признаки заказа и день в UTC.
            Assert.Equal(
                5d,
                await ScalarAsync(
                    contextOptions,
                    $"""
                     SELECT count(*)::int FROM public."vw_TelemetryOrder"
                     WHERE "ScenarioId" = '{scenarioId:D}'::uuid
                       AND "Day" = DATE '{Day:yyyy-MM-dd}'
                       AND "Completed"
                       AND NOT "Incomplete"
                       AND NOT "Blocked"
                     """),
                6);

            // vw_TelemetrySegment: фактические метки участка и задержки.
            Assert.Equal(
                10,
                await ScalarAsync(
                    contextOptions,
                    $"""
                     SELECT "ActualSeconds" FROM public."vw_TelemetrySegment"
                     WHERE "OrderId" = '{orderPrefix}1'
                     """));

            // vw_TelemetryScenarioSummary: перцентили, пропускная способность и доли.
            var summary = $$"""
                           SELECT {0} FROM public."vw_TelemetryScenarioSummary"
                           WHERE "ScenarioId" = '{{scenarioId:D}}'::uuid
                             AND "Day" = DATE '{{Day:yyyy-MM-dd}}'
                           """;

            Assert.Equal(5d, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"Orders\"")), 6);
            Assert.Equal(30, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"MedianDurationSeconds\"")), 6);
            Assert.Equal(48, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"P95DurationSeconds\"")), 6);
            Assert.Equal(49.6, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"P99DurationSeconds\"")), 6);
            // Пропускная способность представления считается по тому же фактическому периоду:
            // пять заказов за 50 с, но не меньше минуты, то есть 300 в час.
            Assert.Equal(300, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"ThroughputPerHour\"")), 6);
            Assert.Equal(0, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"IncompleteShare\"")), 6);
            Assert.Equal(0, await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, summary, "\"BlockedShare\"")), 6);

            // vw_TelemetryMetric: J по весам сценария; в Parameters весов нет, значит все веса единица.
            var metric = $$"""
                          SELECT {0} FROM public."vw_TelemetryMetric"
                          WHERE "ScenarioId" = '{{scenarioId:D}}'::uuid
                            AND "Day" = DATE '{{Day:yyyy-MM-dd}}'
                          """;

            var t = await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, metric, "\"T\""));
            var d = await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, metric, "\"D\""));
            var w = await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, metric, "\"W\""));
            var r = await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, metric, "\"R\""));
            var c = await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, metric, "\"C\""));
            var score = await ScalarAsync(contextOptions, string.Format(CultureInfo.InvariantCulture, metric, "\"Score\""));

            Assert.Equal(10, d, 6);
            Assert.Equal(0.4, r, 6);
            Assert.Equal(0, c, 6);
            Assert.Equal(t + d + w + r + c, score, 6);
        }
        finally
        {
            await using var context = new TelemetryDbContext(contextOptions);
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TelemetrySegment" WHERE "OrderId" LIKE {orderPrefix + "%"}""");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TelemetryOrder" WHERE "OrderId" LIKE {orderPrefix + "%"}""");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TelemetryDaily" WHERE "ScenarioId" = {scenarioId}""");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TelemetryScenario" WHERE "Id" = {scenarioId}""");
        }
    }

    [SkippableFact]
    public void ViewsMigration_DeclaresAllFourViews()
    {
        Assert.Equal(4, Stage45_TelemetryViews.Views.Count);
        Assert.Contains("vw_TelemetryOrder", Stage45_TelemetryViews.Views);
        Assert.Contains("vw_TelemetrySegment", Stage45_TelemetryViews.Views);
        Assert.Contains("vw_TelemetryScenarioSummary", Stage45_TelemetryViews.Views);
        Assert.Contains("vw_TelemetryMetric", Stage45_TelemetryViews.Views);
        Assert.Equal(Stage45_TelemetryViews.Views.Count, Stage45_TelemetryViews.UpSql.Count);
        Assert.All(Stage45_TelemetryViews.UpSql, sql => Assert.Contains("CREATE OR REPLACE VIEW", sql, StringComparison.Ordinal));
    }

    private static async Task SeedAsync(
        DbContextOptions<TelemetryDbContext> options,
        Guid scenarioId,
        string orderPrefix,
        DateTimeOffset created)
    {
        await using var context = new TelemetryDbContext(options);

        context.Scenarios.Add(new TelemetryScenarioRecord
        {
            Id = scenarioId,
            Name = orderPrefix,
            MapId = "801",
            RobotCount = 1,
            StartPoses = "[]",
            Parameters = "{}",
            ParametersHash = new string('b', 64),
            AlgorithmVersion = "test",
            CreatedAt = created,
        });

        for (var index = 1; index <= 4; index++)
        {
            context.Orders.Add(Order($"{orderPrefix}{index}", scenarioId, created, index * 10, index));
        }

        context.Segments.Add(new TelemetrySegmentRecord
        {
            Id = Guid.NewGuid(),
            OrderId = $"{orderPrefix}1",
            RobotId = "98001",
            Sequence = 1,
            FirstNodeSequenceId = 0,
            LastNodeSequenceId = 5,
            PlannedStart = created,
            PlannedEnd = created.AddSeconds(10),
            ActualStart = created.AddSeconds(2),
            ActualEnd = created.AddSeconds(12),
            WaitSeconds = 2,
            ResourceCount = 3,
            Status = "Completed",
        });

        await context.SaveChangesAsync();
    }

    private static TelemetryOrderRecord Order(
        string orderId,
        Guid scenarioId,
        DateTimeOffset created,
        double durationSeconds,
        double waitingSeconds) => new()
    {
        Id = Guid.NewGuid(),
        OrderId = orderId,
        RobotId = "98001",
        ScenarioId = scenarioId,
        MapVersionId = Guid.NewGuid(),
        StartNodeId = "N1",
        TargetNodeId = "N2",
        PlannedDistanceMeters = 10,
        PlannedDurationSeconds = durationSeconds,
        PlannedWaitingSeconds = waitingSeconds,
        Status = "Completed",
        AlgorithmVersion = "test",
        ParametersHash = new string('b', 64),
        CreatedAt = created,
        CompletedAt = created.AddSeconds(durationSeconds),
        ActualDurationSeconds = durationSeconds,
        ActualWaitingSeconds = waitingSeconds,
        ActualDistanceMeters = 10,
        Replans = durationSeconds >= 40 ? 1 : 0,
        Conflicts = 0,
    };

    private static async Task<TelemetryDailyRecord> DailyRowAsync(
        DbContextOptions<TelemetryDbContext> options,
        Guid scenarioId)
    {
        await using var context = new TelemetryDbContext(options);
        return await context.Daily
            .AsNoTracking()
            .SingleAsync(row => row.ScenarioId == scenarioId && row.Day == Day);
    }

    private static async Task<double> ScalarAsync(DbContextOptions<TelemetryDbContext> options, string sql)
    {
        await using var context = new TelemetryDbContext(options);
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync();

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            var value = await command.ExecuteScalarAsync();

            return value is null or DBNull
                ? double.NaN
                : Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}
