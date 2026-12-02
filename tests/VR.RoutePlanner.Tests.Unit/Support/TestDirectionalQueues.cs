using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;

namespace VR.RoutePlanner.Tests.Unit.Support;

/// <summary>
/// Очередь направленных ресурсов для стендов, которым нужен только интерфейс этапа 6:
/// обработчику отмены задач и стендам диспетчера задач.
/// </summary>
internal static class TestDirectionalQueues
{
    /// <summary>Пустая очередь направлений с параметрами стенда.</summary>
    /// <returns>Новая очередь направления.</returns>
    public static DirectionalQueue Empty() =>
        new(new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options()));
}
