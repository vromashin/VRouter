namespace VR.RoutePlanner.Application.Tasks;

/// <summary>Источник запроса, попавшего в очередь задач робота (О-1).</summary>
public enum RobotTaskSource
{
    /// <summary>Оператор: <c>POST api/Order/move-to-node</c>, <c>move-to-charge</c>, <c>move-to-parking</c>, <c>POST api/Agv/order</c>.</summary>
    Operator = 0,

    /// <summary>Автопереезд на зарядку и в парковку из фонового сервиса.</summary>
    Auto = 1,

    /// <summary>Задача WMS из Kafka <c>simple-tasks</c>.</summary>
    Wms = 2,
}

/// <summary>Вид запроса к роботу: определяет ветку исполнения после выдачи из очереди.</summary>
public enum RobotTaskKind
{
    /// <summary>Перемещение в заданный узел.</summary>
    MoveToNode = 0,

    /// <summary>Перемещение на узел <c>CHARGING</c>.</summary>
    MoveToCharge = 1,

    /// <summary>Перемещение на узел <c>PARKING</c>.</summary>
    MoveToParking = 2,

    /// <summary>Задача WMS с цепочкой действий подбора и выгрузки.</summary>
    WmsTask = 3,
}

/// <summary>
/// Элемент очереди задач робота: ключ дедупликации (О-3), источник и вид запроса, приоритет
/// из О-1, время создания у источника и время постановки в очередь для защиты от голодания (О-4).
/// </summary>
/// <param name="Key">Ключ дедупликации: повтор с тем же ключом не ставится второй раз.</param>
/// <param name="Source">Источник запроса.</param>
/// <param name="Kind">Вид запроса.</param>
/// <param name="Priority">Числовой приоритет от источника: меньшее число важнее.</param>
/// <param name="CreatedAt">Момент создания у источника: третий ключ порядка (О-2).</param>
public sealed record RobotTaskQueueItem(
    string Key,
    RobotTaskSource Source,
    RobotTaskKind Kind,
    int Priority,
    DateTimeOffset CreatedAt)
{
    /// <summary>Базовый приоритет операторских запросов (О-1).</summary>
    public const int OperatorPriority = -100;

    /// <summary>Базовый приоритет автопереездов на зарядку и в парковку (О-1).</summary>
    public const int AutoPriority = -50;

    /// <summary>Базовый приоритет задач WMS, если в payload приоритет не задан (О-1).</summary>
    public const int WmsPriority = 0;

    /// <summary>Серийный номер робота; <c>null</c> у задач WMS: робота выбирает диспетчер.</summary>
    public string? SerialNumber { get; init; }

    /// <summary>Целевой узел запроса: часть ключа операторских запросов; у авто-переездов пуст.</summary>
    public string? Target { get; init; }

    /// <summary>Флаг payload <c>isHighestPriority</c>: задача выше всех независимо от числа (О-1).</summary>
    public bool IsHighestPriority { get; init; }

    /// <summary>Момент постановки в очередь; заполняет очередь при приеме.</summary>
    public DateTimeOffset EnqueuedAt { get; init; }

    /// <summary>Порядковый номер постановки в очередь; заполняет очередь при приеме.</summary>
    public long Sequence { get; init; }

    /// <summary>Полезная нагрузка запроса: разобранная задача WMS, параметры переезда и подобное.</summary>
    public object? Payload { get; init; }

    /// <summary>
    /// Ключ дедупликации задачи WMS: по нему задача стоит в очереди и снимается отменой (О-3, О-10).
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>Ключ элемента очереди.</returns>
    public static string WmsKey(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        return $"wms:{taskId}";
    }

    /// <summary>
    /// Задача WMS: ключ дедупликации — <c>TaskId</c> (О-3), робот не задан, приоритет из payload.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <param name="createdAt">Момент создания задачи у источника.</param>
    /// <param name="priority">Приоритет из payload; по умолчанию <see cref="WmsPriority"/>.</param>
    /// <param name="isHighestPriority">Признак высшего приоритета из payload.</param>
    /// <param name="payload">Разобранная задача WMS.</param>
    /// <returns>Элемент очереди.</returns>
    public static RobotTaskQueueItem Wms(
        string taskId,
        DateTimeOffset createdAt,
        int priority = WmsPriority,
        bool isHighestPriority = false,
        object? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        return new RobotTaskQueueItem(
            WmsKey(taskId),
            RobotTaskSource.Wms,
            RobotTaskKind.WmsTask,
            priority,
            createdAt)
        {
            IsHighestPriority = isHighestPriority,
            Payload = payload,
        };
    }

    /// <summary>
    /// Операторский запрос: ключ дедупликации <c>(Serial, Kind, Target)</c> (О-3),
    /// приоритет <see cref="OperatorPriority"/>.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="kind">Вид запроса.</param>
    /// <param name="target">Целевой узел либо <c>null</c>, если узел выбирает сервис.</param>
    /// <param name="createdAt">Момент создания запроса.</param>
    /// <param name="payload">Параметры запроса.</param>
    /// <returns>Элемент очереди.</returns>
    public static RobotTaskQueueItem Operator(
        string serialNumber,
        RobotTaskKind kind,
        string? target,
        DateTimeOffset createdAt,
        object? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        var normalizedTarget = string.IsNullOrWhiteSpace(target) ? "any" : target;
        return new RobotTaskQueueItem(
            $"operator:{serialNumber}:{kind}:{normalizedTarget}",
            RobotTaskSource.Operator,
            kind,
            OperatorPriority,
            createdAt)
        {
            SerialNumber = serialNumber,
            Target = target,
            Payload = payload,
        };
    }

    /// <summary>
    /// Автопереезд на зарядку или в парковку: ключ дедупликации <c>(Serial, Kind)</c> (О-3),
    /// приоритет <see cref="AutoPriority"/>.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="kind">Вид автопереезда: <see cref="RobotTaskKind.MoveToCharge"/> или <see cref="RobotTaskKind.MoveToParking"/>.</param>
    /// <param name="createdAt">Момент создания запроса.</param>
    /// <param name="payload">Параметры переезда.</param>
    /// <returns>Элемент очереди.</returns>
    public static RobotTaskQueueItem Auto(
        string serialNumber,
        RobotTaskKind kind,
        DateTimeOffset createdAt,
        object? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        return new RobotTaskQueueItem(
            $"auto:{serialNumber}:{kind}",
            RobotTaskSource.Auto,
            kind,
            AutoPriority,
            createdAt)
        {
            SerialNumber = serialNumber,
            Payload = payload,
        };
    }
}
