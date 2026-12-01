using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Graph;

namespace VR.RoutePlanner.Application.Tasks;

/// <summary>
/// Пороги заряда для робота, стоящего в парковке или на зарядной станции (О-14). Робот
/// в парковке с зарядом ниже <c>LowerLimit</c> задачу не получает: его забирает автозарядка.
/// Робот на станции получает задачу только с зарядом не ниже <c>TargetLimit</c>. На любом
/// другом узле заряд на выбор робота не влияет.
/// </summary>
public static class RobotChargePolicy
{
    /// <summary>
    /// Годится ли робот в исполнители задачи WMS по узлу, на котором он стоит, и заряду (О-14).
    /// </summary>
    /// <param name="nodeType">Тип узла под роботом: <c>PARKING</c>, <c>CHARGING</c> либо <c>null</c>, если узел неизвестен.</param>
    /// <param name="batteryCharge">Заряд робота, проценты.</param>
    /// <param name="lowerLimit">Порог низкого заряда <c>Routing:Charging:LowerLimit</c>.</param>
    /// <param name="targetLimit">Порог завершения заряда <c>Routing:Charging:TargetLimit</c>.</param>
    /// <returns><c>true</c>, если задачу роботу выдавать можно.</returns>
    public static bool CanReceiveTask(
        string? nodeType,
        double batteryCharge,
        double lowerLimit,
        double targetLimit)
    {
        if (string.Equals(nodeType, RelocationNodeTypes.Parking, StringComparison.Ordinal))
        {
            return batteryCharge >= lowerLimit;
        }

        if (string.Equals(nodeType, RelocationNodeTypes.Charging, StringComparison.Ordinal))
        {
            return batteryCharge >= targetLimit;
        }

        return true;
    }

    /// <summary>
    /// Стоит ли робот на зарядке: признак заряда из <c>state</c> либо узел <c>CHARGING</c>.
    /// Перед выдачей задачи такому роботу отправляется <c>stopCharging</c> (О-14).
    /// </summary>
    /// <param name="nodeType">Тип узла под роботом либо <c>null</c>, если узел неизвестен.</param>
    /// <param name="charging">Признак заряда из состояния робота.</param>
    /// <returns><c>true</c>, если робот заряжается.</returns>
    public static bool IsOnCharging(string? nodeType, bool charging) =>
        charging || string.Equals(nodeType, RelocationNodeTypes.Charging, StringComparison.Ordinal);

    /// <summary>
    /// Тип узла по идентификатору узла и графу карты; <c>null</c>, если графа или узла нет.
    /// </summary>
    /// <param name="graph">Граф карты либо <c>null</c>, если карта недоступна.</param>
    /// <param name="nodeId">Идентификатор узла, например <c>LastNodeId</c> робота.</param>
    /// <returns>Тип узла либо <c>null</c>.</returns>
    public static string? NodeTypeOf(WarehouseGraph? graph, string? nodeId)
    {
        if (graph is null || string.IsNullOrWhiteSpace(nodeId))
        {
            return null;
        }

        foreach (var node in graph.Nodes.Values)
        {
            if (string.Equals(node.NodeId, nodeId, StringComparison.Ordinal))
            {
                return node.NodeType;
            }
        }

        return null;
    }
}
