using System.Collections.Concurrent;

namespace VR.RoutePlanner.Application.Robots;

/// <summary>
/// Карантин робота после провала заказа.
///
/// Если заказ провален по причине, которая означает «робот стоит и не может двигаться»
/// (<c>PROGRESS_TIMEOUT</c>, <c>TRAFFIC_WAIT_TIMEOUT</c>, <c>TRAFFIC_DEADLOCK</c>), новый заказ
/// ему сразу выдавать нельзя: WMS повторит задачу, робот снова встанет на том же месте и снова
/// заблокирует соседей. Карантин снимается, когда робот сдвинулся с узла, где застрял, либо
/// по истечении <c>Routing:Order:QuarantineSeconds</c>.
/// </summary>
public sealed class RobotQuarantine
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Ставит робота в карантин.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="nodeId">Узел, на котором робот застрял; <c>null</c>, если он неизвестен.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="duration">Срок карантина.</param>
    public void Mark(string serialNumber, string? nodeId, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        _entries[serialNumber] = new Entry(nodeId, now + duration, now);
    }

    /// <summary>
    /// Проверяет, снят ли робот с выдачи заказов.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns><c>true</c>, если заказ выдавать нельзя.</returns>
    public bool IsQuarantined(string serialNumber, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(serialNumber)
            || !_entries.TryGetValue(serialNumber, out var entry))
        {
            return false;
        }

        if (now >= entry.Until)
        {
            _entries.TryRemove(serialNumber, out _);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Снимает карантин: робот сдвинулся или оператор разобрал ситуацию.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    public void Clear(string serialNumber)
    {
        if (!string.IsNullOrWhiteSpace(serialNumber))
        {
            _entries.TryRemove(serialNumber, out _);
        }
    }

    /// <summary>
    /// Снимает карантин, если робот ушел с узла, на котором застрял.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="nodeId">Текущий узел из состояния робота.</param>
    /// <returns><c>true</c>, если карантин снят.</returns>
    public bool ClearIfMoved(string serialNumber, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(serialNumber)
            || !_entries.TryGetValue(serialNumber, out var entry))
        {
            return false;
        }

        if (entry.NodeId is null || nodeId is null
            || string.Equals(entry.NodeId, nodeId, StringComparison.Ordinal))
        {
            return false;
        }

        _entries.TryRemove(serialNumber, out _);
        return true;
    }

    /// <summary>Запись карантина: узел, срок и момент постановки.</summary>
    /// <param name="NodeId">Узел, на котором робот застрял.</param>
    /// <param name="Until">Момент снятия карантина по времени.</param>
    /// <param name="Since">Момент постановки.</param>
    private sealed record Entry(string? NodeId, DateTimeOffset Until, DateTimeOffset Since);
}
