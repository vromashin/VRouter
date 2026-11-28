namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>Настройки Kafka для чтения задач WMS и публикации событий.</summary>
public sealed class KafkaOptions
{
    public const string SectionName = "Routing:Kafka";

    /// <summary>Включает чтение задач и публикацию событий.</summary>
    public bool Enabled { get; set; }

    /// <summary>Адрес брокера, например <c>127.0.0.1:9092</c>.</summary>
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";

    /// <summary>Группа консьюмера задач.</summary>
    public string GroupId { get; set; } = "vrp-fleet";

    /// <summary>Топик задач от WMS.</summary>
    public string TasksTopic { get; set; } = "simple-tasks";

    /// <summary>С чего читать при первом запуске группы: <c>Latest</c> или <c>Earliest</c>.</summary>
    public string AutoOffsetReset { get; set; } = "Latest";

    /// <summary>Топик событий выполнения задач.</summary>
    public string EventsTopic { get; set; } = "tasks-events";

    /// <summary>
    /// Группа консьюмера событий задач: по ней читается отмена (О-10). Отдельная от
    /// <see cref="GroupId"/>, чтобы отмена не делила партиции с чтением задач WMS.
    /// </summary>
    public string CancellationGroupId { get; set; } = "vrp-fleet-cancel";

    /// <summary>
    /// Предельный возраст сообщения <c>state</c> робота, секунды: заряд и узел для выдачи задачи
    /// берутся из свежего состояния. Более старое состояние заменяется строкой <c>Agvs</c> (О-14).
    /// </summary>
    public int StateFreshSeconds { get; set; } = 20;

    /// <summary>
    /// Сколько секунд ждать освобождения робота перед публикацией заказа, прежде чем
    /// вернуть задачу в очередь. Робот сразу после завершения предыдущего заказа ещё
    /// несколько секунд занят, и без ожидания первый заказ нового задания отклоняется.
    /// </summary>
    public int RobotBusyWaitSeconds { get; set; } = 30;
}
