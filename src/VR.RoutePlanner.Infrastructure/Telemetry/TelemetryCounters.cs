namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Снимок счетчиков телеметрии: сколько записей записано, потеряно и ждет в очереди.
/// Счетчики живут в памяти процесса и пишутся в журнал раз в минуту.
/// </summary>
/// <param name="Written">Записей сохранено в базе <c>vrp_telemetry</c>.</param>
/// <param name="Dropped">Записей потеряно: переполнение канала или ошибка базы.</param>
/// <param name="Queued">Записей в очереди на запись прямо сейчас.</param>
/// <param name="Batches">Пачек записано успешно.</param>
public readonly record struct TelemetryMetrics(long Written, long Dropped, int Queued, long Batches);

/// <summary>
/// Счетчики телеметрии процесса: записано, потеряно, в очереди, пачек. Нужны для строки журнала
/// раз в минуту и для тестов; наружу отдаются снимком <see cref="Snapshot"/>.
/// </summary>
public sealed class TelemetryCounters
{
    private long _written;
    private long _dropped;
    private long _batches;
    private int _queued;

    /// <summary>Учитывает записи, принятые в очередь.</summary>
    /// <param name="count">Сколько записей принято.</param>
    public void RecordEnqueued(int count)
    {
        Interlocked.Add(ref _queued, count);
    }

    /// <summary>Учитывает записи, забранные из очереди в пачку.</summary>
    /// <param name="count">Сколько записей забрано.</param>
    public void RecordDequeued(int count)
    {
        Interlocked.Add(ref _queued, -count);
    }

    /// <summary>Учитывает успешно записанную пачку.</summary>
    /// <param name="count">Сколько записей сохранено.</param>
    public void RecordWritten(int count)
    {
        Interlocked.Add(ref _written, count);
        Interlocked.Increment(ref _batches);
    }

    /// <summary>Учитывает потерянные записи: канал переполнен или база не ответила.</summary>
    /// <param name="count">Сколько записей потеряно.</param>
    public void RecordDropped(int count)
    {
        Interlocked.Add(ref _dropped, count);
    }

    /// <summary>Текущий снимок счетчиков.</summary>
    /// <returns>Записано, потеряно, в очереди, пачек.</returns>
    public TelemetryMetrics Snapshot() => new(
        Interlocked.Read(ref _written),
        Interlocked.Read(ref _dropped),
        Volatile.Read(ref _queued),
        Interlocked.Read(ref _batches));
}
