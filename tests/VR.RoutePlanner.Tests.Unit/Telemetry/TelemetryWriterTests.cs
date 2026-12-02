using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Tests.Unit.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Фоновая запись телеметрии: переполнение канала не бросает исключений и считает потери,
/// сброс по таймеру срабатывает без заполнения пачки, недоступная база не валит писателя,
/// а ошибка миграций на старте только пишется в журнал.
/// </summary>
public sealed class TelemetryWriterTests
{
    private const string DatabaseUnavailable = "база vrp_telemetry недоступна";

    [Fact]
    public void FullChannel_DropsRecordsWithoutThrowing()
    {
        var counters = new TelemetryCounters();
        using var writer = new TelemetryWriter(
            new ThrowingContextFactory(),
            Options.Create(OptionsFor(capacity: 2, batchSize: 10, flushSeconds: 10)),
            counters,
            NullLogger<TelemetryWriter>.Instance);

        // Писатель не запущен: канал никто не вычитывает, емкость 2 заполняется сразу.
        var accepted = 0;
        for (var index = 0; index < 500; index++)
        {
            if (writer.EnqueueOrder(NewOrder($"FULL-{index}")))
            {
                accepted++;
            }
        }

        var metrics = counters.Snapshot();

        Assert.Equal(2, accepted);
        Assert.Equal(2, metrics.Queued);
        Assert.Equal(498, metrics.Dropped);
        Assert.Equal(0, metrics.Written);
        Assert.Equal(0, metrics.Batches);
    }

    [Fact]
    public async Task FlushByTimer_WritesPartialBatchWithoutFullBatch()
    {
        var counters = new TelemetryCounters();
        var factory = new CountingContextFactory();
        using var writer = new TelemetryWriter(
            factory,
            Options.Create(OptionsFor(capacity: 100, batchSize: 200, flushSeconds: 0.05)),
            counters,
            NullLogger<TelemetryWriter>.Instance);

        await writer.StartAsync(CancellationToken.None);
        try
        {
            for (var index = 0; index < 3; index++)
            {
                Assert.True(writer.EnqueueOrder(NewOrder($"TIMER-{index}")));
            }

            // Пачка из трех записей меньше BatchSize=200, но уходит по таймеру: фабрика спрошена.
            await WaitAsync(() => counters.Snapshot().Dropped == 3, TimeSpan.FromSeconds(10));

            Assert.Equal(1, factory.Attempts);
            Assert.Equal(0, counters.Snapshot().Queued);
            Assert.Equal(0, counters.Snapshot().Written);
        }
        finally
        {
            await writer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DatabaseFailure_KeepsWriterRunningAndCountsDrops()
    {
        var counters = new TelemetryCounters();
        var logger = new RecordingLogger<TelemetryWriter>();
        using var writer = new TelemetryWriter(
            new ThrowingContextFactory(),
            Options.Create(OptionsFor(capacity: 100, batchSize: 5, flushSeconds: 0.05)),
            counters,
            logger);

        await writer.StartAsync(CancellationToken.None);
        try
        {
            for (var index = 0; index < 3; index++)
            {
                writer.EnqueueOrder(NewOrder($"FAIL-{index}"));
            }

            await WaitAsync(() => counters.Snapshot().Dropped == 3, TimeSpan.FromSeconds(10));

            // Вторая пачка проходит через тот же цикл: писатель жив после ошибки базы.
            for (var index = 0; index < 2; index++)
            {
                writer.EnqueueOrder(NewOrder($"FAIL-RETRY-{index}"));
            }

            await WaitAsync(() => counters.Snapshot().Dropped == 5, TimeSpan.FromSeconds(10));

            Assert.Contains(
                logger.Warnings,
                message => message.Contains("не записана", StringComparison.Ordinal));
            Assert.Equal(0, counters.Snapshot().Written);
        }
        finally
        {
            await writer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StartupService_WhenDatabaseUnavailable_LogsErrorAndDoesNotThrow()
    {
        var logger = new RecordingLogger<TelemetryStartupService>();
        var service = new TelemetryStartupService(
            new NpgsqlContextFactory(
                "Host=127.0.0.1;Port=1;Database=vrp_telemetry;Username=rms;Password=ntls;"
                + "Timeout=1;Command Timeout=1;Pooling=false"),
            logger);

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("Миграции телеметрии не применены", StringComparison.Ordinal));
    }

    private static TelemetryOptions OptionsFor(int capacity, int batchSize, double flushSeconds) => new()
    {
        ConnectionString = "Host=127.0.0.1;Port=1;Database=vrp_telemetry",
        ChannelCapacity = capacity,
        BatchSize = batchSize,
        FlushSeconds = flushSeconds,
    };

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
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static async Task WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Условие не выполнено за {timeout.TotalSeconds} с.");
            }

            await Task.Delay(20);
        }
    }

    /// <summary>База телеметрии недоступна: создание контекста падает сразу.</summary>
    private sealed class ThrowingContextFactory : IDbContextFactory<TelemetryDbContext>
    {
        public TelemetryDbContext CreateDbContext() => throw new InvalidOperationException(DatabaseUnavailable);

        public Task<TelemetryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(DatabaseUnavailable);
    }

    /// <summary>Считает попытки создания контекста: так видно, что пачка ушла на запись.</summary>
    private sealed class CountingContextFactory : IDbContextFactory<TelemetryDbContext>
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public TelemetryDbContext CreateDbContext()
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException(DatabaseUnavailable);
        }

        public Task<TelemetryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    /// <summary>Настоящая фабрика Npgsql на заведомо закрытый порт.</summary>
    private sealed class NpgsqlContextFactory : IDbContextFactory<TelemetryDbContext>
    {
        private readonly DbContextOptions<TelemetryDbContext> _options;

        public NpgsqlContextFactory(string connectionString)
        {
            _options = new DbContextOptionsBuilder<TelemetryDbContext>()
                .UseNpgsql(
                    connectionString,
                    npgsql => npgsql.MigrationsHistoryTable(TelemetryMigrationRunner.HistoryTable))
                .Options;
        }

        public TelemetryDbContext CreateDbContext() => new(_options);

        public Task<TelemetryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }
}
