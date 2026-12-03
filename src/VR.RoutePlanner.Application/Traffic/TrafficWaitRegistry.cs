using System.Collections.Concurrent;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Ожидание робота: какой ресурс он просит и кто его держит.
/// </summary>
/// <param name="RobotId">Робот, которому отказано в резерве.</param>
/// <param name="ResourceId">Запрошенный ресурс; <c>null</c>, если отказ пришел от очереди направления без идентификатора.</param>
/// <param name="OwnerRobotId">Владелец ресурса; <c>null</c>, если отказ не назвал владельца.</param>
/// <param name="Since">Момент первого отказа: от него считается возраст ожидания.</param>
/// <param name="LastSeen">Момент последнего отказа: по нему ожидание признается живым.</param>
/// <param name="NodeId">
/// Узел, на котором робот стоял в момент отказа. Пока робот не сменил узел, ожидание живое,
/// даже если часть резервов ему уже выдали: он все равно стоит на месте.
/// </param>
public sealed record TrafficWait(
    string RobotId,
    Guid? ResourceId,
    string? OwnerRobotId,
    DateTimeOffset Since,
    DateTimeOffset LastSeen,
    string? NodeId = null);

/// <summary>
/// Реестр ожиданий трафика в памяти процесса. Наполняется диспетчером трафика на каждом отказе
/// резерва и очищается при выдаче резерва либо освобождении робота.
/// Нужен детектору блокировок: граф «кто кого ждет» строится только по живым ожиданиям.
/// </summary>
public interface ITrafficWaitRegistry
{
    /// <summary>
    /// Запоминает отказ роботу. Повторный отказ обновляет <c>LastSeen</c> и владельца,
    /// но не сдвигает начало ожидания.
    /// </summary>
    /// <param name="robotId">Робот, которому отказано.</param>
    /// <param name="resourceId">Запрошенный ресурс.</param>
    /// <param name="ownerRobotId">Владелец ресурса, если отказ его назвал.</param>
    /// <param name="at">Момент отказа.</param>
    /// <param name="nodeId">Узел, на котором робот стоит, или <c>null</c>, если неизвестен.</param>
    void NoteBlocked(string robotId, Guid? resourceId, string? ownerRobotId, DateTimeOffset at, string? nodeId = null);

    /// <summary>Снимает ожидание робота: резерв выдан, заказ закрыт либо робот отпущен.</summary>
    /// <param name="robotId">Серийный номер робота.</param>
    void Clear(string robotId);

    /// <summary>
    /// Подтверждает ожидание, пока робот стоит на том же узле: <c>state</c> приходит регулярно,
    /// поэтому запись не истекает, даже если новых отказов нет. Робот, который сдвинулся,
    /// ожидание не подтверждает, и оно снимается по возрасту.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="nodeId">Текущий узел робота.</param>
    /// <param name="at">Текущий момент.</param>
    void Touch(string robotId, string? nodeId, DateTimeOffset at);

    /// <summary>
    /// Снимает ожидание только если робот сдвинулся. Стоящий на том же узле робот остается
    /// в ожидании: иначе короткие отказы не набирают возраст и блокировка не детектируется.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="nodeId">Текущий узел робота или <c>null</c>, если неизвестен.</param>
    void ClearUnlessStuck(string robotId, string? nodeId);

    /// <summary>
    /// Снимок живых ожиданий. Записи, не подтвержденные дольше <paramref name="stale"/>,
    /// отбрасываются и удаляются из реестра.
    /// </summary>
    /// <param name="at">Текущий момент.</param>
    /// <param name="stale">Предельный возраст подтверждения.</param>
    /// <returns>Ожидания, которые еще актуальны.</returns>
    IReadOnlyList<TrafficWait> Snapshot(DateTimeOffset at, TimeSpan stale);
}

/// <summary>
/// Потокобезопасный реестр ожиданий трафика в памяти процесса.
/// </summary>
public sealed class TrafficWaitRegistry : ITrafficWaitRegistry
{
    private readonly ConcurrentDictionary<string, TrafficWait> _waits = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void NoteBlocked(
        string robotId,
        Guid? resourceId,
        string? ownerRobotId,
        DateTimeOffset at,
        string? nodeId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        _waits.AddOrUpdate(
            robotId,
            _ => new TrafficWait(robotId, resourceId, ownerRobotId, at, at, nodeId),
            (_, existing) => existing with
            {
                ResourceId = resourceId ?? existing.ResourceId,
                OwnerRobotId = ownerRobotId ?? existing.OwnerRobotId,
                LastSeen = at,
                NodeId = nodeId ?? existing.NodeId,
            });
    }

    /// <inheritdoc />
    public void Touch(string robotId, string? nodeId, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(robotId)
            || !_waits.TryGetValue(robotId, out var wait))
        {
            return;
        }

        if (wait.NodeId is not null
            && nodeId is not null
            && string.Equals(wait.NodeId, nodeId, StringComparison.Ordinal))
        {
            _waits[robotId] = wait with { LastSeen = at };
        }
    }

    /// <inheritdoc />
    public void ClearUnlessStuck(string robotId, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(robotId)
            || !_waits.TryGetValue(robotId, out var wait))
        {
            return;
        }

        // Робот не сменил узел: он все еще стоит там, где ему отказали, значит ожидание живое,
        // даже если часть резервов выдали. Иначе короткие циклы ожидания не набирают возраст
        // и детектор блокировок никогда не срабатывает.
        if (nodeId is not null
            && wait.NodeId is not null
            && string.Equals(wait.NodeId, nodeId, StringComparison.Ordinal))
        {
            return;
        }

        _waits.TryRemove(robotId, out _);
    }

    /// <inheritdoc />
    public void Clear(string robotId)
    {
        if (!string.IsNullOrWhiteSpace(robotId))
        {
            _waits.TryRemove(robotId, out _);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TrafficWait> Snapshot(DateTimeOffset at, TimeSpan stale)
    {
        var alive = new List<TrafficWait>(_waits.Count);

        foreach (var pair in _waits)
        {
            if (at - pair.Value.LastSeen > stale)
            {
                _waits.TryRemove(pair.Key, out _);
                continue;
            }

            alive.Add(pair.Value);
        }

        return alive;
    }
}
