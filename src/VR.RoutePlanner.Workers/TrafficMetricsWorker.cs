using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Периодическая публикация метрик трафика: раз в <c>Routing:Traffic:MetricsSeconds</c> забирает
/// накопленные значения и пишет строку в журнал. Показывает, сколько резервов выдано и не выдано,
/// сколько робот ждал и были ли ожидания длиннее <c>Routing:Traffic:MaxWaitSeconds</c>.
/// </summary>
public sealed class TrafficMetricsWorker : BackgroundService
{
    private readonly TrafficMetrics _metrics;
    private readonly IOptions<TrafficOptions> _options;
    private readonly ILogger<TrafficMetricsWorker> _logger;

    /// <summary>
    /// Создает публикацию метрик.
    /// </summary>
    /// <param name="metrics">Счетчики трафика.</param>
    /// <param name="options">Параметры <c>Routing:Traffic</c>.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficMetricsWorker(
        TrafficMetrics metrics,
        IOptions<TrafficOptions> options,
        ILogger<TrafficMetricsWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _metrics = metrics;
        _options = options;
        _logger = logger;
    }

    /// <summary>Период публикации из <c>Routing:Traffic:MetricsSeconds</c>.</summary>
    internal TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(_options.Value.MetricsSeconds, 0.1));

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

            Publish();
        }
    }

    /// <summary>
    /// Забирает окно метрик и пишет сводку. Ожидание длиннее предела идет уровнем ошибки:
    /// это признак голодания робота, который надо разбирать.
    /// </summary>
    internal void Publish()
    {
        var snapshot = _metrics.Collect();
        if (!snapshot.HasActivity)
        {
            return;
        }

        var limit = _options.Value.MaxWaitSeconds;

        _logger.LogInformation(
            "Метрики трафика за окно: выдано {Reserved}, отказов {Refused} (занято {Blocked}, очередь {Queue}, нет ресурса {NoResource}), "
            + "ожиданий {Waits}, максимум {MaxWait:F0} с, дольше предела {Starved}, блокировок {Deadlocks}, "
            + "передано оператору {Escalated}, снято сторожем {OfflineReleased}, тревог сторожа {OfflineAlarmed}",
            snapshot.Reserved,
            snapshot.Refused,
            snapshot.RefusedBlocked,
            snapshot.RefusedQueue,
            snapshot.RefusedNoResource,
            snapshot.Waits,
            snapshot.MaxWaitSeconds,
            snapshot.StarvedWaits,
            snapshot.Deadlocks,
            snapshot.DeadlockEscalated,
            snapshot.OfflineReleased,
            snapshot.OfflineAlarmed);

        if (snapshot.MaxWaitSeconds > limit || snapshot.StarvedWaits > 0)
        {
            _logger.LogError(
                "Предел ожидания трафика Routing:Traffic:MaxWaitSeconds={Limit:F0} с превышен: ожиданий {Starved}, максимум {MaxWait:F0} с",
                limit,
                snapshot.StarvedWaits,
                snapshot.MaxWaitSeconds);
        }
    }
}
