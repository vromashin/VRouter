using System.Collections.Concurrent;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Посчитанные времена маршрута по роботу: окна ресурсов для резервирования.
/// Живет в памяти процесса, потому что формат плана и схема БД на этапе 4 не меняются.
/// </summary>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="OrderId">Заказ, к которому относится расчет.</param>
/// <param name="MapVersionId">Версия карты расчета.</param>
/// <param name="Timeline">Времена ресурсов маршрута.</param>
/// <param name="StoredAt">Когда расчет положен в кэш.</param>
public sealed record SegmentTimelineEntry(
    string RobotId,
    string OrderId,
    Guid MapVersionId,
    RouteTimeline Timeline,
    DateTimeOffset StoredAt);

/// <summary>
/// Кэш посчитанных времен маршрута: диспетчер трафика берет из него окна ресурсов,
/// когда <c>Routing:Segments:Enabled</c> включен.
/// </summary>
public interface ISegmentTimelineCache
{
    /// <summary>Кладет расчет по роботу, заменяя предыдущий.</summary>
    /// <param name="entry">Расчет маршрута.</param>
    void Store(SegmentTimelineEntry entry);

    /// <summary>Берет расчет по роботу.</summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="entry">Расчет маршрута, если он есть.</param>
    /// <returns><c>true</c>, если расчет найден.</returns>
    bool TryGet(string robotId, out SegmentTimelineEntry entry);

    /// <summary>Снимает расчет по роботу: заказ завершен или отменен.</summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <returns><c>true</c>, если расчет был и удален.</returns>
    bool Remove(string robotId);
}

/// <summary>
/// Кэш времен маршрута в памяти процесса: по одному расчету на робота.
/// </summary>
public sealed class SegmentTimelineCache : ISegmentTimelineCache
{
    private readonly ConcurrentDictionary<string, SegmentTimelineEntry> _entries =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void Store(SegmentTimelineEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.RobotId);

        _entries[entry.RobotId] = entry;
    }

    /// <inheritdoc />
    public bool TryGet(string robotId, out SegmentTimelineEntry entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        return _entries.TryGetValue(robotId, out entry!);
    }

    /// <inheritdoc />
    public bool Remove(string robotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        return _entries.TryRemove(robotId, out _);
    }
}
