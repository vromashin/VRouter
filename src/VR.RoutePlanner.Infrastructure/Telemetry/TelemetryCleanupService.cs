using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Итог чистки сырых строк телеметрии. Агрегаты <c>vrt_TelemetryDaily</c> и справочник
/// сценариев <c>vrt_TelemetryScenario</c> не чистятся никогда и в итог не входят.
/// </summary>
/// <param name="Cutoff">Граница срока хранения: строки старше нее удалены.</param>
/// <param name="Alternatives">Удалено строк <c>vrt_TelemetryAlternative</c>.</param>
/// <param name="Segments">Удалено строк <c>vrt_TelemetrySegment</c>.</param>
/// <param name="Snapshots">Удалено строк <c>vrt_TelemetrySnapshot</c>.</param>
/// <param name="Orders">Удалено строк <c>vrt_TelemetryOrder</c>.</param>
/// <param name="Batches">Сколько пачек удалило хотя бы одну строку.</param>
/// <param name="Succeeded">Чистка дошла до конца без ошибки базы.</param>
public readonly record struct TelemetryCleanupResult(
    DateTimeOffset Cutoff,
    int Alternatives,
    int Segments,
    int Snapshots,
    int Orders,
    int Batches,
    bool Succeeded)
{
    /// <summary>Всего удалено сырых строк.</summary>
    public int Total => Alternatives + Segments + Snapshots + Orders;
}

/// <summary>
/// Фоновая чистка сырых строк телеметрии по сроку хранения <c>Telemetry:RawRetentionDays</c>.
/// Раз в сутки удаляются строки старше срока из <c>vrt_TelemetryAlternative</c>,
/// <c>vrt_TelemetrySegment</c>, <c>vrt_TelemetrySnapshot</c> и <c>vrt_TelemetryOrder</c>:
/// пачками по <see cref="BatchSize"/> строк за транзакцию, чтобы не держать блокировки.
/// Участки и альтернативы удаляются по возрасту их заказа: своей метки времени у этих таблиц
/// нет, а схема не меняется. Ошибка базы не роняет хост: чистка прекращается с предупреждением
/// в журнале, остаток удалится следующим запуском. Ручной запуск для теста и стенда -
/// <see cref="CleanupAsync"/>.
/// </summary>
public sealed class TelemetryCleanupService : BackgroundService
{
    /// <summary>Период фоновой чистки.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>Сколько сырых строк удаляется одной транзакцией.</summary>
    public const int BatchSize = 1000;

    private readonly IDbContextFactory<TelemetryDbContext> _contextFactory;
    private readonly IOptions<TelemetryOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TelemetryCleanupService> _logger;

    /// <summary>Создает фоновую чистку сырых строк телеметрии.</summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>vrp_telemetry</c>.</param>
    /// <param name="options">Параметры <c>Telemetry</c>: срок хранения сырых данных.</param>
    /// <param name="time">Источник времени и таймер периода.</param>
    /// <param name="logger">Логгер.</param>
    public TelemetryCleanupService(
        IDbContextFactory<TelemetryDbContext> contextFactory,
        IOptions<TelemetryOptions> options,
        TimeProvider time,
        ILogger<TelemetryCleanupService> logger)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _contextFactory = contextFactory;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await CleanupAsync(stoppingToken).ConfigureAwait(false);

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
    /// Удаляет сырые строки старше <c>Telemetry:RawRetentionDays</c> от текущего времени.
    /// Ошибка базы не покидает метод: возвращается итог с <c>Succeeded = false</c>,
    /// а причина пишется в журнал. Метод используется фоном, тестами и стендом.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько строк и пачек удалено по таблицам.</returns>
    public async Task<TelemetryCleanupResult> CleanupAsync(CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().AddDays(-_options.Value.RawRetentionDays);
        return await DeleteOlderThanAsync(cutoff, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Удаляет пачками сырые строки старше <paramref name="cutoff"/>. Сначала дочерние таблицы,
    /// затем заказы: участки и альтернативы ищутся по заказу, поэтому заказы удаляются последними.
    /// Ошибка базы не покидает метод.
    /// </summary>
    /// <param name="cutoff">Граница срока хранения: строки старше удаляются.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько строк и пачек удалено по таблицам.</returns>
    public async Task<TelemetryCleanupResult> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var alternatives = 0;
        var segments = 0;
        var snapshots = 0;
        var orders = 0;
        var batches = 0;

        try
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            var alternativesRun = await DeleteBatchesAsync(context, DeleteAlternativesBatchAsync, cutoff, ct)
                .ConfigureAwait(false);
            alternatives = alternativesRun.Deleted;
            batches += alternativesRun.Batches;

            var segmentsRun = await DeleteBatchesAsync(context, DeleteSegmentsBatchAsync, cutoff, ct)
                .ConfigureAwait(false);
            segments = segmentsRun.Deleted;
            batches += segmentsRun.Batches;

            var snapshotsRun = await DeleteBatchesAsync(context, DeleteSnapshotsBatchAsync, cutoff, ct)
                .ConfigureAwait(false);
            snapshots = snapshotsRun.Deleted;
            batches += snapshotsRun.Batches;

            var ordersRun = await DeleteBatchesAsync(context, DeleteOrdersBatchAsync, cutoff, ct)
                .ConfigureAwait(false);
            orders = ordersRun.Deleted;
            batches += ordersRun.Batches;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TelemetryCleanupResult(cutoff, alternatives, segments, snapshots, orders, batches, false);
        }
        catch (Exception exception)
        {
            // База телеметрии недоступна или отменила удаление: хост работает, остаток удалится
            // следующим запуском. Уже удаленные пачки не откатываются, их число попадает в журнал.
            _logger.LogWarning(
                exception,
                "Телеметрия: чистка старше {Cutoff:O} прервана, удалено альтернатив {Alternatives}, "
                + "участков {Segments}, снимков {Snapshots}, заказов {Orders}: {Message}",
                cutoff,
                alternatives,
                segments,
                snapshots,
                orders,
                exception.Message);

            return new TelemetryCleanupResult(cutoff, alternatives, segments, snapshots, orders, batches, false);
        }

        Report(cutoff, alternatives, segments, snapshots, orders, batches);
        return new TelemetryCleanupResult(cutoff, alternatives, segments, snapshots, orders, batches, true);
    }

    /// <summary>
    /// Удаляет строки одной таблицы пачками до исчерпания: каждая пачка это отдельная транзакция.
    /// Неполная пачка означает, что подходящих строк больше нет.
    /// </summary>
    private static async Task<(int Deleted, int Batches)> DeleteBatchesAsync(
        TelemetryDbContext context,
        Func<TelemetryDbContext, DateTimeOffset, CancellationToken, Task<int>> deleteBatch,
        DateTimeOffset cutoff,
        CancellationToken ct)
    {
        var deleted = 0;
        var batches = 0;

        while (!ct.IsCancellationRequested)
        {
            var count = await deleteBatch(context, cutoff, ct).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            deleted += count;
            batches++;

            if (count < BatchSize)
            {
                break;
            }
        }

        return (deleted, batches);
    }

    /// <summary>Удаляет пачку альтернатив, чей заказ старше границы срока хранения.</summary>
    private static Task<int> DeleteAlternativesBatchAsync(
        TelemetryDbContext context,
        DateTimeOffset cutoff,
        CancellationToken ct) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM public."vrt_TelemetryAlternative"
             WHERE ctid IN (
                 SELECT alternative.ctid
                 FROM public."vrt_TelemetryAlternative" AS alternative
                 JOIN public."vrt_TelemetryOrder" AS telemetry_order
                     ON telemetry_order."OrderId" = alternative."OrderId"
                 WHERE telemetry_order."CreatedAt" < {cutoff}
                 LIMIT {BatchSize})
             """,
            ct);

    /// <summary>Удаляет пачку участков, чей заказ старше границы срока хранения.</summary>
    private static Task<int> DeleteSegmentsBatchAsync(
        TelemetryDbContext context,
        DateTimeOffset cutoff,
        CancellationToken ct) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM public."vrt_TelemetrySegment"
             WHERE ctid IN (
                 SELECT segment.ctid
                 FROM public."vrt_TelemetrySegment" AS segment
                 JOIN public."vrt_TelemetryOrder" AS telemetry_order
                     ON telemetry_order."OrderId" = segment."OrderId"
                 WHERE telemetry_order."CreatedAt" < {cutoff}
                 LIMIT {BatchSize})
             """,
            ct);

    /// <summary>Удаляет пачку снимков склада старше границы срока хранения.</summary>
    private static Task<int> DeleteSnapshotsBatchAsync(
        TelemetryDbContext context,
        DateTimeOffset cutoff,
        CancellationToken ct) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM public."vrt_TelemetrySnapshot"
             WHERE ctid IN (
                 SELECT snapshot.ctid
                 FROM public."vrt_TelemetrySnapshot" AS snapshot
                 WHERE snapshot."TakenAt" < {cutoff}
                 LIMIT {BatchSize})
             """,
            ct);

    /// <summary>Удаляет пачку заказов старше границы срока хранения.</summary>
    private static Task<int> DeleteOrdersBatchAsync(
        TelemetryDbContext context,
        DateTimeOffset cutoff,
        CancellationToken ct) =>
        context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM public."vrt_TelemetryOrder"
             WHERE ctid IN (
                 SELECT telemetry_order.ctid
                 FROM public."vrt_TelemetryOrder" AS telemetry_order
                 WHERE telemetry_order."CreatedAt" < {cutoff}
                 LIMIT {BatchSize})
             """,
            ct);

    private void Report(
        DateTimeOffset cutoff,
        int alternatives,
        int segments,
        int snapshots,
        int orders,
        int batches)
    {
        var total = alternatives + segments + snapshots + orders;
        if (total == 0)
        {
            _logger.LogInformation(
                "Телеметрия: сырых строк старше {Cutoff:O} нет, чистить нечего.",
                cutoff);
            return;
        }

        _logger.LogInformation(
            "Телеметрия: чистка старше {Cutoff:O}: удалено заказов {Orders}, участков {Segments}, "
            + "альтернатив {Alternatives}, снимков {Snapshots}, всего {Total} за {Batches} пачек.",
            cutoff,
            orders,
            segments,
            alternatives,
            snapshots,
            total,
            batches);
    }
}
