using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Infrastructure.Kafka;

namespace VR.RoutePlanner.Infrastructure.Tasks;

/// <summary>Элемент снимка очереди: как задача стоит в порядке выдачи.</summary>
/// <param name="Position">Позиция в порядке выдачи, начиная с 1.</param>
/// <param name="Source">Источник запроса.</param>
/// <param name="Key">Ключ дедупликации элемента.</param>
/// <param name="Priority">Приоритет от источника: меньшее число важнее.</param>
/// <param name="IsHighestPriority">Флаг высшего приоритета.</param>
/// <param name="EnqueuedAt">Момент постановки в очередь.</param>
/// <param name="WaitedSeconds">Сколько задача ждет робота, секунды.</param>
/// <param name="Target">Целевой узел запроса либо <c>null</c>.</param>
public sealed record TaskQueueItemView(
    int Position,
    string Source,
    string Key,
    int Priority,
    bool IsHighestPriority,
    DateTimeOffset EnqueuedAt,
    double WaitedSeconds,
    string? Target);

/// <summary>Исполняемая задача: какой робот что ведет.</summary>
/// <param name="SerialNumber">Серийный номер робота.</param>
/// <param name="TaskId">Идентификатор задачи WMS.</param>
/// <param name="OrderId">Заказ задачи либо <c>null</c>, пока он не создан.</param>
/// <param name="State">Состояние задачи.</param>
/// <param name="StartedAt">Момент выдачи задачи роботу.</param>
/// <param name="ElapsedSeconds">Сколько задача исполняется, секунды.</param>
public sealed record TaskQueueRobotView(
    string SerialNumber,
    string TaskId,
    string? OrderId,
    string State,
    DateTimeOffset StartedAt,
    double ElapsedSeconds);

/// <summary>Снимок очереди задач робота для админки (О-8).</summary>
/// <param name="Count">Размер очереди.</param>
/// <param name="Queue">Задачи в порядке выдачи.</param>
/// <param name="Robots">Задачи, исполняемые прямо сейчас, по роботам.</param>
public sealed record TaskQueueSnapshotView(
    int Count,
    IReadOnlyList<TaskQueueItemView> Queue,
    IReadOnlyList<TaskQueueRobotView> Robots);

/// <summary>
/// Сборка снимка очереди задач робота: <c>GET /api/tasks/queue</c> в процессе Api и
/// HTTP-прослушиватель в процессе Workers отдают один и тот же JSON (О-8).
/// </summary>
public static class TaskQueueSnapshot
{
    /// <summary>Путь, по которому снимок отдает прослушиватель в процессе Workers.</summary>
    public const string Path = "/queue";

    /// <summary>Собирает снимок: очередь в порядке выдачи плюс исполняемые задачи по роботам.</summary>
    /// <param name="queue">Очередь задач робота.</param>
    /// <param name="registry">Реестр диспетчера.</param>
    /// <param name="now">Момент снимка.</param>
    /// <returns>Снимок в том виде, в котором он уходит в ответ.</returns>
    public static TaskQueueSnapshotView Build(RobotTaskQueue queue, RobotTaskRegistry registry, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(registry);

        var items = queue
            .Snapshot(now)
            .Select((item, index) => new TaskQueueItemView(
                index + 1,
                item.Source.ToString(),
                item.Key,
                item.Priority,
                item.IsHighestPriority,
                item.EnqueuedAt,
                Math.Max(0, (now - item.EnqueuedAt).TotalSeconds),
                TargetOf(item)))
            .ToList();

        var robots = registry
            .Running()
            .Select(run => new TaskQueueRobotView(
                run.SerialNumber,
                run.TaskId,
                run.OrderId,
                run.State.ToString(),
                run.StartedAt,
                Math.Max(0, (now - run.StartedAt).TotalSeconds)))
            .ToList();

        return new TaskQueueSnapshotView(items.Count, items, robots);
    }

    /// <summary>
    /// Целевой узел элемента: у операторских запросов он из ключа, у задач WMS — первый узел
    /// действий. Задача WMS без разобранной нагрузки узла не имеет.
    /// </summary>
    private static string? TargetOf(RobotTaskQueueItem item) => item.Payload switch
    {
        OperatorTaskRequest request => request.TargetNodeId,
        WmsTask task when task.Actions.Count > 0 => task.Actions[0].Location,
        _ => item.Target,
    };
}