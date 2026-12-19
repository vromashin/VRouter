using VR.RoutePlanner.Application.Evacuation;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Периодический тик автоматической эвакуации свободных роботов из циклов ожиданий.
/// Запускается независимо от автоперемещения и зарядки: эвакуация нужна и при отключенном
/// <c>Routing:Charging:Enabled</c>, иначе взаимные HOLD не разбираются до оператора.
/// </summary>
public sealed class EvacuationWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly EvacuationService _evacuation;
    private readonly ILogger<EvacuationWorker> _logger;

    /// <summary>
    /// Создает работника эвакуации.
    /// </summary>
    /// <param name="evacuation">Координатор эвакуации.</param>
    /// <param name="logger">Журнал.</param>
    public EvacuationWorker(EvacuationService evacuation, ILogger<EvacuationWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(evacuation);
        ArgumentNullException.ThrowIfNull(logger);
        _evacuation = evacuation;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Эвакуация: работник запущен, тик {Interval:F0} с", Interval.TotalSeconds);
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await _evacuation.TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Эвакуация: тик завершился ошибкой");
            }
        }
    }
}
