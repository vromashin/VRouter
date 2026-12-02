namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Постановка записей телеметрии в очередь фонового писателя. Вызывающий код не ждет записи
/// в базу: при переполнении канала запись отбрасывается, а метод возвращает <c>false</c>.
/// Исключения не бросаются никогда, чтобы телеметрия не мешала управлению роботами.
/// </summary>
public interface ITelemetrySink
{
    /// <summary>Ставит в очередь заказ с плановыми и фактическими показателями.</summary>
    /// <param name="record">Строка таблицы <c>vrt_TelemetryOrder</c>.</param>
    /// <returns><c>true</c>, если запись принята в очередь.</returns>
    bool EnqueueOrder(TelemetryOrderRecord record);

    /// <summary>Ставит в очередь участок заказа.</summary>
    /// <param name="record">Строка таблицы <c>vrt_TelemetrySegment</c>.</param>
    /// <returns><c>true</c>, если запись принята в очередь.</returns>
    bool EnqueueSegment(TelemetrySegmentRecord record);

    /// <summary>Ставит в очередь рассмотренный вариант маршрута.</summary>
    /// <param name="record">Строка таблицы <c>vrt_TelemetryAlternative</c>.</param>
    /// <returns><c>true</c>, если запись принята в очередь.</returns>
    bool EnqueueAlternative(TelemetryAlternativeRecord record);

    /// <summary>Ставит в очередь снимок состояния склада на расчет маршрута.</summary>
    /// <param name="record">Строка таблицы <c>vrt_TelemetrySnapshot</c>.</param>
    /// <returns><c>true</c>, если запись принята в очередь.</returns>
    bool EnqueueSnapshot(TelemetrySnapshotRecord record);

    /// <summary>Ставит в очередь сценарий прогона.</summary>
    /// <param name="record">Строка таблицы <c>vrt_TelemetryScenario</c>.</param>
    /// <returns><c>true</c>, если запись принята в очередь.</returns>
    bool EnqueueScenario(TelemetryScenarioRecord record);
}

/// <summary>
/// Заглушка выключенной телеметрии: строка подключения пуста, писателя нет,
/// записи не принимаются и нигде не копятся, ошибок нет.
/// </summary>
public sealed class NullTelemetrySink : ITelemetrySink
{
    /// <inheritdoc />
    public bool EnqueueOrder(TelemetryOrderRecord record) => false;

    /// <inheritdoc />
    public bool EnqueueSegment(TelemetrySegmentRecord record) => false;

    /// <inheritdoc />
    public bool EnqueueAlternative(TelemetryAlternativeRecord record) => false;

    /// <inheritdoc />
    public bool EnqueueSnapshot(TelemetrySnapshotRecord record) => false;

    /// <inheritdoc />
    public bool EnqueueScenario(TelemetryScenarioRecord record) => false;
}
