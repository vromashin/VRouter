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
///
/// Ожидание эвакуации (<see cref="MarkPendingEvacuation"/>) тоже держит бизнес-заказы, но
/// разрешает штатный заказ-эвакуацию: подтвержденный карантин навешивается после прибытия
/// на стоянку (<see cref="ConfirmPending"/>). Неопределенность переводит робота сразу в
/// подтвержденный карантин.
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

        _entries[serialNumber] = new Entry(nodeId, now + duration, now, PendingEvacuation: false);
    }

    /// <summary>
    /// Ставит робота в ожидание безопасной эвакуации после terminal-провала: бизнес-заказы
    /// запрещены, штатный заказ-эвакуация разрешен, подтвержденный карантин навешивается
    /// после подтвержденного прибытия на стоянку.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="nodeId">Узел, на котором робот застрял.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="duration">Срок карантина после подтверждения прибытия либо до истечения.</param>
    public void MarkPendingEvacuation(string serialNumber, string? nodeId, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        _entries[serialNumber] = new Entry(nodeId, now + duration, now, PendingEvacuation: true);
    }

    /// <summary>
    /// Проверяет, снят ли робот с выдачи заказов (подтвержденный карантин либо ожидание эвакуации).
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns><c>true</c>, если обычный заказ выдавать нельзя.</returns>
    public bool IsQuarantined(string serialNumber, DateTimeOffset now) =>
        TryGetLive(serialNumber, now, out _);

    /// <summary>Проверяет подтвержденный карантин: он запрещает и эвакуацию.</summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns><c>true</c>, если робот на подтвержденном карантине.</returns>
    public bool IsHardQuarantined(string serialNumber, DateTimeOffset now) =>
        TryGetLive(serialNumber, now, out var entry) && !entry!.PendingEvacuation;

    /// <summary>Проверяет ожидание безопасной эвакуации после terminal-провала.</summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns><c>true</c>, если робот ожидает эвакуации до применения карантина.</returns>
    public bool IsPendingEvacuation(string serialNumber, DateTimeOffset now) =>
        TryGetLive(serialNumber, now, out var entry) && entry!.PendingEvacuation;

    /// <summary>
    /// Навешивает подтвержденный карантин после подтвержденного прибытия эвакуации.
    /// Если робот был в ожидании эвакуации, срок отсчитывается заново от узла прибытия.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="nodeId">Узел прибытия.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="duration">Срок карантина.</param>
    /// <returns><c>true</c>, если ожидание эвакуации подтверждено.</returns>
    public bool ConfirmPending(string serialNumber, string? nodeId, DateTimeOffset now, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(serialNumber)
            || !_entries.TryGetValue(serialNumber, out var entry)
            || !entry.PendingEvacuation)
        {
            return false;
        }

        _entries[serialNumber] = new Entry(nodeId ?? entry.NodeId, now + duration, entry.Since, PendingEvacuation: false);
        return true;
    }

    /// <summary>
    /// Переводит ожидание эвакуации в подтвержденный карантин при неопределенности
    /// (груз, ошибка, устаревшее состояние, неопределенная публикация).
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="duration">Срок карантина.</param>
    /// <returns><c>true</c>, если робот был в ожидании эвакуации.</returns>
    public bool PromotePendingToHard(string serialNumber, DateTimeOffset now, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(serialNumber)
            || !_entries.TryGetValue(serialNumber, out var entry)
            || !entry.PendingEvacuation)
        {
            return false;
        }

        _entries[serialNumber] = new Entry(entry.NodeId, now + duration, entry.Since, PendingEvacuation: false);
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
    /// Снимает подтвержденный карантин, если робот ушел с узла, на котором застрял.
    /// Ожидание эвакуации не снимается движением: оно подтверждается только прибытием
    /// либо переводится в карантин при неопределенности.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="nodeId">Текущий узел из состояния робота.</param>
    /// <returns><c>true</c>, если карантин снят.</returns>
    public bool ClearIfMoved(string serialNumber, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(serialNumber)
            || !_entries.TryGetValue(serialNumber, out var entry)
            || entry.PendingEvacuation)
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

    private bool TryGetLive(string serialNumber, DateTimeOffset now, out Entry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(serialNumber)
            || !_entries.TryGetValue(serialNumber, out var found))
        {
            return false;
        }

        if (now >= found.Until)
        {
            _entries.TryRemove(serialNumber, out _);
            return false;
        }

        entry = found;
        return true;
    }

    /// <summary>Запись карантина: узел, срок и момент постановки.</summary>
    /// <param name="NodeId">Узел, на котором робот застрял.</param>
    /// <param name="Until">Момент снятия карантина по времени.</param>
    /// <param name="Since">Момент постановки.</param>
    /// <param name="PendingEvacuation">Карантин ожидает подтверждения прибытия эвакуации.</param>
    private sealed record Entry(string? NodeId, DateTimeOffset Until, DateTimeOffset Since, bool PendingEvacuation);
}
