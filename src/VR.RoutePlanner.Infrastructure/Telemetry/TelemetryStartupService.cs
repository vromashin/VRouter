using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Применяет миграции базы <c>vrp_telemetry</c> один раз при старте сервиса, после миграций
/// основной базы и отдельно от них. Ошибка телеметрии пишется в журнал и не прерывает старт:
/// телеметрия не должна мешать заказам и движению роботов.
/// </summary>
public sealed class TelemetryStartupService : IHostedService
{
    private readonly IDbContextFactory<TelemetryDbContext> _contextFactory;
    private readonly ILogger<TelemetryStartupService> _logger;

    /// <summary>Создает сервис применения миграций телеметрии.</summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>vrp_telemetry</c>.</param>
    /// <param name="logger">Логгер.</param>
    public TelemetryStartupService(
        IDbContextFactory<TelemetryDbContext> contextFactory,
        ILogger<TelemetryStartupService> logger)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(logger);

        _contextFactory = contextFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var context = await _contextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false);

            await TelemetryMigrationRunner
                .ApplyAsync(context, _logger, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Миграции телеметрии не применены: {Message}. Телеметрия недоступна, сервис продолжает работу.",
                exception.Message);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
