namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Статусы инцидента эвакуации в таблице <c>vrt_EvacuationIncident</c>.
/// </summary>
public static class EvacuationIncidentStatuses
{
    /// <summary>Цикл найден, попытки еще не выдавались либо пауза истекла.</summary>
    public const string Open = "OPEN";

    /// <summary>Заказ-эвакуация выдан, робот едет к стоянке.</summary>
    public const string Ordered = "ORDERED";

    /// <summary>Робот подтвержден на цели, стоянка цели закреплена.</summary>
    public const string Arrived = "ARRIVED";

    /// <summary>Попытки исчерпаны либо требуется решение оператора.</summary>
    public const string Escalated = "ESCALATED";

    /// <summary>Инцидент закрыт оператором.</summary>
    public const string Resolved = "RESOLVED";
}

/// <summary>
/// Коды причин эвакуации: пишутся в <c>vrt_EvacuationIncident.Reason</c> и журнал.
/// </summary>
public static class EvacuationReasonCodes
{
    /// <summary>Отказ выдачи задачи по емкости маршрута.</summary>
    public const string CapacityBlocked = "CAPACITY_BLOCKED";

    /// <summary>Граф отказов содержит цикл SCC из двух и более роботов.</summary>
    public const string Cycle = "CYCLE";

    /// <summary>Робот не свободен: заказ, карантин, движение, груз, оффлайн.</summary>
    public const string RobotBusy = "ROBOT_BUSY";

    /// <summary>Робот оффлайн либо снимок устарел.</summary>
    public const string RobotOffline = "ROBOT_OFFLINE";

    /// <summary>У робота есть активный заказ.</summary>
    public const string RobotHasOrder = "ROBOT_HAS_ORDER";

    /// <summary>Робот с грузом.</summary>
    public const string RobotHasLoad = "ROBOT_HAS_LOAD";

    /// <summary>Робот на карантине после провала.</summary>
    public const string RobotQuarantined = "ROBOT_QUARANTINED";

    /// <summary>Цель занята другим роботом, его стоянкой или активным заказом.</summary>
    public const string TargetOccupied = "TARGET_OCCUPIED";

    /// <summary>Повторная цель: уже отвергнута в этом инциденте.</summary>
    public const string TargetForbidden = "TARGET_FORBIDDEN";

    /// <summary>Обратный переезд на исходный узел запрещен.</summary>
    public const string TargetReverse = "TARGET_REVERSE";

    /// <summary>Реальный маршрут до цели не строится по ограничениям.</summary>
    public const string NoRoute = "NO_ROUTE";

    /// <summary>Исчерпан лимит попыток за окно.</summary>
    public const string AttemptsExhausted = "ATTEMPTS_EXHAUSTED";

    /// <summary>Нужно решение оператора.</summary>
    public const string OperatorRequired = "OPERATOR_REQUIRED";

    /// <summary>Резерв маршрута или цели отвергнут правилами трафика.</summary>
    public const string ReservationBlocked = "RESERVATION_BLOCKED";

    /// <summary>Узкий коридор занят или робот ждет в очереди коридора: пауза без расхода попыток.</summary>
    public const string CorridorQueue = "CORRIDOR_QUEUE";

    /// <summary>Заказ-эвакуация не опубликован.</summary>
    public const string OrderRejected = "ORDER_REJECTED";

    /// <summary>Заказ-эвакуация не подтвержден роботом.</summary>
    public const string OrderNotAccepted = "ORDER_NOT_ACCEPTED";

    /// <summary>Робот прибыл на цель, стоянка цели закреплена.</summary>
    public const string Arrived = "ARRIVED";

    /// <summary>Ожидание результата предыдущей попытки.</summary>
    public const string AwaitingArrival = "AWAITING_ARRIVAL";

    /// <summary>Признак груза неизвестен: эвакуация запрещена (fail closed).</summary>
    public const string LoadUnknown = "LOAD_UNKNOWN";

    /// <summary>Ошибка безопасности либо нарушение поля: эвакуация запрещена.</summary>
    public const string RobotSafetyViolation = "ROBOT_SAFETY_VIOLATION";

    /// <summary>Положение или узел робота неизвестны: эвакуация запрещена.</summary>
    public const string PositionUnknown = "POSITION_UNKNOWN";
}

/// <summary>
/// Вид ожидания ребра графа эвакуации: отказ резерва, очередь направления, резерв или HOLD,
/// активный заказ, исполняемый участок, неопубликованная задача, физический узел, действие.
/// </summary>
public enum EvacuationEdgeKind
{
    /// <summary>Отказ задачи по емкости: робот ждет владельца резерва или стоянки.</summary>
    CapacityBlocked,

    /// <summary>Ожидание разрешения направленной очереди: владелец может быть не назван.</summary>
    DirectionalQueue,

    /// <summary>Ожидание ресурса, занятого резервом.</summary>
    Reservation,

    /// <summary>Ожидание узла, закрепленного HOLD.</summary>
    Hold,

    /// <summary>Ожидание продолжения активного опубликованного заказа.</summary>
    ActiveOrder,

    /// <summary>Ожидание исполняемого участка маршрута.</summary>
    ExecutingSegment,

    /// <summary>Ожидание неопубликованной задачи.</summary>
    PendingTask,

    /// <summary>Ожидание физического узла, занятого другим роботом.</summary>
    PhysicalNode,

    /// <summary>Ожидание действия робота.</summary>
    Action,
}

/// <summary>
/// Запрос на эвакуацию робота после terminal-провала заказа: до применения карантина
/// проверяется безопасность и выдается штатный заказ на свободную стоянку.
/// </summary>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="MapId">Карта.</param>
/// <param name="NodeId">Узел, на котором робот застрял.</param>
/// <param name="Reason">Причина провала заказа.</param>
/// <param name="Safe">Робот прошел предварительную проверку безопасности на месте.</param>
/// <param name="ObservedAt">Момент наблюдения.</param>
public sealed record EvacuationFailureRequest(
    string RobotId,
    string? MapId,
    string? NodeId,
    string Reason,
    bool Safe,
    DateTimeOffset ObservedAt);

/// <summary>
/// Ребро графа актуальных отказов <c>CAPACITY_BLOCKED</c>: робот не смог получить задачу
/// из-за резерва или стоянки другого робота. Живет только для неопубликованных задач.
/// </summary>
/// <param name="FromRobotId">Робот, которому отказано.</param>
/// <param name="ToRobotId">Робот-владелец блокирующего ресурса.</param>
/// <param name="ResourceCode">Код блокирующего ресурса либо <c>null</c>.</param>
/// <param name="FromNodeId">Узел, на котором стоит заблокированный робот.</param>
/// <param name="ObservedAt">Момент наблюдения отказа.</param>
/// <param name="Kind">Вид ожидания ребра.</param>
/// <param name="ResourceId">Ресурс <c>vrt_TrafficResource.Id</c> либо <c>null</c>.</param>
/// <param name="Direction">Направление проезда 1 или 2 для направленного ресурса.</param>
/// <param name="OrderId">Заказ, к которому относится ожидание, либо <c>null</c>.</param>
/// <param name="TaskKey">Ключ неопубликованной задачи либо <c>null</c>.</param>
/// <param name="FromNodeKey">Типизированный узел источника, если ребро не от робота.</param>
/// <param name="ToNodeKey">
/// Типизированный узел цели, если владелец не робот: <c>DQ:{resourceId}</c>, <c>HOLD:{robot}</c>,
/// <c>NODE:{nodeId}</c>, <c>ORD:{orderId}</c>, <c>SEG:{taskKey}</c>, <c>ACT:{actionId}</c>.
/// </param>
/// <param name="Evidence">Подтверждающее доказательство наблюдения для диагностики.</param>
public sealed record EvacuationEdge(
    string FromRobotId,
    string ToRobotId,
    string? ResourceCode,
    string? FromNodeId,
    DateTimeOffset ObservedAt,
    EvacuationEdgeKind Kind = EvacuationEdgeKind.CapacityBlocked,
    Guid? ResourceId = null,
    short? Direction = null,
    string? OrderId = null,
    string? TaskKey = null,
    string? FromNodeKey = null,
    string? ToNodeKey = null,
    string? Evidence = null)
{
    /// <summary>Типизированный узел робота.</summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <returns>Ключ узла <c>R:{robotId}</c>.</returns>
    public static string RobotNode(string robotId) => string.Concat("R:", robotId);

    /// <summary>Типизированный узел направленной очереди.</summary>
    /// <param name="resourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
    /// <returns>Ключ узла <c>DQ:{resourceId}</c>.</returns>
    public static string QueueNode(Guid resourceId) => string.Concat("DQ:", resourceId.ToString("D"));

    /// <summary>Типизированный узел физического узла карты.</summary>
    /// <param name="nodeId">Идентификатор узла.</param>
    /// <returns>Ключ узла <c>NODE:{nodeId}</c>.</returns>
    public static string PhysicalNode(string nodeId) => string.Concat("NODE:", nodeId);
}

/// <summary>
/// Цикл ожидания: SCC из двух и более роботов по актуальным отказам.
/// </summary>
/// <param name="Robots">Роботы цикла в детерминированном порядке.</param>
/// <param name="Edges">Ребра внутри SCC в детерминированном порядке.</param>
public sealed record EvacuationCycle(IReadOnlyList<string> Robots, IReadOnlyList<EvacuationEdge> Edges)
{
    /// <summary>Устойчивый ключ цикла: отсортированные роботы через запятую.</summary>
    public string Key => string.Join(",", Robots.OrderBy(robot => robot, StringComparer.Ordinal));
}

/// <summary>
/// Лимиты эвакуации: попытки за окно, пауза отказа, запрет повторной цели.
/// </summary>
/// <param name="MaxAttempts">Максимум попыток за окно.</param>
/// <param name="WindowSeconds">Окно подсчета попыток, секунды.</param>
/// <param name="PauseSeconds">Пауза после неудачной попытки, секунды.</param>
/// <param name="TargetBanSeconds">Срок запрета повторной цели, секунды.</param>
/// <param name="StateFreshSeconds">Максимальный возраст снимка робота, секунды.</param>
/// <param name="EdgeFreshSeconds">Максимальный возраст ребра отказа, секунды.</param>
/// <param name="ArrivalTimeoutSeconds">Таймаут ожидания подтвержденного прибытия, секунды.</param>
public sealed record EvacuationLimits(
    int MaxAttempts = 3,
    double WindowSeconds = 600,
    double PauseSeconds = 30,
    double TargetBanSeconds = 600,
    double StateFreshSeconds = 15,
    double EdgeFreshSeconds = 120,
    double ArrivalTimeoutSeconds = 300)
{
    /// <summary>Лимиты по умолчанию: 3 попытки за 10 минут, пауза 30 секунд.</summary>
    public static EvacuationLimits Default { get; } = new();

    /// <summary>Окно попыток.</summary>
    public TimeSpan Window => TimeSpan.FromSeconds(Math.Max(0, WindowSeconds));

    /// <summary>Пауза после отказа.</summary>
    public TimeSpan Pause => TimeSpan.FromSeconds(Math.Max(0, PauseSeconds));

    /// <summary>Срок запрета повторной цели.</summary>
    public TimeSpan TargetBan => TimeSpan.FromSeconds(Math.Max(0, TargetBanSeconds));

    /// <summary>Таймаут прибытия к цели.</summary>
    public TimeSpan ArrivalTimeout => TimeSpan.FromSeconds(Math.Max(0, ArrivalTimeoutSeconds));
}

/// <summary>
/// Сохраняемый инцидент эвакуации, переживающий рестарт процесса.
/// </summary>
public sealed class EvacuationIncident
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Устойчивый ключ инцидента (карта + цикл + кандидат).</summary>
    public string IncidentKey { get; set; } = string.Empty;

    /// <summary>Карта, на которой найден цикл.</summary>
    public string MapId { get; set; } = string.Empty;

    /// <summary>Робот-кандидат на эвакуацию.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Ключ цикла: отсортированные роботы.</summary>
    public string? CycleKey { get; set; }

    /// <summary>Участники инцидента через запятую.</summary>
    public string? Participants { get; set; }

    /// <summary>Ресурсы инцидента через запятую.</summary>
    public string? Resources { get; set; }

    /// <summary>Узел, на котором робот стоял при заведении инцидента.</summary>
    public string? FromNodeId { get; set; }

    /// <summary>Выбранная цель эвакуации.</summary>
    public string? TargetNodeId { get; set; }

    /// <summary>Заказ-эвакуация, выданный роботу.</summary>
    public string? OrderId { get; set; }

    /// <summary>Статус из <see cref="EvacuationIncidentStatuses"/>.</summary>
    public string Status { get; set; } = EvacuationIncidentStatuses.Open;

    /// <summary>Последняя причина или код отказа.</summary>
    public string? Reason { get; set; }

    /// <summary>Число попыток в текущем окне.</summary>
    public int Attempts { get; set; }

    /// <summary>Начало текущего окна попыток.</summary>
    public DateTimeOffset WindowStartedAt { get; set; }

    /// <summary>Момент последней попытки.</summary>
    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>Пауза до этого момента.</summary>
    public DateTimeOffset? PauseUntil { get; set; }

    /// <summary>Запрет повторной цели до этого момента.</summary>
    public DateTimeOffset? TargetBannedUntil { get; set; }

    /// <summary>Момент публикации заказа-эвакуации.</summary>
    public DateTimeOffset? OrderedAt { get; set; }

    /// <summary>Момент подтвержденного прибытия и стоянки цели.</summary>
    public DateTimeOffset? ArrivedAt { get; set; }

    /// <summary>Запрещенные цели через запятую: отвергнутые ранее цели инцидента.</summary>
    public string? ForbiddenTargets { get; set; }

    /// <summary>Решение оператора по инциденту.</summary>
    public string? OperatorResolution { get; set; }

    /// <summary>Момент создания.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Момент последнего изменения.</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Инцидент закрыт: не требует действий.</summary>
    public bool IsTerminal =>
        string.Equals(Status, EvacuationIncidentStatuses.Resolved, StringComparison.Ordinal)
        || string.Equals(Status, EvacuationIncidentStatuses.Arrived, StringComparison.Ordinal);

    /// <summary>Инцидент эскалирован оператору.</summary>
    public bool IsEscalated =>
        string.Equals(Status, EvacuationIncidentStatuses.Escalated, StringComparison.Ordinal);

    /// <summary>Инцидент заведен terminal-провалом заказа, а не циклом ожидания.</summary>
    public bool IsFailureOrigin =>
        CycleKey?.StartsWith(EvacuationService.FailureCyclePrefix, StringComparison.Ordinal) ?? false;

    /// <summary>Список запрещенных целей.</summary>
    public IReadOnlySet<string> ForbiddenTargetSet()
    {
        if (string.IsNullOrWhiteSpace(ForbiddenTargets))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return new HashSet<string>(
            ForbiddenTargets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.Ordinal);
    }

    /// <summary>Запрещает цель с учетом срока бана.</summary>
    public void BanTarget(string nodeId, DateTimeOffset now, TimeSpan ban)
    {
        var set = new HashSet<string>(ForbiddenTargetSet(), StringComparer.Ordinal) { nodeId };
        ForbiddenTargets = string.Join(",", set.OrderBy(value => value, StringComparer.Ordinal));
        TargetBannedUntil = now + ban;
    }
}

/// <summary>
/// Итог одного тика эвакуации: используется метриками и тестами.
/// </summary>
public sealed record EvacuationTickResult(
    int CyclesFound = 0,
    int CandidatesChecked = 0,
    int OrdersCreated = 0,
    int Paused = 0,
    int Escalated = 0,
    int Arrived = 0,
    int Diagnostics = 0)
{
    /// <summary>Пустой итог.</summary>
    public static EvacuationTickResult Empty { get; } = new();

    /// <summary>Складывает итоги двух тиков.</summary>
    public EvacuationTickResult Add(EvacuationTickResult other) => new(
        CyclesFound + other.CyclesFound,
        CandidatesChecked + other.CandidatesChecked,
        OrdersCreated + other.OrdersCreated,
        Paused + other.Paused,
        Escalated + other.Escalated,
        Arrived + other.Arrived,
        Diagnostics + other.Diagnostics);
}

/// <summary>
/// Запрос на атомарную замену стоянки и резервов при эвакуации.
/// </summary>
/// <param name="RobotId">Робот-кандидат.</param>
/// <param name="OrderId">Ключ резервов эвакуации.</param>
/// <param name="MapVersionId">Версия карты.</param>
/// <param name="Windows">Окна маршрута и цели.</param>
/// <param name="Incident">Инцидент, состояние которого пишется в той же транзакции.</param>
public sealed record EvacuationReservationRequest(
    string RobotId,
    string OrderId,
    Guid MapVersionId,
    IReadOnlyList<Traffic.ReservationWindow> Windows,
    EvacuationIncident Incident);

/// <summary>
/// Итог атомарной замены стоянки и резервов.
/// </summary>
/// <param name="Accepted">Резервы выданы и инцидент обновлен в одной транзакции.</param>
/// <param name="BlockedResourceId">Ресурс конфликта.</param>
/// <param name="BlockedRobotId">Владелец конфликта.</param>
/// <param name="BlockedOrderId">Заказ владельца конфликта.</param>
/// <param name="Reason">Причина отказа.</param>
/// <param name="Deadlocked">Транзакция откачена взаимной блокировкой, нужен повтор.</param>
public sealed record EvacuationReservationOutcome(
    bool Accepted,
    Guid? BlockedResourceId = null,
    string? BlockedRobotId = null,
    string? BlockedOrderId = null,
    string? Reason = null,
    bool Deadlocked = false)
{
    /// <summary>Успешный итог.</summary>
    public static EvacuationReservationOutcome Ok() => new(true);

    /// <summary>Конфликт правил трафика.</summary>
    public static EvacuationReservationOutcome Blocked(
        Guid resourceId,
        string? robotId,
        string? orderId,
        string reason) => new(false, resourceId, robotId, orderId, reason);

    /// <summary>Конфликт ограничения расписания.</summary>
    public static EvacuationReservationOutcome Failed(string reason) => new(false, Reason: reason);

    /// <summary>Взаимная блокировка, транзакция откачена.</summary>
    public static EvacuationReservationOutcome Retry() => new(false, Reason: "deadlock", Deadlocked: true);
}
