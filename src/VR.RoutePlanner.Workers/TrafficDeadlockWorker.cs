using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Периодический разбор взаимных блокировок: раз в <c>Routing:Reservation:DeadlockCheckSeconds</c>
/// ищет циклы ожидания между живыми роботами. Цикл, который держится
/// <c>DeadlockPersistSeconds</c>, либо разрывается провалом заказа уступающего робота,
/// либо уходит оператору, если уступающий находится внутри ребра.
/// </summary>
public sealed class TrafficDeadlockWorker : BackgroundService
{
    private readonly TrafficDeadlockWatchdog _watchdog;
    private readonly IOptions<ReservationOptions> _options;
    private readonly ILogger<TrafficDeadlockWorker> _logger;

    /// <summary>
    /// Создает разбор блокировок.
    /// </summary>
    /// <param name="watchdog">Проверка циклов ожидания.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficDeadlockWorker(
        TrafficDeadlockWatchdog watchdog,
        IOptions<ReservationOptions> options,
        ILogger<TrafficDeadlockWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(watchdog);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _watchdog = watchdog;
        _options = options;
        _logger = logger;
    }

    /// <summary>Период проверки из <c>Routing:Reservation:DeadlockCheckSeconds</c>.</summary>
    internal TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(_options.Value.DeadlockCheckSeconds, 0.1));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
    /// Одна проверка: ошибка базы не останавливает разбор, она логируется и повторяется
    /// на следующем тике.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог проверки.</returns>
    internal async Task<TrafficDeadlockResult> CheckOnceAsync(CancellationToken ct)
    {
        try
        {
            return await _watchdog.CheckAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return TrafficDeadlockResult.Empty;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Разбор блокировок трафика завершился ошибкой");
            return TrafficDeadlockResult.Empty;
        }
    }
}
