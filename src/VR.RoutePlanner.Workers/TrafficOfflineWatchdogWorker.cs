using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Периодическая проверка сторожа офлайна: раз в <c>Routing:Reservation:WatchdogSeconds</c>
/// сверяет владельцев резервов с живыми роботами. Молчащий робот сначала попадает в журнал
/// тревогой, затем теряет резервы, чтобы коридор не был занят вечно.
/// </summary>
public sealed class TrafficOfflineWatchdogWorker : BackgroundService
{
    private readonly TrafficOfflineWatchdog _watchdog;
    private readonly IOptions<ReservationOptions> _options;
    private readonly ILogger<TrafficOfflineWatchdogWorker> _logger;

    /// <summary>
    /// Создает сторож офлайна.
    /// </summary>
    /// <param name="watchdog">Проверка владельцев резервов.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficOfflineWatchdogWorker(
        TrafficOfflineWatchdog watchdog,
        IOptions<ReservationOptions> options,
        ILogger<TrafficOfflineWatchdogWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(watchdog);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _watchdog = watchdog;
        _options = options;
        _logger = logger;
    }

    /// <summary>Период проверки из <c>Routing:Reservation:WatchdogSeconds</c>.</summary>
    internal TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(_options.Value.WatchdogSeconds, 0.1));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Первая проверка сразу: после рестарта в таблице могли остаться резервы потерянных роботов.
        await CheckOnceAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await CheckOnceAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Одна проверка: ошибки базы не останавливают сторож, они логируются и повторяются
    /// на следующем тике.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог проверки.</returns>
    internal async Task<TrafficWatchdogResult> CheckOnceAsync(CancellationToken ct)
    {
        try
        {
            return await _watchdog.SweepAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return TrafficWatchdogResult.Empty;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Сторож офлайна завершился ошибкой");
            return TrafficWatchdogResult.Empty;
        }
    }
}
