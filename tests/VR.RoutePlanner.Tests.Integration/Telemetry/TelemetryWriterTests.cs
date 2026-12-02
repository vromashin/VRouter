using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Telemetry;

/// <summary>
/// Фоновая запись на реальной базе <c>vrp_telemetry</c>: 500 записей уходят одной пачкой
/// и одной транзакцией, все строки видны в таблице. Без стендовой строки подключения
/// тесты пропускаются; тесты пишут строки, поэтому идут в последовательной коллекции.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class TelemetryWriterTests
{
    private const string OrderPrefix = "TELEMETRY-WRITER-";

    [SkippableFact]
    public async Task Enqueue500_WritesAllRowsInSingleBatch()
    {
        var connectionString = TelemetryTestDatabase.RequireConnection();
        var contextOptions = TelemetryTestDatabase.BuildOptions(connectionString);
        var factory = new PooledDbContextFactory<TelemetryDbContext>(contextOptions);

        await using (var context = new TelemetryDbContext(contextOptions))
        {
            await TelemetryMigrationRunner.ApplyAsync(context, NullLogger.Instance, CancellationToken.None);
        }

        var options = new TelemetryOptions
        {
            ConnectionString = connectionString,
            BatchSize = 500,
            FlushSeconds = 0.5,
            ChannelCapacity = 10000,
        };

        var counters = new TelemetryCounters();
        var writer = new TelemetryWriter(factory, Options.Create(options), counters, NullLogger<TelemetryWriter>.Instance);
        var orderPrefix = $"{OrderPrefix}{Guid.NewGuid():N}-";

        try
        {
            await writer.StartAsync(CancellationToken.None);

            for (var index = 0; index < 500; index++)
            {
                Assert.True(writer.EnqueueOrder(NewOrder($"{orderPrefix}{index}")));
            }

            await WaitAsync(
                async () => await CountAsync(contextOptions, $"{orderPrefix}%") == 500,
                TimeSpan.FromSeconds(30));

            var metrics = counters.Snapshot();

            // Одна пачка: 500 записей ушли одним FlushAsync, то есть одной транзакцией.
            Assert.Equal(1, metrics.Batches);
            Assert.Equal(500, metrics.Written);
            Assert.Equal(0, metrics.Dropped);
            Assert.Equal(0, metrics.Queued);
        }
        finally
        {
            await writer.StopAsync(CancellationToken.None);
            writer.Dispose();

            await using var context = new TelemetryDbContext(contextOptions);
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM public."vrt_TelemetryOrder" WHERE "OrderId" LIKE {orderPrefix + "%"}""");
        }
    }

    private static TelemetryOrderRecord NewOrder(string orderId) => new()
    {
        Id = Guid.NewGuid(),
        OrderId = orderId,
        RobotId = "98001",
        MapVersionId = Guid.NewGuid(),
        StartNodeId = "N1",
        TargetNodeId = "N2",
        Status = "Completed",
        AlgorithmVersion = "test",
        ParametersHash = "hash",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<int> CountAsync(DbContextOptions<TelemetryDbContext> options, string pattern)
    {
        await using var context = new TelemetryDbContext(options);
        return await context.Orders.AsNoTracking().CountAsync(order => EF.Functions.Like(order.OrderId, pattern));
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition().ConfigureAwait(false))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Условие не выполнено за {timeout.TotalSeconds} с.");
            }

            await Task.Delay(50).ConfigureAwait(false);
        }
    }
}
