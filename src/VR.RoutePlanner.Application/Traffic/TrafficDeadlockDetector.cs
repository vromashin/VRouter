using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Цикл ожидания: роботы по кругу держат ресурсы друг друга, поэтому никто не может двинуться.
/// </summary>
/// <param name="Robots">Участники цикла в порядке ожидания: первый ждет второго, последний ждет первого.</param>
public sealed record TrafficDeadlockCycle(IReadOnlyList<string> Robots)
{
    /// <summary>Ключ цикла для отслеживания его устойчивости: участники без учета порядка.</summary>
    public string Key => string.Join('|', Robots.OrderBy(robot => robot, StringComparer.Ordinal));
}

/// <summary>
/// Детектор блокировок трафика: строит граф ожиданий по реестру отказов и активным резервам.
///
/// Ребро графа «робот A ждет робота B» ставится, если A получил отказ на ресурсе, который
/// сейчас держит B. Цикл в таком графе означает взаимную блокировку живых роботов: каждый
/// готов ехать, но дорогу держит следующий по кругу.
/// </summary>
public static class TrafficDeadlockDetector
{
    /// <summary>
    /// Находит циклы ожидания.
    /// </summary>
    /// <param name="waits">Живые ожидания из <see cref="ITrafficWaitRegistry"/>.</param>
    /// <param name="reservations">Активные резервы: по ним определяется владелец ресурса.</param>
    /// <returns>Циклы ожидания; пустой список, если взаимных ожиданий нет.</returns>
    public static IReadOnlyList<TrafficDeadlockCycle> Find(
        IReadOnlyList<TrafficWait> waits,
        IReadOnlyList<ActiveReservation> reservations)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(reservations);

        // Владельцы ресурсов: у одного ресурса в активных статусах не больше одного владельца.
        var owners = reservations
            .GroupBy(reservation => reservation.ResourceId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(reservation => reservation.StartTime).First().RobotId);

        // Ожидание сводится к паре «робот, кто держит его ресурс». Владелец берется из текущих
        // резервов: сохраненный при отказе владелец мог уже уехать, и опираться на него нельзя -
        // иначе снятая блокировка выглядела бы живой.
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var wait in waits)
        {
            string? owner = null;
            if (wait.ResourceId is { } resourceId && owners.TryGetValue(resourceId, out var current))
            {
                owner = current;
            }
            else if (wait.OwnerRobotId is { } stored)
            {
                owner = stored;
            }

            if (string.IsNullOrWhiteSpace(owner)
                || string.Equals(owner, wait.RobotId, StringComparison.Ordinal))
            {
                continue;
            }

            next[wait.RobotId] = owner;
        }

        var cycles = new List<TrafficDeadlockCycle>();
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 в обходе, 2 пройден

        foreach (var start in next.Keys.OrderBy(robot => robot, StringComparer.Ordinal))
        {
            if (state.ContainsKey(start))
            {
                continue;
            }

            var path = new List<string>();
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            var current = start;

            while (true)
            {
                if (state.TryGetValue(current, out var done))
                {
                    if (done == 1 && index.TryGetValue(current, out var from))
                    {
                        cycles.Add(new TrafficDeadlockCycle(path.Skip(from).ToList()));
                    }

                    break;
                }

                if (!next.TryGetValue(current, out var owner))
                {
                    break;
                }

                state[current] = 1;
                index[current] = path.Count;
                path.Add(current);
                current = owner;
            }

            foreach (var robot in path)
            {
                state[robot] = 2;
            }
        }

        return cycles;
    }

    /// <summary>
    /// Держит ли робот реберный ресурс, то есть находится ли он на проезде.
    /// От этого зависит, можно ли разбирать блокировку снятием резервов: на узле робот стоит
    /// на месте, а в ребре он может быть посередине коридора.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="reservations">Активные резервы.</param>
    /// <returns><c>true</c>, если у робота есть активный резерв ребра.</returns>
    public static bool HoldsEdge(string robotId, IReadOnlyList<ActiveReservation> reservations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);
        ArgumentNullException.ThrowIfNull(reservations);

        return reservations.Any(reservation =>
            string.Equals(reservation.RobotId, robotId, StringComparison.Ordinal)
            && reservation.Kind != TrafficResourceKind.EXCLUSIVE);
    }
}
