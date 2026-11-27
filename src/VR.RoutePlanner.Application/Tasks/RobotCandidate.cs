namespace VR.RoutePlanner.Application.Tasks;

/// <summary>
/// Кандидат на исполнение задачи робота (О-12): робот на связи без активного заказа.
/// </summary>
/// <param name="SerialNumber">Серийный номер робота.</param>
/// <param name="X">Координата X, метры; <c>null</c>, если позиция неизвестна.</param>
/// <param name="Y">Координата Y, метры; <c>null</c>, если позиция неизвестна.</param>
/// <param name="HasLoad">Робот везет груз.</param>
public sealed record RobotCandidate(string SerialNumber, double? X, double? Y, bool HasLoad);

/// <summary>
/// Выбор робота под задачу (О-12) в простейшем виде, готовом к нескольким роботам:
/// ближайший к узлу первого действия по квадрату расстояния, тай-брейк по серийному номеру.
/// </summary>
public static class RobotCandidateSelector
{
    /// <summary>
    /// Выбирает робота под задачу.
    /// </summary>
    /// <param name="candidates">Свободные роботы на связи.</param>
    /// <param name="targetX">Координата X узла первого действия; <c>null</c>, если узел неизвестен.</param>
    /// <param name="targetY">Координата Y узла первого действия; <c>null</c>, если узел неизвестен.</param>
    /// <param name="requiresEmpty">
    /// Задача требует порожнего робота: у задачи несколько действий, груженый робот не подходит.
    /// </param>
    /// <returns>Выбранный робот либо <c>null</c>, если подходящих нет.</returns>
    public static RobotCandidate? Select(
        IReadOnlyList<RobotCandidate> candidates,
        double? targetX,
        double? targetY,
        bool requiresEmpty)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        RobotCandidate? best = null;
        var bestDistance = double.PositiveInfinity;

        foreach (var candidate in candidates)
        {
            if (requiresEmpty && candidate.HasLoad)
            {
                continue;
            }

            var distance = DistanceSquared(candidate, targetX, targetY);
            if (best is null
                || distance < bestDistance
                || (distance == bestDistance
                    && string.CompareOrdinal(candidate.SerialNumber, best.SerialNumber) < 0))
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>
    /// Квадрат расстояния до узла: неизвестная позиция робота или узла не делает робота ближайшим.
    /// </summary>
    private static double DistanceSquared(RobotCandidate candidate, double? targetX, double? targetY)
    {
        if (candidate.X is not { } x || candidate.Y is not { } y || targetX is not { } tx || targetY is not { } ty)
        {
            return double.PositiveInfinity;
        }

        var dx = x - tx;
        var dy = y - ty;
        return (dx * dx) + (dy * dy);
    }
}
