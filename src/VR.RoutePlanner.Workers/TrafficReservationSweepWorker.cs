using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Периодический свип резервов трафика: раз в <c>Routing:Reservation:SweepSeconds</c> переводит
/// просроченные резервы в <c>EXPIRED</c> через <see cref="IReservationEngine.SweepExpiredAsync"/>.
/// Заменяет прежний свип в памяти процесса (<c>TrafficReservationCleanupWorker</c>).
/// </summary>
public sealed class TrafficReservationSweepWorker : BackgroundService
{
    private readonly IReservationEngine _engine;
    private readonly IOptions<ReservationOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficReservationSweepWorker> _logger;

    /// <summary>
    /// Создает свип резервов.
    /// </summary>
    /// <param name="engine">Движок резервов на PostgreSQL.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficReservationSweepWorker(
        IReservationEngine engine,
        IOptions<ReservationOptions> options,
        TimeProvider time,
        ILogger<TrafficReservationSweepWorker> logger)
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

    /// <summary>Период свипа из <c>Routing:Reservation:SweepSeconds</c>.</summary>
    internal TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(_options.Value.SweepSeconds, 0.1));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Первый свип сразу: после рестарта в таблице могли остаться просроченные резервы.
        await SweepOnceAsync(stoppingToken).ConfigureAwait(false);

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

            await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Один свип: движок получает текущий момент источника времени и сам пишет историю
    /// и предупреждения по истекшим резервам.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько резервов истекло.</returns>
    internal async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        try
        {
            var expired = await _engine.SweepExpiredAsync(_time.GetUtcNow(), ct).ConfigureAwait(false);
            if (expired > 0)
            {
                _logger.LogWarning(
                    "Свип резервов: переведено в EXPIRED {Count}, требуется разбор",
                    expired);
            }

            return expired;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Свип резервов трафика завершился ошибкой");
            return 0;
        }
    }
}
