using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Telemetry;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Фоновый расчет суточных агрегатов телеметрии. Раз в сутки пересчитывает закрытые сутки
/// (вчера, UTC) и записывает строки <c>vrt_TelemetryDaily</c>; ручной пересчет за период
/// доступен через <see cref="RecalculateAsync"/>, он же используется тестами и выгрузкой.
/// Ошибка базы не роняет хост: расчет пропускается с предупреждением в журнале.
/// Оценка <c>J</c> считается по весам <c>Telemetry:MetricWeights</c> и попадает в журнал.
/// </summary>
public sealed class TelemetryAggregateService : BackgroundService
{
    /// <summary>Период фонового пересчета.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private readonly TelemetryDailyRecalculator _recalculator;
    private readonly IOptions<TelemetryOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TelemetryAggregateService> _logger;

    /// <summary>Создает фоновый расчет агрегатов.</summary>
    /// <param name="recalculator">Пересчет агрегатов за период.</param>
    /// <param name="options">Параметры <c>Telemetry</c>: веса метрики.</param>
    /// <param name="time">Источник времени и таймер периода.</param>
    /// <param name="logger">Логгер.</param>
    public TelemetryAggregateService(
        TelemetryDailyRecalculator recalculator,
        IOptions<TelemetryOptions> options,
        TimeProvider time,
        ILogger<TelemetryAggregateService> logger)
    {
        ArgumentNullException.ThrowIfNull(recalculator);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _recalculator = recalculator;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var yesterday = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(-1);
            await RecalculateAsync(yesterday, yesterday, stoppingToken).ConfigureAwait(false);

            try
            {
                await Task.Delay(Interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Пересчитывает агрегаты за дни периода включительно. Ошибка базы не покидает метод:
    /// возвращается пустой список, а причина пишется в журнал.
    /// </summary>
    /// <param name="from">Первый день периода, UTC.</param>
    /// <param name="to">Последний день периода, UTC.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Рассчитанные агрегаты периода либо пустой список при ошибке.</returns>
    public async Task<IReadOnlyList<TelemetryDailyAggregate>> RecalculateAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct)
    {
        try
        {
            var aggregates = await _recalculator.RecalculateAsync(from, to, ct).ConfigureAwait(false);
            Report(aggregates);
            return aggregates;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Телеметрия: агрегаты за {From}..{To} не рассчитаны, сервис продолжает работу",
                from,
                to);
            return [];
        }
    }

    private void Report(IReadOnlyList<TelemetryDailyAggregate> aggregates)
    {
        if (aggregates.Count == 0)
        {
            _logger.LogInformation("Телеметрия: заказов для агрегатов за период нет.");
            return;
        }

        var weights = _options.Value.MetricWeights;
        foreach (var aggregate in aggregates)
        {
            _logger.LogInformation(
                "Телеметрия: агрегат {Day} сценарий {ScenarioId}: заказов {Orders}, завершено {Completed}, "
                + "провалено {Failed}, отменено {Cancelled}, медиана {Median}, p95 {P95}, {Throughput} заказов в час, J {Score}",
                aggregate.Day,
                aggregate.ScenarioId,
                aggregate.Orders,
                aggregate.OrdersCompleted,
                aggregate.OrdersFailed,
                aggregate.OrdersCancelled,
                aggregate.MedianDurationSeconds.ToString("F1", CultureInfo.InvariantCulture),
                aggregate.P95DurationSeconds.ToString("F1", CultureInfo.InvariantCulture),
                aggregate.ThroughputPerHour.ToString("F2", CultureInfo.InvariantCulture),
                aggregate.Score(weights).ToString("F2", CultureInfo.InvariantCulture));
        }
    }
}
