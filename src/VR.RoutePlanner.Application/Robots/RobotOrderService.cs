using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Robots;

/// <summary>
/// Заказы роботам: построение плана, сборка и публикация VDA-заказа, ведение статуса
/// по сообщениям <c>state</c>, таймауты, восстановление после рестарта и мгновенные действия.
/// </summary>
public sealed class RobotOrderService : IRobotOrderFailure
{
    /// <summary>Код причины отказа при расхождении состояния робота и заказа.</summary>
    public const string ReasonStateMismatch = "STATE_MISMATCH";

    /// <summary>Код причины отказа при отсутствии подтверждения робота.</summary>
    public const string ReasonNoAccept = "NO_ACCEPT";

    /// <summary>Код причины отказа при молчании робота.</summary>
    public const string ReasonStateSilence = "STATE_SILENCE";

    /// <summary>Код причины отказа при отсутствии прогресса по узлам.</summary>
    public const string ReasonProgressTimeout = "PROGRESS_TIMEOUT";

    /// <summary>Код причины отказа при взаимной блокировке трафика.</summary>
    public const string ReasonTrafficDeadlock = "TRAFFIC_DEADLOCK";

    /// <summary>Код причины отказа при слишком долгом ожидании чужого ресурса трафика.</summary>
    public const string ReasonTrafficWaitTimeout = "TRAFFIC_WAIT_TIMEOUT";

    /// <summary>Код причины отказа в заказе: робот на карантине после провала заказа.</summary>
    public const string ReasonRobotQuarantined = "ROBOT_QUARANTINED";

    /// <summary>Код причины отказа при ошибке робота в <c>state</c>.</summary>
    public const string ReasonRobotError = "ROBOT_ERROR";

    /// <summary>Код причины отказа: робот не поднял <c>orderUpdateId</c> до опубликованного обновления.</summary>
    public const string ReasonUpdateNotAccepted = "UPDATE_NOT_ACCEPTED";

    /// <summary>Код отказа <see cref="AppendLegAsync"/>: заказ не найден или уже не в работе.</summary>
    public const string ReasonOrderNotActive = "ORDER_NOT_ACTIVE";

    /// <summary>Код отказа <see cref="AppendLegAsync"/>: исчерпан предел <c>MaxOrderUpdates</c>.</summary>
    public const string ReasonMaxOrderUpdates = "MAX_ORDER_UPDATES";

    /// <summary>
    /// Код отказа <see cref="EnsureTaskOrder"/>: получен заказ другого источника
    /// (автопереезд, другая задача) вместо заказа задачи WMS.
    /// </summary>
    public const string ReasonOrderNotOwned = "ORDER_NOT_OWNED";

    /// <summary>Поза робота неизвестна: виртуальный старт восстановления невозможен.</summary>
    public const string ReasonRobotPositionUnknown = "ROBOT_POSITION_UNKNOWN";

    private static readonly TimeSpan UpdateThrottle = TimeSpan.FromSeconds(2);

    private static readonly string[] ActiveStatuses =
    [
        RobotOrderStatuses.Draft,
        RobotOrderStatuses.Sent,
        RobotOrderStatuses.Accepted,
        RobotOrderStatuses.Executing,
    ];

    /// <summary>Статусы, в которых заказ может получить обновление плана.</summary>
    private static readonly string[] ExtendStatuses =
    [
        RobotOrderStatuses.Sent,
        RobotOrderStatuses.Accepted,
        RobotOrderStatuses.Executing,
    ];

    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StuckCalmTimeout = TimeSpan.FromSeconds(15);
    private const double StuckMoveMeters = 0.05;
    private const double StuckNodeToleranceMeters = 0.75;
    private const int StuckMaxAttempts = 3;
    private const string StuckCancelActionType = "cancelOrder";

    private readonly IPathPlanner _planner;
    private readonly IVdaOrderComposer composer;
    private readonly IHeaderIdSource _headers;
    private readonly IWarehouseGraphRepository _graphs;
    private readonly IRobotOrderNumberSource _numbers;
    private readonly IRobotOrderPublisher _publisher;
    private readonly IRobotOrderRepository _orders;
    private readonly IRobotStateReader _states;
    private readonly ITrafficCoordinator _traffic;

    /// <summary>
    /// Планирование с безопасными интервалами: <c>null</c>, если этап 4 выключен или не подключен.
    /// </summary>
    private readonly SegmentOrderPlanner? _segments;

    /// <summary>
    /// Участки маршрута: <c>null</c>, если этап 4 выключен или не подключен.
    /// </summary>
    private readonly SegmentOrderFlow? _segmentFlow;

    /// <summary>Наполнение телеметрии потока заказа; заглушка, когда писатель не подключен.</summary>
    private readonly OrderTelemetryRecorder _telemetry;

    /// <summary>
    /// Карантин роботов после провала заказа: не дает WMS сразу выдать задачу застрявшему роботу.
    /// </summary>
    private readonly RobotQuarantine _quarantine;

    /// <summary>Признак груза для безопасной эвакуации после провала; без него эвакуация запрещена.</summary>
    private readonly IEvacuationLoadReader? _loads;

    /// <summary>Наблюдатель ожиданий: заявка на эвакуацию после terminal-провала.</summary>
    private readonly EvacuationCycleObserver? _evacuationObserver;

    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RobotOrderService> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastUpdate = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _lastUpdateSequence = new(StringComparer.Ordinal);

    /// <summary>Последний замеченный прогресс заказа: узел, номер узла и момент.</summary>
    private readonly ConcurrentDictionary<string, OrderProgress> _progress = new(StringComparer.Ordinal);

    /// <summary>
    /// Уже наблюдавшиеся активные действия плана по заказу: симулятор удаляет завершенное
    /// действие из <c>actionStates</c>, поэтому отсутствие ранее виденного действия означает
    /// завершение, а отсутствие еще не виденного — что оно еще не начиналось.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _seenPlanActions =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Начало непрерывного ожидания чужого ресурса трафика по заказу. Пока ожидание идет,
    /// <c>PROGRESS_TIMEOUT</c> не применяется: робот стоит не из-за отказа, а потому что
    /// уступает дорогу. Без этого честная уступка проваливала заказ (стенд: ORD_00325
    /// за роботом 98002).
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _trafficWaitSince = new(StringComparer.Ordinal);

    /// <summary>Заказы, по которым тревога о долгом ожидании трафика уже выдана.</summary>
    private readonly ConcurrentDictionary<string, bool> _trafficWaitReported = new(StringComparer.Ordinal);

    /// <summary>
    /// По одному обработчику на робота: два <c>state</c> подряд не должны дать два продления
    /// с одним <c>orderUpdateId</c> (АС-4) и два разных резерва.
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _serialGates = new(StringComparer.Ordinal);

    /// <summary>
    /// Последнее опубликованное обновление заказа (продление или новое плечо): по нему
    /// <see cref="CheckTimeoutsAsync"/> ловит <c>UPDATE_NOT_ACCEPTED</c>. После рестарта теряется.
    /// </summary>
    private readonly ConcurrentDictionary<string, UpdatePublication> _updates = new(StringComparer.Ordinal);

    /// <summary>Наблюдения за застывшим на ребре роботом по серийному номеру.</summary>
    private readonly ConcurrentDictionary<string, StuckWatch> _stuckWatches = new(StringComparer.Ordinal);

    /// <summary>
    /// Намерения восстановления после отмены заказа застрявшего робота: переживают отмену
    /// старого заказа и ждут спокойного состояния перед публикацией нового маршрута.
    /// </summary>
    private readonly ConcurrentDictionary<string, StuckRecovery> _stuckRecoveries = new(StringComparer.Ordinal);

    /// <summary>
    /// Исходные заказы, по которым идет восстановление застрявшего робота (cancelOrder уже
    /// отправлен, новый заказ еще не опубликован). Нужно наблюдателю WMS, чтобы не принять
    /// отмену старого заказа за отмену задачи.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _recoveryPending = new(StringComparer.Ordinal);

    /// <summary>
    /// Замена исходного заказа на заказ восстановления (<c>ORD_</c>): связь задачи WMS
    /// с новым заказом после отмены старого. Только в памяти процесса.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _orderReplacements = new(StringComparer.Ordinal);

    private long _stuckDetected;
    private long _stuckCancelsSent;
    private long _stuckRecovered;
    private long _stuckEscalated;

    /// <summary>Сколько раз замечено застревание на ребре с момента старта процесса.</summary>
    public long StuckDetectedCount => Interlocked.Read(ref _stuckDetected);

    /// <summary>Сколько мгновенных действий <c>cancelOrder</c> отправлено для восстановления.</summary>
    public long StuckCancelsSentCount => Interlocked.Read(ref _stuckCancelsSent);

    /// <summary>Сколько восстановлений завершилось публикацией нового заказа.</summary>
    public long StuckRecoveredCount => Interlocked.Read(ref _stuckRecovered);

    /// <summary>Сколько восстановлений эскалировано без публикации.</summary>
    public long StuckRecoveryEscalatedCount => Interlocked.Read(ref _stuckEscalated);

    /// <summary>
    /// Заказ восстановления, заменивший исходный заказ застрявшего робота, либо <c>null</c>.
    /// Связь хранится в памяти процесса и теряется при рестарте.
    /// </summary>
    /// <param name="orderId">Исходный заказ (например, заказ WMS <c>TSK:</c>).</param>
    /// <returns>Идентификатор заказа восстановления либо <c>null</c>.</returns>
    public string? GetReplacementOrderId(string orderId) =>
        !string.IsNullOrWhiteSpace(orderId)
        && _orderReplacements.TryGetValue(orderId, out var replacement)
            ? replacement
            : null;

    /// <summary>
    /// Признак, что по исходному заказу идет восстановление застрявшего робота: старый заказ
    /// уже отменен, новый еще не опубликован.
    /// </summary>
    /// <param name="orderId">Исходный заказ.</param>
    /// <returns><c>true</c>, если восстановление в процессе.</returns>
    public bool IsRecoveryPending(string orderId) =>
        !string.IsNullOrWhiteSpace(orderId) && _recoveryPending.ContainsKey(orderId);

    /// <summary>
    /// Создает сервис заказов.
    /// </summary>
    /// <param name="planner">Планировщик маршрута.</param>
    /// <param name="composer">Сборка тела заказа.</param>
    /// <param name="headers">Источник <c>headerId</c>.</param>
    /// <param name="graphs">Графы карт.</param>
    /// <param name="numbers">Источник номеров заказов.</param>
    /// <param name="publisher">Публикация заказа.</param>
    /// <param name="orders">Хранилище заказов.</param>
    /// <param name="states">Последние состояния роботов.</param>
    /// <param name="options">Параметры <c>Routing</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    /// <param name="traffic">Диспетчер трафика: резервы горизонта на <c>state</c> и при выдаче заказа.</param>
    /// <param name="simulatorReset">
    /// Не используется: сброс симулятора убран из потока заказа. Оставлен для совместимости вызовов.
    /// </param>
    /// <param name="segments">
    /// Планирование с безопасными интервалами (этап 4); <c>null</c> — только прежний путь.
    /// Подключается, когда <c>Routing:Segments:Enabled</c>.
    /// </param>
    /// <param name="segmentFlow">
    /// Участки маршрута в <c>vrt_RouteSegment</c> (этап 4, шаг 4); <c>null</c> — движение выдается
    /// всем маршрутом, как раньше.
    /// </param>
    /// <param name="telemetry">
    /// Наполнение телеметрии (этап 4.5); <c>null</c> — записи не собираются, поток заказа не меняется.
    /// </param>
    /// <param name="loads">
    /// Признак груза для эвакуации после провала; <c>null</c> — груз неизвестен, робот не эвакуируется.
    /// </param>
    /// <param name="evacuationObserver">Граф ожиданий и заявки на эвакуацию после провала.</param>
    public RobotOrderService(
        IPathPlanner planner,
        IVdaOrderComposer composer,
        IHeaderIdSource headers,
        IWarehouseGraphRepository graphs,
        IRobotOrderNumberSource numbers,
        IRobotOrderPublisher publisher,
        IRobotOrderRepository orders,
        IRobotStateReader states,
        IOptions<RoutePlannerOptions> options,
        TimeProvider time,
        ILogger<RobotOrderService> logger,
        ITrafficCoordinator traffic,
        ISimulatorResetService? simulatorReset = null,
        SegmentOrderPlanner? segments = null,
        SegmentOrderFlow? segmentFlow = null,
        OrderTelemetryRecorder? telemetry = null,
        RobotQuarantine? quarantine = null,
        IEvacuationLoadReader? loads = null,
        EvacuationCycleObserver? evacuationObserver = null)
    {
        _ = simulatorReset;
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(composer);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(graphs);
        ArgumentNullException.ThrowIfNull(numbers);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(traffic);

        _planner = planner;
        this.composer = composer;
        _headers = headers;
        _graphs = graphs;
        _numbers = numbers;
        _publisher = publisher;
        _orders = orders;
        _states = states;
        _traffic = traffic;
        _options = options;
        _time = time;
        _logger = logger;
        _segments = segments;
        _segmentFlow = segmentFlow;
        _telemetry = telemetry ?? OrderTelemetryRecorder.Disabled;
        _quarantine = quarantine ?? new RobotQuarantine();
        _loads = loads;
        _evacuationObserver = evacuationObserver;
    }

    /// <summary>
    /// Создает и публикует заказ роботу на один узел. Тип действия вил в цели выводится из
    /// <paramref name="hasLoad"/>: порожний робот забирает паллету, груженый ставит.
    /// </summary>
    /// <param name="mapId">Карта.</param>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="targetNodeId">Целевой узел.</param>
    /// <param name="hasLoad">Робот везет груз.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Созданный заказ.</returns>
    /// <exception cref="OrderInProgressException">У робота уже есть незавершенный заказ.</exception>
    /// <exception cref="OrderRejectedException">Заказ не создан: карта, узел или маршрут недоступны.</exception>
    public Task<RobotOrder> CreateOrderAsync(
        string mapId,
        string serialNumber,
        string targetNodeId,
        bool hasLoad,
        CancellationToken ct) =>
        CreateTaskOrderAsync(
            mapId,
            serialNumber,
            targetNodeId,
            hasLoad,
            targetNodeId,
            hasLoad ? "drop" : "pick",
            ct,
            priority: TrafficTaskPriority.Operator());

    /// <summary>
    /// Создает и публикует заказ на всю задачу: первое сообщение (<c>orderUpdateId = 0</c>) ведет
    /// робота к цели первого плеча, а заказ закрывается только в цели всей задачи. Следующие
    /// плечи добавляет <see cref="AppendLegAsync"/>.
    ///
    /// Первое сообщение задачи действий вил не несет: робот только едет к узлу-якорю первого
    /// действия. Действие ставится в последнем узле плана, только если задача им заканчивается
    /// (плечо последнее).
    /// </summary>
    /// <param name="mapId">Карта.</param>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="firstLegTargetNodeId">Цель первого плеча: до нее строится маршрут.</param>
    /// <param name="hasLoad">Робот везет груз на первом плече.</param>
    /// <param name="finalTargetNodeId">Цель всей задачи: по ней заказ получает <c>Completed</c>.</param>
    /// <param name="targetActionType">
    /// Тип действия вил в цели плеча; <c>null</c> — действий нет (за задачей есть следующее плечо,
    /// и действие уедет в сообщении, которое начнется на этом узле).
    /// </param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="targetNodeActionType">
    /// Действие в последнем узле плана без вилочных параметров (<c>startCharging</c> у узла
    /// <c>CHARGING</c>); <c>null</c> — без действия.
    /// </param>
    /// <param name="targetNodeActionBlockingType">Блокирующий тип этого действия; <c>null</c> — <c>SOFT</c>.</param>
    /// <param name="targetNodeActionParameters">Параметры действия целевого узла.</param>
    /// <param name="orderIdOverride">
    /// Явный идентификатор заказа вместо номера из <see cref="IRobotOrderNumberSource"/>: нужен
    /// задачам WMS, где <c>orderId</c> детерминирован (<c>TSK:&lt;taskId&gt;</c>, О-7). Счётчик
    /// номеров при этом не занимается.
    /// </param>
    /// <param name="priority">
    /// Приоритет задачи для очереди направления этапа 6: источник, бизнес-приоритет и
    /// <c>isHighestPriority</c>. <c>null</c> - источник определяется по префиксу <c>OrderId</c>.
    /// </param>
    /// <param name="allowQuarantined">
    /// Разрешить служебный заказ роботу на карантине после провала: автопереезд на стоянку
    /// обязан увести робота с общего узла маршрута, иначе он блокирует остальных.
    /// </param>
    /// <param name="stateSnapshot">
    /// Явное состояние робота для старта и первого узла (восстановление после отмены):
    /// если задано, свежий <c>state</c> из хранилища не запрашивается.
    /// </param>
    /// <param name="startNodeIdOverride">
    /// Явный узел старта маршрута вместо разрешения по <c>lastNodeId</c> и координатам.
    /// Нужен восстановлению застрявшего робота, стоящего между узлами.
    /// </param>
    /// <param name="virtualStartRecovery">
    /// Первое сообщение заказа начинается виртуальным узлом
    /// <c>VIRTUAL_START_RECOVER_&lt;nodeId&gt;</c> в фактической позе робота из
    /// <paramref name="stateSnapshot"/>: нужно восстановлению застрявшего на ребре робота,
    /// когда физическая позиция вне допуска первого узла карты. Планировщик и резервы
    /// трафика по-прежнему работают по реальному маршруту от <paramref name="startNodeIdOverride"/>.
    /// </param>
    /// <returns>Созданный заказ.</returns>
    /// <exception cref="OrderInProgressException">У робота уже есть незавершенный заказ.</exception>
    /// <exception cref="OrderRejectedException">Заказ не создан: карта, узел или маршрут недоступны.</exception>
    /// <summary>Сериализация создания заказов: проверка резервов/плана и сохранение атомарны по процессу.</summary>
    private static readonly SemaphoreSlim OrderCreationGate = new(1, 1);

    /// <summary>
    /// Создает заказ роботу: маршрут, участки, резервы трафика, сохранение. Планирование,
    /// резервирование и запись выполняются последовательно для всех путей вызова.
    /// </summary>
    public async Task<RobotOrder> CreateTaskOrderAsync(
        string mapId,
        string serialNumber,
        string firstLegTargetNodeId,
        bool hasLoad,
        string finalTargetNodeId,
        string? targetActionType,
        CancellationToken ct,
        string? targetNodeActionType = null,
        string? targetNodeActionBlockingType = null,
        IReadOnlyDictionary<string, object?>? targetNodeActionParameters = null,
        string? orderIdOverride = null,
        TrafficTaskPriority? priority = null,
        bool allowQuarantined = false,
        RobotSnapshot? stateSnapshot = null,
        string? startNodeIdOverride = null,
        bool virtualStartRecovery = false)
    {
        await OrderCreationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await CreateTaskOrderCoreAsync(
                mapId,
                serialNumber,
                firstLegTargetNodeId,
                hasLoad,
                finalTargetNodeId,
                targetActionType,
                ct,
                targetNodeActionType,
                targetNodeActionBlockingType,
                targetNodeActionParameters,
                orderIdOverride,
                priority,
                allowQuarantined,
                stateSnapshot,
                startNodeIdOverride,
                virtualStartRecovery).ConfigureAwait(false);
        }
        finally
        {
            OrderCreationGate.Release();
        }
    }

    private async Task<RobotOrder> CreateTaskOrderCoreAsync(
        string mapId,
        string serialNumber,
        string firstLegTargetNodeId,
        bool hasLoad,
        string finalTargetNodeId,
        string? targetActionType,
        CancellationToken ct,
        string? targetNodeActionType = null,
        string? targetNodeActionBlockingType = null,
        IReadOnlyDictionary<string, object?>? targetNodeActionParameters = null,
        string? orderIdOverride = null,
        TrafficTaskPriority? priority = null,
        bool allowQuarantined = false,
        RobotSnapshot? stateSnapshot = null,
        string? startNodeIdOverride = null,
        bool virtualStartRecovery = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(firstLegTargetNodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(finalTargetNodeId);
        var targetNodeId = firstLegTargetNodeId;
        var singleLeg = string.Equals(firstLegTargetNodeId, finalTargetNodeId, StringComparison.Ordinal);

        var options = _options.Value;
        var now = _time.GetUtcNow();

        // Робот, который только что застрял и не сдвинулся, новый заказ не получает: иначе WMS
        // повторяет задачу, робот встает на том же месте и снова блокирует соседей.
        // Штатный заказ-эвакуация разрешен только в ожидании эвакуации; подтвержденный
        // карантин не обходится и allowQuarantined для заказа-эвакуации.
        var evacuationOrder = !string.IsNullOrWhiteSpace(orderIdOverride)
            && orderIdOverride.StartsWith(EvacuationService.OrderIdPrefix, StringComparison.Ordinal);
        var pendingEvacuation = evacuationOrder && _quarantine.IsPendingEvacuation(serialNumber, now);
        if (_quarantine.IsQuarantined(serialNumber, now)
            && (evacuationOrder
                ? !pendingEvacuation
                : !allowQuarantined))
        {
            _logger.LogWarning(
                "Заказ роботу {Serial} отклонен: карантин после провала заказа, до снятия новый заказ не выдается",
                serialNumber);

            throw new OrderRejectedException(
                ReasonRobotQuarantined,
                $"Робот {serialNumber} на карантине после провала заказа: новый заказ не выдается.");
        }

        var current = await _orders.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);
        if (current is not null && ActiveStatuses.Contains(current.Status))
        {
            _logger.LogWarning(
                "Заказ роботу {Serial} отклонен: активен заказ {OrderId} в статусе {Status}",
                serialNumber,
                current.OrderId,
                current.Status);

            throw new OrderInProgressException(current.OrderId, current.Status);
        }

        // Стоянка робота на его узле не снимается заранее: собственный HOLD снимает
        // ReservationEngine внутри транзакции выдачи резерва. Если выдача отклонена чужим
        // резервом, транзакция откатывается и стоянка остается. Раньше снятие здесь
        // оставляло физически стоящего робота без HOLD после отказа создать заказ.
        if (!string.IsNullOrWhiteSpace(orderIdOverride))
        {
            // О-7: заказ задачи пересоздается с тем же TSK:-идентификатором (робот уже стоял в узле,
            // прошлое плечо закрылось сразу). Строку с этим идентификатором, выданную другому роботу,
            // не перезаписываем: SaveAsync обновил бы чужой заказ, а это ошибка конфигурации.
            var sameId = await _orders.GetAsync(orderIdOverride, ct).ConfigureAwait(false);
            if (sameId is not null
                && !string.Equals(sameId.AgvSerialNumber, serialNumber, StringComparison.Ordinal))
            {
                _logger.LogError(
                    "Заказ {OrderId} принадлежит роботу {Owner}, а не {Serial}: создание отменено, чужой заказ не изменяется",
                    orderIdOverride,
                    sameId.AgvSerialNumber,
                    serialNumber);
                throw new OrderRejectedException(
                    ReasonOrderNotOwned,
                    $"Заказ {orderIdOverride} принадлежит роботу {sameId.AgvSerialNumber}, а не {serialNumber}.");
            }
        }

        // Прежний orderId в state робота — норма: заказ публикуется сразу, без cancelOrder
        // и ожидания очистки состояния (Д-8 spec-order-updates).
        // Работаем с последним известным состоянием: если живого state еще нет (сервис только
        // поднялся, робот молчит), берем последнее из базы. Иначе создание заказа ложно падает
        // с NODE_NOT_FOUND на существующей карте.
        var snapshot = stateSnapshot
            ?? await _states.GetLatestAsync(serialNumber, ct).ConfigureAwait(false)
            ?? await _states.GetLastKnownAsync(serialNumber, ct).ConfigureAwait(false);

        if (virtualStartRecovery
            && (snapshot is null
                || !double.IsFinite(snapshot.PositionX)
                || !double.IsFinite(snapshot.PositionY)
                || !double.IsFinite(snapshot.Theta)))
        {
            throw new OrderRejectedException(
                ReasonRobotPositionUnknown,
                "Виртуальный старт восстановления невозможен: поза робота неизвестна.");
        }

        var graph = await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
        if (graph is null)
        {
            throw new OrderRejectedException(RoutePlanReason.MapNotFound, $"Карта '{mapId}' не найдена.");
        }

        // Как AGVControl: поза робота перед заказом не корректируется. Первый узел получает
        // фактические X/Y/theta с широкими допусками, поэтому initPosition не нужен.
        // В потоке заказа AGVControl его не отправляет: для рабочего узла такая коррекция
        // уводила робота внутрь стеллажа к паллете.
        var from = string.IsNullOrWhiteSpace(startNodeIdOverride)
            ? RobotStartNodeResolver.Resolve(graph, snapshot)
            : graph.Nodes.Values.FirstOrDefault(node =>
                node.IsActive && string.Equals(node.NodeId, startNodeIdOverride, StringComparison.Ordinal));
        var to = graph.Nodes.Values.FirstOrDefault(node => node.NodeId == targetNodeId);
        if (from is null || to is null)
        {
            // Диагностика: без нее отказ NODE_NOT_FOUND не отличить от пустой карты,
            // отсутствия состояния робота и опечатки в коде узла.
            _logger.LogWarning(
                "Заказ {Serial} -> {Target}: узел не разрешен. Карта {Map}: узлов {Nodes}; "
                + "робот: состояние {State}, lastNodeId {LastNode}, позиция {X}/{Y}; узел старта {From}, цель {To}",
                serialNumber,
                targetNodeId,
                mapId,
                graph.Nodes.Count,
                snapshot is null ? "нет" : "есть",
                snapshot?.LastNodeId ?? "-",
                snapshot?.PositionX,
                snapshot?.PositionY,
                from?.NodeId ?? "нет",
                to?.NodeId ?? "нет");

            throw new OrderRejectedException(RoutePlanReason.NodeNotFound, "Узел старта или цели не найден на карте.");
        }

        // Действие вил первого плеча: только если задача им заканчивается. Иначе действие
        // уедет в сообщении, которое начнется на этом узле (плечо N > 0).
        var legAction = options.Order.SendForkActions ? targetActionType : null;

        // Робот уже стоит в целевом рабочем узле, а действие вил нужно: движение не требуется,
        // но сообщение публикуется по раскладке узла-якоря (эталон ref-rev-leg2-pick-drop).
        var stationary = from.Id == to.Id
            && WorkingNodeGeometry.IsWorking(to)
            && legAction is not null;

        if (from.Id == to.Id && !stationary)
        {
            // Робот уже стоит на узле подъезда: движение не нужно, сразу фиксируем выполнение.
            // О-7: заказ задачи сохраняется со своим детерминированным идентификатором и терминальным
            // статусом, поэтому продолжение плеч идет по нему, а не по чужому активному заказу
            // робота (автопереезд). Строка одна: следующее плечо перезаписывает ее по OrderId.
            var immediateId = string.IsNullOrWhiteSpace(orderIdOverride)
                ? $"ORD_{await _numbers.NextAsync(ct).ConfigureAwait(false):D5}"
                : orderIdOverride;
            var immediateNow = _time.GetUtcNow();
            var immediate = new RobotOrder(
                immediateId,
                serialNumber,
                0,
                RobotOrderStatuses.Completed,
                "{}",
                0,
                to.NodeId,
                null,
                immediateNow,
                immediateNow,
                immediateNow,
                immediateNow,
                null,
                Array.Empty<RobotOrderNode>());
            await _orders.SaveAsync(immediate, ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Заказ {OrderId}: робот уже на узле {Node}, движение не требуется",
                immediateId,
                to.NodeId);
            return immediate;
        }

        // При стоянке в цели планировщик не вызывается: маршрут пуст, узлы собирает сборщик заказа.
        var calculationStarted = _time.GetTimestamp();
        var plan = stationary
            ? RoutePlanResult.Success(
                new PlannedRoute([], 0, 0, 0, 0, double.PositiveInfinity, false, null),
                null)
            : await _planner
                .PlanAsync(new RoutePlanRequest(mapId, options.DefaultAgvProfile, from.Id, to.Id, hasLoad), ct)
                .ConfigureAwait(false);
        if (!plan.Found || plan.Route is null)
        {
            throw new OrderRejectedException(plan.Reason ?? RoutePlanReason.NoPath, "Маршрут не построен.");
        }

        _logger.LogInformation(
            "Заказ {OrderId}: старт {From} -> {To}, lastNodeId={LastNode}, seq={Seq}, позиция {X}/{Y}",
            targetNodeId,
            from.NodeId,
            to.NodeId,
            snapshot?.LastNodeId,
            snapshot?.LastNodeSequenceId,
            snapshot?.PositionX,
            snapshot?.PositionY);

        var orderId = string.IsNullOrWhiteSpace(orderIdOverride)
            ? $"ORD_{await _numbers.NextAsync(ct).ConfigureAwait(false):D5}"
            : orderIdOverride;
        var headerId = _headers.Next();

        // Этап 4: времена ресурсов маршрута и сверка их окон с активными резервами. При
        // Routing:Segments:Enabled окна резервов берутся по каждому ресурсу, а не одним
        // интервалом на весь горизонт. Blocked: заказ не публикуется, причина и ресурс в журнал,
        // диспетчер задач обрабатывает этот конфликт как CAPACITY_BLOCKED.
        var segmentPlan = await PlanSegmentsAsync(
                mapId,
                serialNumber,
                orderId,
                plan.Route,
                graph,
                hasLoad,
                now,
                ct)
            .ConfigureAwait(false);
        var route = RouteFromChosenLegs(plan.Route, segmentPlan.Legs, graph);

        // Маршрут кончился на узле подхода (цель внутри слота непроезжая): действие pick/drop
        // ставится в последнем узле маршрута, координаты паллеты берутся у целевого узла.
        var approachTarget = plan.ApproachNodeId is not null
            && WorkingNodeGeometry.IsWorking(to)
            ? to
            : null;

        var fullRequest = new VdaOrderRequest(
            route,
            graph,
            mapId,
            orderId,
            options.Order.Manufacturer,
            serialNumber,
            headerId,
            now,
            OrderUpdateId: 0,
            FirstNodeTheta: options.Order.FirstNodeTheta,
            RobotX: snapshot?.PositionX,
            RobotY: snapshot?.PositionY,
            RobotTheta: snapshot?.Theta,
            // Завершающее действие только в последнем плече задачи (Д-4). Заказ на зарядку несет
            // в целевом узле ровно одно действие — startCharging: detectObject у станции не нужен
            // и на симуляторе не завершается, оставляя робота в WORKING.
            TerminalActionType: singleLeg && targetNodeActionType is null ? options.Order.TerminalActionType : null,
            ApproachTarget: approachTarget,
            // Стоянка в узле: сообщение начинается тройкой узла-якоря, маршрута нет,
            // действие вил стоит на дубле узла.
            AnchorNode: stationary ? to : null,
            AnchorActionType: stationary ? legAction : null,
            TargetActionType: stationary ? null : legAction,
            SequenceIdBase: 0,
            FirstNodeIsPose: !virtualStartRecovery,
            // Действие целевого узла (startCharging у CHARGING): без вилочных параметров (Д-4).
            TargetNodeActionType: targetNodeActionType,
            TargetNodeActionBlockingType: targetNodeActionBlockingType,
            TargetNodeActionParameters: targetNodeActionParameters,
            // Восстановление застрявшего на ребре: виртуальный узел в фактической позе робота
            // вместо первого узла карты, маршрут и действия сдвигаются на +2.
            VirtualStartRecovery: virtualStartRecovery);

        // PlanJson лежит полный план: нарезка нужна только для отправки и обновлений.
        var planJson = composer.Compose(fullRequest);

        // Два активных заказа не должны одновременно делить ребра маршрута: при движении
        // навстречу в одном коридоре роботы встают в 1.3 м друг от друга, а резервы по
        // времени не спасают от встречи, когда оба уже в коридоре. Второй заказ ждет
        // завершения первого, как задача по одному узлу погрузки (NODE_BUSY).
        if (orderId.StartsWith("TSK:", StringComparison.Ordinal))
        {
            var newEdges = PlanEdgeIds(planJson);
            if (plan.Route is not null)
            {
                foreach (var segment in plan.Route.Segments)
                {
                    if (!string.IsNullOrWhiteSpace(segment.EdgeCode))
                    {
                        newEdges.Add(segment.EdgeCode);
                    }
                }
            }
            var newNodeIds = PlanNodeIds(planJson)
                .Where(nodeId => !nodeId.StartsWith("VIRTUAL_START_", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            if (newEdges.Count > 0 || newNodeIds.Count > 0)
            {
                var active = await _orders.GetActiveAsync(ct).ConfigureAwait(false);
                _logger.LogInformation(
                    "Проверка пересечения маршрута {OrderId} робота {Serial}: ребер {Edges}, узлов {Nodes}, активных заказов {Active}: {ActiveText}",
                    orderId,
                    serialNumber,
                    newEdges.Count,
                    newNodeIds.Count,
                    active.Count,
                    string.Join("; ", active.Select(other =>
                        $"{other.OrderId}/{other.AgvSerialNumber}/{other.Status}/{(string.IsNullOrWhiteSpace(other.PlanJson) ? 0 : PlanNodeIds(other.PlanJson).Count)} узлов")));
                // Один WMS-заказ в работе за раз: встречный коридор узкий, а проверка по
                // планам ненадежна из-за нарезки и коротких маршрутов. Следующая задача
                // ждет, пока предыдущий TSK-заказ не завершится или не отменится.
                var activeWms = active.FirstOrDefault(other =>
                    !string.Equals(other.AgvSerialNumber, serialNumber, StringComparison.Ordinal)
                    && other.OrderId.StartsWith("TSK:", StringComparison.Ordinal));
                if (activeWms is not null)
                {
                    _logger.LogWarning(
                        "Заказ {OrderId} робота {Serial}: активен WMS-заказ {OtherOrder} робота {OtherSerial}, "
                        + "заказ не выдан до его завершения",
                        orderId,
                        serialNumber,
                        activeWms.OrderId,
                        activeWms.AgvSerialNumber);
                    throw new OrderRejectedException(
                        TrafficReservationResult.ReasonBlocked,
                        $"Активен другой WMS-заказ {activeWms.OrderId} робота {activeWms.AgvSerialNumber}.",
                        activeWms.AgvSerialNumber,
                        null);
                }

                foreach (var other in active)
                {
                    if (string.Equals(other.AgvSerialNumber, serialNumber, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var otherEdges = PlanEdgeIds(other.PlanJson);
                    var otherNodes = PlanNodeIds(other.PlanJson);
                    var shared = newEdges.FirstOrDefault(otherEdges.Contains);
                    var sharedNode = shared is null ? newNodeIds.FirstOrDefault(otherNodes.Contains) : null;
                    if (shared is not null || sharedNode is not null)
                    {
                        _logger.LogWarning(
                            "Заказ {OrderId} робота {Serial}: маршрут пересекает активный заказ {OtherOrder} робота {OtherSerial} "
                            + "(ребро {Edge}, узел {Node}), заказ не выдан до завершения встречного маршрута",
                            orderId,
                            serialNumber,
                            other.OrderId,
                            other.AgvSerialNumber,
                            shared ?? "-",
                            sharedNode ?? "-");
                        throw new OrderRejectedException(
                            TrafficReservationResult.ReasonBlocked,
                            $"Маршрут пересекает активный заказ {other.OrderId} робота {other.AgvSerialNumber}.",
                            other.AgvSerialNumber,
                            shared ?? sharedNode);
                    }
                }
            }
        }

        // Этап 4, шаг 4: при Routing:Segments:Enabled робот получает первый участок, а остальные
        // участки держатся в полном плане и уходят обновлениями заказа по мере прохождения.
        // Участок режется по горизонту в безопасной точке ожидания, поэтому робот всегда может
        // остановиться на его последнем узле.
        var segmentPlanSplit = BuildSegmentPlan(
            orderId,
            serialNumber,
            planJson,
            route,
            segmentPlan.Segments);

        var planNodeCount = CountNodes(planJson);
        var chunks = OrderChunkPlanner.Slice(planNodeCount, options.Order.ReleasedNodes);
        var chunk = segmentPlanSplit is { } split
            ? new OrderChunk(0, split.FirstNodeCount)
            : chunks.Count > 0 ? chunks[0] : new OrderChunk(0, planNodeCount);
        var orderJson = chunk.StartIndex == 0 && chunk.NodeCount >= planNodeCount
            ? planJson
            : composer.Compose(fullRequest with
            {
                SliceStartIndex = chunk.StartIndex,
                SliceNodeCount = chunk.NodeCount,
            });

        // Трафик влияет только на выдачу заказа: горизонт нового плана резервируется атомарно,
        // при занятом коридоре заказ не публикуется и не сохраняется (409 TRAFFIC_BLOCKED).
        // В режиме участков резервируется выданный участок: ресурсы за его концом робот не держит.
        // Ключ резерва - идентификатор заказа, а не прошлый заказ из state: иначе продолжение
        // участка резервировалось бы под другим ключом и конфликтовало с собственным резервом.
        var traffic = await _traffic
            .TryReserveForOrderAsync(
                TrafficSnapshot(serialNumber, mapId, snapshot, now, orderId),
                segmentPlanSplit is null ? planJson : orderJson,
                ct,
                segmentPlan.Timeline,
                priority,
                fullPlanJson: segmentPlanSplit is null ? null : planJson)
            .ConfigureAwait(false);

        // Очередь направления этапа 6 не выдала разрешение проезда: это ожидание, а не отказ
        // заказа. Заказ не публикуется, диспетчер возвращает задачу в очередь с причиной
        // DIRECTION_QUEUE: робот освобождается и повторяет попытку следующим проходом.
        if (!traffic.Accepted)
        {
            if (traffic.ReasonCode == TrafficReservationResult.ReasonDirectionQueue)
            {
                _logger.LogWarning(
                    "Заказ {OrderId} робота {Serial}: разрешение направления не выдано, ресурс {Resource}, позиция в очереди {Position}",
                    orderId,
                    serialNumber,
                    traffic.BlockedResourceCode,
                    traffic.QueuePosition);

                throw new OrderRejectedException(
                    TrafficReservationResult.ReasonDirectionQueue,
                    $"Очередь направления: ресурс {traffic.BlockedResourceCode}, позиция {traffic.QueuePosition}.");
            }

            if (traffic.ReasonCode == TrafficReservationResult.ReasonBlocked)
            {
                throw new OrderRejectedException(
                    TrafficReservationResult.ReasonBlocked,
                    $"Коридор занят роботом {traffic.BlockedBySerial}: ресурс {traffic.BlockedResourceCode}.",
                    traffic.BlockedBySerial,
                    traffic.BlockedResourceCode);
            }

            // Нет ресурса или расчет не сопоставлен с планом: заказ не сохранен и не
            // опубликован, иначе робот поедет без резерва.
            throw new OrderRejectedException(
                traffic.ReasonCode ?? TrafficReservationResult.ReasonNoResource,
                $"Трафик заказа не выдан: ресурс {traffic.BlockedResourceCode ?? "нет ресурса"}.");
        }

        var nodes = BuildNodes(planJson, orderId, chunk);
        var order = new RobotOrder(
            orderId,
            serialNumber,
            0,
            RobotOrderStatuses.Sent,
            planJson,
            chunk.NodeCount,
            // Цель всей задачи: Completed только здесь, конец промежуточного плеча заказ не закрывает.
            finalTargetNodeId,
            plan.ApproachNodeId,
            now,
            now,
            null,
            null,
            null,
            nodes);

        // Сначала сохранение, затем публикация: если vrt_RobotOrder не принял заказ (например,
        // OrderId длиннее varchar(32)), робот не должен получить заказ, которого нет в базе.
        // Ошибка сохранения уходит наверх, в ExecuteAsync: задача завершается Failed по общему
        // обработчику, сообщение роботу не публикуется.
        await _orders.SaveAsync(order, ct).ConfigureAwait(false);

        // Участки создаются после сохранения заказа: строка vrt_RouteSegment ссылается на заказ
        // по OrderId, и первым делом фиксируется первый участок в PLANNED, затем его резерв.
        if (segmentPlanSplit is { } segments)
        {
            var created = await _segmentFlow!
                .CreateAsync(segments.Drafts, ct)
                .ConfigureAwait(false);
            if (created.Count > 0)
            {
                await _segmentFlow!.ReserveAsync(created[0], ct).ConfigureAwait(false);
            }
        }

        // Телеметрия этапа 4.5: плановые показатели заказа, участки, рассмотренные варианты
        // и снимок склада на расчет. Записи идут только в очередь фонового писателя и никогда
        // не влияют на выдачу заказа, поэтому вызов идет после сохранения и участков.
        var calculationMs = (int)Math.Round(_time.GetElapsedTime(calculationStarted).TotalMilliseconds);
        _telemetry.RecordOrderPlanned(
            new OrderTelemetryPlan(
                orderId,
                orderId.StartsWith("TSK:", StringComparison.Ordinal) ? orderId : null,
                serialNumber,
                graph.MapKey,
                from.NodeId,
                finalTargetNodeId,
                plan.Route.TotalLengthMeters,
                plan.Route.TotalSeconds,
                segmentPlan.Waits?.Values.Sum() ?? 0,
                calculationMs,
                now,
                BuildTelemetrySegments(now, segmentPlan.Segments),
                segmentPlan.Options ?? []));

        // Снимок склада: активные роботы, занятые и зарезервированные ресурсы маршрута и глубина
        // очереди задач берутся из источника счетчиков. Узкие секции, встречные потоки и
        // интенсивность задач появятся на этапе 6, до него они нули. Ошибка источника не влияет
        // на выдачу заказа: снимок пишется нулями.
        var timeline = segmentPlan.Timeline;
        IReadOnlyCollection<Guid> resourceIds = timeline is null
            ? Array.Empty<Guid>()
            : timeline.Entries
                .Select(entry => entry.ResourceId)
                .Where(resourceId => resourceId != Guid.Empty)
                .Distinct()
                .ToList();
        var snapshotFrom = timeline is { Entries.Count: > 0 } ? timeline.Entries.Min(entry => entry.WindowStart) : now;
        var snapshotTo = timeline is { Entries.Count: > 0 } ? timeline.Entries.Max(entry => entry.WindowEnd) : now;

        await _telemetry
            .RecordSnapshotAsync(
                orderId,
                serialNumber,
                new TelemetryWarehouseQuery(graph.MapKey, resourceIds, snapshotFrom, snapshotTo),
                now,
                ct)
            .ConfigureAwait(false);

        await _publisher
            .PublishAsync(options.Order.Manufacturer, serialNumber, orderJson, ct)
            .ConfigureAwait(false);        LogPublication(orderId, 0, orderJson, to.NodeId, "заказ");
        _logger.LogInformation(
            "Заказ {OrderId} роботу {Serial}: узлов {Nodes} (в сообщении {Sent}, кусков {Chunks}), длина {Length:F2} м",
            orderId,
            serialNumber,
            nodes.Count,
            chunk.NodeCount,
            chunks.Count,
            plan.Route.TotalLengthMeters);

        return order;
    }

    /// <summary>
    /// Причина отказа резерва, которую лечит ожидание чужого ресурса или очереди направления.
    /// Структурный <see cref="TrafficReservationResult.ReasonNoResource"/> ожиданием не является.
    /// </summary>
    /// <param name="reason">Код причины отказа.</param>
    /// <returns><c>true</c>, если ресурс занят или идет очередь направления.</returns>
    private static bool IsTrafficWaitReason(string? reason) =>
        reason is TrafficReservationResult.ReasonBlocked
            or TrafficReservationResult.ReasonDirectionQueue;

    /// <summary>
    /// Маршрут для сборки VDA-сообщения по выбранным ногам расчета: если планировщик трафика
    /// взял обход, публикуется именно он, а не исходный маршрут A*. Без выбранных ног
    /// (расчет пропущен или маршрут пуст) остается исходный маршрут.
    /// </summary>
    /// <param name="original">Исходный маршрут A*.</param>
    /// <param name="legs">Выбранные ребра расчета; <c>null</c> или пусто, если обхода не было.</param>
    /// <param name="graph">Граф карты для определения направления ребер.</param>
    /// <returns>Маршрут выбранного варианта.</returns>
    private static PlannedRoute RouteFromChosenLegs(
        PlannedRoute original,
        IReadOnlyList<RouteTimeLeg>? legs,
        WarehouseGraph graph)
    {
        if (legs is null || legs.Count == 0)
        {
            return original;
        }

        var edges = new Dictionary<string, WarehouseEdge>(StringComparer.Ordinal);
        foreach (var list in graph.Edges.Values)
        {
            foreach (var edge in list)
            {
                edges.TryAdd(edge.EdgeId, edge);
            }
        }

        var segments = new List<RouteSegment>(legs.Count);
        var totalMeters = 0.0;
        var minClearance = double.PositiveInfinity;
        foreach (var leg in legs)
        {
            if (!edges.TryGetValue(leg.EdgeCode, out var edge))
            {
                return original;
            }

            var direction = graph.Nodes.TryGetValue(edge.FromNodeId, out var fromNode)
                && string.Equals(fromNode.NodeId, leg.FromNode.NodeCode, StringComparison.Ordinal)
                ? RouteEdgeDirection.Forward
                : RouteEdgeDirection.Backward;
            segments.Add(new RouteSegment(
                leg.EdgeCode,
                direction,
                leg.LengthMeters,
                SpeedMetersPerSecond: 0,
                leg.ClearanceMeters,
                CostSeconds: 0,
                CumulativeSeconds: 0,
                IsNarrow: false,
                leg.EdgeResourceId,
                Passable: true));
            totalMeters += leg.LengthMeters;
            if (leg.ClearanceMeters < minClearance)
            {
                minClearance = leg.ClearanceMeters;
            }
        }

        return new PlannedRoute(
            segments,
            totalMeters,
            TotalSeconds: 0,
            TotalCost: 0,
            TurnCount: 0,
            minClearance,
            PredictedRisk: original.PredictedRisk,
            original.Reason);
    }

    /// <summary>
    /// Планирует заказ с безопасными интервалами: времена ресурсов маршрута и сверка их окон
    /// с активными резервами. При выключенном <c>Routing:Segments:Enabled</c> или отсутствии
    /// планировщика возвращается пропуск расчета, и окна резервов считаются прежним путем.
    /// </summary>
    /// <param name="mapId">Карта из сообщения робота.</param>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="orderId">Идентификатор создаваемого заказа.</param>
    /// <param name="route">Маршрут планера A*.</param>
    /// <param name="graph">Граф карты: коды узлов и ребер.</param>
    /// <param name="hasLoad">Робот везет груз.</param>
    /// <param name="start">Время старта движения, UTC.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Времена ресурсов либо отказ <c>Blocked</c>.</returns>
    /// <exception cref="OrderRejectedException">Маршрут заблокирован чужим резервом.</exception>
    private async Task<SegmentOrderPlanningResult> PlanSegmentsAsync(
        string mapId,
        string serialNumber,
        string orderId,
        PlannedRoute route,
        WarehouseGraph graph,
        bool hasLoad,
        DateTimeOffset start,
        CancellationToken ct)
    {
        if (_segments is null || !_options.Value.Segments.Enabled)
        {
            return SegmentOrderPlanningResult.Skipped();
        }

        var planned = await _segments
            .PlanAsync(
                new SegmentOrderPlanningRequest(
                    serialNumber,
                    mapId,
                    orderId,
                    start,
                    hasLoad,
                    route,
                    graph),
                ct)
            .ConfigureAwait(false);

        if (planned.IsBlocked)
        {
            _logger.LogWarning(
                "Заказ {OrderId} робота {Serial}: заказ не выдан, ресурс {Resource} занят роботом {Owner}",
                orderId,
                serialNumber,
                planned.BlockedResourceCode,
                planned.BlockedByRobotId);

            throw new OrderRejectedException(
                TrafficReservationResult.ReasonBlocked,
                $"Коридор занят роботом {planned.BlockedByRobotId}: ресурс {planned.BlockedResourceCode}.",
                planned.BlockedByRobotId,
                planned.BlockedResourceCode);
        }

        if (planned.HasTimeline)
        {
            _logger.LogInformation(
                "Заказ {OrderId} робота {Serial}: времена ресурсов посчитаны ({Resources} шт., до {Finish:O})",
                orderId,
                serialNumber,
                planned.Timeline!.Entries.Count,
                planned.Timeline.Finish);
        }

        return planned;
    }

    /// <summary>
    /// Участки заказа для телеметрии: плановые метки считаются от времени постановки заказа,
    /// число ресурсов берется по индексам плана (узлы и ребра участка).
    /// </summary>
    /// <param name="start">Время постановки заказа, UTC.</param>
    /// <param name="ranges">Участки из расчета времен; <c>null</c>, если участки не выдаются.</param>
    /// <returns>Участки для записи телеметрии; пусто, если участков нет.</returns>
    private static IReadOnlyList<OrderTelemetrySegment> BuildTelemetrySegments(
        DateTimeOffset start,
        IReadOnlyList<RouteSegmentRange>? ranges)
    {
        if (ranges is null || ranges.Count == 0)
        {
            return [];
        }

        var segments = new List<OrderTelemetrySegment>(ranges.Count);
        foreach (var range in ranges)
        {
            segments.Add(new OrderTelemetrySegment(
                range.Sequence,
                range.FirstNodeIndex,
                range.LastNodeIndex,
                start.AddSeconds(range.StartSeconds),
                start.AddSeconds(range.EndSeconds),
                range.LastNodeIndex - range.FirstNodeIndex + 2,
                0));
        }

        return segments;
    }

    /// <summary>
    /// Границы участков в номерах узлов плана: участок режется по маршруту планера, а номера
    /// берутся из собранного плана, потому что перед маршрутом бывает префикс (поза робота
    /// или узел-якорь) и нумерация сдвигается.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="planJson">Полный план заказа.</param>
    /// <param name="route">Маршрут планера: число его узлов задает префикс плана.</param>
    /// <param name="ranges">Участки из расчета времен.</param>
    /// <returns>
    /// Черновики участков и число узлов плана для первого участка; <c>null</c>, если участки
    /// не выдаются (выключено, участков нет или план не сходится с маршрутом).
    /// </returns>
    private SegmentPlanSplit? BuildSegmentPlan(
        string orderId,
        string robotId,
        string planJson,
        PlannedRoute route,
        IReadOnlyList<RouteSegmentRange>? ranges)
    {
        if (_segmentFlow is null || !_segmentFlow.IsEnabled || ranges is not { Count: > 0 })
        {
            return null;
        }

        var sequences = PlanNodeSequences(planJson);
        var routeNodes = route.Segments.Count + 1;
        var prefix = sequences.Count - routeNodes;
        if (prefix < 0)
        {
            return null;
        }

        var drafts = new List<RouteSegmentDraft>(ranges.Count);
        foreach (var range in ranges)
        {
            drafts.Add(new RouteSegmentDraft(
                orderId,
                robotId,
                range.Sequence,
                sequences[prefix + range.FirstNodeIndex],
                sequences[prefix + range.LastNodeIndex],
                $"{orderId}:{range.Sequence}"));
        }

        return new SegmentPlanSplit(drafts, prefix + ranges[0].LastNodeIndex + 1);
    }

    /// <summary>Номера <c>sequenceId</c> узлов плана по порядку.</summary>
    private static IReadOnlyList<int> PlanNodeSequences(string planJson)
    {
        using var document = JsonDocument.Parse(planJson);
        var sequences = new List<int>();
        foreach (var node in document.RootElement.GetProperty("nodes").EnumerateArray())
        {
            sequences.Add(node.GetProperty("sequenceId").GetInt32());
        }

        return sequences;
    }

    /// <summary>Разбиение плана на участки: черновики строк и граница первого сообщения.</summary>
    /// <param name="Drafts">Черновики участков в порядке выдачи.</param>
    /// <param name="FirstNodeCount">Сколько узлов плана входит в первый участок.</param>
    private sealed record SegmentPlanSplit(IReadOnlyList<RouteSegmentDraft> Drafts, int FirstNodeCount);

    /// <summary>
    /// Проверяет, что заказ принадлежит задаче WMS (О-7): идентификатор заказа задачи
    /// детерминирован — <c>TSK:&lt;taskId&gt;</c>. Плечи задачи продолжаются только в собственном
    /// заказе: полученный заказ автопереезда или другой задачи — ошибка конфигурации,
    /// чужой заказ при этом не изменяется.
    /// </summary>
    /// <param name="order">Полученный заказ.</param>
    /// <param name="taskOrderId">Идентификатор заказа задачи.</param>
    /// <returns>Тот же заказ, если он принадлежит задаче.</returns>
    /// <exception cref="OrderRejectedException">Заказ принадлежит другому источнику.</exception>
    public RobotOrder EnsureTaskOrder(RobotOrder order, string taskOrderId)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskOrderId);

        if (IsTaskOrderOrReplacement(order.OrderId, taskOrderId))
        {
            return order;
        }

        _logger.LogError(
            "Заказ {OrderId} не принадлежит задаче: ожидался {Expected}. Чужой заказ не изменяется",
            order.OrderId,
            taskOrderId);
        throw new OrderRejectedException(
            ReasonOrderNotOwned,
            $"Заказ {order.OrderId} не принадлежит задаче (ожидался {taskOrderId}).");
    }

    /// <summary>
    /// Заказ задачи или заказ восстановления, последовательно заменивший его: после
    /// застревания плечи продолжаются в <c>ORD_</c>-заказе восстановления.
    /// </summary>
    private bool IsTaskOrderOrReplacement(string orderId, string taskOrderId)
    {
        if (string.Equals(orderId, taskOrderId, StringComparison.Ordinal))
        {
            return true;
        }

        var current = taskOrderId;
        for (var depth = 0; depth < 8; depth++)
        {
            var replacement = GetReplacementOrderId(current);
            if (replacement is null)
            {
                return false;
            }

            if (string.Equals(orderId, replacement, StringComparison.Ordinal))
            {
                return true;
            }

            current = replacement;
        }

        return false;
    }

    /// <summary>
    /// Добавляет к заказу задачи следующее плечо: публикует <c>order update</c> с тем же
    /// <c>orderId</c>, <c>orderUpdateId + 1</c> и нумерацией, продолжающей прошлое сообщение.
    ///
    /// Сообщение плеча начинается на узле-якоре — последнем узле плана заказа, где робот
    /// выполняет действие вил: узел-якорь без курса, ребро <c>VIRTUAL_START_&lt;nodeId&gt;</c>,
    /// дубль узла с курсом к паллете и действием <paramref name="anchorActionType"/>, затем
    /// маршрут до цели плеча с действием <paramref name="targetActionType"/>. Подтверждение
    /// прошлого плеча по <c>state</c> не ожидается: публикация идет сразу (поправка 2, П-1).
    /// </summary>
    /// <param name="orderId">Заказ задачи.</param>
    /// <param name="targetNodeId">Цель плеча.</param>
    /// <param name="hasLoad">Робот везет груз на этом плече.</param>
    /// <param name="anchorActionType">
    /// Тип действия вил на узле-якоре (действие предыдущего плеча); <c>null</c> — без действия.
    /// </param>
    /// <param name="targetActionType">
    /// Тип действия вил в цели плеча; <c>null</c> — без действия (за плечом есть следующее).
    /// </param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Заказ после публикации плеча.</returns>
    /// <exception cref="OrderRejectedException">
    /// <c>ORDER_NOT_ACTIVE</c>, <c>MAX_ORDER_UPDATES</c> или причина планировщика; сообщение
    /// при этом не публикуется.
    /// </exception>
    public async Task<RobotOrder> AppendLegAsync(
        string orderId,
        string targetNodeId,
        bool hasLoad,
        string? anchorActionType,
        string? targetActionType,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetNodeId);

        var order = await _orders.GetAsync(orderId, ct).ConfigureAwait(false)
            ?? throw new OrderRejectedException(ReasonOrderNotActive, $"Заказ {orderId} не найден.");

        // Общий с ApplyStateAsync обработчик робота: продление и смена плеча не дают
        // двух сообщений с одним orderUpdateId. Ожидание чужого трафика идет вне семафора:
        // под ним state не обрабатывался, и заказ проваливался по PROGRESS_TIMEOUT.
        var gate = _serialGates.GetOrAdd(order.AgvSerialNumber, _ => new SemaphoreSlim(1, 1));
        while (true)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            RobotOrder? appended;
            TrafficWaitPendingException? pending;
            try
            {
                appended = await AppendLegCoreAsync(orderId, targetNodeId, hasLoad, anchorActionType, targetActionType, ct)
                    .ConfigureAwait(false);
                pending = null;
            }
            catch (TrafficWaitPendingException wait)
            {
                appended = null;
                pending = wait;
            }
            finally
            {
                gate.Release();
            }

            if (appended is not null)
            {
                return appended;
            }

            NoteTrafficWait(pending!.OrderId, _time.GetUtcNow());
            _logger.LogWarning(
                "Заказ {OrderId}: плечо к {Node} ждёт освобождения ресурса {Resource} робота {Owner}",
                pending.OrderId,
                pending.NodeId,
                pending.ResourceCode,
                pending.OwnerSerial);

            await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);

            var fresh = await _orders.GetAsync(pending.OrderId, ct).ConfigureAwait(false);
            if (fresh is null || !ExtendStatuses.Contains(fresh.Status))
            {
                throw new OrderRejectedException(
                    ReasonOrderNotActive,
                    $"Заказ {pending.OrderId} завершился до выдачи плеча к {pending.NodeId}.");
            }
        }
    }

    private async Task<RobotOrder> AppendLegCoreAsync(
        string orderId,
        string targetNodeId,
        bool hasLoad,
        string? anchorActionType,
        string? targetActionType,
        CancellationToken ct)
    {
        var options = _options.Value;

        // Заказ перечитывается под обработчиком робота: state мог поменять его до входа.
        var order = await _orders.GetAsync(orderId, ct).ConfigureAwait(false);
        if (order is null || !ExtendStatuses.Contains(order.Status))
        {
            throw new OrderRejectedException(
                ReasonOrderNotActive,
                $"Заказ {orderId} не в работе (статус {order?.Status ?? "нет"}).");
        }

        if (order.OrderUpdateId >= options.Order.MaxOrderUpdates)
        {
            throw new OrderRejectedException(
                ReasonMaxOrderUpdates,
                $"Заказ {orderId}: достигнут предел обновлений {options.Order.MaxOrderUpdates}.");
        }

        // Поза робота нужна только для геометрии точки остановки: публикация плеча от нее
        // не зависит (П-1), поэтому ожидания подтверждения здесь нет.
        var snapshot = await _states.GetLatestAsync(order.AgvSerialNumber, ct).ConfigureAwait(false);

        var mapId = PlanMapId(order.PlanJson) ?? snapshot?.MapId;
        var graph = string.IsNullOrWhiteSpace(mapId)
            ? null
            : await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
        if (graph is null)
        {
            throw new OrderRejectedException(RoutePlanReason.MapNotFound, $"Карта '{mapId}' не найдена.");
        }

        // Старт плеча — последний узел плана заказа (П-5), а не узел по снимку робота:
        // робот может стоять между узлами, а продолжение заказа должно начинаться там,
        // где кончилось предыдущее сообщение.
        var from = LegStartNode(graph, order) ?? RobotStartNodeResolver.Resolve(graph, snapshot);
        var to = graph.Nodes.Values.FirstOrDefault(node => node.NodeId == targetNodeId);
        if (from is null || to is null)
        {
            throw new OrderRejectedException(RoutePlanReason.NodeNotFound, "Узел старта или цели не найден на карте.");
        }

        var sendFork = options.Order.SendForkActions;
        var anchorAction = sendFork ? anchorActionType : null;
        var endAction = sendFork ? targetActionType : null;

        // Действие узла-якоря уже стоит в плане заказа (первое сообщение со стоянкой в узле
        // сразу несло действие): повторять его нельзя, иначе робот выполнит вилы дважды.
        if (anchorAction is not null && PlanHasAction(order.PlanJson, from.NodeId, anchorAction))
        {
            anchorAction = null;
        }

        var empty = from.Id == to.Id;
        if (empty && anchorAction is null && endAction is null)
        {
            // Д-7: робот уже в цели плеча, движения и действий нет — сообщение не публикуется.
            _logger.LogInformation(
                "Заказ {OrderId}: плечо к {Node} выполнено без публикации, робот уже в узле",
                orderId,
                to.NodeId);
            return order;
        }

        var plan = empty
            ? RoutePlanResult.Success(
                new PlannedRoute([], 0, 0, 0, 0, double.PositiveInfinity, false, null),
                null)
            : await _planner
                .PlanAsync(new RoutePlanRequest(mapId!, options.DefaultAgvProfile, from.Id, to.Id, hasLoad), ct)
                .ConfigureAwait(false);
        if (!plan.Found || plan.Route is null)
        {
            throw new OrderRejectedException(plan.Reason ?? RoutePlanReason.NoPath, "Маршрут не построен.");
        }

        var lastLeg = string.Equals(to.NodeId, order.TargetNodeId, StringComparison.Ordinal);
        var updateId = order.OrderUpdateId + 1;
        var now = _time.GetUtcNow();

        // В режиме участков новое плечо считается по ресурсам до сборки сообщения:
        // обход планера меняет маршрут, и публиковать нужно именно выбранный обход.
        var legTimeline = await PlanSegmentsAsync(
                mapId!,
                order.AgvSerialNumber,
                order.OrderId,
                plan.Route,
                graph,
                hasLoad,
                now,
                ct)
            .ConfigureAwait(false);
        var route = RouteFromChosenLegs(plan.Route, legTimeline.Legs, graph);

        var request = new VdaOrderRequest(
            route,
            graph,
            mapId!,
            order.OrderId,
            options.Order.Manufacturer,
            order.AgvSerialNumber,
            _headers.Next(),
            now,
            OrderUpdateId: updateId,
            FirstNodeTheta: options.Order.FirstNodeTheta,
            RobotX: snapshot?.PositionX,
            RobotY: snapshot?.PositionY,
            RobotTheta: snapshot?.Theta,
            TerminalActionType: lastLeg ? options.Order.TerminalActionType : null,
            ApproachTarget: plan.ApproachNodeId is not null && WorkingNodeGeometry.IsWorking(to) ? to : null,
            // П-2 и П-4: сообщение начинается тройкой узла-якоря, маршрут идет за ней.
            AnchorNode: from,
            AnchorActionType: anchorAction,
            TargetActionType: endAction,
            // Д-2: номера продолжают прошлое сообщение (эталон: последний узел 12 -> поза 12).
            SequenceIdBase: LastPlanSequenceId(order) ?? 0,
            // П-3: первый узел сообщения N > 0 — узел-якорь с координатами карты и без курса.
            FirstNodeIsPose: false);

        var planJson = composer.Compose(request);
        var planNodeCount = CountNodes(planJson);
        var chunks = OrderChunkPlanner.Slice(planNodeCount, options.Order.ReleasedNodes);
        var chunk = chunks.Count > 0 ? chunks[0] : new OrderChunk(0, planNodeCount);
        var messageJson = chunk.StartIndex == 0 && chunk.NodeCount >= planNodeCount
            ? planJson
            : composer.Compose(request with
            {
                SliceStartIndex = chunk.StartIndex,
                SliceNodeCount = chunk.NodeCount,
            });

        // Узлы прошлого плеча из заказа уходят: PlanJson и узлы хранят только текущее плечо.
        // Резерв трафика пересоберется по новому PlanJson на следующем state.
        var updated = order with
        {
            PlanJson = planJson,
            OrderUpdateId = updateId,
            ReleasedNodeCount = chunk.NodeCount,
            Nodes = BuildNodes(planJson, order.OrderId, chunk),
        };

        var reserved = await _traffic
            .TryReserveForOrderAsync(
                snapshot!,
                messageJson,
                ct,
                legTimeline.Timeline,
                priority: null,
                fullPlanJson: planJson)
            .ConfigureAwait(false);
        if (!reserved.Accepted)
        {
            if (IsTrafficWaitReason(reserved.ReasonCode))
            {
                throw new TrafficWaitPendingException(
                    order.OrderId,
                    to.NodeId,
                    reserved.BlockedResourceCode,
                    reserved.BlockedBySerial);
            }

            // Структурный отказ плана или ресурса повтором не лечится: останавливаемся
            // с явным отказом, а не держим заказ в ожидании трафика до таймаута.
            _logger.LogWarning(
                "Заказ {OrderId}: плечо к {Node} не выдано, {Reason}: ресурс {Resource}",
                order.OrderId,
                to.NodeId,
                reserved.ReasonCode ?? TrafficReservationResult.ReasonNoResource,
                reserved.BlockedResourceCode);
            throw new OrderRejectedException(
                reserved.ReasonCode ?? TrafficReservationResult.ReasonNoResource,
                $"Плечо к {to.NodeId} не выдано: ресурс {reserved.BlockedResourceCode ?? "нет ресурса"}.",
                reserved.BlockedBySerial,
                reserved.BlockedResourceCode);
        }

        // Сначала сохранение, затем публикация: плечо уходит роботу только после того, как заказ
        // с новым orderUpdateId записан в vrt_RobotOrder. Иначе при ошибке записи робот получил бы
        // продолжение заказа, которого нет в базе.
        // Участки прошлого плана закрываются по тому же правилу, что и при завершении заказа:
        // смена плеча заменяет маршрут целиком, но проеханный участок не должен освобождаться.
        // Опубликованные участки (последний узел не дальше последнего опубликованного узла)
        // получают COMPLETED с метками проезда, RELEASED остаются только невыданные, чей первый
        // узел больше последнего опубликованного (стенд: TSK:DZHMB18QH45MSA0ZMDBM99VGRM, средний
        // участок 14..24 освобождался при смене плеча и остался RELEASED без фактических меток,
        // хотя робот его проехал). Резервы снимает диспетчер трафика, как и раньше.
        await CompleteSegmentsAsync(
                order.OrderId,
                "смена плеча",
                ct,
                reachedNodeSequenceId: null,
                publishedThroughNodeSequenceId: LastPublishedSequence(order))
            .ConfigureAwait(false);
        await _orders.SaveAsync(updated, ct).ConfigureAwait(false);

        await _publisher
            .PublishAsync(options.Order.Manufacturer, order.AgvSerialNumber, messageJson, ct)
            .ConfigureAwait(false);
        RememberUpdate(order, updateId, now);
        LogPublication(order.OrderId, updateId, messageJson, to.NodeId, "плечо");
        return updated;
    }

    /// <summary>
    /// Обновляет статус заказа по сообщению <c>state</c>.
    ///
    /// Единственная точка входа автомата. Сообщения одного робота обрабатываются по очереди:
    /// иначе два <c>state</c> подряд дают два продления с одним <c>orderUpdateId</c> (АС-4).
    /// </summary>
    /// <param name="snapshot">Снимок робота.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Заказ после обновления либо <c>null</c>, если заказа нет.</returns>
    public async Task<RobotOrder?> ApplyStateAsync(RobotSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var gate = _serialGates.GetOrAdd(snapshot.SerialNumber, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ApplyStateCoreAsync(snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<RobotOrder?> ApplyStateCoreAsync(RobotSnapshot snapshot, CancellationToken ct)
    {
        var now = _time.GetUtcNow();

        if (_quarantine.ClearIfMoved(snapshot.SerialNumber, snapshot.LastNodeId))
        {
            // Робот ушел с узла, на котором застрял: карантин снят досрочно.
            _logger.LogInformation(
                "Робот {Serial} сдвинулся с узла застревания, карантин снят",
                snapshot.SerialNumber);
        }

        if (_stuckRecoveries.TryGetValue(snapshot.SerialNumber, out var pendingRecovery))
        {
            if (pendingRecovery.Stage == StuckRecoveryStage.AwaitingCalm)
            {
                var (handled, recoveredOrder) = await TryAdvanceStuckRecoveryAsync(
                        pendingRecovery,
                        snapshot,
                        now,
                        ct)
                    .ConfigureAwait(false);
                if (handled)
                {
                    return recoveredOrder;
                }
            }
            else if (pendingRecovery.Stage == StuckRecoveryStage.Published
                && !string.IsNullOrWhiteSpace(snapshot.OrderId)
                && !string.Equals(snapshot.OrderId, pendingRecovery.PublishedOrderId, StringComparison.Ordinal)
                && !string.Equals(snapshot.OrderId, pendingRecovery.OriginalOrderId, StringComparison.Ordinal))
            {
                // Робот перешел к другому заказу: намерение восстановления больше не актуально.
                _stuckRecoveries.TryRemove(snapshot.SerialNumber, out _);
                _recoveryPending.TryRemove(pendingRecovery.OriginalOrderId, out _);
            }
        }

        if (string.IsNullOrWhiteSpace(snapshot.OrderId))
        {
            _stuckWatches.TryRemove(snapshot.SerialNumber, out _);
            return await CloseWithoutOrderIdAsync(snapshot, now, ct).ConfigureAwait(false);
        }

        var order = await _orders.GetAsync(snapshot.OrderId!, ct).ConfigureAwait(false);
        if (order is null)
        {
            _stuckWatches.TryRemove(snapshot.SerialNumber, out _);
            return null;
        }

        // На первом state после выдачи нового заказа робот может еще присылать последний узел
        // и номера прошлого заказа, пока не обработал новое сообщение. Такой прогресс не относится
        // к опубликованному куску: иначе заказ мгновенно продлевается без резерва ресурсов.
        if (_segmentFlow is { IsEnabled: true })
        {
            snapshot = WithoutUnpublishedProgress(snapshot, order);
        }

        _telemetry.ObserveOrderState(order, snapshot);

        var status = order.Status;
        var failure = order.FailureReason;
        DateTimeOffset? acceptedAt = order.AcceptedAt;
        DateTimeOffset? completedAt = order.CompletedAt;

        // Строка 10 таблицы §3.1: устаревшая версия заказа игнорируется целиком.
        if (snapshot.OrderUpdateId < order.OrderUpdateId)
        {
            return order;
        }

        var blockingError = RobotErrorClassifier.HasBlockingError(snapshot);
        if (blockingError && ActiveStatuses.Contains(status))
        {
            // Строки 2 и 3: до первого сдвига с первого узла плана заказ еще не поехал — Rejected.
            status = order.Status == RobotOrderStatuses.Sent && !HasMovedFromFirstNode(order, snapshot.LastNodeId)
                ? RobotOrderStatuses.Rejected
                : RobotOrderStatuses.Failed;
            failure = ReasonRobotError;
        }
        else if (status == RobotOrderStatuses.Sent)
        {
            status = RobotOrderStatuses.Accepted;
            acceptedAt = now;
        }

        var nodes = MergeNodes(order, snapshot, out var reachedLast);

        if (status == RobotOrderStatuses.Accepted && (snapshot.Driving || nodes.Any(node => node.Reached)))
        {
            status = RobotOrderStatuses.Executing;
        }

        if (ActiveStatuses.Contains(status) && HasFinishedCancelAction(snapshot))
        {
            status = RobotOrderStatuses.Cancelled;
        }

        // Ошибка действия вил текущего плеча: заказ проваливается, cancelOrder не отправляется (Д-9).
        if (ActiveStatuses.Contains(status) && HasFailedPlanAction(order, snapshot))
        {
            status = RobotOrderStatuses.Failed;
            failure = ReasonRobotError;
        }

        // Закрытие заказа только в цели всей задачи (Д-6 spec-order-updates): пройден последний
        // узел текущего сообщения и это TargetNodeId. Конец промежуточного плеча заказ не закрывает.
        // Пустые nodeStates/edgeStates доказательством финиша не считаются (АС-1, Д-2).
        var reachedTarget = !string.IsNullOrWhiteSpace(order.TargetNodeId)
            && string.Equals(snapshot.LastNodeId, order.TargetNodeId, StringComparison.Ordinal);

        // Запоминаем все увиденные активные действия до проверки завершения: симулятор удаляет
        // FINISHED действие из actionStates, и без этой отметки оно считалось бы не начатым.
        if (snapshot.ActionStates is { Count: > 0 } observedActions)
        {
            var seenActions = _seenPlanActions.GetOrAdd(order.OrderId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            foreach (var action in observedActions)
            {
                seenActions.TryAdd(action.ActionId, 0);
            }
        }

        if (status == RobotOrderStatuses.Executing
            && !snapshot.Driving
            && !HasRunningAction(snapshot)
            && ArePlanActionsFinished(order, snapshot)
            && reachedLast
            && reachedTarget)
        {
            status = RobotOrderStatuses.Completed;
            completedAt = now;
        }

        if (status == RobotOrderStatuses.Completed)
        {
            // Заказ закрыт: пройден весь план, отметку получают и узлы без отдельного lastNodeId.
            nodes = nodes.Select(node => node.Reached ? node : node with { Reached = true }).ToList();
        }

        var stuckCancelSent = false;
        try
        {
            stuckCancelSent = await ObserveStuckAsync(order with { Status = status }, snapshot, now, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Робот {Serial}: ошибка проверки застревания на ребре",
                snapshot.SerialNumber);
        }

        if (stuckCancelSent)
        {
            // cancelOrder уже перевел заказ в Cancelled и снял резервы (SendInstantActionAsync):
            // локальный снимок state не должен вернуть старый заказ в активный статус.
            var cancelled = await _orders.GetAsync(order.OrderId, ct).ConfigureAwait(false)
                ?? (order with { Status = RobotOrderStatuses.Cancelled });
            ForgetOrder(order.OrderId);
            _logger.LogInformation(
                "Заказ {OrderId}: отменен для восстановления застрявшего робота {Serial}",
                cancelled.OrderId,
                snapshot.SerialNumber);
            return cancelled;
        }

        var changed = status != order.Status
            || !nodes.SequenceEqual(order.Nodes)
            || acceptedAt != order.AcceptedAt
            || completedAt != order.CompletedAt
            || failure != order.FailureReason;

        if (!changed && !ExtendStatuses.Contains(status))
        {
            await _traffic.OnStateAsync(snapshot, order.PlanJson, ct).ConfigureAwait(false);
            return order;
        }

        var updated = order with
        {
            Status = status,
            AcceptedAt = acceptedAt,
            CompletedAt = completedAt,
            FailureReason = failure,
            Nodes = nodes,
        };

        if (ExtendStatuses.Contains(status))
        {
            updated = await ExtendPlanAsync(updated, snapshot, ct).ConfigureAwait(false);
        }

        await _orders.SaveAsync(updated, ct).ConfigureAwait(false);
        _logger.LogInformation("Заказ {OrderId}: статус {Status}", updated.OrderId, updated.Status);

        TrackProgress(updated, snapshot, now);

        if (ActiveStatuses.Contains(updated.Status))
        {
            await _traffic.OnStateAsync(snapshot, updated.PlanJson, ct).ConfigureAwait(false);
            return updated;
        }

        ForgetOrder(updated.OrderId);

        // Завершение заказа закрывает участки: пройденные получают COMPLETED, невыданные
        // освобождаются. Отмена и провал идут прежним путем освобождения.
        if (string.Equals(updated.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
        {
            await CompleteSegmentsAsync(
                    updated.OrderId,
                    updated.Status,
                    ct,
                    LastReachedSequence(updated, snapshot),
                    LastPublishedSequence(updated))
                .ConfigureAwait(false);
        }
        else
        {
            await ReleaseSegmentsAsync(updated.OrderId, updated.Status, ct).ConfigureAwait(false);
        }

        if (string.Equals(updated.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
        {
            await _traffic.ReleaseAsync(updated.AgvSerialNumber, ct).ConfigureAwait(false);
            await HoldPositionAsync(snapshot, ct).ConfigureAwait(false);
        }
        else
        {
            // Отмена/провал по state: снимаем резервы только при подтвержденной остановке.
            await ReleaseTrafficAfterFailureAsync(updated, snapshot, now, updated.Status, ct).ConfigureAwait(false);
        }

        // Телеметрия этапа 4.5: фактические показатели, остановки, пробег, статус и фактические
        // метки участков дописываются в строки, заведенные при создании заказа.
        await _telemetry.RecordOrderFinishedAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    /// <summary>
    /// Робот очистил <c>orderId</c>. Если у робота есть активный заказ и <c>lastNodeId</c> доказывает
    /// финиш — заказ закрывается (строка 7 таблицы §3.1, риск Р-1), иначе только освобождаются резервы.
    /// </summary>
    private async Task<RobotOrder?> CloseWithoutOrderIdAsync(
        RobotSnapshot snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var order = await _orders
            .GetActiveForRobotAsync(snapshot.SerialNumber, ct)
            .ConfigureAwait(false);

        if (order is null || !ActiveStatuses.Contains(order.Status))
        {
            await _traffic.ReleaseAsync(snapshot.SerialNumber, ct).ConfigureAwait(false);
            await HoldPositionAsync(snapshot, ct).ConfigureAwait(false);
            return null;
        }

        // Только цель всей задачи: последний узел промежуточного плеча заказ не закрывает (Д-6).
        var finished = !string.IsNullOrWhiteSpace(snapshot.LastNodeId)
            && string.Equals(snapshot.LastNodeId, order.TargetNodeId, StringComparison.Ordinal);

        if (!finished)
        {
            // Точного совпадения с целью плана нет: заказ не трогаем, чтобы не закрыть чужой.
            await _traffic.ReleaseAsync(snapshot.SerialNumber, ct).ConfigureAwait(false);
            await HoldPositionAsync(snapshot, ct).ConfigureAwait(false);
            return null;
        }

        var completed = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = order.CompletedAt ?? now,
            Nodes = MergeNodes(order, snapshot, out _)
                .Select(node => node with { Reached = true })
                .ToList(),
        };

        await _orders.SaveAsync(completed, ct).ConfigureAwait(false);

        // Робот доехал до цели и очистил orderId: пройденным считается последний опубликованный
        // узел, поэтому опубликованный участок закрывается, а невыданные освобождаются.
        await CompleteSegmentsAsync(
                completed.OrderId,
                RobotOrderStatuses.Completed,
                ct,
                snapshot.LastNodeSequenceId ?? LastPublishedSequence(completed),
                LastPublishedSequence(completed))
            .ConfigureAwait(false);
        await _traffic.ReleaseAsync(snapshot.SerialNumber, ct).ConfigureAwait(false);
        await HoldPositionAsync(snapshot, ct).ConfigureAwait(false);
        await _telemetry.RecordOrderFinishedAsync(completed, ct).ConfigureAwait(false);
        ForgetOrder(completed.OrderId);
        _logger.LogInformation(
            "Заказ {OrderId} закрыт по lastNodeId {Node}: робот очистил orderId",
            completed.OrderId,
            snapshot.LastNodeId);

        return completed;
    }

    /// <summary>
    /// Публикует обновление заказа, когда кусок почти исчерпан: план продолжается от последнего
    /// достигнутого узла, <c>orderUpdateId</c> растет, нумерация исходного плана сохраняется.
    /// </summary>
    private async Task<RobotOrder> ExtendPlanAsync(RobotOrder order, RobotSnapshot snapshot, CancellationToken ct)
    {
        // Этап 4, шаг 4: при включенных участках продолжение выдается участком, а не куском плана.
        if (_segmentFlow is { IsEnabled: true } segmentFlow)
        {
            return await ExtendSegmentAsync(order, snapshot, segmentFlow, ct).ConfigureAwait(false);
        }

        var orderOptions = _options.Value.Order;

        // В режиме ReleasedNodes = 0 робот получил весь маршрут: чанков и обновлений нет,
        // newBaseRequest ни к чему не обязывает.
        if (orderOptions.ReleasedNodes <= 0)
        {
            if (snapshot.NewBaseRequest)
            {
                _logger.LogInformation(
                    "Заказ {OrderId}: newBaseRequest проигнорирован, режим ReleasedNodes=0",
                    order.OrderId);
            }

            return order;
        }

        if (string.IsNullOrWhiteSpace(order.PlanJson))
        {
            return order;
        }

        if (!ExtendStatuses.Contains(order.Status))
        {
            return order;
        }

        // Строка 11 таблицы §3.1: версия робота больше нашей — продление не выполняется,
        // наш OrderUpdateId не переписывается. Продление идет только вровень с нашей версией.
        if (!string.Equals(snapshot.OrderId, order.OrderId, StringComparison.Ordinal)
            || snapshot.OrderUpdateId != order.OrderUpdateId)
        {
            return order;
        }

        if (order.OrderUpdateId >= orderOptions.MaxOrderUpdates)
        {
            _logger.LogWarning(
                "Заказ {OrderId}: достигнут предел обновлений {Max}",
                order.OrderId,
                orderOptions.MaxOrderUpdates);
            return order;
        }

        var reached = order.Nodes.Where(node => node.Reached).Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal);

        // AGV выставляет newBaseRequest, когда его базовый план исчерпан: как в AGVControl,
        // строим продолжение от последнего достигнутого узла, не дожидаясь счётчика узлов.
        var remaining = snapshot.NewBaseRequest ? 0 : snapshot.LastNodeSequenceId is { } lastSeq
            ? VdaOrderUpdater.CountUnreachedInChunk(
                order.PlanJson,
                lastSeq,
                orderOptions.ReleasedNodes,
                snapshot.NodeStates)
            : VdaOrderUpdater.CountUnreachedReleased(order.PlanJson, reached);

        _logger.LogInformation(
            "Заказ {OrderId}: продление, seq={Seq}, осталось={Remaining}, версия={Version}",
            order.OrderId,
            snapshot.LastNodeSequenceId,
            remaining,
            order.OrderUpdateId);

        if (remaining > 1)
        {
            return order;
        }

        var now = _time.GetUtcNow();
        if (_lastUpdate.TryGetValue(order.AgvSerialNumber, out var last) && now - last < UpdateThrottle)
        {
            return order;
        }

        var reachedSequence = snapshot.LastNodeSequenceId
            ?? order.Nodes.Where(node => node.Reached).Select(node => node.SequenceId).DefaultIfEmpty(-1).Max();
        if (_lastUpdateSequence.TryGetValue(order.AgvSerialNumber, out var lastSequence)
            && reachedSequence <= lastSequence)
        {
            return order;
        }

        var releasedNodes = orderOptions.ReleasedNodes;
        var updateJson = VdaOrderUpdater.BuildUpdate(
            order.PlanJson,
            order.OrderUpdateId + 1,
            releasedNodes,
            _headers.Next(),
            now,
            snapshot.LastNodeId,
            snapshot.LastNodeSequenceId,
            reached);

        if (updateJson is null)
        {
            return order;
        }

        await _publisher
            .PublishAsync(orderOptions.Manufacturer, order.AgvSerialNumber, updateJson, ct)
            .ConfigureAwait(false);
        _lastUpdate[order.AgvSerialNumber] = now;
        _lastUpdateSequence[order.AgvSerialNumber] = reachedSequence;
        RememberUpdate(order, order.OrderUpdateId + 1, now);
        LogPublication(order.OrderId, order.OrderUpdateId + 1, updateJson, LastPlanNodeId(order), "продление");

        var updatedNodes = BuildNodesFromPlan(updateJson, order.OrderId, reached);
        _logger.LogInformation(
            "Заказ {OrderId}: обновление {Version}, узлов в плане {Nodes}",
            order.OrderId,
            order.OrderUpdateId + 1,
            updatedNodes.Count);

        return order with
        {
            PlanJson = updateJson,
            OrderUpdateId = order.OrderUpdateId + 1,
            ReleasedNodeCount = updatedNodes.Count,
            Nodes = updatedNodes,
        };
    }

    /// <summary>
    /// Выдает продолжение движения участком: когда робот прошел <c>Routing:Segments:ExtendAtPercent</c>
    /// текущего участка, публикуется <c>order update</c> с узлами и ребрами следующего участка.
    /// Если начальный расчет не нарезал следующий участок, он создается здесь же: номер
    /// на единицу больше, границы продолжают предыдущий участок, ключ выдачи свой.
    ///
    /// Ресурсы следующего участка резервируются до публикации. Если резерв не удался, продолжения
    /// нет: участок помечается <c>FAILED</c> (в <c>PLANNED</c> он не остается), робот доезжает
    /// до последнего узла текущего участка и ждет там, а причина и ресурс уходят в журнал.
    /// Следующая попытка на новом достигнутом узле создает участок со своим номером и ключом.
    /// Повтор выдачи по тому же достигнутому узлу не делается: отклоненное
    /// роботом обновление не повторяется, заказ падает по <c>UPDATE_NOT_ACCEPTED</c>
    /// (<see cref="CheckTimeoutsAsync"/>).
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="snapshot">Снимок робота.</param>
    /// <param name="flow">Участки заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Заказ с выданным участком либо без изменений.</returns>
    private async Task<RobotOrder> ExtendSegmentAsync(
        RobotOrder order,
        RobotSnapshot snapshot,
        SegmentOrderFlow flow,
        CancellationToken ct)
    {
        // Список активных заказов читается без дочерних узлов: для продления нужны узлы
        // плана, иначе неизвестен последний опубликованный узел и проверка прогресса не работает.
        if (order.Nodes.Count == 0)
        {
            order = await _orders.GetAsync(order.OrderId, ct).ConfigureAwait(false) ?? order;
        }

        if (string.IsNullOrWhiteSpace(order.PlanJson) || !ExtendStatuses.Contains(order.Status))
        {
            return order;
        }

        // Снимок из хранилища (повтор выдачи по таймеру) тоже может нести чужой прогресс.
        snapshot = WithoutUnpublishedProgress(snapshot, order);

        // Строка 11 таблицы §3.1: продолжение идет вровень с нашей версией заказа.
        // Робот мог применить наше обновление раньше, чем оно сохранилось у нас (публикация
        // и запись не атомарны): тогда номер робота больше нашего, и прежняя строгая сверка
        // блокировала продление навсегда - маршрут обрывался на границе участка.
        if (!string.Equals(snapshot.OrderId, order.OrderId, StringComparison.Ordinal))
        {
            return order;
        }

        if (snapshot.OrderUpdateId < order.OrderUpdateId)
        {
            // Робот еще не применил последнее обновление: продолжение не выдаем.
            return order;
        }

        if (snapshot.OrderUpdateId > order.OrderUpdateId)
        {
            _logger.LogWarning(
                "Заказ {OrderId}: робот сообщает orderUpdateId {Robot}, у нас {Ours}: подтягиваем номер и продолжаем выдачу",
                order.OrderId,
                snapshot.OrderUpdateId,
                order.OrderUpdateId);

            order = order with { OrderUpdateId = snapshot.OrderUpdateId };
        }

        var orderOptions = _options.Value.Order;
        if (order.OrderUpdateId >= orderOptions.MaxOrderUpdates)
        {
            _logger.LogWarning(
                "Заказ {OrderId}: достигнут предел обновлений {Max}",
                order.OrderId,
                orderOptions.MaxOrderUpdates);
            return order;
        }

        var reachedSequence = snapshot.LastNodeSequenceId
            ?? order.Nodes.Where(node => node.Reached).Select(node => node.SequenceId).DefaultIfEmpty(-1).Max();
        if (reachedSequence < 0)
        {
            return order;
        }

        var segments = await flow.GetAsync(order.OrderId, ct).ConfigureAwait(false);
        if (segments.Count == 0)
        {
            return order;
        }

        // Жизненный цикл: первый пройденный узел участка - IN_PROGRESS, последний - COMPLETED.
        segments = await flow.TrackAsync(segments, reachedSequence, ct).ConfigureAwait(false);

        // Проваленные участки в выдаче не участвуют: резерв им не дали, робот их не получил.
        // Иначе отказ резерва оставлял бы участок перед роботом навсегда.
        var issued = segments
            .Where(segment => segment.Status != RouteSegmentStatus.Failed)
            .ToList();

        var next = RouteSegmentProgress.NextToIssue(issued);
        if (next is null)
        {
            // Начальный расчет нарезал заказ не целиком: продолжение создается здесь же, иначе
            // заказ упирается в последний участок и дальше не идет (стенд: одна строка 0..12).
            next = await CreateContinuationAsync(order, segments, flow, ct).ConfigureAwait(false);
            if (next is null)
            {
                return order;
            }

            issued.Add(next);
        }

        var current = RouteSegmentProgress.Previous(issued, next);
        if (current is null)
        {
            return order;
        }

        if (reachedSequence < current.LastNodeSequenceId
            && !RouteSegmentProgress.IsPassedPercent(current, reachedSequence, flow.ExtendAtPercent))
        {
            return order;
        }

        var now = _time.GetUtcNow();
        if (_lastUpdate.TryGetValue(order.AgvSerialNumber, out var last) && now - last < UpdateThrottle)
        {
            return order;
        }

        // Одна попытка на достигнутый узел: без реального прогресса обновление не повторяется.
        // Исключение: следующий участок еще PLANNED (не выдан). Его повторная попытка на том же
        // достигнутом узле допустима: иначе после завершения текущего участка продолжение
        // не публикуется и заказ упирается в конец участка до PROGRESS_TIMEOUT.
        if (next.Status != RouteSegmentStatus.Planned
            && _lastUpdateSequence.TryGetValue(order.AgvSerialNumber, out var lastSequence)
            && reachedSequence <= lastSequence)
        {
            return order;
        }

        var reached = order.Nodes
            .Where(node => node.Reached)
            .Select(node => node.NodeId)
            .ToHashSet(StringComparer.Ordinal);

        // Продолжение кончается последним узлом следующего участка и начинается со стыка:
        // последнего опубликованного узла заказа. Нумерация берется из заказа, а не из state
        // робота: state может прислать нулевой узел, и продолжение повторило бы уже отправленные
        // узлы - робот отвергает такой update (стенд: 0..14, затем снова 0..24, UPDATE_NOT_ACCEPTED).
        var publishedThrough = order.Nodes
            .Where(node => node.Released)
            .Select(node => (int?)node.SequenceId)
            .Max();

        var updateJson = VdaOrderUpdater.BuildUpdate(
            order.PlanJson,
            order.OrderUpdateId + 1,
            releasedNodeCount: 0,
            _headers.Next(),
            now,
            snapshot.LastNodeId,
            snapshot.LastNodeSequenceId,
            reached,
            upToNodeSequenceId: next.LastNodeSequenceId,
            fromNodeSequenceId: publishedThrough);

        if (updateJson is null)
        {
            return order;
        }

        var reserved = await _traffic
            .TryReserveForOrderAsync(snapshot, updateJson, ct, fullPlanJson: order.PlanJson)
            .ConfigureAwait(false);

        _lastUpdate[order.AgvSerialNumber] = now;

        if (!reserved.Accepted)
        {
            if (IsTrafficWaitReason(reserved.ReasonCode))
            {
                // Ожидание чужого ресурса это не отсутствие прогресса: робот уступает по правилам
                // трафика. Фиксируем начало ожидания, чтобы PROGRESS_TIMEOUT не проваливал заказ.
                NoteTrafficWait(order.OrderId, now);

                // Отказ резерва по занятости: участок остается PLANNED и уходит в ожидание.
                // Раньше он помечался FAILED и выходил из выдачи, из-за этого маршрут обрывался
                // на середине: робот доезжал до конца изданного участка и стоял без продолжения.
                // Теперь участок вернется в выдачу при следующей проверке (CheckTimeouts повторяет
                // выдачу каждую итерацию), как только держатель ресурса уедет.
                _logger.LogWarning(
                    "Заказ {OrderId}: участок {Sequence} ждёт освобождения ресурса {Resource} (робот {Owner}): "
                    + "продолжение будет выдано после освобождения, робот стоит на узле {Node}",
                    order.OrderId,
                    next.Sequence,
                    reserved.BlockedResourceCode,
                    reserved.BlockedBySerial,
                    current.LastNodeSequenceId);
            }
            else
            {
                // Структурный отказ плана/ресурса не ожидание: без отметки ожидания
                // сработает штатный таймаут прогресса с явной диагностикой.
                _logger.LogError(
                    "Заказ {OrderId}: участок {Sequence} не выдан, {Reason}: ресурс {Resource}",
                    order.OrderId,
                    next.Sequence,
                    reserved.ReasonCode ?? TrafficReservationResult.ReasonNoResource,
                    reserved.BlockedResourceCode);
            }

            return order;
        }

        _lastUpdateSequence[order.AgvSerialNumber] = reachedSequence;

        await flow.ReserveAsync(next, ct).ConfigureAwait(false);
        await _publisher
            .PublishAsync(orderOptions.Manufacturer, order.AgvSerialNumber, updateJson, ct)
            .ConfigureAwait(false);
        RememberUpdate(order, order.OrderUpdateId + 1, now);
        LogPublication(order.OrderId, order.OrderUpdateId + 1, updateJson, LastPlanNodeId(order), "участок");

        var updatedNodes = BuildNodesFromPlan(updateJson, order.OrderId, reached);
        _logger.LogInformation(
            "Заказ {OrderId}: участок {Sequence} выдан, обновление {Version}, узлов {Nodes}",
            order.OrderId,
            next.Sequence,
            order.OrderUpdateId + 1,
            updatedNodes.Count);

        // PlanJson остается полным планом: следующий участок режется из него же.
        var extended = order with
        {
            OrderUpdateId = order.OrderUpdateId + 1,
            ReleasedNodeCount = updatedNodes.Count,
            Nodes = updatedNodes,
        };

        // Номер обновления сохраняется сразу после публикации: иначе робот уже работает
        // по новому обновлению, а у нас записан старый номер, и сверка в начале метода
        // блокирует следующее продление (маршрут обрывается на границе участка).
        await _orders.SaveAsync(extended, ct).ConfigureAwait(false);

        return extended;
    }

    /// <summary>
    /// Создает следующий участок заказа, когда начальный расчет не нарезал его заранее:
    /// номер растет на единицу, границы продолжают последний участок до конца плана,
    /// ключ выдачи свой (<c>OrderId:Sequence</c>) — повторное продление второй участок
    /// с тем же номером не создает.
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="segments">Участки заказа в порядке выдачи.</param>
    /// <param name="flow">Участки заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Новый участок в <c>PLANNED</c> либо <c>null</c>: план кончился или предел участков.</returns>
    private async Task<RouteSegmentEntry?> CreateContinuationAsync(
        RobotOrder order,
        IReadOnlyList<RouteSegmentEntry> segments,
        SegmentOrderFlow flow,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(order.PlanJson) || segments.Count == 0)
        {
            return null;
        }

        // Границы продолжают последний выданный участок: проваленный участок роботу не доехал,
        // поэтому продолжение начинается там, где кончился последний доставленный участок.
        var delivered = segments
            .Where(segment => segment.Status != RouteSegmentStatus.Failed)
            .OrderBy(segment => segment.Sequence)
            .LastOrDefault();

        var last = delivered ?? segments.OrderBy(segment => segment.Sequence).Last();
        var planSequences = PlanNodeSequences(order.PlanJson);
        if (planSequences.Count == 0)
        {
            return null;
        }

        var planLastSequenceId = planSequences[^1];
        var sequence = segments.Max(segment => segment.Sequence) + 1;
        if (last.LastNodeSequenceId >= planLastSequenceId
            || sequence > _options.Value.Segments.MaxSegmentsPerOrder)
        {
            return null;
        }

        var draft = new RouteSegmentDraft(
            order.OrderId,
            order.AgvSerialNumber,
            sequence,
            last.LastNodeSequenceId,
            planLastSequenceId,
            $"{order.OrderId}:{sequence}");

        var created = await flow.CreateAsync([draft], ct).ConfigureAwait(false);
        if (created.Count == 0)
        {
            return null;
        }

        var segment = created[0];
        _logger.LogInformation(
            "Заказ {OrderId}: создан следующий участок {Sequence}, узлы {First}-{Last}",
            order.OrderId,
            segment.Sequence,
            segment.FirstNodeSequenceId,
            segment.LastNodeSequenceId);

        return segment;
    }

    /// <summary>
    /// Освобождает участки заказа вместе с его резервами: при отмене, смене плеча и завершении.
    /// Резервы снимает диспетчер трафика по <c>OrderId</c>: отдельной связи участка и резерва нет.
    /// </summary>
    /// <param name="orderId">Заказ.</param>
    /// <param name="reason">Причина освобождения для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Задача освобождения.</returns>
    private async Task ReleaseSegmentsAsync(string orderId, string reason, CancellationToken ct)
    {
        if (_segmentFlow is null || !_segmentFlow.IsEnabled || string.IsNullOrWhiteSpace(orderId))
        {
            return;
        }

        try
        {
            await _segmentFlow.ReleaseAsync(orderId, reason, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
        {
            // Освобождение не должно ломать автомат статусов заказа: участок остается как есть,
            // причина в журнале.
            _logger.LogWarning(
                "Заказ {OrderId}: участки не освобождены ({Reason}), причина: {Error}",
                orderId,
                reason,
                error.Message);
        }
    }

    /// <summary>
    /// Закрывает участки завершенного заказа: участок, чей последний узел робот прошел,
    /// получает <c>COMPLETED</c>, невыданные и непройденные освобождаются. Резервы снимает
    /// диспетчер трафика по тому же заказу.
    /// </summary>
    /// <param name="orderId">Заказ.</param>
    /// <param name="reason">Причина закрытия для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="reachedNodeSequenceId">Номер последнего пройденного узла плана.</param>
    /// <param name="publishedThroughNodeSequenceId">Номер последнего опубликованного роботу узла плана.</param>
    /// <returns>Задача закрытия.</returns>
    private async Task CompleteSegmentsAsync(
        string orderId,
        string reason,
        CancellationToken ct,
        int? reachedNodeSequenceId = null,
        int? publishedThroughNodeSequenceId = null)
    {
        if (_segmentFlow is null || !_segmentFlow.IsEnabled || string.IsNullOrWhiteSpace(orderId))
        {
            return;
        }

        try
        {
            await _segmentFlow
                .CompleteAsync(orderId, reason, ct, reachedNodeSequenceId, publishedThroughNodeSequenceId)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
        {
            // Закрытие участков не должно ломать автомат статусов заказа: участок остается
            // как есть, причина в журнале.
            _logger.LogWarning(
                "Заказ {OrderId}: участки не закрыты ({Reason}), причина: {Error}",
                orderId,
                reason,
                error.Message);
        }
    }

    /// <summary>
    /// Номер последнего пройденного узла плана: из <c>state</c> робота, а если робот его не прислал -
    /// последний опубликованный узел заказа. По нему завершение отличает пройденный участок
    /// (<c>COMPLETED</c>) от невыданного (<c>RELEASED</c>).
    /// </summary>
    /// <param name="order">Заказ после обновления.</param>
    /// <param name="snapshot">Снимок робота.</param>
    /// <returns>Номер узла либо <c>null</c>, если узлов нет.</returns>
    private static int? LastReachedSequence(RobotOrder order, RobotSnapshot snapshot) =>
        snapshot.LastNodeSequenceId ?? LastPublishedSequence(order);

    /// <summary>
    /// Номер последнего опубликованного роботу узла заказа.
    /// </summary>
    /// <param name="order">Заказ.</param>
    /// <returns>Номер узла либо <c>null</c>, если публикаций не было.</returns>
    private static int? LastPublishedSequence(RobotOrder order) =>
        order.Nodes
            .Where(node => node.Released)
            .Select(node => (int?)node.SequenceId)
            .Max();

    /// <summary>
    /// Возвращает заказ по идентификатору.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <param name="ct">Отмена.</param>
    /// <returns>Заказ или <c>null</c>.</returns>
    public Task<RobotOrder?> GetOrderAsync(string orderId, CancellationToken ct) =>
        _orders.GetAsync(orderId, ct);

    /// <summary>
    /// Проверяет, есть ли у робота незавершенный заказ.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="ct">Отмена.</param>
    /// <returns><c>true</c>, если заказ в работе.</returns>
    public async Task<bool> HasActiveOrderAsync(string serialNumber, CancellationToken ct)
    {
        var active = await _orders.GetActiveAsync(ct).ConfigureAwait(false);
        return active.Any(order => string.Equals(order.AgvSerialNumber, serialNumber, StringComparison.Ordinal));
    }

    /// <summary>
    /// Отправляет pick/drop как instantAction, как это делает AGVControl: координаты паллеты
    /// берутся от текущей позы робота на расстоянии длины корпуса.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="actionType">Тип действия: pick или drop.</param>
    /// <param name="ct">Отмена.</param>
    /// <returns>Идентификатор действия.</returns>
    public async Task<string> TriggerForkAsync(string serialNumber, string actionType, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionType);

        var snapshot = await _states.GetLatestAsync(serialNumber, ct).ConfigureAwait(false)
            ?? throw new OrderRejectedException(RoutePlanReason.NodeNotFound, "Нет состояния робота для действия вил.");

        var options = _options.Value;
        var length = options.AgvProfiles.TryGetValue(options.DefaultAgvProfile, out var profile)
            ? profile.LengthMeters
            : 1.455;
        var distance = length + 0.05;

        var containerX = snapshot.PositionX + (distance * Math.Cos(snapshot.Theta));
        var containerY = snapshot.PositionY + (distance * Math.Sin(snapshot.Theta));

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["containerTypeId"] = "0",
            ["containerX"] = containerX,
            ["containerY"] = containerY,
            ["containerTheta"] = snapshot.Theta,
            ["onlyFork"] = true,
            ["autoReturnNode"] = false,
            ["noScan"] = false,
        };

        var actionId = Guid.NewGuid().ToString("N");
        var payload = VdaInstantActionPayload.Build(actionType, actionId, _time.GetUtcNow(), parameters);
        await _publisher.PublishInstantActionAsync(options.Order.Manufacturer, serialNumber, payload, ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Роботу {Serial} отправлено действие {Action} ({ActionId}), паллета {X}/{Y}",
            serialNumber,
            actionType,
            actionId,
            Math.Round(containerX, 3),
            Math.Round(containerY, 3));

        return actionId;
    }

    /// <summary>
    /// Возвращает статус действия робота из последнего состояния.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="actionId">Идентификатор действия.</param>
    /// <param name="ct">Отмена.</param>
    /// <returns>Статус действия или <c>null</c>.</returns>
    public async Task<string?> GetActionStatusAsync(string serialNumber, string actionId, CancellationToken ct)
    {
        var snapshot = await _states.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);
        return snapshot?.ActionStates?.FirstOrDefault(item => item.ActionId == actionId)?.ActionStatus;
    }
    /// <summary>
    /// Читает номер активного заказа робота.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Номер заказа либо <c>null</c>, если активного заказа нет.</returns>
    public async Task<string?> GetActiveOrderIdAsync(string serialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        var order = await _orders.GetActiveForRobotAsync(serialNumber, ct).ConfigureAwait(false);
        return order is not null && ActiveStatuses.Contains(order.Status) ? order.OrderId : null;
    }

    /// <summary>
    /// Проваливает активный заказ робота по внешней причине: разбор блокировки трафика.
    /// Участки закрываются, резервы снимаются, отметки заказа забываются.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="reason">Код причины для <c>vrt_RobotOrder.FailureReason</c>.</param>
    /// <param name="ct">Отмена.</param>
    /// <returns><c>true</c>, если активный заказ был и провален.</returns>
    public async Task<bool> FailOrderAsync(string serialNumber, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var order = await _orders.GetActiveForRobotAsync(serialNumber, ct).ConfigureAwait(false);
        if (order is null || !ActiveStatuses.Contains(order.Status))
        {
            return false;
        }

        var failed = order with { Status = RobotOrderStatuses.Failed, FailureReason = reason };

        var now = _time.GetUtcNow();
        var held = await _states.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);

        await _orders.SaveAsync(failed, ct).ConfigureAwait(false);
        await ReleaseSegmentsAsync(failed.OrderId, reason, ct).ConfigureAwait(false);
        ForgetOrder(failed.OrderId);
        await ReleaseTrafficAfterFailureAsync(failed, held, now, reason, ct).ConfigureAwait(false);
        await QuarantineAfterFailureAsync(serialNumber, reason, held, now, ct).ConfigureAwait(false);

        _logger.LogError(
            "Заказ {OrderId} робота {Serial} провален по причине {Reason}",
            failed.OrderId,
            serialNumber,
            reason);

        return true;
    }

    /// <summary>Карантин роботов: доступен тестам для проверки выдачи заказов.</summary>
    internal RobotQuarantine Quarantine => _quarantine;

    /// <summary>Текущий момент по источнику времени: для тестов карантина.</summary>
    internal DateTimeOffset TimeNow => _time.GetUtcNow();

    /// <summary>
    /// Проверяет таймауты активных заказов роботов.
    /// </summary>
    /// <param name="ct">Отмена.</param>
    /// <returns>Сколько заказов переведено в <c>Failed</c> или <c>Rejected</c>.</returns>
    public async Task<int> CheckTimeoutsAsync(CancellationToken ct)
    {
        var options = _options.Value.Order;
        var now = _time.GetUtcNow();
        var failed = 0;

        foreach (var active in await _orders.GetActiveAsync(ct).ConfigureAwait(false))
        {
            // Тот же per-robot семафор, что у ApplyStateAsync/AppendLegAsync: таймер и state
            // не должны одновременно продолжить заказ с одним orderUpdateId. Ожидание ограничено,
            // чтобы занятый state не подвесил воркер таймеров; при занятом семафоре тик пропускается.
            var gate = _serialGates.GetOrAdd(active.AgvSerialNumber, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                await CheckTimeoutForOrderAsync(active, options, now, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        return failed;

        async Task CheckTimeoutForOrderAsync(
            RobotOrder active,
            OrderOptions options,
            DateTimeOffset now,
            CancellationToken ct)
        {
            // Повторное чтение под семафором: state мог сменить статус/orderUpdateId, пока ждали.
            var order = await _orders.GetAsync(active.OrderId, ct).ConfigureAwait(false);
            if (order is null || !ActiveStatuses.Contains(order.Status))
            {
                return;
            }

            var snapshot = await _states.GetLatestAsync(order.AgvSerialNumber, ct).ConfigureAwait(false);
            string? reason = null;

            if (snapshot is not null
                && order.Status == RobotOrderStatuses.Sent
                && string.Equals(snapshot.OrderId, order.OrderId, StringComparison.Ordinal))
            {
                // Робот уже принял заказ, просто событие accept не попало в обработчик: фиксируем прием.
                order = order with
                {
                    Status = RobotOrderStatuses.Accepted,
                    AcceptedAt = order.AcceptedAt ?? now,
                };
                await _orders.SaveAsync(order, ct).ConfigureAwait(false);
            }

            if (order.Status == RobotOrderStatuses.Executing && snapshot is not null)
            {
                if (HasStaleActiveAction(snapshot, now))
                {
                    // Активное действие давно не обновляется: симулятор реального робота
                    // не публикует FINISHED при выключенном поиске паллеты. Снимаем
                    // зависший статус, чтобы продолжить заказ; при реальном занятом
                    // действии робот сам отклонит продолжение.
                    var staleActions = snapshot.ActionStates!
                        .Where(action => IsActiveActionStatus(action.ActionStatus))
                        .Select(action => action.ActionId)
                        .ToHashSet(StringComparer.Ordinal);
                    var normalized = snapshot with
                    {
                        ActionStates = snapshot.ActionStates!
                            .Where(action => !staleActions.Contains(action.ActionId))
                            .ToList(),
                    };
                    await ApplyStateAsync(normalized, ct).ConfigureAwait(false);
                    order = await _orders.GetAsync(active.OrderId, ct).ConfigureAwait(false);
                    if (order is null || !ActiveStatuses.Contains(order.Status))
                    {
                        return;
                    }

                    snapshot = normalized;
                }

                // Стоящий робот новых state не присылает, поэтому ожидание не закончится само:
                // пробуем резерв заново каждый тик. Держатель мог уехать, и путь уже свободен.
                await RetryTrafficAsync(order, snapshot, ct).ConfigureAwait(false);
            }

            if (order.Status == RobotOrderStatuses.Sent
                && order.SentAt is not null
                && (now - order.SentAt.Value).TotalSeconds > options.AcceptTimeoutSeconds)
            {
                reason = ReasonNoAccept;
            }
            else if (order.Status != RobotOrderStatuses.Executing
                && order.SentAt is not null
                && (now - order.SentAt.Value).TotalSeconds <= options.AcceptTimeoutSeconds)
            {
                // Робот ещё не подтвердил заказ: молчание состояния не считается отказом,
                // пока не истекло окно приёма. Иначе заказ падает раньше, чем робот ответит.
                reason = null;
            }
            else if (snapshot is null
                || snapshot.OrderId != order.OrderId
                || (now - snapshot.ReceivedAt).TotalSeconds > options.StateSilenceSeconds)
            {
                reason = ReasonStateSilence;
            }
            else if (order.Status is RobotOrderStatuses.Accepted or RobotOrderStatuses.Executing
                && snapshot.OrderUpdateId < order.OrderUpdateId
                && _updates.TryGetValue(order.OrderId, out var publication)
                && publication.UpdateId == order.OrderUpdateId
                && (now - publication.At).TotalSeconds > options.UpdateAcceptTimeoutSeconds)
            {
                // Д-9: обновление не повторяется и cancelOrder не отправляется; робот остается
                // в последнем подтвержденном узле, решение за оператором.
                reason = ReasonUpdateNotAccepted;
            }
            else if (order.Status == RobotOrderStatuses.Executing
                && IsWaitingForTraffic(order, now, options))
            {
                // Ожидание чужого ресурса трафика заказ не проваливает, но и бесконечным быть
                // не может: если держатель ресурса застрял, заказ снимается с отдельной причиной,
                // чтобы WMS выдала его повторно, а не ждала молча.
                if (WaitSeconds(order, now) > options.TrafficWaitMaxSeconds)
                {
                    reason = ReasonTrafficWaitTimeout;
                }
            }
            else if (order.Status == RobotOrderStatuses.Executing
                && (now - LastProgressAt(order)).TotalSeconds > options.ProgressTimeoutSeconds)
            {
                // АС-9: таймаут отсчитывается от последнего прогресса, а не от AcceptedAt.
                reason = ReasonProgressTimeout;
            }

            if (reason is null)
            {
                return;
            }

            await _orders
                .SaveAsync(order with { Status = RobotOrderStatuses.Failed, FailureReason = reason }, ct)
                .ConfigureAwait(false);
            await ReleaseSegmentsAsync(order.OrderId, reason, ct).ConfigureAwait(false);
            ForgetOrder(order.OrderId);
            // Освобождаем резервы только при подтвержденной остановке; иначе сохраняем их
            // и закрепляем HOLD на фактическом узле.
            await ReleaseTrafficAfterFailureAsync(order, snapshot, now, reason, ct).ConfigureAwait(false);
            await QuarantineAfterFailureAsync(order.AgvSerialNumber, reason, snapshot, now, ct).ConfigureAwait(false);

            _logger.LogWarning("Заказ {OrderId} провален: {Reason}", order.OrderId, reason);
            failed++;
        }
    }

    /// <summary>
    /// Убирает из снимка прогресс, который не мог быть достигнут в опубликованной части заказа:
    /// номер последнего узла больше последнего выданного роботу узла. Узлы и ребра такого снимка
    /// тоже отбрасываются, чтобы не отмечать пройденными и неопубликованные узлы плана.
    /// </summary>
    /// <param name="snapshot">Снимок робота из <c>state</c>.</param>
    /// <param name="order">Заказ, по которому идет обработка.</param>
    /// <returns>Снимок без недостоверного прогресса.</returns>
    private static RobotSnapshot WithoutUnpublishedProgress(RobotSnapshot snapshot, RobotOrder order)
    {
        if (snapshot.LastNodeSequenceId is not { } sequence || order.Nodes.Count == 0)
        {
            return snapshot;
        }

        var publishedThrough = order.Nodes
            .Where(node => node.Released)
            .Select(node => node.SequenceId)
            .DefaultIfEmpty(-1)
            .Max();

        if (sequence <= publishedThrough)
        {
            return snapshot;
        }

        return snapshot with
        {
            LastNodeId = null,
            LastNodeSequenceId = null,
            NodeStates = Array.Empty<RobotNodeState>(),
            EdgeStates = Array.Empty<RobotEdgeState>(),
        };
    }

    /// <summary>
    /// Момент последнего прогресса заказа: сдвиг <c>lastNodeId</c>/<c>lastNodeSequenceId</c>,
    /// иначе подтверждение заказа.
    /// </summary>
    private DateTimeOffset LastProgressAt(RobotOrder order) =>
        _progress.TryGetValue(order.OrderId, out var tracked)
            ? tracked.At
            : order.AcceptedAt ?? order.SentAt ?? order.CreatedAt;

    /// <summary>
    /// Повторяет запрос резерва для стоящего робота. Робот, который ждет чужой ресурс, новых
    /// <c>state</c> не присылает, поэтому без повтора ожидание не закончится даже после того,
    /// как держатель уехал. Успешный резерв снимает отметку ожидания.
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task RetryTrafficAsync(RobotOrder order, RobotSnapshot? snapshot, CancellationToken ct)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(order.PlanJson))
        {
            return;
        }

        // Продолжение участка выдает именно ExtendSegmentAsync: именно там резервируется
        // горизонт следующего участка. Если режим участков выключен, повторяем резерв горизонта
        // целиком: порядок отказа тот же.
        var advanced = _segmentFlow is null
            ? await RetryHorizonAsync(order, snapshot, ct).ConfigureAwait(false)
            : await RetrySegmentAsync(order, snapshot, ct).ConfigureAwait(false);

        if (!advanced)
        {
            return;
        }

        if (_trafficWaitSince.TryRemove(order.OrderId, out _))
        {
            // Робот действительно ждал: отсчет отсутствия прогресса начинается заново. Если он
            // и после этого не поедет, его провалит обычный PROGRESS_TIMEOUT.
            _progress[order.OrderId] = new OrderProgress(
                snapshot.LastNodeId,
                snapshot.LastNodeSequenceId,
                _time.GetUtcNow());

            _logger.LogInformation(
                "Заказ {OrderId}: путь освободился, резерв выдан повторно, робот продолжает",
                order.OrderId);
        }

        _trafficWaitReported.TryRemove(order.OrderId, out _);
    }

    /// <summary>
    /// Повторяет резерв горизонта заказа в режиме без участков.
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если резерв выдан.</returns>
    private async Task<bool> RetryHorizonAsync(RobotOrder order, RobotSnapshot snapshot, CancellationToken ct)
    {
        var result = await _traffic
            .TryReserveForOrderAsync(snapshot, order.PlanJson, ct)
            .ConfigureAwait(false);

        return result.Accepted;
    }

    /// <summary>
    /// Повторяет выдачу следующего участка: в режиме участков горизонт резервируется там.
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если участок выдан.</returns>
    private async Task<bool> RetrySegmentAsync(RobotOrder order, RobotSnapshot snapshot, CancellationToken ct)
    {
        var extended = await ExtendSegmentAsync(order, snapshot, _segmentFlow!, ct).ConfigureAwait(false);

        return !ReferenceEquals(extended, order);
    }

    /// <summary>
    /// Сколько секунд заказ ждет чужой ресурс трафика. Для заказа без отметки ожидания
    /// возвращает 0.
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns>Секунды ожидания.</returns>
    private double WaitSeconds(RobotOrder order, DateTimeOffset now) =>
        _trafficWaitSince.TryGetValue(order.OrderId, out var since)
            ? Math.Max(0, (now - since).TotalSeconds)
            : 0;

    /// <summary>
    /// Идет ли ожидание чужого ресурса трафика: робот стоит, потому что дорогу держит другой робот.
    /// Заказ при этом не проваливается, но долгое ожидание дает тревогу в журнал: разбирать
    /// должен оператор либо сторож офлайна снимает резерв потерянного робота.
    /// </summary>
    /// <param name="order">Заказ в работе.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="options">Параметры <c>Routing:Order</c>.</param>
    /// <returns><c>true</c>, если заказ ждет чужой ресурс.</returns>
    private bool IsWaitingForTraffic(RobotOrder order, DateTimeOffset now, OrderOptions options)
    {
        if (!_trafficWaitSince.TryGetValue(order.OrderId, out var since))
        {
            return false;
        }

        var waitSeconds = (now - since).TotalSeconds;
        if (waitSeconds >= options.TrafficWaitAlarmSeconds && _trafficWaitReported.TryAdd(order.OrderId, true))
        {
            _logger.LogError(
                "Заказ {OrderId} робота {Serial}: ожидание чужого ресурса трафика {Wait:F0} с, нужен разбор",
                order.OrderId,
                order.AgvSerialNumber,
                waitSeconds);
        }

        return true;
    }

    /// <summary>
    /// Отмечает начало ожидания чужого ресурса трафика по заказу. Повторный вызов начало
    /// не сдвигает: важен момент, когда робот встал в очередь, а не последний отказ.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <param name="now">Момент отказа резерва.</param>
    internal void NoteTrafficWait(string orderId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        _trafficWaitSince.TryAdd(orderId, now);
    }

    /// <summary>
    /// Остановка робота подтверждена свежим <c>state</c>: робот не движется, активных
    /// действий нет, снимок не старше <c>StateSilenceSeconds</c>.
    /// </summary>
    /// <param name="snapshot">Последнее состояние робота либо <c>null</c>.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns><c>true</c>, если остановка подтверждена.</returns>
    private bool IsRobotStopped(RobotSnapshot? snapshot, DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return false;
        }

        if (snapshot.Driving || HasRunningAction(snapshot))
        {
            return false;
        }

        return (now - snapshot.ReceivedAt).TotalSeconds <= _options.Value.Order.StateSilenceSeconds;
    }

    /// <summary>
    /// Освобождает резервы робота после провала/отмены заказа только при подтвержденной
    /// остановке. Пока остановка не подтверждена, резервы остаются в силе (fail-closed):
    /// иначе физически занятый узел или ребро открываются соседям. В этом случае делается
    /// попытка закрепить HOLD на фактическом узле, чтобы защита шла по положению робота.
    /// </summary>
    /// <param name="order">Проваленный или отмененный заказ.</param>
    /// <param name="snapshot">Последнее состояние робота либо <c>null</c>.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="reason">Причина для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task ReleaseTrafficAfterFailureAsync(
        RobotOrder order,
        RobotSnapshot? snapshot,
        DateTimeOffset now,
        string reason,
        CancellationToken ct)
    {
        if (IsRobotStopped(snapshot, now))
        {
            await _traffic.ReleaseAsync(order.AgvSerialNumber, ct).ConfigureAwait(false);
            if (snapshot is not null)
            {
                await HoldPositionAsync(snapshot, ct).ConfigureAwait(false);
            }

            return;
        }

        if (snapshot is not null)
        {
            await HoldPositionAsync(snapshot, ct).ConfigureAwait(false);
        }

        _logger.LogWarning(
            "Заказ {OrderId} ({Reason}): остановка робота {Serial} не подтверждена (state={State}, driving={Driving}); резервы сохранены до подтвержденной остановки",
            order.OrderId,
            reason,
            order.AgvSerialNumber,
            snapshot is null ? "нет" : "есть",
            snapshot?.Driving);
    }

    /// <summary>
    /// Закрепляет за роботом узел, на котором он остался без заказа. Без этого другой робот
    /// видит узел свободным, планирует через него и физически упирается в стоящего соседа.
    /// </summary>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task HoldPositionAsync(RobotSnapshot snapshot, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(snapshot.LastNodeId) || string.IsNullOrWhiteSpace(snapshot.MapId))
        {
            return;
        }

        // Симулятор после target-only эвакуационного заказа может оставить в state старый
        // LastNodeId, хотя физически робот уже на цели. Для стоянки берем ближайший узел
        // карты к фактической позиции, если он однозначно рядом; иначе LastNodeId.
        var nodeId = snapshot.LastNodeId!;
        if (!string.IsNullOrWhiteSpace(snapshot.MapId))
        {
            try
            {
                var graph = await _graphs.LoadAsync(snapshot.MapId!, ct).ConfigureAwait(false);
                var nearest = graph.Nodes.Values
                    .Where(node => node.IsActive)
                    .Select(node => (Node: node, Distance: Math.Sqrt(
                        Math.Pow(node.X - snapshot.PositionX, 2) + Math.Pow(node.Y - snapshot.PositionY, 2))))
                    .Where(item => item.Distance <= 0.5)
                    .OrderBy(item => item.Distance)
                    .ThenBy(item => item.Node.NodeId, StringComparer.Ordinal)
                    .Select(item => item.Node.NodeId)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(nearest))
                {
                    nodeId = nearest;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
            {
                // Карта недоступна: остается LastNodeId из снимка.
            }
        }

        await _traffic
            .HoldAsync(snapshot.SerialNumber, snapshot.MapId!, nodeId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Ставит робота в карантин после провала заказа, который означает «стоит и не может
    /// двигаться». Такой робот не должен сразу получать новую задачу: WMS повторит ее,
    /// робот встанет на том же месте и снова заблокирует соседей.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="reason">Причина провала заказа.</param>
    /// <param name="snapshot">Последнее состояние робота либо <c>null</c>.</param>
    /// <param name="now">Текущий момент.</param>
    private async Task QuarantineAfterFailureAsync(
        string serialNumber,
        string reason,
        RobotSnapshot? snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (reason is not (ReasonProgressTimeout or ReasonTrafficWaitTimeout or ReasonTrafficDeadlock or ReasonStateSilence))
        {
            return;
        }

        var seconds = _options.Value.Order.QuarantineSeconds;
        if (seconds <= 0)
        {
            return;
        }

        var duration = TimeSpan.FromSeconds(seconds);
        var safe = await IsSafeForEvacuationAsync(serialNumber, snapshot, now, ct).ConfigureAwait(false);
        if (safe)
        {
            // До применения карантина пробуем безопасно увести пустого робота на свободную
            // стоянку штатным заказом-эвакуацией. Карантин навешивается после прибытия.
            _quarantine.MarkPendingEvacuation(serialNumber, snapshot?.LastNodeId, now, duration);
            _evacuationObserver?.RecordFailure(
                serialNumber,
                snapshot?.MapId,
                snapshot?.LastNodeId,
                reason,
                safe: true,
                now);
            _logger.LogWarning(
                "Робот {Serial} ожидает безопасной эвакуации до карантина после провала заказа: {Reason}",
                serialNumber,
                reason);
            return;
        }

        // Неопределенность (груз, ошибка, устаревшее состояние, неизвестная позиция):
        // робота не двигаем, оставляем в карантине и заводим операторский инцидент.
        _quarantine.Mark(serialNumber, snapshot?.LastNodeId, now, duration);
        _evacuationObserver?.RecordFailure(
            serialNumber,
            snapshot?.MapId,
            snapshot?.LastNodeId,
            reason,
            safe: false,
            now);
        _logger.LogWarning(
            "Робот {Serial} на карантине {Seconds:F0} с после провала заказа: {Reason}, нужен разбор",
            serialNumber,
            seconds,
            reason);
    }

    /// <summary>
    /// Предварительная проверка безопасности эвакуации после провала: свежий ONLINE,
    /// не движется, без ошибок и активных действий, известны карта и узел, груз достоверно
    /// отсутствует. Любая неизвестность дает <c>false</c> (fail closed).
    /// </summary>
    private async Task<bool> IsSafeForEvacuationAsync(
        string serialNumber,
        RobotSnapshot? snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (snapshot is null || _loads is null)
        {
            return false;
        }

        if (!string.Equals(snapshot.ConnectionState, "ONLINE", StringComparison.OrdinalIgnoreCase)
            || (now - snapshot.ReceivedAt).TotalSeconds > _options.Value.Order.StateSilenceSeconds
            || snapshot.Driving
            || snapshot.Errors.Count > 0
            || string.IsNullOrWhiteSpace(snapshot.MapId)
            || string.IsNullOrWhiteSpace(snapshot.LastNodeId)
            || (snapshot.ActionStates?.Any(action =>
                string.Equals(action.ActionStatus, "PENDING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.ActionStatus, "WAITING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.ActionStatus, "INITIALIZING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.ActionStatus, "RUNNING", StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return false;
        }

        try
        {
            var loaded = await _loads.GetLoadedRobotsAsync(now, ct).ConfigureAwait(false);
            return !loaded.Contains(serialNumber);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "Робот {Serial}: признак груза неизвестен при провале заказа, эвакуация запрещена",
                serialNumber);
            return false;
        }
    }

    /// <summary>
    /// Снимает служебные отметки заказа: публикацию, прогресс и ожидание трафика.
    /// Вызывается, когда заказ вышел из активных статусов.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    private void ForgetOrder(string orderId)
    {
        _updates.TryRemove(orderId, out _);
        _progress.TryRemove(orderId, out _);
        _trafficWaitSince.TryRemove(orderId, out _);
        _trafficWaitReported.TryRemove(orderId, out _);
    }

    /// <summary>
    /// Восстанавливает заказы после рестарта: продолжает те, что подтверждены <c>state</c>,
    /// остальные проваливает с <c>STATE_MISMATCH</c>.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько заказов провалено при восстановлении.</returns>
    public async Task<int> RecoverAsync(CancellationToken ct)
    {
        var failed = 0;
        foreach (var order in await _orders.GetActiveAsync(ct).ConfigureAwait(false))
        {
            var snapshot = await _states.GetLatestAsync(order.AgvSerialNumber, ct).ConfigureAwait(false);
            if (snapshot is not null && snapshot.OrderId == order.OrderId && snapshot.Driving)
            {
                // Горизонт резерва восстанавливается тем же расчетом внутри ApplyStateAsync (§2.6).
                _logger.LogInformation("Заказ {OrderId} продолжен после рестарта", order.OrderId);
                await ApplyStateAsync(snapshot, ct).ConfigureAwait(false);
                continue;
            }

            if (snapshot is null)
            {
                _logger.LogWarning(
                    "Заказ {OrderId}: резерв не восстановлен, ждём state робота {Serial}",
                    order.OrderId,
                    order.AgvSerialNumber);
            }

            await _orders
                .SaveAsync(
                    order with { Status = RobotOrderStatuses.Failed, FailureReason = ReasonStateMismatch },
                    ct)
                .ConfigureAwait(false);
            await ReleaseSegmentsAsync(order.OrderId, ReasonStateMismatch, ct).ConfigureAwait(false);
            await _traffic.ReleaseAsync(order.AgvSerialNumber, ct).ConfigureAwait(false);
            _logger.LogWarning("Заказ {OrderId} провален при восстановлении: {Reason}", order.OrderId, ReasonStateMismatch);
            failed++;
        }

        return failed;
    }

    /// <summary>
    /// Последнее сообщение <c>state</c> робота: по нему перед публикацией заказа проверяется
    /// занятость (<c>driving</c> и активные действия) и то, что робот уже держит этот заказ.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Снимок состояния либо <c>null</c>, если свежих данных нет.</returns>
    public Task<RobotSnapshot?> GetRobotStateAsync(string serialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        return _states.GetLatestAsync(serialNumber, ct);
    }

    /// <summary>
    /// Публикует мгновенное действие роботу.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="actionType">Тип действия.</param>
    /// <param name="actionId">Идентификатор действия.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Идентификатор действия.</returns>
    public Task<string> SendInstantActionAsync(
        string serialNumber,
        string actionType,
        string actionId,
        CancellationToken ct) =>
        SendInstantActionAsync(serialNumber, actionType, actionId, parameters: null, ct);

    /// <summary>
    /// Публикует мгновенное действие роботу с явными параметрами (<c>actionParameters</c>).
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="actionType">Тип действия.</param>
    /// <param name="actionId">Идентификатор действия.</param>
    /// <param name="parameters">Параметры действия; <c>null</c> — без <c>actionParameters</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Идентификатор действия.</returns>
    public async Task<string> SendInstantActionAsync(
        string serialNumber,
        string actionType,
        string actionId,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionType);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionId);

        var payload = VdaInstantActionPayload.Build(actionType, actionId, _time.GetUtcNow(), parameters);
        await _publisher
            .PublishInstantActionAsync(_options.Value.Order.Manufacturer, serialNumber, payload, ct)
            .ConfigureAwait(false);

        if (actionType == "cancelOrder")
        {
            var order = await _orders.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);
            if (order is not null && ActiveStatuses.Contains(order.Status))
            {
                var now = _time.GetUtcNow();
                await _orders
                    .SaveAsync(order with { Status = RobotOrderStatuses.Cancelled }, ct)
                    .ConfigureAwait(false);
                await ReleaseSegmentsAsync(order.OrderId, "cancelOrder", ct).ConfigureAwait(false);

                // cancelOrder отправлен, но робот может еще двигаться: пока остановка не
                // подтверждена свежим state, резервы не снимаем (fail-closed).
                var snapshot = await _states.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);
                if (IsRobotStopped(snapshot, now))
                {
                    await _traffic.ReleaseAsync(serialNumber, ct).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogWarning(
                        "Робот {Serial}: cancelOrder отправлен, остановка не подтверждена (state={State}, driving={Driving}); резервы по заказу {OrderId} сохранены",
                        serialNumber,
                        snapshot is null ? "нет" : "есть",
                        snapshot?.Driving,
                        order.OrderId);
                }
            }
        }

        return actionId;
    }

    private async Task<bool> ObserveStuckAsync(
        RobotOrder order,
        RobotSnapshot snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!ActiveStatuses.Contains(order.Status)
            || string.IsNullOrWhiteSpace(order.PlanJson)
            || !snapshot.Driving
            || snapshot.Errors.Count > 0
            || HasRunningAction(snapshot))
        {
            _stuckWatches.TryRemove(snapshot.SerialNumber, out _);
            return false;
        }

        if (!_stuckWatches.TryGetValue(snapshot.SerialNumber, out var watch)
            || !string.Equals(watch.OrderId, order.OrderId, StringComparison.Ordinal)
            || watch.LastNodeSequenceId != snapshot.LastNodeSequenceId
            || !string.Equals(watch.LastNodeId, snapshot.LastNodeId, StringComparison.Ordinal))
        {
            _stuckWatches[snapshot.SerialNumber] = new StuckWatch
            {
                OrderId = order.OrderId,
                LastNodeId = snapshot.LastNodeId,
                LastNodeSequenceId = snapshot.LastNodeSequenceId,
                X = snapshot.PositionX,
                Y = snapshot.PositionY,
                Since = now,
                Samples = 1,
            };
            return false;
        }

        var moveX = snapshot.PositionX - watch.X;
        var moveY = snapshot.PositionY - watch.Y;
        if ((moveX * moveX) + (moveY * moveY) >= StuckMoveMeters * StuckMoveMeters)
        {
            // Сдвиг: новый замер. Восстановление по новому заказу состоялось, намерение снимается.
            watch.X = snapshot.PositionX;
            watch.Y = snapshot.PositionY;
            watch.Since = now;
            watch.Samples = 1;
            watch.StuckReported = false;
            ResetStuckRecoveryOnMovement(snapshot.SerialNumber);
            return false;
        }

        watch.Samples++;
        var stillSeconds = (now - watch.Since).TotalSeconds;
        if (watch.Samples < 2 || now - watch.Since < StuckWindow || watch.StuckReported)
        {
            return false;
        }

        watch.StuckReported = true;
        Interlocked.Increment(ref _stuckDetected);
        _logger.LogWarning(
            "Робот {Serial} застрял на ребре: заказ {OrderId}, узел {NodeId} (seq {SequenceId}), позиция ({X:F2}, {Y:F2}) не меняется {Seconds:F1} с",
            snapshot.SerialNumber,
            order.OrderId,
            snapshot.LastNodeId,
            snapshot.LastNodeSequenceId,
            snapshot.PositionX,
            snapshot.PositionY,
            stillSeconds);

        return await BeginStuckRecoveryAsync(order, snapshot, now, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Снимает намерение восстановления, когда робот сдвинулся с места: прогресс по новому
    /// заказу показывает, что повторять восстановление по старому маршруту не нужно.
    /// </summary>
    private void ResetStuckRecoveryOnMovement(string serialNumber)
    {
        if (_stuckRecoveries.TryGetValue(serialNumber, out var recovery)
            && recovery.Stage != StuckRecoveryStage.AwaitingCalm)
        {
            _stuckRecoveries.TryRemove(serialNumber, out _);
        }
    }

    /// <summary>
    /// Начинает восстановление застрявшего робота: находит фактический узел, проверяет лимит
    /// попыток и отправляет <c>cancelOrder</c>. Возвращает <c>true</c>, если заказ отменен
    /// и текущий <c>state</c> нельзя сохранять поверх отмены.
    /// </summary>
    private async Task<bool> BeginStuckRecoveryAsync(
        RobotOrder order,
        RobotSnapshot snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var legTarget = ResolveLegTarget(order.PlanJson, snapshot, _options.Value.Order);
        // Если робот застрял между узлами и движется вперед, фактическим стартом
        // восстановления берем следующий узел его плана, а не геометрически ближайший
        // покинутый узел позади: виртуальное ребро к покинутому узлу направлено назад
        // и робот не может начать с него движение.
        var mapId = PlanMapId(order.PlanJson) ?? snapshot.MapId;
        if (string.IsNullOrWhiteSpace(mapId) || string.IsNullOrWhiteSpace(legTarget.NodeId))
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                order.OrderId,
                $"не известна карта ({mapId ?? "нет"}) или цель текущего плеча ({legTarget.NodeId ?? "нет"}); cancelOrder не отправлен");
            return false;
        }

        var targetNodeId = legTarget.NodeId!;
        _stuckRecoveries.TryGetValue(snapshot.SerialNumber, out var previous);
        var samePlan = previous is not null
            && string.Equals(previous.MapId, mapId, StringComparison.Ordinal)
            && string.Equals(previous.TargetNodeId, targetNodeId, StringComparison.Ordinal);
        var attempts = samePlan ? previous!.Attempts : 0;
        if (attempts >= StuckMaxAttempts)
        {
            if (samePlan)
            {
                previous!.Stage = StuckRecoveryStage.Escalated;
            }

            EscalateStuckRecovery(
                snapshot.SerialNumber,
                order.OrderId,
                $"исчерпан лимит попыток восстановления ({attempts}/{StuckMaxAttempts}) к узлу {targetNodeId}");
            return false;
        }

        WarehouseGraph graph;
        try
        {
            graph = await _graphs.LoadAsync(mapId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                order.OrderId,
                $"граф карты {mapId} недоступен: {exception.Message}",
                exception);
            return false;
        }

        var nextPlanNode = ResolveNextPlanNode(order.PlanJson, snapshot, graph);
        var (fromNodeId, nodeReason) = nextPlanNode is not null
            ? (nextPlanNode, string.Empty)
            : ResolveNearestActiveNode(graph, snapshot);
        if (fromNodeId is null)
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                order.OrderId,
                $"фактический узел не определен: {nodeReason}; cancelOrder не отправлен");
            return false;
        }

        var targetAction = legTarget.Action;
        var hasLoad = await ResolveStuckLoadAsync(
                snapshot.SerialNumber,
                targetAction.TargetActionType,
                now,
                ct)
            .ConfigureAwait(false);

        var actionId = Guid.NewGuid().ToString("N");
        _recoveryPending[order.OrderId] = 0;
        try
        {
            await SendInstantActionAsync(snapshot.SerialNumber, StuckCancelActionType, actionId, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _recoveryPending.TryRemove(order.OrderId, out _);
            throw;
        }
        catch (Exception exception)
        {
            _recoveryPending.TryRemove(order.OrderId, out _);
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                order.OrderId,
                $"cancelOrder не отправлен: {exception.Message}",
                exception);
            return false;
        }

        _stuckRecoveries[snapshot.SerialNumber] = new StuckRecovery
        {
            OriginalOrderId = order.OrderId,
            MapId = mapId,
            TargetNodeId = targetNodeId,
            FinalTargetNodeId = order.TargetNodeId ?? string.Empty,
            FromNodeId = fromNodeId,
            TargetActionType = targetAction.TargetActionType,
            TargetNodeActionType = targetAction.TargetNodeActionType,
            TargetNodeActionBlockingType = targetAction.TargetNodeActionBlockingType,
            TargetNodeActionParameters = targetAction.TargetNodeActionParameters,
            HasLoad = hasLoad,
            Attempts = attempts + 1,
            CancelSentAt = now,
            Stage = StuckRecoveryStage.AwaitingCalm,
        };
        _stuckWatches.TryRemove(snapshot.SerialNumber, out _);
        Interlocked.Increment(ref _stuckCancelsSent);
        _logger.LogWarning(
            "Робот {Serial} застрял: отправлен cancelOrder {ActionId} для заказа {OrderId}; фактический узел {From}, цель {Target}, попытка {Attempt}/{MaxAttempts}",
            snapshot.SerialNumber,
            actionId,
            order.OrderId,
            fromNodeId,
            targetNodeId,
            attempts + 1,
            StuckMaxAttempts);
        return true;
    }

    /// <summary>
    /// Ждет спокойное состояние после <c>cancelOrder</c> (свежий state без движения и без
    /// заказа) и только затем публикует новый заказ от фактического узла к цели.
    /// </summary>
    private async Task<(bool Handled, RobotOrder? Order)> TryAdvanceStuckRecoveryAsync(
        StuckRecovery recovery,
        RobotSnapshot snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.OrderId)
            && !string.Equals(snapshot.OrderId, recovery.OriginalOrderId, StringComparison.Ordinal))
        {
            _stuckRecoveries.TryRemove(snapshot.SerialNumber, out _);
            _recoveryPending.TryRemove(recovery.OriginalOrderId, out _);
            _logger.LogWarning(
                "Робот {Serial}: восстановление после cancelOrder отменено, появился заказ {OrderId}",
                snapshot.SerialNumber,
                snapshot.OrderId);
            return (false, null);
        }

        var elapsed = (now - recovery.CancelSentAt).TotalSeconds;
        if (now - recovery.CancelSentAt >= StuckCalmTimeout)
        {
            _stuckRecoveries.TryRemove(snapshot.SerialNumber, out _);
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                $"после cancelOrder не пришло спокойное состояние за {elapsed:F0} с (driving={snapshot.Driving}, orderId={snapshot.OrderId ?? "нет"}); новый заказ не публикуется");
            return (false, null);
        }

        // Симулятор реального робота после cancelOrder может ещё показывать orderId
        // отменённого заказа, пока не придёт новое обновление: главное, что он остановлен.
        if (snapshot.Driving || HasRunningAction(snapshot))
        {
            return (false, null);
        }

        // Остановка подтверждена: старые резервы отмененного заказа можно снять перед
        // публикацией нового заказа от фактического узла.
        await _traffic.ReleaseAsync(snapshot.SerialNumber, ct).ConfigureAwait(false);

        var order = await PublishStuckRecoveryOrderAsync(
                recovery,
                snapshot with { OrderId = null },
                now,
                ct)
            .ConfigureAwait(false);
        if (order is null)
        {
            _stuckRecoveries.TryRemove(snapshot.SerialNumber, out _);
            _recoveryPending.TryRemove(recovery.OriginalOrderId, out _);
        }

        return (true, order);
    }

    /// <summary>
    /// Публикует новый заказ восстановления штатным путем <see cref="CreateTaskOrderAsync"/>:
    /// от фактического узла к цели исходного заказа с сохраненным действием цели и нагрузкой.
    /// </summary>
    private async Task<RobotOrder?> PublishStuckRecoveryOrderAsync(
        StuckRecovery recovery,
        RobotSnapshot snapshot,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!double.IsFinite(snapshot.PositionX)
            || !double.IsFinite(snapshot.PositionY)
            || !double.IsFinite(snapshot.Theta))
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                "поза робота в спокойном state неизвестна; новый заказ не публикуется");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.MapId)
            && !string.IsNullOrWhiteSpace(recovery.MapId)
            && !string.Equals(snapshot.MapId, recovery.MapId, StringComparison.Ordinal))
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                $"карта робота {snapshot.MapId} не совпадает с картой заказа {recovery.MapId}; новый заказ не публикуется");
            return null;
        }

        string orderId;
        try
        {
            orderId = $"ORD_{await _numbers.NextAsync(ct).ConfigureAwait(false):D5}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                $"номер нового заказа не получен: {exception.Message}",
                exception);
            await HoldAfterRecoveryFailureAsync(recovery, snapshot, ct).ConfigureAwait(false);
            return null;
        }

        // Если робот фактически уже в точке реального узла, виртуальный старт дал бы ребро
        // нулевой длины: симулятор встает на нем с driving=true. В этом случае стартуем
        // обычным заказом от реального узла.
        var needsVirtualStart = true;
        try
        {
            var graph = await _graphs.LoadAsync(recovery.MapId, ct).ConfigureAwait(false);
            var fromNode = graph.Nodes.Values.FirstOrDefault(node =>
                string.Equals(node.NodeId, recovery.FromNodeId, StringComparison.Ordinal));
            if (fromNode is not null)
            {
                var distance = Math.Sqrt(
                    Math.Pow(fromNode.X - snapshot.PositionX, 2)
                    + Math.Pow(fromNode.Y - snapshot.PositionY, 2));
                needsVirtualStart = distance > 0.4;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
        {
            // Без графа остается виртуальный старт по сохраненным координатам.
        }

        try
        {
            var order = await CreateTaskOrderAsync(
                    recovery.MapId,
                    snapshot.SerialNumber,
                    recovery.TargetNodeId,
                    recovery.HasLoad,
                    string.IsNullOrWhiteSpace(recovery.FinalTargetNodeId)
                        ? recovery.TargetNodeId
                        : recovery.FinalTargetNodeId,
                    recovery.TargetActionType,
                    ct,
                    targetNodeActionType: recovery.TargetNodeActionType,
                    targetNodeActionBlockingType: recovery.TargetNodeActionBlockingType,
                    targetNodeActionParameters: recovery.TargetNodeActionParameters,
                    orderIdOverride: orderId,
                    priority: null,
                    allowQuarantined: false,
                    stateSnapshot: snapshot,
                    startNodeIdOverride: recovery.FromNodeId,
                    virtualStartRecovery: needsVirtualStart)
                .ConfigureAwait(false);
            recovery.Stage = StuckRecoveryStage.Published;
            recovery.PublishedOrderId = order.OrderId;
            _recoveryPending.TryRemove(recovery.OriginalOrderId, out _);
            _orderReplacements[recovery.OriginalOrderId] = order.OrderId;
            Interlocked.Increment(ref _stuckRecovered);
            _logger.LogInformation(
                "Робот {Serial}: восстановление после застревания, опубликован заказ {OrderId} от узла {From} к {Target}, действие {Action}, попытка {Attempt}/{MaxAttempts}, отменен заказ {OldOrder}",
                snapshot.SerialNumber,
                order.OrderId,
                recovery.FromNodeId,
                recovery.TargetNodeId,
                recovery.TargetActionType ?? recovery.TargetNodeActionType ?? "-",
                recovery.Attempts,
                StuckMaxAttempts,
                recovery.OriginalOrderId);
            return order;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OrderInProgressException exception)
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                $"активен заказ {exception.OrderId} в статусе {exception.Status}; новый заказ не публикуется");
            return null;
        }
        catch (OrderRejectedException exception)
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                $"новый заказ отклонен: {exception.Reason} {exception.Message}");
            await HoldAfterRecoveryFailureAsync(recovery, snapshot, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            EscalateStuckRecovery(
                snapshot.SerialNumber,
                recovery.OriginalOrderId,
                $"новый заказ не создан: {exception.Message}",
                exception);
            await HoldAfterRecoveryFailureAsync(recovery, snapshot, ct).ConfigureAwait(false);
            return null;
        }
    }

    private async Task HoldAfterRecoveryFailureAsync(
        StuckRecovery recovery,
        RobotSnapshot snapshot,
        CancellationToken ct)
    {
        try
        {
            await _traffic
                .HoldAsync(snapshot.SerialNumber, recovery.MapId, recovery.FromNodeId, ct)
                .ConfigureAwait(false);
            _logger.LogWarning(
                "Робот {Serial}: новый заказ не опубликован, робот закреплен (HOLD) на фактическом узле {Node}",
                snapshot.SerialNumber,
                recovery.FromNodeId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Робот {Serial}: HOLD на фактическом узле {Node} не поставлен",
                snapshot.SerialNumber,
                recovery.FromNodeId);
        }
    }

    private void EscalateStuckRecovery(
        string serialNumber,
        string orderId,
        string reason,
        Exception? exception = null)
    {
        _recoveryPending.TryRemove(orderId, out _);
        Interlocked.Increment(ref _stuckEscalated);
        if (exception is null)
        {
            _logger.LogError(
                "Робот {Serial}: восстановление после застревания заказа {OrderId} эскалировано: {Reason}",
                serialNumber,
                orderId,
                reason);
        }
        else
        {
            _logger.LogError(
                exception,
                "Робот {Serial}: восстановление после застревания заказа {OrderId} эскалировано: {Reason}",
                serialNumber,
                orderId,
                reason);
        }
    }

    /// <summary>
    /// Фактический узел робота по координатам: ближайший активный узел графа в пределах допуска.
    /// При равенстве расстояний (робот посередине ребра) порядок детерминирован по <c>NodeId</c>.
    /// </summary>
    private static string? ResolveNextPlanNode(
        string? planJson,
        RobotSnapshot snapshot,
        WarehouseGraph graph)
    {
        var root = ParsePlan(planJson);
        if (root is not { } plan
            || !plan.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var currentNodeId = snapshot.LastNodeId;
        var currentSequence = snapshot.LastNodeSequenceId;
        var next = nodes.EnumerateArray()
            .Select(node =>
            {
                var nodeId = node.TryGetProperty("nodeId", out var id) ? id.GetString() : null;
                var sequence = node.TryGetProperty("sequenceId", out var seq) && seq.TryGetInt32(out var value)
                    ? value
                    : int.MinValue;
                return (NodeId: nodeId, Sequence: sequence);
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.NodeId))
            .Where(item =>
            {
                if (currentSequence.HasValue)
                {
                    return item.Sequence > currentSequence.Value;
                }

                return !string.Equals(item.NodeId, currentNodeId, StringComparison.Ordinal);
            })
            .OrderBy(item => item.Sequence)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(next.NodeId))
        {
            return null;
        }

        var exists = graph.Nodes.Values.Any(node =>
            node.IsActive
            && string.Equals(node.NodeId, next.NodeId, StringComparison.Ordinal));
        if (!exists)
        {
            return null;
        }

        var candidate = graph.Nodes.Values.First(node =>
            node.IsActive
            && string.Equals(node.NodeId, next.NodeId, StringComparison.Ordinal));
        var dx = candidate.X - snapshot.PositionX;
        var dy = candidate.Y - snapshot.PositionY;
        var distance = Math.Sqrt((dx * dx) + (dy * dy));
        if (distance > 3.0)
        {
            return null;
        }

        // Берем только узел впереди по курсу, чтобы виртуальное ребро не было разворотом назад.
        var forward = (dx * Math.Cos(snapshot.Theta)) + (dy * Math.Sin(snapshot.Theta));
        return forward > 0 ? next.NodeId : null;
    }

    private static (string? NodeId, string Reason) ResolveNearestActiveNode(
        WarehouseGraph graph,
        RobotSnapshot snapshot)
    {
        var nearest = graph.Nodes.Values
            .Where(node => node.IsActive)
            .Select(node => (Node: node, Distance: Math.Sqrt(
                Math.Pow(node.X - snapshot.PositionX, 2) + Math.Pow(node.Y - snapshot.PositionY, 2))))
            .OrderBy(item => item.Distance)
            .ThenBy(item => item.Node.NodeId, StringComparer.Ordinal)
            .FirstOrDefault();
        if (nearest.Node is null)
        {
            return (null, "на карте нет активных узлов");
        }

        if (nearest.Distance > StuckNodeToleranceMeters)
        {
            return (null, $"ближайший активный узел {nearest.Node.NodeId} в {nearest.Distance:F2} м, допуск {StuckNodeToleranceMeters:F2} м");
        }

        return (nearest.Node.NodeId, string.Empty);
    }

    private async Task<bool> ResolveStuckLoadAsync(
        string serialNumber,
        string? targetActionType,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (string.Equals(targetActionType, "pick", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(targetActionType, "drop", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_loads is null)
        {
            return false;
        }

        try
        {
            var loaded = await _loads.GetLoadedRobotsAsync(now, ct).ConfigureAwait(false);
            return loaded.Contains(serialNumber);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Робот {Serial}: признак груза недоступен, восстановление считает робота порожним",
                serialNumber);
            return false;
        }
    }

    /// <summary>
    /// Цель текущего плеча из плана заказа: ближайшее к роботу незавершенное действие
    /// (<c>pick</c>/<c>drop</c>/<c>startCharging</c>) по <c>PlanJson</c> и <c>actionStates</c>.
    /// Для многоплечевой задачи <see cref="RobotOrder.TargetNodeId"/> — конечная цель всей
    /// задачи, поэтому до промежуточного действия recovery обязан ехать в его узел, а не
    /// в конечный узел.
    /// </summary>
    /// <param name="planJson">Полный план текущего плеча или задачи.</param>
    /// <param name="snapshot">Свежий снимок состояния робота.</param>
    /// <param name="options">Параметры заказа.</param>
    /// <returns>Узел и действие текущего плеча либо <c>null</c>, если план не разобрать.</returns>
    private static (string? NodeId, RecoveredTargetAction Action) ResolveLegTarget(
        string? planJson,
        RobotSnapshot snapshot,
        OrderOptions options)
    {
        var empty = new RecoveredTargetAction(null, null, null, null);
        var root = ParsePlan(planJson);
        if (root is not { } plan
            || !plan.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array
            || nodes.GetArrayLength() == 0)
        {
            return (null, empty);
        }

        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var state in snapshot.ActionStates ?? [])
        {
            if (!string.IsNullOrWhiteSpace(state.ActionId) && !string.IsNullOrWhiteSpace(state.ActionStatus))
            {
                statuses[state.ActionId] = state.ActionStatus!;
            }
        }

        int? reachedSequence = snapshot.LastNodeSequenceId;
        if (!string.IsNullOrWhiteSpace(snapshot.LastNodeId))
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.TryGetProperty("nodeId", out var nodeIdElement)
                    && string.Equals(nodeIdElement.GetString(), snapshot.LastNodeId, StringComparison.Ordinal)
                    && node.TryGetProperty("sequenceId", out var sequenceElement)
                    && sequenceElement.TryGetInt32(out var nodeSequence))
                {
                    reachedSequence = nodeSequence;
                    break;
                }
            }
        }

        JsonElement? lastNode = null;
        string? lastNodeId = null;
        JsonElement? selectedNode = null;
        string? selectedNodeId = null;
        var hasSignificantAction = false;
        foreach (var node in nodes.EnumerateArray())
        {
            var nodeId = node.TryGetProperty("nodeId", out var nodeIdElement)
                && nodeIdElement.ValueKind == JsonValueKind.String
                    ? nodeIdElement.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                continue;
            }

            lastNode = node;
            lastNodeId = nodeId;
            var sequence = node.TryGetProperty("sequenceId", out var sequenceElement)
                && sequenceElement.TryGetInt32(out var sequenceValue)
                    ? sequenceValue
                    : 0;
            if (!node.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var action in actions.EnumerateArray())
            {
                var actionType = action.TryGetProperty("actionType", out var typeElement)
                    && typeElement.ValueKind == JsonValueKind.String
                        ? typeElement.GetString()
                        : null;
                if (string.IsNullOrWhiteSpace(actionType))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(options.TerminalActionType)
                    && string.Equals(actionType, options.TerminalActionType, StringComparison.Ordinal))
                {
                    continue;
                }

                hasSignificantAction = true;
                var actionId = action.TryGetProperty("actionId", out var idElement)
                    && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString()
                        : null;
                bool done;
                if (!string.IsNullOrWhiteSpace(actionId) && statuses.TryGetValue(actionId!, out var status))
                {
                    done = string.Equals(status, "FINISHED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    // Свежего статуса действия нет: пройденным считаем только узел,
                    // который робот уже миновал по плану.
                    done = reachedSequence is { } reached && sequence < reached;
                }

                if (!done)
                {
                    selectedNode = node;
                    selectedNodeId = nodeId;
                    break;
                }
            }

            if (selectedNode is not null)
            {
                break;
            }
        }

        if (selectedNode is { } chosen && selectedNodeId is not null)
        {
            return (selectedNodeId, ReadNodeTargetAction(chosen, options));
        }

        if (lastNode is { } target && lastNodeId is not null)
        {
            // Действий в плане нет — едем в последний узел; если все действия уже
            // завершены, повторно ставить их в целевом узле нельзя.
            return (lastNodeId, hasSignificantAction ? empty : ReadNodeTargetAction(target, options));
        }

        return (null, empty);
    }

    /// <summary>
    /// Действия выбранного узла плана: вилочное действие (<c>pick</c>/<c>drop</c>) и действие
    /// узла (<c>startCharging</c>) с параметрами и блокировкой. Завершающее действие
    /// <see cref="OrderOptions.TerminalActionType"/> не восстанавливается: заказ собирает его заново.
    /// </summary>
    private static RecoveredTargetAction ReadNodeTargetAction(JsonElement target, OrderOptions options)
    {
        if (!target.TryGetProperty("actions", out var actions)
            || actions.ValueKind != JsonValueKind.Array)
        {
            return new RecoveredTargetAction(null, null, null, null);
        }

        string? targetActionType = null;
        string? nodeActionType = null;
        string? blockingType = null;
        Dictionary<string, object?>? parameters = null;
        foreach (var action in actions.EnumerateArray())
        {
            var actionType = action.TryGetProperty("actionType", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(actionType))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(options.TerminalActionType)
                && string.Equals(actionType, options.TerminalActionType, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(actionType, ChargingNodeAction.ActionType, StringComparison.Ordinal))
            {
                nodeActionType = actionType;
                blockingType = action.TryGetProperty("blockingType", out var blocking)
                    && blocking.ValueKind == JsonValueKind.String
                        ? blocking.GetString()
                        : null;
                parameters = ReadActionParameters(action);
                continue;
            }

            targetActionType ??= actionType;
        }

        return new RecoveredTargetAction(targetActionType, nodeActionType, blockingType, parameters);
    }

    private static Dictionary<string, object?>? ReadActionParameters(JsonElement action)
    {
        if (!action.TryGetProperty("actionParameters", out var parameters)
            || parameters.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        Dictionary<string, object?>? result = null;
        foreach (var parameter in parameters.EnumerateArray())
        {
            var key = parameter.TryGetProperty("key", out var keyElement)
                && keyElement.ValueKind == JsonValueKind.String
                    ? keyElement.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(key)
                || !parameter.TryGetProperty("value", out var valueElement))
            {
                continue;
            }

            result ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            result[key] = ReadActionParameterValue(valueElement);
        }

        return result;
    }

    private static object? ReadActionParameterValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var integer))
                {
                    return integer;
                }

                return value.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            default:
                return value.GetRawText();
        }
    }

    private static IReadOnlyList<RobotOrderNode> BuildNodes(
        string planJson,
        string orderId,
        OrderChunk chunk)
    {
        using var document = JsonDocument.Parse(planJson);
        var nodes = new List<RobotOrderNode>();
        var index = 0;
        foreach (var node in document.RootElement.GetProperty("nodes").EnumerateArray())
        {
            nodes.Add(new RobotOrderNode(
                orderId,
                node.GetProperty("sequenceId").GetInt32(),
                node.GetProperty("nodeId").GetString() ?? string.Empty,
                Released: index >= chunk.StartIndex && index <= chunk.EndIndex,
                Reached: false,
                ActionCount: node.GetProperty("actions").GetArrayLength()));
            index++;
        }

        return nodes;
    }

    private static int CountNodes(string planJson)
    {
        using var document = JsonDocument.Parse(planJson);
        return document.RootElement.GetProperty("nodes").GetArrayLength();
    }

    private static IReadOnlyList<RobotOrderNode> BuildNodesFromPlan(
        string planJson,
        string orderId,
        IReadOnlyCollection<string> reached)
    {
        using var document = JsonDocument.Parse(planJson);
        var result = new List<RobotOrderNode>();
        foreach (var node in document.RootElement.GetProperty("nodes").EnumerateArray())
        {
            var nodeId = node.GetProperty("nodeId").GetString() ?? string.Empty;
            result.Add(new RobotOrderNode(
                orderId,
                node.GetProperty("sequenceId").GetInt32(),
                nodeId,
                node.GetProperty("released").GetBoolean(),
                reached.Contains(nodeId),
                0));
        }

        return result;
    }

    private static IReadOnlyList<RobotOrderNode> MergeNodes(
        RobotOrder order,
        RobotSnapshot snapshot,
        out bool reachedLast)
    {
        reachedLast = false;

        if (order.Nodes.Count == 0)
        {
            return order.Nodes;
        }

        var byNode = snapshot.NodeStates
            .GroupBy(node => node.NodeId)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

        // АС-8: released значит «разрешено войти», а не «проехал». Reached из released не выводится.
        var merged = order.Nodes
            .Select(node => byNode.TryGetValue(node.NodeId, out var state)
                ? node with { Released = node.Released || state.Released }
                : node)
            .ToList();

        // Достижение подтверждает только lastNodeId: все узлы до него включительно пройдены.
        // Первый узел плана считается стартом, а не прогрессом (строка 2 таблицы §3.1).
        if (!string.IsNullOrWhiteSpace(snapshot.LastNodeId))
        {
            // Узел может повторяться (стоянка в цели: узел позы и дубль с действием), поэтому
            // сначала ищем по паре nodeId + lastNodeSequenceId, затем только по nodeId.
            var reachedIndex = snapshot.LastNodeSequenceId is { } lastSequence
                ? merged.FindIndex(node =>
                    node.SequenceId == lastSequence
                    && string.Equals(node.NodeId, snapshot.LastNodeId, StringComparison.Ordinal))
                : -1;
            if (reachedIndex < 0)
            {
                reachedIndex = merged.FindIndex(node =>
                    string.Equals(node.NodeId, snapshot.LastNodeId, StringComparison.Ordinal));
            }

            for (var index = 1; index <= reachedIndex && index < merged.Count; index++)
            {
                merged[index] = merged[index] with { Reached = true };
            }
        }

        reachedLast = merged[^1].Reached;
        return merged;
    }

    /// <summary>
    /// Стартовый узел плеча: последний узел плана заказа (П-5). Робот мог не доехать до него
    /// или стоять между узлами — продолжение заказа все равно начинается там, где кончилось
    /// предыдущее сообщение, иначе робот отвергает update как невалидное продолжение.
    /// </summary>
    private static WarehouseNode? LegStartNode(WarehouseGraph graph, RobotOrder order)
    {
        var nodes = PlanNodeIds(order.PlanJson);
        if (nodes.Count == 0)
        {
            return null;
        }

        var last = nodes[^1];
        return graph.Nodes.Values.FirstOrDefault(node => string.Equals(node.NodeId, last, StringComparison.Ordinal));
    }

    /// <summary>
    /// В плане заказа уже есть действие этого типа в узле: повторно его не ставим.
    /// </summary>
    private static bool PlanHasAction(string? planJson, string nodeId, string actionType)
    {
        var root = ParsePlan(planJson);
        if (root is not { } plan
            || !plan.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            if (!node.TryGetProperty("nodeId", out var id)
                || !string.Equals(id.GetString(), nodeId, StringComparison.Ordinal)
                || !node.TryGetProperty("actions", out var actions)
                || actions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var action in actions.EnumerateArray())
            {
                if (action.TryGetProperty("actionType", out var type)
                    && string.Equals(type.GetString(), actionType, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// В <c>actionStates</c> есть <c>FAILED</c> по действию из текущего плана заказа.
    /// Чужие (прошлых заказов) действия не учитываются.
    /// </summary>
    private static bool HasFailedPlanAction(RobotOrder order, RobotSnapshot snapshot)
    {
        var failed = snapshot.ActionStates?
            .Where(action => string.Equals(action.ActionStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            .Select(action => action.ActionId)
            .ToHashSet(StringComparer.Ordinal);
        if (failed is null || failed.Count == 0)
        {
            return false;
        }

        return PlanActionIds(order.PlanJson).Any(failed.Contains);
    }

    private static List<(string ActionId, string? ActionType, int Sequence)> PlanActions(
        string? planJson,
        int reachedSequence)
    {
        var result = new List<(string, string?, int)>();
        var root = ParsePlan(planJson);
        if (root is not { } plan || !plan.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            var sequence = node.TryGetProperty("sequenceId", out var sequenceValue)
                && sequenceValue.TryGetInt32(out var number)
                    ? number
                    : 0;
            if (sequence > reachedSequence)
            {
                continue;
            }

            if (!node.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var action in actions.EnumerateArray())
            {
                if (!action.TryGetProperty("actionId", out var id) || id.GetString() is not { Length: > 0 } actionId)
                {
                    continue;
                }

                var actionType = action.TryGetProperty("actionType", out var type) ? type.GetString() : null;
                result.Add((actionId, actionType, sequence));
            }
        }

        return result;
    }

    private const int StaleActionSeconds = 20;

    /// <summary>Снимок с активными действиями, по которым давно нет новых state: симулятор с выключенным поиском паллеты не публикует FINISHED.</summary>
    private static bool HasStaleActiveAction(RobotSnapshot snapshot, DateTimeOffset now)
    {
        var age = (now - snapshot.ReceivedAt).TotalSeconds;
        return age > StaleActionSeconds
            && snapshot.ActionStates is { Count: > 0 } actions
            && actions.Any(action => IsActiveActionStatus(action.ActionStatus));
    }

    private static bool IsActiveActionStatus(string? status) =>
        string.Equals(status, "RUNNING", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "INITIALIZING", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "WAITING", StringComparison.OrdinalIgnoreCase);

    /// <summary>Реальные ребра плана без виртуальных стартов и пустых идентификаторов.</summary>
    private static HashSet<string> PlanEdgeIds(string? planJson)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var root = ParsePlan(planJson);
        if (root is not { } plan
            || !plan.TryGetProperty("edges", out var edges)
            || edges.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var edge in edges.EnumerateArray())
        {
            if (!edge.TryGetProperty("edgeId", out var id))
            {
                continue;
            }

            var edgeId = id.GetString();
            if (!string.IsNullOrWhiteSpace(edgeId)
                && !edgeId.StartsWith("VIRTUAL_START_", StringComparison.Ordinal))
            {
                result.Add(edgeId);
            }
        }

        return result;
    }

    private static IEnumerable<string> PlanActionIds(string? planJson, int reachedSequence = int.MaxValue)
    {
        var root = ParsePlan(planJson);
        if (root is not { } plan || !plan.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var ids = new List<string>();
        foreach (var node in nodes.EnumerateArray())
        {
            // Действия будущих узлов не ждем: робот до них еще не доехал.
            var sequence = node.TryGetProperty("sequenceId", out var sequenceValue)
                && sequenceValue.TryGetInt32(out var number)
                    ? number
                    : 0;

            if (sequence > reachedSequence)
            {
                continue;
            }

            if (!node.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            ids.AddRange(actions.EnumerateArray()
                .Select(action => action.TryGetProperty("actionId", out var id) ? id.GetString() : null)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!));
        }

        return ids;
    }

    private static JsonElement? ParsePlan(string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(planJson);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>sequenceId</c> последнего узла плана заказа: база нумерации следующего сообщения.
    /// Берется из <c>PlanJson</c> — полного плана плеча, а не из сохраненных узлов: узлы
    /// описывают только отправленный кусок, и его последний узел может быть серединой маршрута.
    /// </summary>
    private static int? LastPlanSequenceId(RobotOrder order) =>
        PlanSequenceRange(order.PlanJson)?.Last
        ?? (order.Nodes.Count > 0 ? order.Nodes[^1].SequenceId : null);

    /// <summary>Первый и последний <c>sequenceId</c> узлов сообщения.</summary>
    private static (int First, int Last)? PlanSequenceRange(string? planJson)
    {
        var root = ParsePlan(planJson);
        if (root is not { } plan
            || !plan.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array
            || nodes.GetArrayLength() == 0)
        {
            return null;
        }

        static int Sequence(JsonElement node) =>
            node.TryGetProperty("sequenceId", out var id) && id.TryGetInt32(out var value) ? value : 0;

        return (Sequence(nodes[0]), Sequence(nodes[nodes.GetArrayLength() - 1]));
    }

    /// <summary>Карта плана: <c>nodePosition.mapId</c> первого узла.</summary>
    private static string? PlanMapId(string? planJson)
    {
        var root = ParsePlan(planJson);
        if (root is not { } plan
            || !plan.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array
            || nodes.GetArrayLength() == 0
            || !nodes[0].TryGetProperty("nodePosition", out var position)
            || !position.TryGetProperty("mapId", out var mapId))
        {
            return null;
        }

        return mapId.GetString();
    }

    private void RememberUpdate(RobotOrder order, int updateId, DateTimeOffset at) =>
        _updates[order.OrderId] = new UpdatePublication(order.AgvSerialNumber, order.OrderId, updateId, at);

    /// <summary>
    /// Журнал каждой публикации: история плеч в базе не хранится, разбор идет по этим записям.
    /// </summary>
    private void LogPublication(string orderId, int updateId, string messageJson, string? legTarget, string kind)
    {
        var range = PlanSequenceRange(messageJson);
        _logger.LogInformation(
            "Публикация {Kind}: заказ {OrderId}, orderUpdateId={UpdateId}, sequenceId {First}..{Last}, цель плеча {Target}",
            kind,
            orderId,
            updateId,
            range?.First,
            range?.Last,
            legTarget);
    }

    private static string? LastPlanNodeId(RobotOrder order)
    {
        if (order.Nodes.Count > 0)
        {
            return order.Nodes[^1].NodeId;
        }

        var nodes = PlanNodeIds(order.PlanJson);
        return nodes.Count > 0 ? nodes[^1] : null;
    }

    /// <summary>
    /// Робот сдвинулся с первого узла плана: нужно для выбора <c>Rejected</c> либо <c>Failed</c>
    /// при блокирующей ошибке (строки 2 и 3 таблицы §3.1).
    /// </summary>
    private static bool HasMovedFromFirstNode(RobotOrder order, string? lastNodeId)
    {
        if (string.IsNullOrWhiteSpace(lastNodeId))
        {
            return false;
        }

        var first = order.Nodes.Count > 0
            ? order.Nodes[0].NodeId
            : PlanNodeIds(order.PlanJson).FirstOrDefault();

        return first is not null && !string.Equals(first, lastNodeId, StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> PlanNodeIds(string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(planJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("nodes", out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return nodes.EnumerateArray()
                .Select(node => node.TryGetProperty("nodeId", out var id) ? id.GetString() : null)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Робот выполнил <c>cancelOrder</c>: строка 8 таблицы §3.1.
    /// </summary>
    private static bool HasFinishedCancelAction(RobotSnapshot snapshot) =>
        snapshot.ActionStates?.Any(action =>
            string.Equals(action.ActionType, "cancelOrder", StringComparison.OrdinalIgnoreCase)
            && string.Equals(action.ActionStatus, "FINISHED", StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Робот выполняет действие: заказ не закрывается, пока действие в
    /// <c>WAITING</c>/<c>INITIALIZING</c>/<c>RUNNING</c>.
    /// </summary>
    private static bool HasRunningAction(RobotSnapshot snapshot) =>
        snapshot.ActionStates?.Any(action =>
            string.Equals(action.ActionStatus, "RUNNING", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action.ActionStatus, "WAITING", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action.ActionStatus, "INITIALIZING", StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Номер узла, до которого робот доехал: сначала ищется по <c>lastNodeId</c> в плане,
    /// потом берется из состояния. Действия узлов дальше этого номера не ждем.
    /// </summary>
    /// <param name="planJson">План заказа.</param>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <returns>Номер достигнутого узла либо <see cref="int.MaxValue"/>, если определить нельзя.</returns>
    private static int ReachedSequence(string? planJson, RobotSnapshot snapshot)
    {
        var root = ParsePlan(planJson);
        if (root is { } plan
            && plan.TryGetProperty("nodes", out var nodes)
            && nodes.ValueKind == JsonValueKind.Array
            && !string.IsNullOrWhiteSpace(snapshot.LastNodeId))
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.TryGetProperty("nodeId", out var nodeId)
                    && string.Equals(nodeId.GetString(), snapshot.LastNodeId, StringComparison.Ordinal)
                    && node.TryGetProperty("sequenceId", out var sequence)
                    && sequence.TryGetInt32(out var number))
                {
                    return number;
                }
            }
        }

        // Узел не найден в плане: опираемся на состояние, иначе ждем все действия (безопасно).
        return snapshot.LastNodeSequenceId ?? int.MaxValue;
    }

    /// <summary>
    /// Все действия плана заказа дошли до <c>FINISHED</c>. Действие появляется в
    /// <c>actionStates</c> через несколько десятков миллисекунд после остановки робота,
    /// поэтому его отсутствие означает «еще не началось», а не «выполнено»: заказ не закрывается.
    /// В журнал пишется, каких <c>actionId</c> не хватает и в каком они статусе.
    /// </summary>
    private bool ArePlanActionsFinished(RobotOrder order, RobotSnapshot snapshot)
    {
        // Учитываются только действия узлов, которые робот уже достиг. Действие на конечном
        // узле не должно блокировать движение к нему: иначе заказ стоит на середине маршрута
        // в ожидании drop/pick, до которого еще не доехал (стенд: wa68 при действии на wo-1-6).
        var reachedSequence = ReachedSequence(order.PlanJson, snapshot);
        var planActions = PlanActions(order.PlanJson, reachedSequence);
        if (planActions.Count == 0)
        {
            return true;
        }

        var statuses = new Dictionary<string, string?>(StringComparer.Ordinal);
        var seen = _seenPlanActions.GetOrAdd(order.OrderId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        foreach (var action in snapshot.ActionStates ?? [])
        {
            statuses[action.ActionId] = action.ActionStatus;
            seen.TryAdd(action.ActionId, 0);
        }

        List<string>? unfinished = null;
        foreach (var planAction in planActions)
        {
            var actionId = planAction.ActionId;
            if (statuses.TryGetValue(actionId, out var activeStatus)
                && (string.Equals(activeStatus, "RUNNING", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(activeStatus, "INITIALIZING", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(activeStatus, "WAITING", StringComparison.OrdinalIgnoreCase))
                && (_time.GetUtcNow() - snapshot.ReceivedAt).TotalSeconds > StaleActionSeconds)
            {
                // Симулятор при выключенном поиске паллеты не публикует FINISHED после RUNNING.
                continue;
            }

            if (!statuses.TryGetValue(actionId, out var actionStatus))
            {
                // Симулятор удаляет FINISHED/FAILED действие из actionStates. Отсутствие
                // ранее виденного или пройденного действия означает завершение.
                if (planAction.Sequence < reachedSequence || seen.ContainsKey(actionId))
                {
                    continue;
                }
            }
            else if (string.Equals(actionStatus, "FINISHED", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            unfinished ??= [];
            unfinished.Add($"{actionId}={(actionStatus ?? "нет в actionStates")}");
        }

        if (unfinished is null)
        {
            return true;
        }

        _logger.LogInformation(
            "Заказ {OrderId}: ожидание завершения действий плана — {Actions}",
            order.OrderId,
            string.Join(", ", unfinished));
        return false;
    }

    /// <summary>
    /// Запоминает прогресс заказа для <c>PROGRESS_TIMEOUT</c>: таймаут считается от последнего
    /// сдвига <c>lastNodeId</c>/<c>lastNodeSequenceId</c>, а не от <c>AcceptedAt</c> (АС-9).
    /// </summary>
    private void TrackProgress(RobotOrder order, RobotSnapshot snapshot, DateTimeOffset now)
    {
        if (!string.Equals(order.Status, RobotOrderStatuses.Executing, StringComparison.Ordinal))
        {
            return;
        }

        if (_progress.TryGetValue(order.OrderId, out var tracked)
            && string.Equals(tracked.LastNodeId, snapshot.LastNodeId, StringComparison.Ordinal)
            && tracked.LastNodeSequenceId == snapshot.LastNodeSequenceId)
        {
            return;
        }

        _progress[order.OrderId] = new OrderProgress(snapshot.LastNodeId, snapshot.LastNodeSequenceId, now);

        // Робот сдвинулся: ожидание трафика кончилось, счетчик тревоги сбрасывается.
        _trafficWaitSince.TryRemove(order.OrderId, out _);
        _trafficWaitReported.TryRemove(order.OrderId, out _);
    }

    /// <summary>
    /// Снимок для трафика при выдаче заказа: горизонт нового плана считается от его начала,
    /// а резерв относится к выдаваемому заказу.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="mapId">Карта заказа.</param>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="orderId">Идентификатор выдаваемого заказа: ключ резерва.</param>
    /// <returns>Снимок для диспетчера трафика.</returns>
    private static RobotSnapshot TrafficSnapshot(
        string serialNumber,
        string mapId,
        RobotSnapshot? snapshot,
        DateTimeOffset now,
        string orderId) =>
        (snapshot ?? new RobotSnapshot(
            serialNumber,
            "UNKNOWN",
            false,
            null,
            0,
            0,
            0,
            0,
            mapId,
            0,
            [],
            [],
            now,
            string.Empty))
        with
        {
            MapId = mapId,
            LastNodeSequenceId = 0,
            OrderId = orderId,
        };

    /// <summary>
    /// Плечо не зарезервировано из-за чужого ресурса: повтор ожидается вне семафора робота,
    /// чтобы обработка <c>state</c> и продление заказа продолжались.
    /// </summary>
    private sealed class TrafficWaitPendingException(
        string orderId,
        string nodeId,
        string? resourceCode,
        string? ownerSerial) : Exception
    {
        /// <summary>Заказ, чье плечо ждет ресурс.</summary>
        public string OrderId { get; } = orderId;

        /// <summary>Цель плеча.</summary>
        public string NodeId { get; } = nodeId;

        /// <summary>Код занятого ресурса.</summary>
        public string? ResourceCode { get; } = resourceCode;

        /// <summary>Робот-владелец ресурса.</summary>
        public string? OwnerSerial { get; } = ownerSerial;
    }

    /// <summary>Последний замеченный прогресс заказа.</summary>
    private sealed record OrderProgress(string? LastNodeId, int? LastNodeSequenceId, DateTimeOffset At);

    /// <summary>Действие цели, сохраненное из плана исходного заказа для нового маршрута.</summary>
    private sealed record RecoveredTargetAction(
        string? TargetActionType,
        string? TargetNodeActionType,
        string? TargetNodeActionBlockingType,
        IReadOnlyDictionary<string, object?>? TargetNodeActionParameters);

    private enum StuckRecoveryStage
    {
        AwaitingCalm,
        Published,
        Escalated,
    }

    /// <summary>
    /// Намерение восстановления застрявшего робота после <c>cancelOrder</c>: хранится в памяти
    /// по серийному номеру, пока не придет спокойный state и новый заказ не будет опубликован.
    /// </summary>
    private sealed class StuckRecovery
    {
        public string OriginalOrderId { get; init; } = string.Empty;

        public string MapId { get; init; } = string.Empty;

        public string TargetNodeId { get; init; } = string.Empty;

        /// <summary>Цель всей задачи из исходного заказа: промежуточный recovery-заказ ее не закрывает.</summary>
        public string FinalTargetNodeId { get; init; } = string.Empty;

        public string FromNodeId { get; init; } = string.Empty;

        public string? TargetActionType { get; init; }

        public string? TargetNodeActionType { get; init; }

        public string? TargetNodeActionBlockingType { get; init; }

        public IReadOnlyDictionary<string, object?>? TargetNodeActionParameters { get; init; }

        public bool HasLoad { get; init; }

        public int Attempts { get; init; }

        public DateTimeOffset CancelSentAt { get; init; }

        public StuckRecoveryStage Stage { get; set; }

        public string? PublishedOrderId { get; set; }
    }

    /// <summary>Наблюдение за неподвижностью робота с <c>driving=true</c>.</summary>
    private sealed class StuckWatch
    {
        public string OrderId { get; init; } = string.Empty;

        public string? LastNodeId { get; init; }

        public int? LastNodeSequenceId { get; init; }

        public double X { get; set; }

        public double Y { get; set; }

        public DateTimeOffset Since { get; set; }

        public int Samples { get; set; }

        public bool StuckReported { get; set; }
    }

    /// <summary>Опубликованное обновление заказа: робот, заказ, версия и момент публикации.</summary>
    private sealed record UpdatePublication(string Serial, string OrderId, int UpdateId, DateTimeOffset At);
}

/// <summary>
/// У робота уже есть незавершенный заказ.
/// </summary>
public sealed class OrderInProgressException : Exception
{
    /// <summary>Создает исключение.</summary>
    /// <param name="orderId">Активный заказ.</param>
    /// <param name="status">Его статус.</param>
    public OrderInProgressException(string orderId, string status)
        : base($"У робота активен заказ {orderId} в статусе {status}.")
    {
        OrderId = orderId;
        Status = status;
    }

    /// <summary>Активный заказ.</summary>
    public string OrderId { get; }

    /// <summary>Статус активного заказа.</summary>
    public string Status { get; }
}

/// <summary>
/// Заказ не создан из-за карты, узла или маршрута.
/// </summary>
public sealed class OrderRejectedException : Exception
{
    /// <summary>Создает исключение.</summary>
    /// <param name="reason">Код причины.</param>
    /// <param name="message">Текст.</param>
    /// <param name="blockedByRobotId">Робот-владелец конфликтного ресурса либо <c>null</c>.</param>
    /// <param name="blockedResourceCode">Код конфликтного ресурса либо <c>null</c>.</param>
    public OrderRejectedException(
        string reason,
        string message,
        string? blockedByRobotId = null,
        string? blockedResourceCode = null)
        : base(message)
    {
        Reason = reason;
        BlockedByRobotId = blockedByRobotId;
        BlockedResourceCode = blockedResourceCode;
    }

    /// <summary>Код причины.</summary>
    public string Reason { get; }

    /// <summary>Робот-владелец конфликтного ресурса: ребро CAPACITY_BLOCKED.</summary>
    public string? BlockedByRobotId { get; }

    /// <summary>Код конфликтного ресурса: ребро CAPACITY_BLOCKED.</summary>
    public string? BlockedResourceCode { get; }
}
