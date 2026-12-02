using VR.RoutePlanner.Application.Tasks;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Данные приоритета задачи для очереди направленного ресурса: источник, бизнес-приоритет
/// и признак <c>isHighestPriority</c> передаются вызывающим явно, а не угадываются по
/// префиксу <c>OrderId</c>. <see cref="TaskKey"/> — ключ задачи в очереди задач: по нему
/// отмена снимает робота из очереди направления.
/// </summary>
/// <param name="Source">Источник задачи: WMS, оператор или автопереезд.</param>
/// <param name="BusinessPriority">Приоритет задачи WMS: меньшее число важнее.</param>
/// <param name="IsHighestPriority">Признак высшего приоритета из payload задачи WMS.</param>
/// <param name="CreatedAt">Момент создания задачи у источника: возраст дает <c>P_deadline</c>.</param>
/// <param name="TaskKey">Ключ задачи в очереди задач; <c>null</c>, если задача вне очереди.</param>
public sealed record TrafficTaskPriority(
    RobotTaskSource Source,
    int BusinessPriority = 0,
    bool IsHighestPriority = false,
    DateTimeOffset? CreatedAt = null,
    string? TaskKey = null)
{
    /// <summary>Операторский запрос: база приоритета оператора (О-1).</summary>
    /// <param name="taskKey">Ключ задачи в очереди задач.</param>
    /// <returns>Приоритет операторского запроса.</returns>
    public static TrafficTaskPriority Operator(string? taskKey = null) =>
        new(RobotTaskSource.Operator, TaskKey: taskKey);

    /// <summary>Автопереезд на зарядку или в парковку: база приоритета автопереездов (О-1).</summary>
    /// <returns>Приоритет автопереезда.</returns>
    public static TrafficTaskPriority Auto() => new(RobotTaskSource.Auto);

    /// <summary>Задача WMS с приоритетом из payload.</summary>
    /// <param name="businessPriority">Приоритет из payload: меньшее число важнее.</param>
    /// <param name="isHighestPriority">Признак <c>isHighestPriority</c> из payload.</param>
    /// <param name="createdAt">Момент создания задачи у источника.</param>
    /// <param name="taskKey">Ключ задачи в очереди задач.</param>
    /// <returns>Приоритет задачи WMS.</returns>
    public static TrafficTaskPriority Wms(
        int businessPriority,
        bool isHighestPriority,
        DateTimeOffset? createdAt = null,
        string? taskKey = null) =>
        new(RobotTaskSource.Wms, businessPriority, isHighestPriority, createdAt, taskKey);
}
