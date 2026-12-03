using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Периодическое обновление стоянок роботов без заказа: узел, на котором стоит робот, должен
/// остаться закрепленным. Без обновления свип истечет стоянку через
/// <c>Routing:Reservation:ReservedExpirySeconds</c>, и другой робот сочтет узел свободным,
/// спланирует через него и физически упрется в стоящего соседа.
/// </summary>
public sealed class TrafficHoldWorker : BackgroundService
{
    private readonly IReservationEngine _engine;
    private readonly IOptions<ReservationOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficHoldWorker> _logger;

    /// <summary>
    /// Создает обновление стоянок.
    /// </summary>
    /// <param name="engine">Движок резервов.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficHoldWorker(
        IReservationEngine engine,
        IOptions<ReservationOptions> options,
        TimeProvider time,
        ILogger<TrafficHoldWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _engine = engine;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <summary>Период обновления: вдвое чаще, чем истекает стоянка.</summary>
    internal TimeSpan Interval =>
        TimeSpan.FromSeconds(Math.Max(_options.Value.ReservedExpirySeconds / 2, 5));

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

                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Обновление стоянок роботов завершилось ошибкой");
            }
        }
    }

    /// <summary>Обновляет отметки стоянок; отдельных строк в журнале не пишет.</summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько стоянок обновлено.</returns>
    internal async Task<int> RefreshAsync(CancellationToken ct)
    {
        var refreshed = await _engine.RefreshHoldsAsync(_time.GetUtcNow(), ct).ConfigureAwait(false);
        if (refreshed > 0)
        {
            _logger.LogTrace("Обновлено стоянок роботов: {Count}", refreshed);
        }

        return refreshed;
    }
}
