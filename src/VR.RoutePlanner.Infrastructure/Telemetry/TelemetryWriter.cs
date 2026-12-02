using VR.RoutePlanner.Application.Telemetry;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Фоновый писатель телеметрии. Записи накапливаются в канале в памяти емкостью
/// <c>Telemetry:ChannelCapacity</c>, забираются пачками до <c>Telemetry:BatchSize</c>
/// или по таймеру <c>Telemetry:FlushSeconds</c> и вставляются одной транзакцией
/// в базу <c>vrp_telemetry</c>. Переполнение канала и ошибка базы означают потерю пачки
/// и рост счетчика потерь; управление роботами телеметрию не ждет и хост не падает.
/// </summary>
public sealed class TelemetryWriter : BackgroundService, ITelemetrySink
{
    /// <summary>Период строки журнала со счетчиками: записано, потеряно, очередь.</summary>
    public static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(1);

    /// <summary>Сколько ждать записи остатка очереди на остановке сервиса.</summary>
    private static readonly TimeSpan StopFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly Channel<object> _channel;
    private readonly IDbContextFactory<TelemetryDbContext> _contextFactory;
    private readonly TelemetryCounters _counters;
    private readonly IOptions<TelemetryOptions> _options;
    private readonly ILogger<TelemetryWriter> _logger;

    /// <summary>Создает фонового писателя телеметрии.</summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>vrp_telemetry</c>.</param>
    /// <param name="options">Параметры телеметрии.</param>
    /// <param name="counters">Счетчики записанного и потерянного.</param>
    /// <param name="logger">Логгер.</param>
    public TelemetryWriter(
        IDbContextFactory<TelemetryDbContext> contextFactory,
        IOptions<TelemetryOptions> options,
        TelemetryCounters counters,
        ILogger<TelemetryWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(counters);
        ArgumentNullException.ThrowIfNull(logger);

        _contextFactory = contextFactory;
        _options = options;
        _counters = counters;
        _logger = logger;

        // Полный канал не блокирует вызывающего: TryWrite возвращает false, запись теряется
        // и учитывается счетчиком потерь. Режим Wait обязателен: DropWrite вернул бы true
        // и потери прошли бы мимо счетчиков.
        _channel = Channel.CreateBounded<object>(new BoundedChannelOptions(options.Value.ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>Текущий снимок счетчиков писателя.</summary>
    /// <returns>Записано, потеряно, в очереди, пачек.</returns>
    public TelemetryMetrics Metrics => _counters.Snapshot();

    /// <inheritdoc />
    public bool EnqueueOrder(TelemetryOrderRecord record) => Enqueue(record);

    /// <inheritdoc />
    public bool EnqueueSegment(TelemetrySegmentRecord record) => Enqueue(record);

    /// <inheritdoc />
    public bool EnqueueAlternative(TelemetryAlternativeRecord record) => Enqueue(record);

    /// <inheritdoc />
    public bool EnqueueSnapshot(TelemetrySnapshotRecord record) => Enqueue(record);

    /// <inheritdoc />
    public bool EnqueueScenario(TelemetryScenarioRecord record) => Enqueue(record);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _options.Value;
        var flushInterval = TimeSpan.FromSeconds(options.FlushSeconds);
        var flushMilliseconds = (long)flushInterval.TotalMilliseconds;
        var reportMilliseconds = (long)ReportInterval.TotalMilliseconds;
        var batch = new List<object>(options.BatchSize);
        var lastReport = Environment.TickCount64;

        while (!stoppingToken.IsCancellationRequested)
        {
            bool hasData;
            try
            {
                hasData = await _channel.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!hasData)
            {
                break;
            }

            batch.Clear();
            await FillAsync(batch, options.BatchSize, flushMilliseconds, stoppingToken).ConfigureAwait(false);
            await FlushAsync(batch, stoppingToken).ConfigureAwait(false);

            if (Environment.TickCount64 - lastReport >= reportMilliseconds)
            {
                lastReport = Environment.TickCount64;
                Report();
            }
        }

        await FlushRemainingAsync(options.BatchSize).ConfigureAwait(false);
        Report();
    }

    /// <summary>
    /// Забирает записи из канала: сначала все доступные, затем ждет еще до конца окна сброса.
    /// Пачка закрывается заполнением <paramref name="batchSize"/> или истечением
    /// <paramref name="flushMilliseconds"/> от начала накопления.
    /// </summary>
    private async Task FillAsync(
        List<object> batch,
        int batchSize,
        long flushMilliseconds,
        CancellationToken stoppingToken)
    {
        var deadline = Environment.TickCount64 + flushMilliseconds;

        while (batch.Count < batchSize && !stoppingToken.IsCancellationRequested)
        {
            while (batch.Count < batchSize && _channel.Reader.TryRead(out var record))
            {
                batch.Add(record);
            }

            if (batch.Count >= batchSize)
            {
                return;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                return;
            }

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(remaining));

            try
            {
                if (!await _channel.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                // Истекло окно сброса или сервис останавливается: сбрасываем накопленное.
                return;
            }
        }
    }

    /// <summary>Вставляет пачку одной транзакцией. Ошибка базы теряет пачку, цикл продолжается.</summary>
    private async Task FlushAsync(List<object> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }

        var count = batch.Count;
        _counters.RecordDequeued(count);

        try
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            await AddRecordsAsync(context, batch, ct).ConfigureAwait(false);

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);

            _counters.RecordWritten(count);        }
        catch (Exception exception)
        {
            // База телеметрии недоступна или отменила запись: пачка потеряна, сервис рабочий.
            _counters.RecordDropped(count);
            _logger.LogWarning(
                exception,
                "Пачка телеметрии из {Count} записей не записана в vrp_telemetry: {Message}. Записи потеряны.",
                count,
                exception.Message);
        }
    }

    /// <summary>Дописывает остаток очереди на остановке, не дольше <see cref="StopFlushTimeout"/>.</summary>
    private async Task FlushRemainingAsync(int batchSize)
    {
        var batch = new List<object>(batchSize);
        while (batch.Count < batchSize && _channel.Reader.TryRead(out var record))
        {
            batch.Add(record);
        }

        if (batch.Count == 0)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(StopFlushTimeout);
        await FlushAsync(batch, timeout.Token).ConfigureAwait(false);
    }

    private static async Task AddRecordsAsync(TelemetryDbContext context, List<object> batch, CancellationToken ct)
    {
        foreach (var record in batch)
        {
            switch (record)
            {
                // Заказ и участок пишутся дважды: плановые показатели при создании и фактические
                // при завершении. Ключ строки один и тот же, поэтому вторая запись обновляет первую.
                case TelemetryOrderRecord order:
                    await UpsertAsync(context, context.Orders, order, ct).ConfigureAwait(false);
                    break;
                case TelemetrySegmentRecord segment:
                    await UpsertAsync(context, context.Segments, segment, ct).ConfigureAwait(false);
                    break;
                case TelemetryAlternativeRecord alternative:
                    context.Alternatives.Add(alternative);
                    break;
                case TelemetrySnapshotRecord snapshot:
                    context.Snapshots.Add(snapshot);
                    break;
                case TelemetryScenarioRecord scenario:
                    context.Scenarios.Add(scenario);
                    break;
                default:
                    throw new ArgumentException(
                        $"Неизвестная запись телеметрии: {record.GetType().Name}.",
                        nameof(batch));
            }
        }
    }

    /// <summary>
    /// Вставка или обновление строки по первичному ключу: запись с тем же ключом уже в базе
    /// обновляется, иначе добавляется. Позволяет дописывать фактические показатели заказа.
    /// </summary>
    /// <param name="context">Контекст базы <c>vrp_telemetry</c>.</param>
    /// <param name="set">Таблица.</param>
    /// <param name="record">Строка.</param>
    /// <param name="ct">Токен отмены.</param>
    private static async Task UpsertAsync<TEntity>(
        TelemetryDbContext context,
        DbSet<TEntity> set,
        TEntity record,
        CancellationToken ct)
        where TEntity : class
    {
        var keyProperty = context.Model
            .FindEntityType(typeof(TEntity))
            ?.FindPrimaryKey()
            ?.Properties[0]
            .PropertyInfo
            ?? throw new InvalidOperationException($"У таблицы {typeof(TEntity).Name} нет первичного ключа.");

        var key = keyProperty.GetValue(record);
        var existing = await set.FindAsync([key], ct).ConfigureAwait(false);
        if (existing is null)
        {
            await set.AddAsync(record, ct).ConfigureAwait(false);
            return;
        }

        context.Entry(existing).CurrentValues.SetValues(record);
    }

    private bool Enqueue(object record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!_channel.Writer.TryWrite(record))
        {
            _counters.RecordDropped(1);
            return false;
        }

        _counters.RecordEnqueued(1);
        return true;
    }

    private void Report()
    {
        var metrics = _counters.Snapshot();
        _logger.LogInformation(
            "Телеметрия: записано {Written}, потеряно {Dropped}, в очереди {Queued}, пачек {Batches}.",
            metrics.Written,
            metrics.Dropped,
            metrics.Queued,
            metrics.Batches);
    }
}
