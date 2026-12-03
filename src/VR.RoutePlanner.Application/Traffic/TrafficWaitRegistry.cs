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
public sealed record TrafficWait(
    string RobotId,
    Guid? ResourceId,
    string? OwnerRobotId,
    DateTimeOffset Since,
    DateTimeOffset LastSeen);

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
    void NoteBlocked(string robotId, Guid? resourceId, string? ownerRobotId, DateTimeOffset at);

    /// <summary>Снимает ожидание робота: резерв выдан, заказ закрыт либо робот отпущен.</summary>
    /// <param name="robotId">Серийный номер робота.</param>
    void Clear(string robotId);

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
    public void NoteBlocked(string robotId, Guid? resourceId, string? ownerRobotId, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        _waits.AddOrUpdate(
            robotId,
            _ => new TrafficWait(robotId, resourceId, ownerRobotId, at, at),
            (_, existing) => existing with
            {
                ResourceId = resourceId ?? existing.ResourceId,
                OwnerRobotId = ownerRobotId ?? existing.OwnerRobotId,
                LastSeen = at,
            });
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
