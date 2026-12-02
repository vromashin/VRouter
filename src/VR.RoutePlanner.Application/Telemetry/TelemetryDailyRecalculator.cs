namespace VR.RoutePlanner.Application.Telemetry;

/// <summary>
/// Хранилище суточных агрегатов и исходных заказов для пересчета. Абстракция отделяет
/// расчет от базы <c>vrp_telemetry</c>: пересчет за период проверяется в тестах без PostgreSQL.
/// </summary>
public interface ITelemetryDailyStore
{
    /// <summary>Читает заказы за дни периода включительно.</summary>
    /// <param name="from">Первый день периода, UTC.</param>
    /// <param name="to">Последний день периода, UTC.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Заказы периода.</returns>
    Task<IReadOnlyList<TelemetryOrderRecord>> ReadOrdersAsync(DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>Читает уже рассчитанные суточные агрегаты периода.</summary>
    /// <param name="from">Первый день периода, UTC.</param>
    /// <param name="to">Последний день периода, UTC.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Строки <c>vrt_TelemetryDaily</c> периода.</returns>
    Task<IReadOnlyList<TelemetryDailyRecord>> ReadDailyAsync(DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>
    /// Записывает агрегаты одной транзакцией: существующие строки обновляются, новые вставляются,
    /// строки без данных за день удаляются.
    /// </summary>
    /// <param name="written">Строки к вставке и обновлению.</param>
    /// <param name="removed">Идентификаторы строк к удалению: за день данных больше нет.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Задача записи.</returns>
    Task SaveAsync(
        IReadOnlyList<TelemetryDailyRecord> written,
        IReadOnlyList<Guid> removed,
        CancellationToken ct);
}

/// <summary>
/// Пересчет суточных агрегатов за период. Повторный расчет того же дня не добавляет вторую
/// строку: ключ строки это день и сценарий, существующая строка обновляется. Строка дня,
/// по которому данных не осталось (например, сырые записи вычищены), удаляется.
/// </summary>
public sealed class TelemetryDailyRecalculator
{
    private readonly ITelemetryDailyStore _store;
    private readonly TimeProvider _time;

    /// <summary>Создает пересчет суточных агрегатов.</summary>
    /// <param name="store">Хранилище агрегатов и заказов.</param>
    /// <param name="time">Источник времени для отметки расчета.</param>
    public TelemetryDailyRecalculator(ITelemetryDailyStore store, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(time);

        _store = store;
        _time = time;
    }

    /// <summary>
    /// Пересчитывает агрегаты за дни периода включительно и записывает их.
    /// </summary>
    /// <param name="from">Первый день периода, UTC.</param>
    /// <param name="to">Последний день периода, UTC.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Рассчитанные агрегаты периода.</returns>
    public async Task<IReadOnlyList<TelemetryDailyAggregate>> RecalculateAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct)
    {
        if (to < from)
        {
            throw new ArgumentOutOfRangeException(nameof(to), to, "Последний день периода раньше первого.");
        }

        var orders = await _store.ReadOrdersAsync(from, to, ct).ConfigureAwait(false);
        var aggregates = TelemetryAggregateCalculator.Calculate(orders);
        var existing = await _store.ReadDailyAsync(from, to, ct).ConfigureAwait(false);

        var byKey = new Dictionary<(DateOnly Day, Guid? ScenarioId), TelemetryDailyRecord>(existing.Count);
        foreach (var record in existing)
        {
            byKey[(record.Day, record.ScenarioId)] = record;
        }

        var now = _time.GetUtcNow();
        var written = new List<TelemetryDailyRecord>(aggregates.Count);
        foreach (var aggregate in aggregates)
        {
            if (!byKey.Remove((aggregate.Day, aggregate.ScenarioId), out var record))
            {
                record = new TelemetryDailyRecord { Id = Guid.NewGuid() };
            }

            Apply(record, aggregate, now);
            written.Add(record);
        }

        // Оставшиеся в byKey строки относятся к дням, по которым заказов больше нет.
        var removed = byKey.Values.Select(record => record.Id).ToList();
        if (written.Count > 0 || removed.Count > 0)
        {
            await _store.SaveAsync(written, removed, ct).ConfigureAwait(false);
        }

        return aggregates;
    }

    private static void Apply(TelemetryDailyRecord record, TelemetryDailyAggregate aggregate, DateTimeOffset now)
    {
        record.Day = aggregate.Day;
        record.ScenarioId = aggregate.ScenarioId;
        record.OrdersCompleted = aggregate.OrdersCompleted;
        record.OrdersFailed = aggregate.OrdersFailed + aggregate.OrdersCancelled;
        record.AverageDurationSeconds = aggregate.AverageDurationSeconds;
        record.MedianDurationSeconds = aggregate.MedianDurationSeconds;
        record.P95DurationSeconds = aggregate.P95DurationSeconds;
        record.P99DurationSeconds = aggregate.P99DurationSeconds;
        record.AverageWaitingSeconds = aggregate.AverageWaitingSeconds;
        record.MedianWaitingSeconds = aggregate.MedianWaitingSeconds;
        record.P95WaitingSeconds = aggregate.P95WaitingSeconds;
        record.P99WaitingSeconds = aggregate.P99WaitingSeconds;
        record.DistanceMeters = aggregate.DistanceMeters;
        record.Replans = aggregate.Replans;
        record.Conflicts = aggregate.Conflicts;
        record.ThroughputPerHour = aggregate.ThroughputPerHour;
        record.CreatedAt = now;
    }
}
