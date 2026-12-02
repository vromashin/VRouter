using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Infrastructure.Telemetry;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Чистка по сроку хранения без базы: недоступная база телеметрии не пробрасывает исключение
/// наружу, а видна в итоге и в журнале. Работа с реальными строками проверяется
/// в <c>TelemetryCleanupTests</c> на стендовой базе.
/// </summary>
public sealed class TelemetryCleanupServiceTests
{
    [Fact]
    public async Task CleanupAsync_DatabaseUnavailable_DoesNotThrowAndReportsFailure()
    {
        var logger = new CollectingLogger();
        var service = new TelemetryCleanupService(
            new ThrowingContextFactory(),
            Options.Create(new TelemetryOptions { RawRetentionDays = 90 }),
            TimeProvider.System,
            logger);

        var result = await service.CleanupAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.Total);
        Assert.Equal(0, result.Batches);
        Assert.Single(logger.Warnings);
        Assert.Contains("чистка", logger.Warnings[0], StringComparison.Ordinal);

        // Граница срока хранения считается от текущего времени по RawRetentionDays.
        var expected = DateTimeOffset.UtcNow.AddDays(-90);
        Assert.InRange(result.Cutoff, expected.AddMinutes(-1), expected.AddMinutes(1));
    }

    [Fact]
    public async Task DeleteOlderThanAsync_CancelledToken_DoesNotThrow()
    {
        var service = new TelemetryCleanupService(
            new ThrowingContextFactory(),
            Options.Create(new TelemetryOptions()),
            TimeProvider.System,
            new CollectingLogger());

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await service.DeleteOlderThanAsync(DateTimeOffset.UnixEpoch, cts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(DateTimeOffset.UnixEpoch, result.Cutoff);
    }

    /// <summary>Фабрика контекста недоступной базы: создание контекста падает.</summary>
    private sealed class ThrowingContextFactory : IDbContextFactory<TelemetryDbContext>
    {
        public TelemetryDbContext CreateDbContext() =>
            throw new InvalidOperationException("база vrp_telemetry недоступна");

        public Task<TelemetryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("база vrp_telemetry недоступна");
    }

    /// <summary>Логгер, собирающий предупреждения для проверки записи в журнал.</summary>
    private sealed class CollectingLogger : ILogger<TelemetryCleanupService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
