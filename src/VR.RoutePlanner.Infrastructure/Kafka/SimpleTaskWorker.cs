using System.Collections.Concurrent;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Legacy;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>
/// Читает задачи WMS и исполняет их роботом: подбор в первом узле, выгрузка во втором.
/// События выполнения публикуются в топик <c>tasks-events</c>.
///
/// Чтение и выдача разделены на два независимых цикла (О-6): цикл чтения только разбирает
/// сообщение и ставит задачу в <see cref="RobotTaskQueue"/>, цикл диспетчера забирает задачу
/// из очереди, когда есть свободный робот. Задача исполняется в фоне, поэтому несколько
/// свободных роботов получают задачи параллельно, а следующие продолжают ставиться в очередь.
/// </summary>
public sealed class SimpleTaskWorker : BackgroundService
{
    /// <summary>Состояние связи робота, при котором он годится в кандидаты (О-12).</summary>
    private const string OnlineState = "ONLINE";

    /// <summary>Префикс идентификатора заказа задачи WMS: <c>TSK:&lt;taskId&gt;</c> (О-7).</summary>
    private const string TaskOrderIdPrefix = "TSK:";

    private string? _lastWmsRobotSerial;

    /// <summary>
    /// Предел длины <c>orderId</c>: колонка <c>vrt_RobotOrder.OrderId</c> — <c>varchar(32)</c>,
    /// значение длиннее роняет сохранение заказа (PostgreSQL 22001).
    /// </summary>
    private const int TaskOrderIdMaxLength = 32;

    /// <summary>Предел паузы перед повторной выдачей задачи тому же роботу (О-15).</summary>
    private static readonly TimeSpan MaxAcceptanceRetryDelay = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan TrafficRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>Статус действия, при котором робот считается занятым: действие исполняется.</summary>
    private const string ActionStateRunning = "RUNNING";

    /// <summary>Статус действия, при котором робот считается занятым: действие ждет исполнения.</summary>
    private const string ActionStatePending = "PENDING";

    /// <summary>Статус действия, при котором робот считается занятым: действие в очереди узла.</summary>
    private const string ActionStateWaiting = "WAITING";

    /// <summary>Статус действия, при котором робот считается занятым: действие готовится к запуску.</summary>
    private const string ActionStateInitializing = "INITIALIZING";

    /// <summary>Статусы заказа, в которых задача считается исполняемой (О-7).</summary>
    private static readonly string[] ActiveOrderStatuses =
    [
        RobotOrderStatuses.Draft,
        RobotOrderStatuses.Sent,
        RobotOrderStatuses.Accepted,
        RobotOrderStatuses.Executing,
    ];

    private readonly IOptions<KafkaOptions> _kafka;
    private readonly RobotOrderService orders;
    private readonly ILegacyAgvRepository agvs;
    private readonly IRobotOrderRepository _orderRepository;
    private readonly IWarehouseGraphRepository _graphs;
    private readonly RobotTaskQueue _queue;
    private readonly RobotTaskRegistry _registry;
    private readonly IRobotOperationLock _robotLock;
    private readonly OperatorTaskService _operatorTasks;
    private readonly ITaskEventPublisher _events;
    private readonly IOptions<Application.Configuration.RoutePlannerOptions> _orderOptions;
    private readonly IOptions<Application.Configuration.ChargingOptions> _chargingOptions;
    private readonly TimeProvider _time;
    private readonly ILogger<SimpleTaskWorker> logger;
    private readonly Application.Evacuation.EvacuationCycleObserver? _evacuationObserver;

    private readonly DateTimeOffset _startedAt;

    /// <summary>
    /// Роботы, которым задача не выдавалась из-за не снятого признака заряда: серийный номер →
    /// момент, до которого робот пропускается. Иначе диспетчер забирал бы задачу у того же
    /// робота каждый проход (О-14).
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _chargingBlocked = new(StringComparer.Ordinal);

    /// <summary>
    /// Занятые роботы: серийный номер → задача, которую робот исполняет сейчас. Заказ задачи
    /// создается уже в фоне, поэтому одного признака «активный заказ в БД» мало: между выдачей
    /// задачи и появлением заказа робот занят только здесь.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _busyRobots = new(StringComparer.Ordinal);

    /// <summary>
    /// Роботы, которым задача не выдавалась после отказа принятия заказа: серийный номер →
    /// момент, до которого робот пропускается (О-15). Без паузы диспетчер выдал бы ему ту же
    /// задачу следующим проходом.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _acceptanceBlocked = new(StringComparer.Ordinal);

    /// <summary>
    /// Узлы действий задач, выданных диспетчером и еще не завершенных: задача → узлы действий.
    /// Заказ задачи создается в фоне, поэтому без этой записи два свободных робота получили бы
    /// в одном проходе диспетчера задачи с одним и тем же узлом действия. Словарь защищен
    /// тем же замком <see cref="_runningGate"/>, что и <see cref="_running"/>.
    /// </summary>
    private readonly Dictionary<string, string[]> _runningActionLocations = new(StringComparer.Ordinal);

    /// <summary>
    /// Задачи, отложенные из-за занятого узла действия: задача → момент, до которого ее не берут.
    /// Не дает диспетчеру крутить одну задачу и писать журнал на каждый проход.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _locationBlocked = new(StringComparer.Ordinal);

    /// <summary>Попытки задачи WMS по <c>TaskId</c>: от них растет пауза перед повтором (О-15).</summary>
    private readonly ConcurrentDictionary<string, int> _taskAttempts = new(StringComparer.Ordinal);

    /// <summary>
    /// Роботы, о устаревшем состоянии которых предупреждение уже написано: иначе журнал получал
    /// бы строку на каждый проход диспетчера. Робот убирается из набора, когда состояние снова
    /// становится свежим.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _staleStateWarned = new(StringComparer.Ordinal);

    /// <summary>Запущенные исполнения: задача → робот и задача фона. По ним идет ожидание при остановке.</summary>
    private readonly Dictionary<string, RunningExecution> _running = new(StringComparer.Ordinal);

    /// <summary>Замок <see cref="_running"/>.</summary>
    private readonly object _runningGate = new();

    /// <summary>Токен остановки хоста: исполнения в фоне отменяются вместе с ним.</summary>
    private CancellationToken _hostStoppingToken = CancellationToken.None;

    /// <summary>
    /// Офсеты прочитанных задач и подтверждение по партиции. Автокоммит выключен: сообщение
    /// подтверждается только после того, как задача получила итог, иначе задача, стоявшая
    /// в очереди в момент остановки воркера, теряется молча. Экземпляр общий с обработчиком
    /// отмены: задача, снятая из очереди отменой WMS, тоже получила итог.
    /// </summary>
    private readonly TaskOffsetTracker _offsets;

    /// <summary>
    /// Создает обработчик задач WMS.
    /// </summary>
    /// <param name="options">Параметры <c>Routing:Kafka</c>.</param>
    /// <param name="orders">Заказы роботам.</param>
    /// <param name="agvs">Чтение роботов из legacy-таблицы <c>Agvs</c>: связь, груз, позиция.</param>
    /// <param name="orderRepository">Хранилище заказов: активный заказ делает робота занятым.</param>
    /// <param name="graphs">Графы карт: координаты узла первого действия для выбора робота.</param>
    /// <param name="queue">Очередь задач робота: одна на все источники (О-1).</param>
    /// <param name="registry">Реестр исполняемых и завершенных задач: дедупликация по TaskId (О-3).</param>
    /// <param name="robotLock">Эксклюзивная работа с роботом: блокировка общая с автопереездами.</param>
    /// <param name="operatorTasks">Операторские запросы из очереди (О-1).</param>
    /// <param name="events">Публикация событий задач в <c>tasks-events</c>.</param>
    /// <param name="orderOptions">Параметры <c>Routing</c>.</param>
    /// <param name="chargingOptions">Параметры <c>Routing:Charging</c>: пороги заряда и таймаут <c>stopCharging</c> (О-14).</param>
    /// <param name="offsets">
    /// Трекер офсетов прочитанных задач: тот же экземпляр получает обработчик отмены (О-10).
    /// </param>
    /// <param name="time">Источник времени: ожидание в очереди и время постановки.</param>
    /// <param name="logger">Журнал.</param>
    /// <param name="evacuationObserver">Граф отказов CAPACITY_BLOCKED для эвакуации; <c>null</c> отключает запись.</param>
    public SimpleTaskWorker(
        IOptions<KafkaOptions> options,
        RobotOrderService orders,
        ILegacyAgvRepository agvs,
        IRobotOrderRepository orderRepository,
        IWarehouseGraphRepository graphs,
        RobotTaskQueue queue,
        RobotTaskRegistry registry,
        IRobotOperationLock robotLock,
        OperatorTaskService operatorTasks,
        ITaskEventPublisher events,
        IOptions<Application.Configuration.RoutePlannerOptions> orderOptions,
        IOptions<Application.Configuration.ChargingOptions> chargingOptions,
        TaskOffsetTracker offsets,
        TimeProvider time,
        ILogger<SimpleTaskWorker> logger,
        Application.Evacuation.EvacuationCycleObserver? evacuationObserver = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(agvs);
        ArgumentNullException.ThrowIfNull(orderRepository);
        ArgumentNullException.ThrowIfNull(graphs);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(robotLock);
        ArgumentNullException.ThrowIfNull(operatorTasks);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(orderOptions);
        ArgumentNullException.ThrowIfNull(chargingOptions);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _kafka = options;
        RobotBusyWait = TimeSpan.FromSeconds(Math.Max(1, options.Value.RobotBusyWaitSeconds));
        this.orders = orders;
        this.agvs = agvs;
        _orderRepository = orderRepository;
        _graphs = graphs;
        _queue = queue;
        _registry = registry;
        _robotLock = robotLock;
        _operatorTasks = operatorTasks;
        _events = events;
        _orderOptions = orderOptions;
        _chargingOptions = chargingOptions;
        _offsets = offsets;
        _time = time;
        this.logger = logger;
        _evacuationObserver = evacuationObserver;
        _startedAt = time.GetUtcNow();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = _kafka.Value;
        if (!settings.Enabled)
        {
            logger.LogInformation("Чтение задач WMS выключено");
            return;
        }

        _hostStoppingToken = stoppingToken;

        await Task.Yield();

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = settings.BootstrapServers,
            GroupId = settings.GroupId,
            AutoOffsetReset = Enum.TryParse<AutoOffsetReset>(settings.AutoOffsetReset, ignoreCase: true, out var reset)
                ? reset
                : AutoOffsetReset.Latest,

            // Офсет подтверждается вручную и только после итога задачи: при автокоммите
            // задача, стоявшая в очереди в момент перезапуска, не вернулась бы после рестарта.
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
        }).Build();

        Committer ??= new ConsumerOffsetCommitter(consumer);

        consumer.Subscribe(settings.TasksTopic);
        logger.LogInformation("Чтение задач WMS включено: {Topic} через {Brokers}", settings.TasksTopic, settings.BootstrapServers);

        // О-7: заказы, созданные до остановки сервиса, досматриваются после старта — иначе
        // их финал не уйдет в tasks-events и задача в WMS останется «Выполняется».
        try
        {
            await RecoverActiveOrdersAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Восстановление задач WMS после старта: ошибка, чтение задач продолжается");
        }

        try
        {
            await RunLoopsAsync(consumer, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            // Остановка: запущенные задачи получают отмену, но их статусы не переписываются.
            await DrainAsync().ConfigureAwait(false);
        }

        consumer.Close();
    }

    /// <summary>
    /// Запускает цикл чтения и цикл диспетчера одновременно (О-6): консьюмер не ждет
    /// исполнения задачи, а диспетчер не ждет следующего сообщения.
    /// </summary>
    /// <remarks>
    /// Оба цикла уводятся в пул явно. Цикл чтения блокирует поток на <c>Consume</c>, поэтому
    /// прямой вызов в <see cref="Task.WhenAll(Task[])"/> выполнился бы синхронно до первого
    /// настоящего <c>await</c> и диспетчер не запустился бы вовсе. Отмена осталась прежней:
    /// токен передается в оба цикла, а не в планировщик, поэтому <see cref="Task.Run(Func{Task})"/>
    /// получает <see cref="CancellationToken.None"/> и задачи не пропускаются при остановке.
    /// </remarks>
    /// <param name="consumer">Консьюмер топика задач.</param>
    /// <param name="ct">Токен остановки хоста.</param>
    internal async Task RunLoopsAsync(IConsumer<string, string> consumer, CancellationToken ct)
    {
        await Task.WhenAll(
            Task.Run(() => ConsumeLoopAsync(consumer, ct), CancellationToken.None),
            Task.Run(() => DispatchLoopAsync(ct), CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>Шаг опроса состояния заказа. В тестах уменьшается.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Пауза диспетчера, когда подходящего свободного робота нет (О-6).</summary>
    internal TimeSpan BusyDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Пауза диспетчера, когда очередь пуста.</summary>
    internal TimeSpan IdleDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Сколько диспетчер ждет освобождения робота, занятого другим компонентом (автопереездом).
    /// Не дождался — задача остается в очереди до следующего прохода.
    /// </summary>
    internal TimeSpan RobotLockWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Сколько диспетчер ждет запущенные задачи при остановке хоста.</summary>
    internal TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Сколько ждать освобождения робота перед публикацией заказа: <c>driving=false</c> и нет
    /// действий в <c>PENDING</c>/<c>RUNNING</c>. Значение из <c>Routing:Kafka:RobotBusyWaitSeconds</c>,
    /// в тестах подменяется короче. Не дождались — задача возвращается в очередь (О-15).
    /// </summary>
    internal TimeSpan RobotBusyWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Шаг опроса состояния робота перед публикацией заказа. <c>null</c> — берется из
    /// <c>Routing:Charging:PollSeconds</c>.
    /// </summary>
    internal TimeSpan? StatePollInterval { get; init; }

    /// <summary>
    /// Подтверждение офсетов Kafka: создается вместе с консьюмером, в тестах подменяется
    /// записью вызовов.
    /// </summary>
    internal ITaskOffsetCommitter? Committer { get; set; }

    /// <summary>
    /// Цикл чтения: <c>Consume</c> → разбор → постановка в очередь. Исполнения задачи здесь нет:
    /// следующий <c>Consume</c> идет сразу после постановки (О-6).
    /// </summary>
    private async Task ConsumeLoopAsync(IConsumer<string, string> consumer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try
            {
                result = consumer.Consume(TimeSpan.FromSeconds(1));
            }
            catch (ConsumeException exception)
            {
                logger.LogWarning(exception, "Ошибка чтения задач WMS");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (result?.Message?.Value is null)
            {
                CommitPending();
                continue;
            }

            try
            {
                await EnqueueTaskAsync(result.Message.Value, ct, result.TopicPartitionOffset).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Одно сообщение не останавливает чтение остальных.
                logger.LogError(exception, "Задача WMS не поставлена в очередь");
            }

            // Офсет подтверждается только здесь: к этому моменту задача либо получила итог,
            // либо стоит в очереди и своего итога еще ждет.
            CommitPending();
        }
    }

    /// <summary>
    /// Подтверждает офсеты задач, получивших итог: по партиции только непрерывную
    /// последовательность. При остановке хоста не вызывается, поэтому активные задачи
    /// после рестарта доставляются снова.
    /// </summary>
    internal void CommitPending()
    {
        var pending = _offsets.Pending();
        if (pending.Count == 0 || Committer is null)
        {
            return;
        }

        try
        {
            Committer.Commit(pending);
        }
        catch (KafkaException exception)
        {
            // Офсеты не подтверждены: повторим следующим проходом, итог задачи уже опубликован.
            logger.LogWarning(
                exception,
                "Офсеты задач WMS не подтверждены: ошибка коммита, повтор при следующем чтении");
            return;
        }

        _offsets.Confirmed(pending);
        logger.LogDebug(
            "Офсеты задач WMS подтверждены: {Offsets}",
            string.Join(", ", pending.Select(offset => offset.ToString())));
    }

    /// <summary>
    /// Цикл диспетчера: снятие просроченных задач, выдача лучших задач свободным роботам,
    /// запуск исполнений в фоне. Когда подходящего свободного робота нет, цикл спит
    /// <see cref="BusyDelay"/>.
    /// </summary>
    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool dispatched;
            try
            {
                dispatched = await DispatchOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Диспетчер очереди задач: ошибка");
                dispatched = false;
            }

            if (dispatched)
            {
                continue;
            }

            try
            {
                await Task.Delay(_queue.Count > 0 ? BusyDelay : IdleDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Один шаг диспетчера: снять завершившиеся, затем выдавать задачи, пока в очереди есть
    /// подходящая задача и подходящий свободный робот. Каждая задача исполняется в фоне,
    /// поэтому второй свободный робот получает следующую задачу в том же проходе.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если хотя бы одна задача выдана в этом шаге.</returns>
    internal async Task<bool> DispatchOnceAsync(CancellationToken ct)
    {
        await PurgeExpiredAsync(ct).ConfigureAwait(false);
        ReapFinished();

        var dispatched = false;
        while (!ct.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();

            // Порядок выдачи тот же, что у TryDequeue (О-2): снимок строится по тому же Compare.
            // Задача снимается по ключу только после выбора робота: если подходящего робота нет,
            // задача остается в очереди и не теряет время ожидания (О-12, О-5).
            var snapshot = _queue.Snapshot(now);
            if (snapshot.Count == 0)
            {
                break;
            }

            var candidates = await CandidatesAsync(ct).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                break;
            }

            if (!await DispatchOneAsync(snapshot, candidates, now, ct).ConfigureAwait(false))
            {
                break;
            }

            dispatched = true;
        }

        return dispatched;
    }

    /// <summary>
    /// Выдает одну задачу из снимка очереди свободному роботу и запускает исполнение в фоне.
    /// </summary>
    /// <param name="snapshot">Снимок очереди в порядке выдачи.</param>
    /// <param name="candidates">Свободные роботы на связи.</param>
    /// <param name="now">Текущее время: ожидание в очереди для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если задача выдана и запущена.</returns>
    private async Task<bool> DispatchOneAsync(
        IReadOnlyList<RobotTaskQueueItem> snapshot,
        IReadOnlyList<RobotCandidate> candidates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var item in snapshot)
        {
            if (item.Payload is OperatorTaskRequest operatorRequest)
            {
                // Операторский запрос адресован конкретному роботу: нужен именно он и свободный.
                if (!candidates.Any(candidate =>
                        string.Equals(candidate.SerialNumber, operatorRequest.SerialNumber, StringComparison.Ordinal)))
                {
                    logger.LogDebug(
                        "Запрос {Key}: робот {Serial} занят или не на связи, остается в очереди",
                        item.Key,
                        operatorRequest.SerialNumber);
                    continue;
                }

                var operatorTaken = _queue.Remove(item.Key);
                if (operatorTaken is null)
                {
                    continue;
                }

                logger.LogInformation(
                    "Запрос {Key}: выдан роботу {Serial} ({Kind}), ожидание {Wait:F1} с, размер очереди {Size}",
                    item.Key,
                    operatorRequest.SerialNumber,
                    operatorRequest.Kind,
                    (now - operatorTaken.EnqueuedAt).TotalSeconds,
                    _queue.Count);

                Launch(
                    item.Key,
                    operatorRequest.SerialNumber,
                    token => _operatorTasks.ExecuteQueuedAsync(operatorRequest, token),
                    ct);
                return true;
            }

            if (item.Payload is not WmsTask task)
            {
                // Иные источники (автопереезды по флагу зарядки) исполняет свой обработчик.
                logger.LogDebug("Задача {Key}: источник {Source} пока не исполняется диспетчером", item.Key, item.Source);
                continue;
            }

            var actionLocations = ActionLocations(task);
            if (actionLocations.Length > 0)
            {
                // Правило узла действия: задачи с одним узлом (pick/drop/Location) не должны
                // одновременно исполняться разными роботами. Пока активный заказ или выданная
                // задача держит узел, задача остается в очереди без заказа и без робота.
                if (_locationBlocked.TryGetValue(task.TaskId, out var blockedUntil))
                {
                    if (now < blockedUntil)
                    {
                        continue;
                    }

                    _locationBlocked.TryRemove(task.TaskId, out _);
                }

                var blocker = await FindActionLocationBlockerAsync(task, ct).ConfigureAwait(false);
                if (blocker is not null)
                {
                    DelayForBlockedLocation(task, actionLocations, blocker, now);
                    continue;
                }
            }

            var robot = await SelectRobotAsync(task, candidates, ct).ConfigureAwait(false);
            if (robot is null)
            {
                logger.LogInformation(
                    "Задача {TaskId}: подходящего робота нет, остается в очереди (свободных {Free})",
                    task.TaskId,
                    candidates.Count);
                continue;
            }

            // Эксклюзивная работа с роботом: ту же блокировку берет планировщик автопереездов
            // («проверка занятости + создание заказа»). Без нее диспетчер и переезд создавали
            // роботу два заказа сразу: переезд получал NO_ACCEPT (проверено на стенде).
            // Держится до публикации заказа задачи, дальше робот виден по активному заказу.
            var robotLock = await _robotLock
                .TryEnterAsync(robot.SerialNumber, RobotLockWait, ct)
                .ConfigureAwait(false);
            if (robotLock is null)
            {
                logger.LogInformation(
                    "Задача {TaskId}: робот {Serial} занят другим компонентом, задача остается в очереди",
                    task.TaskId,
                    robot.SerialNumber);
                continue;
            }

            var taken = _queue.Remove(item.Key);
            if (taken is null)
            {
                // Задачу забрал другой обработчик: берем следующую.
                await robotLock.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            if (actionLocations.Length > 0
                && !TryReserveActionLocations(task.TaskId, actionLocations))
            {
                // Узел занял параллельный вызов, пока выбирался робот: заказ не создаем,
                // задача возвращается в очередь.
                _locationBlocked[task.TaskId] = _time.GetUtcNow().Add(AcceptanceRetryDelay(1));
                await robotLock.DisposeAsync().ConfigureAwait(false);
                Requeue(task, taken.EnqueuedAt, RobotTaskQueue.CodeNodeBusy);
                continue;
            }

            _locationBlocked.TryRemove(task.TaskId, out _);

            logger.LogInformation(
                "Задача {TaskId}: выдана роботу {Serial}, ожидание {Wait:F1} с, размер очереди {Size}",
                task.TaskId,
                robot.SerialNumber,
                (now - taken.EnqueuedAt).TotalSeconds,
                _queue.Count);

            // О-10: задача попадает в реестр в момент выдачи, поэтому отмена находит робота
            // и его заказ даже в те первые мгновения, когда заказ еще не создан.
            _registry.TryStart(task.TaskId, robot.SerialNumber);

            _lastWmsRobotSerial = robot.SerialNumber;
            Launch(task.TaskId, robot.SerialNumber, token => ExecuteAsync(task, robot.SerialNumber, token, taken.EnqueuedAt, robotLock, candidates), ct);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Запускает исполнение задачи в фоне: робот помечается занятым, а цикл диспетчера
    /// продолжается сразу, не дожидаясь завершения заказа.
    /// </summary>
    /// <param name="taskId">Задача (или ключ запроса), которую исполняет робот.</param>
    /// <param name="serialNumber">Робот, получивший задачу.</param>
    /// <param name="body">Исполнение задачи.</param>
    /// <param name="ct">Токен диспетчера: отмена вместе с ним.</param>
    private void Launch(string taskId, string serialNumber, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        _busyRobots[serialNumber] = taskId;

        var execution = CancellationTokenSource.CreateLinkedTokenSource(_hostStoppingToken, ct);
        var completion = Task.Run(() => RunExecutionAsync(taskId, serialNumber, body, execution), CancellationToken.None);

        lock (_runningGate)
        {
            _running[taskId] = new RunningExecution(serialNumber, completion);
        }
    }

    /// <summary>
    /// Исполнение в фоне: ошибка одного исполнения не роняет остальные и не остается
    /// незамеченной, токен исполнения освобождается по завершении.
    /// </summary>
    private async Task RunExecutionAsync(
        string taskId,
        string serialNumber,
        Func<CancellationToken, Task> body,
        CancellationTokenSource execution)
    {
        try
        {
            await body(execution.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested)
        {
            // Остановка сервиса либо отмена диспетчера: исполнитель сам решает, что делать со статусом.
            logger.LogDebug("Задача {TaskId}: исполнение роботом {Serial} снято отменой", taskId, serialNumber);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Задача {TaskId}: исполнение роботом {Serial} прервано ошибкой", taskId, serialNumber);
        }
        finally
        {
            execution.Dispose();
        }
    }

    /// <summary>
    /// Снимает завершившиеся исполнения: робот освобождается и снова участвует в выборе (О-12).
    /// Статус задачи к этому моменту уже опубликован исполнителем.
    /// </summary>
    private void ReapFinished()
    {
        List<(string TaskId, string SerialNumber)> released = [];
        lock (_runningGate)
        {
            foreach (var (taskId, execution) in _running.ToList())
            {
                if (!execution.Completion.IsCompleted)
                {
                    continue;
                }

                _running.Remove(taskId);
                _runningActionLocations.Remove(taskId);
                released.Add((taskId, execution.SerialNumber));
            }
        }

        foreach (var (taskId, serialNumber) in released)
        {
            _busyRobots.TryRemove(serialNumber, out _);
            logger.LogInformation(
                "Задача {TaskId}: робот {Serial} освобожден, исполняемых задач {Running}, занятых роботов {Busy}",
                taskId,
                serialNumber,
                RunningCount,
                _busyRobots.Count);
        }
    }

    /// <summary>
    /// Ожидание запущенных исполнений при остановке хоста: их статусы не переписываются,
    /// а по истечении <see cref="ShutdownTimeout"/> диспетчер не ждет дальше.
    /// </summary>
    /// <returns>Задача ожидания.</returns>
    internal async Task DrainAsync()
    {
        Task[] pending;
        lock (_runningGate)
        {
            pending = _running.Values.Select(execution => execution.Completion).ToArray();
        }

        if (pending.Length == 0)
        {
            return;
        }

        logger.LogInformation("Диспетчер: остановка, исполняемых задач {Count}", pending.Length);
        try
        {
            await Task.WhenAll(pending).WaitAsync(ShutdownTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Диспетчер: исполнения не завершились за {Timeout:F0} с, статусы оставлены как есть",
                ShutdownTimeout.TotalSeconds);
        }

        ReapFinished();
    }

    /// <summary>Сколько задач исполняется прямо сейчас.</summary>
    private int RunningCount
    {
        get
        {
            lock (_runningGate)
            {
                return _running.Count;
            }
        }
    }

    /// <summary>
    /// Разбирает сообщение задачи и ставит ее в очередь. Старые задачи из истории топика
    /// не ставятся: робот уже не там, узлы могли измениться.
    /// </summary>
    /// <param name="payload">Тело сообщения <c>simple-tasks</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="offset">
    /// Офсет сообщения: подтверждается только после итога задачи. <c>null</c> — сообщение
    /// пришло не из Kafka (тест, восстановление).
    /// </param>
    internal async Task EnqueueTaskAsync(string payload, CancellationToken ct, TopicPartitionOffset? offset = null)
    {
        if (offset is not null)
        {
            _offsets.Track(offset);
        }

        var task = WmsTaskParser.Parse(payload);
        if (task is null)
        {
            logger.LogWarning("Задача WMS не разобрана: {Payload}", payload);

            // Разобрать сообщение не выйдет и после рестарта: офсет подтверждается, иначе
            // оно блокирует подтверждение всей партиции.
            CompleteOffset(offset);
            return;
        }

        if (task.CreatedAt != DateTimeOffset.MinValue && task.CreatedAt < _startedAt.AddMinutes(-1))
        {
            logger.LogInformation("Задача {TaskId} пропущена: создана до запуска сервиса", task.TaskId);
            CompleteOffset(offset);
            return;
        }

        // О-3: задача, которая уже исполняется или завершилась, второй раз не ставится.
        if (_registry.Contains(task.TaskId))
        {
            logger.LogWarning(
                "Задача {TaskId}: повтор не поставлен в очередь, причина {Reason}",
                task.TaskId,
                RobotTaskQueue.CodeDuplicate);

            // Повторная доставка после рестарта: задача уже исполняется (ее ведет восстановление
            // заказов) либо завершена — второй заказ не создается, офсет подтверждается.
            CompleteOffset(offset);
            return;
        }

        if (offset is not null)
        {
            // Итог задачи подтверждает офсет ее сообщения: связь нужна до постановки в очередь.
            _offsets.Associate(task.TaskId, offset);
        }

        var item = RobotTaskQueueItem.Wms(
            task.TaskId,
            task.CreatedAt == DateTimeOffset.MinValue ? _time.GetUtcNow() : task.CreatedAt,
            task.Priority,
            task.IsHighestPriority,
            task);

        var result = _queue.Enqueue(item);
        if (!result.Queued)
        {
            logger.LogWarning(
                "Задача {TaskId}: не поставлена в очередь, причина {Reason}",
                task.TaskId,
                result.Reason);

            // О-5: сверх предела длины задача отклоняется с публикацией отказа.
            if (string.Equals(result.Reason, RobotTaskQueue.CodeQueueFull, StringComparison.Ordinal))
            {
                await PublishFailedAsync(task.TaskId, result.Reason!, ct).ConfigureAwait(false);
            }

            // Отказ опубликован: задача получила итог, повтор из Kafka не нужен.
            CompleteOffset(offset);
            return;
        }

        logger.LogInformation(
            "Задача {TaskId}: в очереди WMS, приоритет {Priority}, высший {Highest}, размер {Size}, позиция {Position}",
            task.TaskId,
            task.Priority,
            task.IsHighestPriority,
            _queue.Count,
            PositionOf(result.Item.Key));
    }

    /// <summary>
    /// Снимает задачи, не дождавшиеся робота (О-5): публикует <c>Failed</c> с причиной
    /// <c>QUEUE_TIMEOUT</c> и пишет в журнал.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    internal async Task PurgeExpiredAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        foreach (var removal in _queue.PurgeExpired(now))
        {
            var taskId = removal.Item.Payload is WmsTask task ? task.TaskId : removal.Item.Key;
            logger.LogWarning(
                "Задача {TaskId}: снята с очереди по ожиданию {Wait:F1} с, причина {Reason}",
                taskId,
                (now - removal.Item.EnqueuedAt).TotalSeconds,
                removal.Reason);

            await PublishFailedAsync(taskId, removal.Reason, ct).ConfigureAwait(false);
            _taskAttempts.TryRemove(taskId, out _);

            // Задача снята окончательно (QUEUE_TIMEOUT) — итог получен, офсет подтверждается.
            // Возврат в очередь по О-15 сюда не попадает: он итогом не считается.
            if (string.Equals(removal.Reason, RobotTaskQueue.CodeQueueTimeout, StringComparison.Ordinal))
            {
                _offsets.Complete(taskId);
            }
        }
    }

    /// <summary>Отмечает офсет сообщения получившим итог; <c>null</c> — сообщение не из Kafka.</summary>
    /// <param name="offset">Офсет сообщения.</param>
    private void CompleteOffset(TopicPartitionOffset? offset)
    {
        if (offset is not null)
        {
            _offsets.Complete(offset);
        }
    }

    /// <summary>
    /// Отмечает офсет задачи получившим итог: <c>Finished</c>, <c>Failed</c>, <c>Cancelled</c>
    /// или <c>DUPLICATE</c>. Задача, вернувшаяся в очередь, офсет не подтверждает.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    private void CompleteTask(string taskId) => _offsets.Complete(taskId);

    /// <summary>Позиция элемента в порядке выдачи, начиная с 1; <c>0</c>, если элемента нет.</summary>
    private int PositionOf(string key)
    {
        var snapshot = _queue.Snapshot(_time.GetUtcNow());
        for (var index = 0; index < snapshot.Count; index++)
        {
            if (string.Equals(snapshot[index].Key, key, StringComparison.Ordinal))
            {
                return index + 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// Свободные роботы на связи (О-12): <c>ONLINE</c> в legacy-таблице, без активного заказа
    /// и без задачи, запущенной диспетчером в фоне.
    /// </summary>
    private async Task<IReadOnlyList<RobotCandidate>> CandidatesAsync(CancellationToken ct)
    {
        var rows = await agvs.ListAsync(ct).ConfigureAwait(false);
        var active = await _orderRepository.GetActiveAsync(ct).ConfigureAwait(false);
        var busy = active.Select(order => order.AgvSerialNumber).ToHashSet(StringComparer.Ordinal);
        var graph = await ChargingGraphAsync(ct).ConfigureAwait(false);
        var options = _chargingOptions.Value;

        // Пауза после отказа stopCharging живет в реальном времени: она же отсчитывается
        // в ReleaseChargingAsync.
        var now = DateTimeOffset.UtcNow;

        var candidates = new List<RobotCandidate>(rows.Count);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.SerialNumber)
                || !string.Equals(row.ConnectionState, OnlineState, StringComparison.OrdinalIgnoreCase)
                || busy.Contains(row.SerialNumber)
                || _busyRobots.ContainsKey(row.SerialNumber))
            {
                continue;
            }

            // О-14: парковка с зарядом ниже LowerLimit ждет автозарядку, станция выдает задачу
            // только с зарядом не ниже TargetLimit. Заряд и узел берутся из свежего state робота:
            // строка Agvs обновляется с задержкой, и по ней решение принималось по старым данным.
            var state = await orders.GetRobotStateAsync(row.SerialNumber, ct).ConfigureAwait(false);
            var fresh = IsStateFresh(state);
            if (fresh)
            {
                _staleStateWarned.TryRemove(row.SerialNumber, out _);
            }
            else
            {
                WarnStaleStateOnce(row, state);
            }

            // Устаревший снимок все равно новее строки Agvs: не откатываем узел и позицию назад.
            var lastNodeId = state?.LastNodeId ?? row.LastNodeId;
            var batteryCharge = fresh ? state!.BatteryCharge : row.BatteryCharge;
            var positionX = state?.PositionX ?? row.PositionX;
            var positionY = state?.PositionY ?? row.PositionY;
            // Тип узла для политики зарядки определяем по фактической позиции: после
            // initPosition симулятор обновляет позу, но в state еще может оставаться
            // старый lastNodeId (ch1/wa67), из-за чего робот ошибочно считается на зарядке.
            double px = positionX ?? row.PositionX ?? 0;
            double py = positionY ?? row.PositionY ?? 0;
            var nearest = graph?.Nodes.Values
                .Where(node => node.IsActive)
                .Select(node => (Node: node, Distance: Math.Sqrt(
                    Math.Pow(node.X - px, 2) + Math.Pow(node.Y - py, 2))))
                .Where(item => item.Distance <= 0.75)
                .OrderBy(item => item.Distance)
                .ThenBy(item => item.Node.NodeId, StringComparer.Ordinal)
                .Select(item => item.Node)
                .FirstOrDefault();
            var nodeType = nearest?.NodeType ?? RobotChargePolicy.NodeTypeOf(graph, lastNodeId);
            if (!RobotChargePolicy.CanReceiveTask(nodeType, batteryCharge, options.LowerLimit, options.TargetLimit))
            {
                logger.LogDebug(
                    "Робот {Serial}: узел {Node} ({Type}), заряд {Charge:F1}% — задача не выдается (О-14)",
                    row.SerialNumber,
                    lastNodeId,
                    nodeType,
                    batteryCharge);
                continue;
            }

            if (_chargingBlocked.TryGetValue(row.SerialNumber, out var blockedUntil))
            {
                if (now < blockedUntil)
                {
                    continue;
                }

                _chargingBlocked.TryRemove(row.SerialNumber, out _);
            }

            // О-15: робот, не принявший заказ, пропускается до конца паузы перед повтором.
            if (_acceptanceBlocked.TryGetValue(row.SerialNumber, out var acceptanceUntil))
            {
                if (_time.GetUtcNow() < acceptanceUntil)
                {
                    continue;
                }

                _acceptanceBlocked.TryRemove(row.SerialNumber, out _);
            }

            candidates.Add(new RobotCandidate(row.SerialNumber, positionX, positionY, row.HasLoad));
        }

        // Порядок кандидатов не зависит от порядка строк таблицы: выбор воспроизводим.
        candidates.Sort((left, right) => string.CompareOrdinal(left.SerialNumber, right.SerialNumber));
        return candidates;
    }

    /// <summary>
    /// Свежесть состояния робота: не старше <c>Routing:Kafka:StateFreshSeconds</c>. Устаревшее
    /// состояние для выдачи задачи не годится, вместо него используется строка <c>Agvs</c>.
    /// </summary>
    /// <param name="state">Последнее полученное состояние робота либо <c>null</c>.</param>
    /// <returns><c>true</c>, если решение О-14 можно строить на состоянии.</returns>
    private bool IsStateFresh(RobotSnapshot? state) =>
        state is not null && _time.GetUtcNow() - state.ReceivedAt <= StateFreshLimit;

    /// <summary>Предел возраста состояния робота: <c>Routing:Kafka:StateFreshSeconds</c>.</summary>
    private TimeSpan StateFreshLimit => TimeSpan.FromSeconds(Math.Max(0, _kafka.Value.StateFreshSeconds));

    /// <summary>
    /// Предупреждение о работе по строке <c>Agvs</c> из-за устаревшего состояния: одно на робота,
    /// а не на каждый проход диспетчера.
    /// </summary>
    /// <param name="row">Строка <c>Agvs</c>, из которой берутся заряд и узел.</param>
    /// <param name="state">Устаревшее состояние робота либо <c>null</c>, если состояния нет.</param>
    private void WarnStaleStateOnce(LegacyAgvRecord row, RobotSnapshot? state)
    {
        if (!_staleStateWarned.TryAdd(row.SerialNumber!, 0))
        {
            return;
        }

        logger.LogWarning(
            "Робот {Serial}: состояние устарело (получено {Receipt}), заряд {Charge:F1}% и узел {Node} "
            + "берутся из строки Agvs",
            row.SerialNumber,
            state?.ReceivedAt,
            row.BatteryCharge,
            row.LastNodeId);
    }

    /// <summary>
    /// Граф карты автопереездов (<c>Routing:Charging:MapId</c>): по нему определяется тип узла
    /// под роботом (О-14). Недоступная карта не мешает выдаче задач.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Граф карты либо <c>null</c>, если карта недоступна.</returns>
    private async Task<WarehouseGraph?> ChargingGraphAsync(CancellationToken ct)
    {
        try
        {
            return await _graphs.LoadAsync(_chargingOptions.Value.MapId, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogWarning(
                exception,
                "Карта {Map} недоступна, узел робота не учитывается при выдаче задачи",
                _chargingOptions.Value.MapId);
            return null;
        }
    }

    /// <summary>
    /// Выбирает робота под задачу (О-12): несколько действий — только порожний робот,
    /// одно действие — груз не важен; из подходящих берется ближайший к узлу первого действия.
    /// </summary>
    private async Task<RobotCandidate?> SelectRobotAsync(
        WmsTask task,
        IReadOnlyList<RobotCandidate> candidates,
        CancellationToken ct)
    {
        var target = await TargetPointAsync(task, ct).ConfigureAwait(false);
        // Справедливость: если робот только что выполнил WMS-задачу, следующую отдаем другому
        // свободному роботу. Иначе один ближайший робот забирает все задачи подряд, пока
        // остальные простаивают.
        var pool = candidates;
        var last = _lastWmsRobotSerial;
        if (!string.IsNullOrWhiteSpace(last)
            && candidates.Count > 1
            && candidates.Any(candidate => !string.Equals(candidate.SerialNumber, last, StringComparison.Ordinal)))
        {
            pool = candidates
                .Where(candidate => !string.Equals(candidate.SerialNumber, last, StringComparison.Ordinal))
                .ToList();
        }

        return RobotCandidateSelector.Select(pool, target?.X, target?.Y, task.Actions.Count > 1);
    }

    /// <summary>Координаты узла первого действия задачи; <c>null</c>, если узел или карта неизвестны.</summary>
    private async Task<(double X, double Y)?> TargetPointAsync(WmsTask task, CancellationToken ct)
    {
        var location = task.Actions[0].Location;
        try
        {
            var graph = await _graphs.LoadAsync(task.AreaWmsId, ct).ConfigureAwait(false);
            var node = graph.Nodes.Values
                .FirstOrDefault(candidate => string.Equals(candidate.NodeId, location, StringComparison.Ordinal));
            return node is null ? null : (node.X, node.Y);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogWarning(
                exception,
                "Задача {TaskId}: карта {Map} недоступна, робот выбирается без расстояния",
                task.TaskId,
                task.AreaWmsId);
            return null;
        }
    }

    /// <summary>
    /// Проверяет, не создан ли уже заказ задачи WMS (О-7). Идентификатор заказа задачи
    /// детерминирован — <c>TSK:&lt;taskId&gt;</c>, — поэтому повторная доставка из Kafka после
    /// рестарта процесса находит прежний заказ в <c>vrt_RobotOrder</c> и второго не создает.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, которому выдана задача: чужая строка заказа заказом задачи не считается.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если повтор пропущен и создавать заказ не нужно.</returns>
    internal async Task<bool> SkipDuplicateAsync(WmsTask task, string serialNumber, CancellationToken ct)
    {
        var orderId = TaskOrderId(task.TaskId);
        var existing = await _orderRepository.GetAsync(orderId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            // Заказ мог быть создан в прежнем формате идентификатора (обрезанный hex):
            // повтор из Kafka не должен создавать по нему второй заказ.
            var legacyId = TaskOrderIdLegacy(task.TaskId);
            if (!string.Equals(legacyId, orderId, StringComparison.Ordinal))
            {
                existing = await _orderRepository.GetAsync(legacyId, ct).ConfigureAwait(false);
                orderId = legacyId;
            }
        }

        if (existing is null)
        {
            return false;
        }

        // Строка того же TSK:-идентификатора могла достаться другому роботу: это не наш заказ.
        // Такую строку не трогаем и выполнение не блокируем, иначе задача закрывается как
        // «уже исполняется», хотя ее исполняет чужой робот.
        if (!string.Equals(existing.AgvSerialNumber, serialNumber, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Задача {TaskId}: строка заказа {OrderId} выдана роботу {Other}, а не {Serial}: чужой заказ, повтор не пропускается",
                task.TaskId,
                orderId,
                existing.AgvSerialNumber,
                serialNumber);
            return false;
        }

        if (string.Equals(existing.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
        {
            // Finished второй раз не публикуется: WMS уже получила результат задачи.
            logger.LogInformation(
                "Задача {TaskId}: задача уже выполнена, повтор пропущен (заказ {OrderId}), причина {Reason}",
                task.TaskId,
                orderId,
                RobotTaskQueue.CodeDuplicate);
            _registry.Finish(task.TaskId, RobotTaskRunState.Finished);

            // Повтор после рестарта: задача уже завершена, второго заказа нет — офсет подтверждается.
            CompleteTask(task.TaskId);
            return true;
        }

        if (string.Equals(existing.Status, RobotOrderStatuses.Rejected, StringComparison.Ordinal))
        {
            // О-15: Rejected — робот заказ не взял. Строка удаляется, заказ создается заново
            // с тем же TSK:-идентификатором, как будто прежней попытки не было.
            await _orderRepository.DeleteAsync(orderId, ct).ConfigureAwait(false);
            logger.LogInformation(
                "Задача {TaskId}: строка отказанного заказа {OrderId} удалена, заказ создается заново",
                task.TaskId,
                orderId);
            return false;
        }

        if (ActiveOrderStatuses.Contains(existing.Status))
        {
            logger.LogInformation(
                "Задача {TaskId}: задача уже исполняется, повтор пропущен (заказ {OrderId}, статус {Status})",
                task.TaskId,
                orderId,
                existing.Status);

            // Заказ активен: задачу досматривает восстановление заказов после старта,
            // поэтому повторное сообщение итогом не считается, но подтверждается.
            CompleteTask(task.TaskId);
            return true;
        }

        // Failed, Cancelled (и прочие терминальные): задача не выполнена, но новый заказ
        // не создается — WMS узнает об отказе по причине DUPLICATE (О-8).
        logger.LogWarning(
            "Задача {TaskId}: повтор пропущен, заказ {OrderId} в статусе {Status}, причина {Reason}",
            task.TaskId,
            orderId,
            existing.Status,
            RobotTaskQueue.CodeDuplicate);
        await PublishFailedAsync(task.TaskId, RobotTaskQueue.CodeDuplicate, ct).ConfigureAwait(false);
        _registry.Finish(task.TaskId, RobotTaskRunState.Failed);

        // Отказ DUPLICATE опубликован: итог задачи получен, офсет подтверждается.
        CompleteTask(task.TaskId);
        return true;
    }

    /// <summary>
    /// Идентификатор заказа задачи WMS: <c>TSK:&lt;taskId&gt;</c> (О-7). Детерминирован по TaskId
    /// и не длиннее <see cref="TaskOrderIdMaxLength"/>: <c>"TSK:" + GUID</c> дает 40 символов
    /// и не влезает в <c>vrt_RobotOrder.OrderId varchar(32)</c>. GUID кодируется обратимо —
    /// base32 из 16 байт (26 символов, всего 30), — поэтому после рестарта процесса по заказу
    /// восстанавливается <c>TaskId</c> (см. <see cref="TaskOrderIdCodec"/>).
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>Идентификатор заказа задачи длиной не более 32 символов.</returns>
    internal static string TaskOrderId(string taskId) => TaskOrderIdCodec.Encode(taskId);

    /// <summary>
    /// Идентификатор заказа задачи в прежнем формате (обрезанный hex, обратно не восстанавливается):
    /// по нему повтор из Kafka находит заказ, созданный до перехода на base32.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>Идентификатор заказа задачи в прежнем формате.</returns>
    internal static string TaskOrderIdLegacy(string taskId) => TaskOrderIdCodec.EncodeLegacy(taskId);

    /// <summary>
    /// Статусы заказа задачи WMS, при которых заказ переживает рестарт процесса: робот заказ уже
    /// получил, а задача в WMS остается исполняемой, поэтому финал заказа надо досмотреть.
    /// </summary>
    private static readonly string[] RecoverableStatuses =
    [
        RobotOrderStatuses.Sent,
        RobotOrderStatuses.Accepted,
        RobotOrderStatuses.Executing,
    ];

    /// <summary>
    /// Сколько ждать финала восстановленного заказа за один проход. По истечении ожидание
    /// повторяется: заказ мог быть создан до рестарта и ехать долго.
    /// </summary>
    internal TimeSpan RecoveryWatchTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Восстановление после старта воркера: заказы задач WMS, созданные до остановки сервиса,
    /// никто не досматривает, и их финал не уходит в <c>tasks-events</c> — задача в WMS остается
    /// в статусе «Выполняется» навсегда. Для каждого активного заказа восстанавливается
    /// <c>TaskId</c> из <c>orderId</c>, задача регистрируется в реестре исполнителем и берется
    /// под наблюдение тем же опросом состояния заказа, что и обычное исполнение.
    /// </summary>
    /// <param name="ct">Токен остановки.</param>
    /// <returns>Сколько заказов взято под наблюдение.</returns>
    internal async Task<int> RecoverActiveOrdersAsync(CancellationToken ct)
    {
        var active = await _orderRepository.GetActiveAsync(ct).ConfigureAwait(false);
        var recovered = 0;
        foreach (var order in active)
        {
            if (!RecoverableStatuses.Contains(order.Status, StringComparer.Ordinal))
            {
                continue;
            }

            if (!order.OrderId.StartsWith(TaskOrderIdCodec.Prefix, StringComparison.Ordinal))
            {
                // Заказ не от задачи WMS: его ведет тот, кто создал.
                continue;
            }

            if (!TaskOrderIdCodec.TryDecode(order.OrderId, out var taskId))
            {
                // Прежний формат идентификатора: TaskId не восстановить, задача WMS неизвестна.
                logger.LogWarning(
                    "Задача WMS неизвестна: заказ {OrderId} в статусе {Status}, TaskId из идентификатора не восстанавливается (прежний формат); заказ досматривается без события задачи",
                    order.OrderId,
                    order.Status);
                Launch(order.OrderId, order.AgvSerialNumber, token => WatchUnknownOrderAsync(order.OrderId, token), ct);
                continue;
            }

            if (_registry.Contains(taskId) || !_registry.TryStart(taskId, order.AgvSerialNumber))
            {
                logger.LogInformation(
                    "Задача {TaskId}: восстановление не нужно, задача уже в реестре (заказ {OrderId})",
                    taskId,
                    order.OrderId);
                continue;
            }

            _registry.SetOrderId(taskId, order.OrderId);
            logger.LogInformation(
                "Задача {TaskId}: восстановлен досмотр заказа {OrderId} (робот {Serial}, статус {Status})",
                taskId,
                order.OrderId,
                order.AgvSerialNumber,
                order.Status);
            Launch(taskId, order.AgvSerialNumber, token => WatchRecoveredOrderAsync(order.OrderId, taskId, order.AgvSerialNumber, token), ct);
            recovered++;
        }

        if (recovered > 0)
        {
            logger.LogInformation("Восстановление задач WMS: заказов под наблюдением {Count}", recovered);
        }

        return recovered;
    }

    /// <summary>
    /// Досматривает восстановленный заказ до терминального статуса и публикует финал задачи
    /// ровно один раз: <c>Completed</c> → <c>Finished</c>, <c>Failed</c>/<c>Rejected</c> →
    /// <c>Failed</c>, <c>Cancelled</c> наружу публикует обработчик отмены (О-10).
    /// </summary>
    /// <param name="orderId">Заказ задачи.</param>
    /// <param name="taskId">Восстановленный идентификатор задачи WMS.</param>
    /// <param name="serialNumber">Робот, исполняющий заказ.</param>
    /// <param name="ct">Токен остановки.</param>
    private async Task WatchRecoveredOrderAsync(string orderId, string taskId, string serialNumber, CancellationToken ct)
    {
        string? outcome;
        var currentOrderId = orderId;
        do
        {
            (outcome, currentOrderId) = await WaitTerminalAsync(currentOrderId, taskId, ct).ConfigureAwait(false);
        }
        while (outcome is null && !ct.IsCancellationRequested);

        if (outcome is null || !IsRunningInRegistry(taskId))
        {
            // Остановка сервиса либо задача уже закрыта (отмена WMS): второй раз не публикуем.
            return;
        }

        if (string.Equals(outcome, RobotOrderStatuses.Completed, StringComparison.Ordinal))
        {
            await PublishAsync(new { TaskId = taskId, Status = "Finished", AgvId = await ResolveAgvIdAsync(serialNumber, ct).ConfigureAwait(false) }, ct)
                .ConfigureAwait(false);
            _registry.Finish(taskId, RobotTaskRunState.Finished);
            logger.LogInformation(
                "Задача {TaskId}: восстановленный заказ {OrderId} выполнен, опубликован Finished",
                taskId,
                currentOrderId);
            return;
        }

        if (string.Equals(outcome, RobotOrderStatuses.Cancelled, StringComparison.Ordinal)
            || _registry.IsCancelRequested(taskId))
        {
            _registry.Finish(taskId, RobotTaskRunState.Cancelled);
            logger.LogInformation(
                "Задача {TaskId}: восстановленный заказ {OrderId} отменен",
                taskId,
                currentOrderId);
            return;
        }

        await PublishAsync(new { TaskId = taskId, Status = "Failed", AgvId = await ResolveAgvIdAsync(serialNumber, ct).ConfigureAwait(false) }, ct)
            .ConfigureAwait(false);
        _registry.Finish(taskId, RobotTaskRunState.Failed);
        logger.LogWarning(
            "Задача {TaskId}: восстановленный заказ {OrderId} завершился со статусом {Status}, опубликован Failed",
            taskId,
            currentOrderId,
            outcome);
    }

    /// <summary>
    /// Досматривает заказ, у которого <c>TaskId</c> не восстанавливается (прежний формат
    /// идентификатора): задача WMS останется неизвестной, но заказ доводится до терминального
    /// статуса, чтобы робот освободился, а в журнал попал факт неизвестной задачи.
    /// </summary>
    /// <param name="orderId">Заказ задачи.</param>
    /// <param name="ct">Токен остановки.</param>
    private async Task WatchUnknownOrderAsync(string orderId, CancellationToken ct)
    {
        string? outcome;
        var currentOrderId = orderId;
        do
        {
            (outcome, currentOrderId) = await WaitTerminalAsync(currentOrderId, taskId: null, ct).ConfigureAwait(false);
        }
        while (outcome is null && !ct.IsCancellationRequested);

        if (outcome is null)
        {
            return;
        }

        logger.LogWarning(
            "Задача WMS неизвестна: заказ {OrderId} завершился со статусом {Status}, событие задачи не публикуется",
            orderId,
            outcome);
    }

    /// <summary>
    /// Ждет терминального статуса заказа. В отличие от <see cref="WaitCompletionAsync"/> ожидание
    /// не завершает заказ провалом по таймауту: по истечении <see cref="RecoveryWatchTimeout"/>
    /// возвращается <c>null</c> и наблюдение продолжается.
    /// </summary>
    /// <param name="orderId">Заказ задачи.</param>
    /// <param name="taskId">Идентификатор задачи WMS для обновления реестра при переключении на заказ восстановления; <c>null</c>, если задача неизвестна.</param>
    /// <param name="ct">Токен остановки.</param>
    /// <returns>Терминальный статус и эффективный заказ (с учетом замены восстановлением) либо <c>null</c>, если заказ еще исполняется.</returns>
    private async Task<(string? Status, string OrderId)> WaitTerminalAsync(
        string orderId,
        string? taskId,
        CancellationToken ct)
    {
        var currentOrderId = orderId;
        var deadline = DateTimeOffset.UtcNow.Add(RecoveryWatchTimeout);
        while (!ct.IsCancellationRequested)
        {
            var order = await orders.GetOrderAsync(currentOrderId, ct).ConfigureAwait(false);
            if (order is null)
            {
                return (RobotOrderStatuses.Failed, currentOrderId);
            }

            if (order.Status is RobotOrderStatuses.Completed or RobotOrderStatuses.Failed
                or RobotOrderStatuses.Cancelled or RobotOrderStatuses.Rejected)
            {
                var followed = await TryFollowRecoveryAsync(taskId, currentOrderId, order.Status, ct)
                    .ConfigureAwait(false);
                currentOrderId = followed.OrderId;
                if (followed.Continue)
                {
                    if (DateTimeOffset.UtcNow >= deadline)
                    {
                        return (null, currentOrderId);
                    }

                    continue;
                }

                return (order.Status, currentOrderId);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return (null, currentOrderId);
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        return (null, currentOrderId);
    }

    /// <summary>
    /// Старый заказ отменен восстановлением застрявшего робота: пока recovery идет или
    /// опубликован новый заказ <c>ORD_</c>, наблюдение переключается на него. Возвращает
    /// <c>true</c>, если ожидание нужно продолжить (переключение или recovery в процессе).
    /// </summary>
    private async Task<(bool Continue, string OrderId)> TryFollowRecoveryAsync(
        string? taskId,
        string currentOrderId,
        string status,
        CancellationToken ct)
    {
        if (!string.Equals(status, RobotOrderStatuses.Cancelled, StringComparison.Ordinal))
        {
            return (false, currentOrderId);
        }

        var replacement = orders.GetReplacementOrderId(currentOrderId);
        if (replacement is not null)
        {
            logger.LogInformation(
                "Задача {TaskId}: заказ {OldOrderId} заменен заказом восстановления {NewOrderId}, наблюдение переключено",
                taskId ?? "-",
                currentOrderId,
                replacement);
            if (taskId is not null)
            {
                _registry.SetOrderId(taskId, replacement);
            }

            return (true, replacement);
        }

        if (orders.IsRecoveryPending(currentOrderId))
        {
            // Recovery уже отменил старый заказ, но новый еще не опубликован: не считаем
            // отмену финалом задачи, ждем публикации заказа восстановления.
            logger.LogInformation(
                "Задача {TaskId}: заказ {OrderId} отменен, идет восстановление застрявшего робота; ожидание нового заказа",
                taskId ?? "-",
                currentOrderId);
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            return (true, currentOrderId);
        }

        return (false, currentOrderId);
    }

    /// <summary>Задача еще исполняется по реестру: финал публикуется только для нее.</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns><c>true</c>, если задача в реестре исполняется.</returns>
    private bool IsRunningInRegistry(string taskId) => _registry.Find(taskId) is { IsRunning: true };


    /// <summary>
    /// Исполняет задачу выбранным роботом: публикует <c>Running</c>, ведет заказ и публикует
    /// <c>Finished</c> либо <c>Failed</c>.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, выбранный диспетчером.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="enqueuedAt">Момент постановки задачи в очередь: возврат в очередь его сохраняет (О-15).</param>
    /// <param name="robotLock">Блокировка робота, взятая диспетчером: освобождается после публикации заказа.</param>
    /// <param name="candidates">
    /// Свободные роботы на момент выдачи: при конфликте резерва трафика заказ пробуется
    /// следующему кандидату в том же порядке предпочтения.
    /// </param>
    internal async Task ExecuteAsync(
        WmsTask task,
        string serialNumber,
        CancellationToken ct,
        DateTimeOffset? enqueuedAt = null,
        IAsyncDisposable? robotLock = null,
        IReadOnlyList<RobotCandidate>? candidates = null)
    {
        RobotOrder? order = null;
        try
        {
            // О-7: заказ задачи WMS детерминирован, поэтому повтор по TaskId ловится по vrt_RobotOrder,
            // даже если реестр в памяти пуст после рестарта процесса.
            if (await SkipDuplicateAsync(task, serialNumber, ct).ConfigureAwait(false))
            {
                return;
            }

            // О-14: роботу на зарядке сначала отправляется stopCharging, заказ уходит только
            // после снятия признака заряда. Не снялся — задача возвращается в очередь без заказа.
            if (!await ReleaseChargingAsync(task, serialNumber, enqueuedAt, ct).ConfigureAwait(false))
            {
                return;
            }

            logger.LogInformation(
                "Задача {TaskId}: действий {Count}, первое {First}, робот {Serial}",
                task.TaskId,
                task.Actions.Count,
                task.Actions[0].Location,
                serialNumber);

            // Робот хранит orderId последнего выполненного заказа постоянно (штатное поведение
            // VDA5050), поэтому очистки orderId перед публикацией не ждем и cancelOrder не шлем.
            // Проверяется только занятость: driving и действия в PENDING/RUNNING. Ожидание идет
            // в фоновом исполнении, диспетчер продолжает выдавать задачи другим роботам.
            var readiness = await WaitRobotReadyAsync(task, serialNumber, ct).ConfigureAwait(false);

            // Идемпотентность: робот уже держит публикуемый orderId — заказ выдан, второго не шлем.
            if (string.Equals(readiness.RobotOrderId, TaskOrderId(task.TaskId), StringComparison.Ordinal))
            {
                logger.LogInformation(
                    "Задача {TaskId}: робот {Serial} уже держит orderId {OrderId}, повторная публикация не выполняется",
                    task.TaskId,
                    serialNumber,
                    readiness.RobotOrderId);
                return;
            }

            // Робот занят дольше срока ожидания: заказ не публикуется, задача возвращается
            // в очередь по О-15 с прежней причиной отказа принятия.
            if (!readiness.Idle)
            {
                await TryRequeueNotAcceptedAsync(task, serialNumber, null, enqueuedAt, ct).ConfigureAwait(false);
                return;
            }

            // Реестр диспетчера: кто ведет задачу, под каким заказом и что отмена уже запрошена (О-10).
            // Диспетчер ставит запись в момент выдачи; повторный TryStart для той же задачи безвреден.
            _registry.TryStart(task.TaskId, serialNumber);

            order = await PublishLegsAsync(task, serialNumber, ct).ConfigureAwait(false);

            // Running публикуется один раз на задачу и только после того, как заказ создан:
            // иначе при конфликте резерва событие уйдет с роботом, который задачу не получит.
            // При возврате в очередь и повторной выдаче повторный Running не шлется, иначе
            // в tasks-events два начала подряд.
            if (_registry.TryMarkRunningPublished(task.TaskId))
            {
                await PublishAsync(new { TaskId = task.TaskId, Status = "Running", AgvId = await ResolveAgvIdAsync(serialNumber, ct).ConfigureAwait(false) }, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                logger.LogInformation(
                    "Задача {TaskId}: повторная выдача роботу {Serial}, Running не публикуется",
                    task.TaskId,
                    serialNumber);
            }

            var completion = await WaitCompletionAsync(order.OrderId, task.TaskId, ct).ConfigureAwait(false);
            var outcome = completion.Status;
            if (!string.Equals(completion.OrderId, order.OrderId, StringComparison.Ordinal))
            {
                // Заказ заменен заказом восстановления застрявшего робота: финал смотрим по нему.
                order = await orders.GetOrderAsync(completion.OrderId, ct).ConfigureAwait(false) ?? order;
            }

            if (string.Equals(outcome, RobotOrderStatuses.Cancelled, StringComparison.Ordinal)
                || _registry.IsCancelRequested(task.TaskId))
            {
                // Статус Cancelled наружу публикует обработчик отмены (О-10): второй раз не шлем.
                logger.LogInformation(
                    "Задача {TaskId}: отменена по событию WMS, робот {Serial}, заказ {OrderId}",
                    task.TaskId,
                    serialNumber,
                    order.OrderId);
                _registry.Finish(task.TaskId, RobotTaskRunState.Cancelled);

                // Итог получен: офсет сообщения подтверждается.
                CompleteTask(task.TaskId);
                return;
            }

            if (!string.Equals(outcome, RobotOrderStatuses.Completed, StringComparison.Ordinal))
            {
                // О-15: заказ, который робот так и не принял (нет перехода в Accepted, NO_ACCEPT),
                // задачу не проваливает: она возвращается в очередь, Failed не публикуется.
                if (await TryRequeueNotAcceptedAsync(task, serialNumber, order, enqueuedAt, ct).ConfigureAwait(false))
                {
                    return;
                }

                throw new InvalidOperationException($"Заказ {order.OrderId} завершился со статусом {outcome}.");
            }

            await PublishAsync(new { TaskId = task.TaskId, Status = "Finished", AgvId = await ResolveAgvIdAsync(serialNumber, ct).ConfigureAwait(false) }, ct)
                .ConfigureAwait(false);
            _registry.Finish(task.TaskId, RobotTaskRunState.Finished);
            logger.LogInformation("Задача {TaskId}: выполнена", task.TaskId);

            // Задача дошла до итога: только теперь офсет сообщения подтверждается.
            CompleteTask(task.TaskId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Остановка сервиса: заказ робота не отменяется, статус задачи не становится Failed.
            logger.LogInformation(
                "Задача {TaskId}: исполнение прервано остановкой сервиса, робот {Serial}",
                task.TaskId,
                serialNumber);
        }
        catch (OrderRejectedException exception) when (
            string.Equals(exception.Reason, TrafficReservationResult.ReasonDirectionQueue, StringComparison.Ordinal))
        {
            // Очередь направления этапа 6 не выдала разрешение проезда: заказ не создан, Failed
            // не публикуется. Задача возвращается в очередь с причиной DIRECTION_QUEUE, робот
            // освобождается, повтор идет следующим проходом после освобождения ресурса.
            logger.LogWarning(
                "Задача {TaskId}: робот {Serial} ждет разрешения направления, заказ не создан ({Message}), "
                + "задача возвращена в очередь",
                task.TaskId,
                serialNumber,
                exception.Message);

            RequeueBlocked(task, serialNumber, enqueuedAt, RobotTaskQueue.CodeDirectionQueue);
            return;
        }
        catch (OrderRejectedException exception) when (
            string.Equals(exception.Reason, TrafficReservationResult.ReasonCorridorQueue, StringComparison.Ordinal))
        {
            // Очередь узкого коридора этапа 6.1 не выдала разрешение проезда: заказ не создан,
            // Failed не публикуется. Задача возвращается в очередь с причиной CORRIDOR_QUEUE
            // и короткой паузой, попытка не расходуется: повтор идет, как только коридор освободится.
            RequeueCorridorQueue(task, serialNumber, enqueuedAt, exception);
            return;
        }
        catch (OrderRejectedException exception) when (
            string.Equals(exception.Reason, TrafficReservationResult.ReasonBlocked, StringComparison.Ordinal))
        {
            // Конфликт резерва (этап 3): заказ этому роботу не выдан, следующий кандидат
            // может взять задачу сразу, без возврата в очередь и без паузы.
            if (await TryContinueWithNextCandidateAsync(task, serialNumber, candidates, enqueuedAt, ct).ConfigureAwait(false))
            {
                return;
            }

            logger.LogWarning(
                "Задача {TaskId}: робот {Serial} не получил заказ, все коридоры заняты резервами трафика ({Message})",
                task.TaskId,
                serialNumber,
                exception.Message);

            var observedAt = _time.GetUtcNow();
            if (!string.IsNullOrWhiteSpace(exception.BlockedByRobotId))
            {
                _evacuationObserver?.RecordBlocked(
                    serialNumber,
                    exception.BlockedByRobotId,
                    exception.BlockedResourceCode,
                    fromNodeId: null,
                    observedAt);
            }
            else
            {
                // Владелец не назван (очередь направления, HOLD, физический узел): ребро идет
                // к типизированному узлу, а не строится robot-to-robot по null.
                _evacuationObserver?.RecordBlockedUnknownOwner(
                    serialNumber,
                    VR.RoutePlanner.Application.Evacuation.EvacuationEdgeKind.CapacityBlocked,
                    exception.BlockedResourceCode,
                    resourceId: null,
                    direction: null,
                    task.TaskId,
                    orderId: null,
                    fromNodeId: null,
                    observedAt);
            }

            // Свободных кандидатов нет: задача возвращается в очередь с причиной CAPACITY_BLOCKED.
            RequeueCapacityBlocked(task, serialNumber, enqueuedAt);
            return;
        }
        catch (Exception exception)
        {
            if (ct.IsCancellationRequested)
            {
                // Остановка сервиса может прийти в виде обёрнутого исключения из репозитория
                // или заказа. Для WMS это не провал задачи: заказ робота не отменяется,
                // статус Failed не публикуется (иначе WMS считает задачу потерянной).
                logger.LogInformation(
                    exception,
                    "Задача {TaskId}: исполнение прервано остановкой сервиса, робот {Serial}",
                    task.TaskId,
                    serialNumber);
                return;
            }

            if (_registry.IsCancelRequested(task.TaskId))
            {
                logger.LogInformation(
                    exception,
                    "Задача {TaskId}: исполнение прервано отменой WMS",
                    task.TaskId);
                _registry.Finish(task.TaskId, RobotTaskRunState.Cancelled);

                // Отмена WMS — тоже итог: офсет подтверждается.
                CompleteTask(task.TaskId);
                return;
            }

            // О-15: отказ до принятия заказа (ошибка сохранения до публикации, отказ обновления)
            // задачу не проваливает: она возвращается в очередь с прежними TaskId и CreatedAt.
            if (await TryRequeueNotAcceptedAsync(task, serialNumber, order, enqueuedAt, ct).ConfigureAwait(false))
            {
                return;
            }

            logger.LogError(exception, "Задача {TaskId}: ошибка исполнения", task.TaskId);
            await PublishAsync(new { TaskId = task.TaskId, Status = "Failed", AgvId = await ResolveAgvIdAsync(serialNumber, ct).ConfigureAwait(false) }, ct)
                .ConfigureAwait(false);
            _registry.Finish(task.TaskId, RobotTaskRunState.Failed);
            CompleteTask(task.TaskId);
        }
        finally
        {
            // Блокировка робота снимается по завершении исполнения: заказ опубликован,
            // и дальше робот виден по активному заказу в vrt_RobotOrder.
            if (robotLock is not null)
            {
                await robotLock.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Готовит робота на зарядке к задаче WMS (О-14): отправляет <c>stopCharging</c> и ждет,
    /// пока у робота снимется признак заряда. Если признак не снялся за
    /// <c>Routing:Charging:StopChargingTimeoutSeconds</c>, задача возвращается в очередь
    /// с причиной <see cref="RobotTaskQueue.CodeChargingNotStopped"/>, заказ не создается.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, выбранный диспетчером.</param>
    /// <param name="enqueuedAt">Прежний момент постановки в очередь: ожидание не обнуляется.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если заказ можно создавать.</returns>
    private async Task<bool> ReleaseChargingAsync(
        WmsTask task,
        string serialNumber,
        DateTimeOffset? enqueuedAt,
        CancellationToken ct)
    {
        var options = _chargingOptions.Value;
        var row = await FindAgvAsync(serialNumber, ct).ConfigureAwait(false);
        var nodeType = RobotChargePolicy.NodeTypeOf(
            await ChargingGraphAsync(ct).ConfigureAwait(false),
            row?.LastNodeId);
        if (!RobotChargePolicy.IsOnCharging(nodeType, row?.IsCharging == true))
        {
            return true;
        }

        // stopCharging по умолчанию не отправляем: симулятор оставляет действие в WAITING
        // и после этого отклоняет все заказы. Заказ публикуется сразу, робот уезжает
        // со станции и зарядка прекращается сама (О-14, Routing:Charging:SendStopCharging).
        if (!options.SendStopCharging)
        {
            logger.LogInformation(
                "Задача {TaskId}: робот {Serial} на зарядке, stopCharging не отправляется (настройка выключена)",
                task.TaskId,
                serialNumber);
            return true;
        }

        try
        {
            // Симулятор держит stopCharging в состоянии WAITING и новый заказ при этом
            // отклоняет, поэтому повторно команду не шлем: она уже отправлена ранее.
            var state = await orders.GetRobotStateAsync(serialNumber, ct).ConfigureAwait(false);
            if (state is not null && HasPendingStopCharging(state))
            {
                logger.LogInformation(
                    "Задача {TaskId}: робот {Serial} уже имеет незавершенный stopCharging, повторно не отправляем",
                    task.TaskId,
                    serialNumber);
            }
            else
            {
                var actionId = await orders
                    .SendInstantActionAsync(
                        serialNumber,
                        ChargingNodeAction.StopActionType,
                        Guid.NewGuid().ToString("N"),
                        ct)
                    .ConfigureAwait(false);
                logger.LogInformation(
                    "Задача {TaskId}: робот {Serial} на зарядке, отправлен stopCharging {ActionId}",
                    task.TaskId,
                    serialNumber,
                    actionId);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Задача {TaskId}: робот {Serial}: stopCharging не отправлен",
                task.TaskId,
                serialNumber);
        }

        var timeout = TimeSpan.FromSeconds(Math.Max(options.StopChargingTimeoutSeconds, 0.1));
        var interval = TimeSpan.FromSeconds(Math.Max(options.PollSeconds, 0.1));
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var current = await FindAgvAsync(serialNumber, ct).ConfigureAwait(false);
            if (current is null || !current.IsCharging)
            {
                logger.LogInformation(
                    "Задача {TaskId}: робот {Serial} снял признак зарядки, заказ создается",
                    task.TaskId,
                    serialNumber);
                return true;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                break;
            }

            await Task.Delay(interval, ct).ConfigureAwait(false);
        }

        // Задача возвращается в очередь целиком: заказа у робота нет, выдать ее сможет другой робот.
        // Реестр и ожидание возвращает общий путь возврата: задача снова ожидает, а не исполняется.
        Requeue(task, enqueuedAt, RobotTaskQueue.CodeChargingNotStopped);

        // Робот не снимает зарядку: без паузы диспетчер забирал бы задачу у него каждый проход.
        _chargingBlocked[serialNumber] = DateTimeOffset.UtcNow.AddSeconds(Math.Max(options.RetryDelaySeconds, 1));

        logger.LogWarning(
            "Задача {TaskId}: робот {Serial} не снял признак зарядки за {Timeout:F0} с, "
            + "заказ не создан, причина {Reason}",
            task.TaskId,
            serialNumber,
            timeout.TotalSeconds,
            RobotTaskQueue.CodeChargingNotStopped);
        return false;
    }

    /// <summary>
    /// Возвращает задачу в очередь, если робот не принял заказ (О-15). Строка неудавшегося
    /// заказа удаляется: следующая попытка создает заказ заново с тем же детерминированным
    /// <c>TSK:</c>-идентификатором, иначе проверка идемпотентности О-7 увидит прежний заказ.
    /// <c>Failed</c> не публикуется, <c>cancelOrder</c> роботу не отправляется: отменять нечего.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, не принявший заказ.</param>
    /// <param name="order">Заказ задачи, если он успел создаться.</param>
    /// <param name="enqueuedAt">Прежний момент постановки в очередь: ожидание не обнуляется.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="failureReason">
    /// Причина, которая пишется в журнал вместо причины из строки заказа: заказ по правилу О-15
    /// не создается вовсе (робот не очистил состояние прошлого заказа).
    /// </param>
    /// <returns><c>true</c>, если задача возвращена в очередь; <c>false</c>, если заказ принят роботом.</returns>
    private async Task<bool> TryRequeueNotAcceptedAsync(
        WmsTask task,
        string serialNumber,
        RobotOrder? order,
        DateTimeOffset? enqueuedAt,
        CancellationToken ct,
        string? failureReason = null)
    {
        var current = order;
        try
        {
            // Статус читается из хранилища: строка в памяти отстает от состояния робота.
            current = await _orderRepository.GetAsync(TaskOrderId(task.TaskId), ct).ConfigureAwait(false) ?? order;
            if (current is not null && !IsNotAccepted(current))
            {
                return false;
            }

            if (current is not null)
            {
                await _orderRepository.DeleteAsync(current.OrderId, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Строку удалить не удалось: повтор упрется в О-7, поэтому задача закрывается как раньше.
            logger.LogWarning(
                exception,
                "Задача {TaskId}: строка неудавшегося заказа не удалена, повтор невозможен",
                task.TaskId);
            return false;
        }

        var attempts = failureReason is not null
            && string.Equals(failureReason, RobotTaskQueue.CodeCorridorQueue, StringComparison.Ordinal)
                ? _taskAttempts.GetValueOrDefault(task.TaskId)
                : _taskAttempts.AddOrUpdate(task.TaskId, 1, (_, value) => value + 1);
        var delay = failureReason is null or "ORDER_NOT_SAVED" or RobotTaskQueue.CodeCapacityBlocked
            or RobotTaskQueue.CodeDirectionQueue
            or RobotTaskQueue.CodeCorridorQueue
            ? TrafficRetryDelay
            : AcceptanceRetryDelay(attempts);
        _acceptanceBlocked[serialNumber] = _time.GetUtcNow().Add(delay);

        var reason = failureReason ?? current?.FailureReason ?? current?.Status ?? "ORDER_NOT_SAVED";
        var requeued = Requeue(task, enqueuedAt, reason);

        logger.LogWarning(
            "Задача {TaskId}: робот {Serial} не принял заказ {OrderId} ({Reason}), попытка {Attempt}, "
            + "пауза {Delay:F0} с, {OrderState}, задача возвращена в очередь ({Queued}), Failed не публикуется",
            task.TaskId,
            serialNumber,
            current?.OrderId ?? TaskOrderId(task.TaskId),
            reason,
            attempts,
            delay.TotalSeconds,
            current is null ? "строки заказа нет" : "строка заказа удалена",
            requeued.Queued);
        return true;
    }

    /// <summary>
    /// Общий путь возврата задачи в очередь (О-14, О-15): реестр забывает задачу, чтобы она снова
    /// считалась ожидающей, а не исполняемой, и ожидание продолжается с прежнего момента постановки.
    /// Причина возврата пишется в журнал.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="enqueuedAt">Прежний момент постановки в очередь: ожидание не обнуляется.</param>
    /// <param name="reason">Причина возврата в очередь.</param>
    /// <returns>Результат постановки в очередь: признак принятия и причина отказа.</returns>
    private RobotTaskEnqueueResult Requeue(WmsTask task, DateTimeOffset? enqueuedAt, string reason)
    {
        // Реестр: задача не в терминальном состоянии, повторная выдача должна пройти (О-3, О-15).
        _registry.Forget(task.TaskId);

        var item = RobotTaskQueueItem.Wms(
            task.TaskId,
            task.CreatedAt == DateTimeOffset.MinValue ? _time.GetUtcNow() : task.CreatedAt,
            task.Priority,
            task.IsHighestPriority,
            task);
        var requeued = _queue.Enqueue(item, enqueuedAt);

        logger.LogWarning(
            "Задача {TaskId}: возвращена в очередь ({Queued}), причина {Reason}",
            task.TaskId,
            requeued.Queued,
            reason);

        return requeued;
    }

    /// <summary>
    /// Конфликт резерва трафика при выдаче заказа (этап 3): сразу пробуется следующий кандидат
    /// в том же порядке предпочтения, что у диспетчера (<see cref="RobotCandidateSelector"/>),
    /// без возврата задачи в очередь. Заказ к этому моменту не создан, роботу ничего не
    /// публиковалось, поэтому смена робота не оставляет следов в <c>vrt_RobotOrder</c>.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="blockedSerial">Робот, которому коридор занят.</param>
    /// <param name="candidates">Свободные роботы на момент выдачи.</param>
    /// <param name="enqueuedAt">Прежний момент постановки в очередь: ожидание не обнуляется.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если задача передана следующему кандидату.</returns>
    private async Task<bool> TryContinueWithNextCandidateAsync(
        WmsTask task,
        string blockedSerial,
        IReadOnlyList<RobotCandidate>? candidates,
        DateTimeOffset? enqueuedAt,
        CancellationToken ct)
    {
        var remaining = candidates?
            .Where(candidate => !string.Equals(candidate.SerialNumber, blockedSerial, StringComparison.Ordinal))
            .ToList();

        if (remaining is null || remaining.Count == 0)
        {
            return false;
        }

        var next = await SelectRobotAsync(task, remaining, ct).ConfigureAwait(false);
        if (next is null)
        {
            return false;
        }

        var nextRobotLock = await _robotLock
            .TryEnterAsync(next.SerialNumber, RobotLockWait, ct)
            .ConfigureAwait(false);
        if (nextRobotLock is null)
        {
            logger.LogInformation(
                "Задача {TaskId}: коридор занят для робота {Blocked}, следующий кандидат {Serial} занят другим компонентом",
                task.TaskId,
                blockedSerial,
                next.SerialNumber);
            return false;
        }

        logger.LogInformation(
            "Задача {TaskId}: коридор занят для робота {Blocked}, заказ пробуется роботу {Serial}",
            task.TaskId,
            blockedSerial,
            next.SerialNumber);

        // Робот занят на время повторной попытки: диспетчер не выдаст ему вторую задачу.
        _busyRobots[next.SerialNumber] = task.TaskId;

        // О-10: отмена ищет исполнение по реестру, поэтому запись переводится на нового робота.
        _registry.Forget(task.TaskId);
        _registry.TryStart(task.TaskId, next.SerialNumber);

        try
        {
            await ExecuteAsync(task, next.SerialNumber, ct, enqueuedAt, nextRobotLock, remaining)
                .ConfigureAwait(false);
        }
        finally
        {
            _busyRobots.TryRemove(next.SerialNumber, out _);
        }

        return true;
    }

    /// <summary>
    /// Узлы действий задачи (pick/drop/Location) без пустых значений: по ним проверяется
    /// занятость узла другими активными заказами и выданными задачами.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <returns>Уникальные непустые узлы действий в порядке задачи.</returns>
    private static string[] ActionLocations(WmsTask task) =>
        task.Actions
            .Select(action => action.Location)
            .Where(location => !string.IsNullOrWhiteSpace(location))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Ищет, чем занят узел действия задачи: выданной задачей, которая еще исполняется,
    /// либо активным чужим заказом (<c>Sent</c>/<c>Accepted</c>/<c>Executing</c>) с тем же
    /// <see cref="RobotOrder.TargetNodeId"/>. Свой заказ и задачи без узлов не блокируют.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Описание занятости либо <c>null</c>, если узлы свободны.</returns>
    internal async Task<string?> FindActionLocationBlockerAsync(WmsTask task, CancellationToken ct)
    {
        var locations = ActionLocations(task);
        if (locations.Length == 0)
        {
            return null;
        }

        lock (_runningGate)
        {
            foreach (var (otherTaskId, otherLocations) in _runningActionLocations)
            {
                if (string.Equals(otherTaskId, task.TaskId, StringComparison.Ordinal))
                {
                    continue;
                }

                var conflict = otherLocations.FirstOrDefault(
                    location => locations.Contains(location, StringComparer.Ordinal));
                if (conflict is not null)
                {
                    return $"задача {otherTaskId} уже исполняется на узле {conflict}";
                }
            }
        }

        var active = await _orderRepository.GetActiveAsync(ct).ConfigureAwait(false);
        var ownOrderId = TaskOrderId(task.TaskId);
        var ownLegacyOrderId = TaskOrderIdLegacy(task.TaskId);
        foreach (var order in active)
        {
            if (!RobotOrderStatuses.IsActive(order.Status))
            {
                continue;
            }

            if (string.Equals(order.OrderId, ownOrderId, StringComparison.Ordinal)
                || string.Equals(order.OrderId, ownLegacyOrderId, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(order.TargetNodeId))
            {
                continue;
            }

            if (locations.Contains(order.TargetNodeId, StringComparer.Ordinal))
            {
                return $"активный заказ {order.OrderId} (робот {order.AgvSerialNumber}, статус {order.Status}) "
                    + $"на узле {order.TargetNodeId}";
            }
        }

        return null;
    }

    /// <summary>
    /// Откладывает задачу из-за занятого узла действия: заказ не создается, задача остается
    /// в очереди. Пауза растет удвоением от <c>Routing:Charging:RetryDelaySeconds</c>, поэтому
    /// журнал не пишется на каждый проход диспетчера.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="locations">Узлы действий задачи.</param>
    /// <param name="blocker">Описание занятости узла.</param>
    /// <param name="now">Текущий момент.</param>
    private void DelayForBlockedLocation(
        WmsTask task,
        string[] locations,
        string blocker,
        DateTimeOffset now)
    {
        var attempts = _taskAttempts.AddOrUpdate(task.TaskId, 1, (_, value) => value + 1);
        var delay = AcceptanceRetryDelay(attempts);
        _locationBlocked[task.TaskId] = now.Add(delay);

        logger.LogWarning(
            "Задача {TaskId}: узел действия {Locations} занят ({Blocker}), заказ не создан, робот не занят, "
            + "попытка {Attempt}, пауза {Delay:F0} с, задача остается в очереди, причина {Reason}",
            task.TaskId,
            string.Join(", ", locations),
            blocker,
            attempts,
            delay.TotalSeconds,
            RobotTaskQueue.CodeNodeBusy);
    }

    /// <summary>
    /// Резервирует узлы действий за выданной задачей до конца ее исполнения: пока заказ задачи
    /// создается в фоне, только эта запись не дает второму роботу взять задачу с тем же узлом.
    /// Проверка и запись атомарны под <see cref="_runningGate"/>.
    /// </summary>
    /// <param name="taskId">Задача WMS.</param>
    /// <param name="locations">Узлы действий задачи.</param>
    /// <returns><c>true</c>, если узлы свободны и зарезервированы.</returns>
    private bool TryReserveActionLocations(string taskId, string[] locations)
    {
        lock (_runningGate)
        {
            foreach (var (otherTaskId, otherLocations) in _runningActionLocations)
            {
                if (string.Equals(otherTaskId, taskId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (otherLocations.Any(location => locations.Contains(location, StringComparer.Ordinal)))
                {
                    return false;
                }
            }

            _runningActionLocations[taskId] = locations;
            return true;
        }
    }

    /// <summary>
    /// Возврат задачи в очередь, когда свободных кандидатов нет, а все коридоры заняты чужими
    /// резервами: причина <see cref="RobotTaskQueue.CodeCapacityBlocked"/>. Пауза того же типа,
    /// что у отказа принятия заказа: удвоение от <c>Routing:Charging:RetryDelaySeconds</c> на робота.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, которому коридор занят.</param>
    /// <param name="enqueuedAt">Прежний момент постановки в очередь: ожидание не обнуляется.</param>
    private void RequeueCapacityBlocked(WmsTask task, string serialNumber, DateTimeOffset? enqueuedAt) =>
        RequeueBlocked(task, serialNumber, enqueuedAt, RobotTaskQueue.CodeCapacityBlocked);

    /// <summary>
    /// Возврат задачи в очередь по отказу трафика с паузой робота: конфликт резерва
    /// (<see cref="RobotTaskQueue.CodeCapacityBlocked"/>) либо ожидание очереди направления
    /// (<see cref="RobotTaskQueue.CodeDirectionQueue"/>). Пауза растет удвоением от
    /// <c>Routing:Charging:RetryDelaySeconds</c>, ожидание задачи не обнуляется.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, которому трафик не выдал проезд.</param>
    /// <param name="enqueuedAt">Прежний момент постановки в очередь: ожидание не обнуляется.</param>
    /// <param name="reason">Причина возврата: <c>CAPACITY_BLOCKED</c> либо <c>DIRECTION_QUEUE</c>.</param>
    private void RequeueBlocked(WmsTask task, string serialNumber, DateTimeOffset? enqueuedAt, string reason)
    {
        var attempts = _taskAttempts.AddOrUpdate(task.TaskId, 1, (_, value) => value + 1);
        // Ожидание чужого WMS-заказа или коридора не повод держать задачу в паузе 300 с:
        // после освобождения робота она должна пробоваться снова через короткий интервал.
        var delay = TrafficRetryDelay;
        _acceptanceBlocked[serialNumber] = _time.GetUtcNow().Add(delay);

        var requeued = Requeue(task, enqueuedAt, reason);

        logger.LogWarning(
            "Задача {TaskId}: проезд не выдан, робот {Serial}, попытка {Attempt}, пауза {Delay:F0} с, "
            + "задача возвращена в очередь ({Queued}), причина {Reason}",
            task.TaskId,
            serialNumber,
            attempts,
            delay.TotalSeconds,
            requeued.Queued,
            reason);
    }

    /// <summary>
    /// Возвращает задачу в очередь по причине <c>corridor-queue</c>: узкий коридор занят
    /// или робот ждет в очереди коридора. Короткая пауза, счетчик попыток не растет,
    /// Failed не публикуется, в журнал пишутся ресурс и позиция очереди.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="enqueuedAt">Время постановки задачи в очередь.</param>
    /// <param name="exception">Отказ трафика с ресурсом и позицией очереди.</param>
    private void RequeueCorridorQueue(
        WmsTask task,
        string serialNumber,
        DateTimeOffset? enqueuedAt,
        OrderRejectedException exception)
    {
        var delay = TrafficRetryDelay;
        _acceptanceBlocked[serialNumber] = _time.GetUtcNow().Add(delay);
        var requeued = Requeue(task, enqueuedAt, RobotTaskQueue.CodeCorridorQueue);

        logger.LogWarning(
            "Задача {TaskId}: робот {Serial} ждет освобождения узкого коридора, ресурс {Resource}, "
            + "позиция в очереди {Position}, пауза {Delay:F0} с, задача возвращена в очередь ({Queued}), причина {Reason}",
            task.TaskId,
            serialNumber,
            exception.BlockedResourceCode,
            exception.QueuePosition,
            delay.TotalSeconds,
            requeued.Queued,
            RobotTaskQueue.CodeCorridorQueue);
    }

    /// <summary>
    /// Заказ не принят роботом (О-15): нет перехода в <c>Accepted</c>, нет подтверждения либо
    /// робот отказался от заказа (<c>Rejected</c>). Принятый (<c>Accepted</c>/<c>Executing</c>)
    /// и завершенный заказ сюда не относятся: строку такого заказа не удаляют, решение за WMS.
    /// </summary>
    /// <param name="order">Заказ задачи.</param>
    /// <returns><c>true</c>, если заказ не был принят роботом.</returns>
    private static bool IsNotAccepted(RobotOrder order)
    {
        if (order.AcceptedAt is not null
            || string.Equals(order.Status, RobotOrderStatuses.Accepted, StringComparison.Ordinal)
            || string.Equals(order.Status, RobotOrderStatuses.Executing, StringComparison.Ordinal)
            || string.Equals(order.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
        {
            return false;
        }

        // Draft/Sent — робот заказ не подтверждал; Rejected — отказался до первого сдвига;
        // Failed с причиной NO_ACCEPT — приема не дождались.
        return string.Equals(order.Status, RobotOrderStatuses.Draft, StringComparison.Ordinal)
            || string.Equals(order.Status, RobotOrderStatuses.Sent, StringComparison.Ordinal)
            || string.Equals(order.Status, RobotOrderStatuses.Rejected, StringComparison.Ordinal)
            || string.Equals(order.FailureReason, RobotOrderService.ReasonNoAccept, StringComparison.Ordinal);
    }

    /// <summary>
    /// Пауза перед повторной выдачей задачи тому же роботу (О-15): удвоение от
    /// <c>Routing:Charging:RetryDelaySeconds</c> до предела <see cref="MaxAcceptanceRetryDelay"/>.
    /// </summary>
    /// <param name="attempts">Номер попытки по <c>TaskId</c>, начиная с 1.</param>
    /// <returns>Пауза для этого робота.</returns>
    private TimeSpan AcceptanceRetryDelay(int attempts)
    {
        var baseSeconds = Math.Max(_chargingOptions.Value.RetryDelaySeconds, 1);
        var doubled = baseSeconds * Math.Pow(2, Math.Clamp(attempts - 1, 0, 20));
        return doubled >= MaxAcceptanceRetryDelay.TotalSeconds
            ? MaxAcceptanceRetryDelay
            : TimeSpan.FromSeconds(doubled);
    }

    /// <summary>Строка legacy-таблицы <c>Agvs</c> по серийному номеру; <c>null</c>, если робота нет.</summary>
    private async Task<LegacyAgvRecord?> FindAgvAsync(string serialNumber, CancellationToken ct)
    {
        var rows = await agvs.ListAsync(ct).ConfigureAwait(false);
        return rows.FirstOrDefault(row => string.Equals(row.SerialNumber, serialNumber, StringComparison.Ordinal));
    }

    /// <summary>
    /// Один VDA-заказ на задачу: первое действие создает заказ (сообщение 0 несет только
    /// движение), каждое следующее уходит как <see cref="RobotOrderService.AppendLegAsync"/>
    /// сразу после последнего чанка предыдущего плеча, без ожидания подтверждения по <c>state</c>.
    /// Действие вил ставится в сообщении, которое начинается на узле-якоре (П-2). Возвращает
    /// заказ после публикации последнего плеча.
    /// </summary>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, исполняющий задачу.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Заказ задачи.</returns>
    internal async Task<RobotOrder> PublishLegsAsync(WmsTask task, string serialNumber, CancellationToken ct)
    {
        var finalTarget = task.Actions[^1].Location;
        var sendFork = _orderOptions.Value.Order.SendForkActions;

        // О-7: у задачи ровно один заказ — TSK:<taskId>. Плечи продолжаются только в собственном
        // заказе задачи: «активный заказ робота» (автопереезд, другая задача) продолжением
        // не считается, даже если робот стоит под ним.
        var taskOrderId = TaskOrderId(task.TaskId);
        RobotOrder? order = null;
        string? previousTarget = null;
        WmsTaskAction? previousAction = null;

        for (var index = 0; index < task.Actions.Count; index++)
        {
            var action = task.Actions[index];
            var hasLoad = action.ActionType != WmsTaskParser.PickUp;
            var last = index == task.Actions.Count - 1;

            // Следующее плечо резервируется и публикуется только после того, как робот
            // реально закончил действие предыдущего плеча: заранее взятые резервы двух плеч
            // на пересекающихся маршрутах дают взаимный цикл (стенд: 98001 и 98002).
            if (previousAction is not null
                && order is not null
                && order.Status != RobotOrderStatuses.Completed)
            {
                var effectiveOrderId = await WaitPreviousActionDoneAsync(
                        serialNumber,
                        order.OrderId,
                        previousTarget!,
                        previousAction,
                        ct)
                    .ConfigureAwait(false);
                if (!string.Equals(effectiveOrderId, order.OrderId, StringComparison.Ordinal))
                {
                    // Заказ заменен восстановлением застрявшего робота: дальше ведем новый заказ.
                    order = await orders.GetOrderAsync(effectiveOrderId, ct).ConfigureAwait(false) ?? order;
                    _registry.SetOrderId(task.TaskId, order.OrderId);
                    if (string.Equals(order.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
                    {
                        return order;
                    }
                }
            }

            // Действие вил на узле-якоре — действие предыдущего плеча задачи: оно уходит
            // в сообщении, которое начинается на узле, где робот его выполняет.
            var anchorAction = index > 0 && sendFork
                ? ForkActionType(task.Actions[index - 1].ActionType)
                : null;

            // Действие самого плеча ставится только в последнем плече задачи: за ним нет
            // сообщения, которое началось бы на его узле.
            var targetAction = sendFork ? ForkActionType(action.ActionType) : null;

            if (order is null || order.Status == RobotOrderStatuses.Completed)
            {
                // Completed здесь только у заказа, закрытого сразу (робот уже стоял в узле):
                // следующему действию нужен заказ заново, но с тем же идентификатором задачи —
                // строка в vrt_RobotOrder одна (SaveAsync обновляет ее по OrderId).
                await WaitFreeAsync(serialNumber, ct).ConfigureAwait(false);

                order = await orders
                    .CreateTaskOrderAsync(
                        task.AreaWmsId,
                        serialNumber,
                        action.Location,
                        hasLoad,
                        finalTarget,
                        targetAction,
                        ct,
                        orderIdOverride: taskOrderId,
                        priority: TrafficTaskPriority.Wms(
                            task.Priority,
                            task.IsHighestPriority,
                            task.CreatedAt == DateTimeOffset.MinValue ? null : task.CreatedAt,
                            RobotTaskQueueItem.WmsKey(task.TaskId)))
                    .ConfigureAwait(false);

                // Задача опубликована: отказы этой задаче больше не являются неопубликованными.
                _evacuationObserver?.ClearRobot(serialNumber);
            }
            else
            {
                // Следующее плечо — сразу после последнего чанка предыдущего: продолжение заказа
                // должно начинаться на последнем отправленном узле, иначе робот его отвергает.
                var effectiveOrderId = await WaitLegReleasedAsync(order.OrderId, previousTarget!, ct)
                    .ConfigureAwait(false);
                if (!string.Equals(effectiveOrderId, order.OrderId, StringComparison.Ordinal))
                {
                    // Заказ заменен восстановлением: продолжение публикуем уже в новом заказе.
                    order = await orders.GetOrderAsync(effectiveOrderId, ct).ConfigureAwait(false) ?? order;
                    _registry.SetOrderId(task.TaskId, order.OrderId);
                    if (string.Equals(order.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
                    {
                        return order;
                    }
                }

                order = await orders
                    .AppendLegAsync(order.OrderId, action.Location, hasLoad, anchorAction, targetAction, ct)
                    .ConfigureAwait(false);
            }

            // Защита: заказ с идентификатором, не принадлежащим задаче, продолжать нельзя. Это
            // ошибка конфигурации, а не повод вести чужой заказ: чужой заказ не трогается,
            // ошибка уходит в журнал, задача возвращается в очередь по правилу непринятия (О-15).
            order = orders.EnsureTaskOrder(order, taskOrderId);

            previousTarget = action.Location;
            previousAction = action;
            _registry.SetOrderId(task.TaskId, order.OrderId);
            logger.LogInformation(
                "Задача {TaskId}: шаг {Location} под заказом {OrderId}, версия {Version}",
                task.TaskId,
                action.Location,
                order.OrderId,
                order.OrderUpdateId);
        }

        return order!;
    }

    /// <summary>Тип действия вил задачи WMS в терминах VDA 5050.</summary>
    private static string ForkActionType(int actionType) =>
        actionType == WmsTaskParser.PickUp ? "pick" : "drop";

    /// <summary>
    /// Ждет прихода робота в узел предыдущего плеча. Действие вил на этом узле приходит
    /// в сообщении следующего плеча (П-2: действие ставится на узле-якоре), поэтому ждать
    /// <c>HasLoad</c> бессмысленно и приводит к взаимному ожиданию: робот ждет действие,
    /// а действие ждет следующее сообщение. До прихода узла следующее плечо не резервируется,
    /// чтобы не держать резервы двух плеч одновременно.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="orderId">Заказ задачи.</param>
    /// <param name="targetNodeId">Узел действия предыдущего плеча.</param>
    /// <param name="action">Выполненное действие.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task<string> WaitPreviousActionDoneAsync(
        string serialNumber,
        string orderId,
        string targetNodeId,
        WmsTaskAction action,
        CancellationToken ct)
    {
        var currentOrderId = orderId;
        var switched = false;
        var deadline = _time.GetUtcNow().AddMinutes(15);
        while (!ct.IsCancellationRequested)
        {
            var current = await _orderRepository.GetAsync(currentOrderId, ct).ConfigureAwait(false);
            if (current is not null && !ActiveOrderStatuses.Contains(current.Status))
            {
                if (string.Equals(current.Status, RobotOrderStatuses.Cancelled, StringComparison.Ordinal))
                {
                    var followed = await TryFollowRecoveryAsync(taskId: null, currentOrderId, current.Status, ct)
                        .ConfigureAwait(false);
                    if (followed.Continue)
                    {
                        switched |= !string.Equals(followed.OrderId, currentOrderId, StringComparison.Ordinal);
                        currentOrderId = followed.OrderId;
                        continue;
                    }
                }

                if (switched && string.Equals(current.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
                {
                    return currentOrderId;
                }

                throw new InvalidOperationException(
                    $"Заказ {currentOrderId} завершился со статусом {current.Status} до плеча к {targetNodeId}.");
            }

            var rows = await agvs.ListAsync(ct).ConfigureAwait(false);
            var robot = rows.FirstOrDefault(row =>
                string.Equals(row.SerialNumber, serialNumber, StringComparison.Ordinal));
            var loadDone = action.ActionType == WmsTaskParser.PickUp
                ? robot?.HasLoad == true
                : robot?.HasLoad == false;
            if (robot is not null
                && string.Equals(robot.LastNodeId, targetNodeId, StringComparison.Ordinal)
                && !robot.Driving)
            {
                // Продолжение плеча робот принимает только после терминального статуса
                // действия этого узла в свежем state: одного HasLoad/LastNode недостаточно,
                // пока действие еще RUNNING/INITIALIZING. Если actionId в плане нет
                // (старый формат или действие на следующем якоре), работает прежний признак.
                var forkActionType = ForkActionType(action.ActionType);
                var planActionId = FindPlanActionId(current?.PlanJson, targetNodeId, forkActionType);
                if (planActionId is null)
                {
                    if (loadDone)
                    {
                        return currentOrderId;
                    }
                }
                else
                {
                    var state = await orders.GetRobotStateAsync(serialNumber, ct).ConfigureAwait(false);
                    if (IsTerminalAction(state, planActionId, forkActionType))
                    {
                        return currentOrderId;
                    }

                    // Симулятор при выключенном поиске паллеты не публикует FINISHED
                    // после RUNNING: активное действие без новых state дольше порога
                    // считаем завершенным; реально занятый робот отклонит продолжение.
                    var actionStatus = state?.ActionStates?
                        .FirstOrDefault(item => string.Equals(item.ActionId, planActionId, StringComparison.Ordinal))?
                        .ActionStatus;
                    var isActive = string.Equals(actionStatus, "RUNNING", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(actionStatus, "INITIALIZING", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(actionStatus, "WAITING", StringComparison.OrdinalIgnoreCase);
                    if (isActive && state is not null && (_time.GetUtcNow() - state.ReceivedAt).TotalSeconds > 20)
                    {
                        return currentOrderId;
                    }
                }
            }

            if (_time.GetUtcNow() >= deadline)
            {
                throw new TimeoutException(
                    $"Робот {serialNumber} не выполнил действие на узле {targetNodeId} за отведенное время.");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return currentOrderId;
    }

    /// <summary>
    /// <c>actionId</c> вилочного действия в узле плана заказа: по нему проверяется
    /// терминальный статус действия в свежем <c>state.actionStates</c>.
    /// </summary>
    /// <param name="planJson">План заказа.</param>
    /// <param name="nodeId">Узел, где стоит действие.</param>
    /// <param name="actionType">Тип действия (<c>pick</c>/<c>drop</c>).</param>
    /// <returns>Идентификатор действия либо <c>null</c>, если в плане его нет.</returns>
    private static string? FindPlanActionId(string? planJson, string nodeId, string actionType)
    {
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(planJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("nodes", out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var node in nodes.EnumerateArray())
            {
                if (!node.TryGetProperty("nodeId", out var nodeIdElement)
                    || !string.Equals(nodeIdElement.GetString(), nodeId, StringComparison.Ordinal)
                    || !node.TryGetProperty("actions", out var actions)
                    || actions.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var action in actions.EnumerateArray())
                {
                    if (action.TryGetProperty("actionType", out var typeElement)
                        && string.Equals(typeElement.GetString(), actionType, StringComparison.OrdinalIgnoreCase)
                        && action.TryGetProperty("actionId", out var idElement))
                    {
                        var actionId = idElement.GetString();
                        if (!string.IsNullOrWhiteSpace(actionId))
                        {
                            return actionId;
                        }
                    }
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Действие вил с этим <c>actionId</c> завершилось (<c>FINISHED</c>/<c>FAILED</c>)
    /// в свежем состоянии робота; статус из симулятора <c>FAILED</c> не путается с типом.
    /// </summary>
    private static bool IsTerminalAction(RobotSnapshot? snapshot, string actionId, string actionType)
    {
        // Симулятор удаляет FINISHED/FAILED действие из actionStates. Поэтому отсутствие
        // actionId после подтвержденных LastNode/!Driving/HasLoad означает, что действие
        // завершилось; не терминальным считается только явно активный статус.
        var action = snapshot?.ActionStates?.FirstOrDefault(item =>
            string.Equals(item.ActionId, actionId, StringComparison.Ordinal)
            && string.Equals(item.ActionType, actionType, StringComparison.OrdinalIgnoreCase));
        if (action is null)
        {
            return true;
        }

        return string.Equals(action.ActionStatus, "FINISHED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action.ActionStatus, "FAILED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ждет, пока уйдет последний чанк плеча: сообщение следующего плеча продолжает заказ
    /// с последнего отправленного узла. Ожидание по публикациям, а не по <c>state</c>:
    /// подтверждение плеча роботом следующему сообщению не нужно.
    /// </summary>
    private async Task<string> WaitLegReleasedAsync(string orderId, string target, CancellationToken ct)
    {
        var currentOrderId = orderId;
        var switched = false;
        var deadline = DateTimeOffset.UtcNow.AddMinutes(15);
        while (!ct.IsCancellationRequested)
        {
            var current = await orders.GetOrderAsync(currentOrderId, ct).ConfigureAwait(false);
            if (current is null)
            {
                throw new InvalidOperationException($"Заказ {currentOrderId} не найден при ожидании плеча к {target}.");
            }

            if (string.Equals(current.Status, RobotOrderStatuses.Cancelled, StringComparison.Ordinal))
            {
                var followed = await TryFollowRecoveryAsync(taskId: null, currentOrderId, current.Status, ct)
                    .ConfigureAwait(false);
                if (followed.Continue)
                {
                    switched |= !string.Equals(followed.OrderId, currentOrderId, StringComparison.Ordinal);
                    currentOrderId = followed.OrderId;
                    continue;
                }
            }

            if (current.Status is RobotOrderStatuses.Failed or RobotOrderStatuses.Cancelled
                or RobotOrderStatuses.Rejected)
            {
                throw new InvalidOperationException(
                    $"Заказ {currentOrderId} завершился со статусом {current.Status} до плеча к {target}.");
            }

            if (switched && string.Equals(current.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
            {
                return currentOrderId;
            }

            if (string.Equals(LastReleasedNodeId(current), target, StringComparison.Ordinal))
            {
                return currentOrderId;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new InvalidOperationException($"Заказ {currentOrderId}: последний чанк плеча к {target} не отправлен.");
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException(ct);
    }

    /// <summary>Последний отправленный (<c>released</c>) узел плана заказа.</summary>
    private static string? LastReleasedNodeId(RobotOrder order)
    {
        for (var index = order.Nodes.Count - 1; index >= 0; index--)
        {
            if (order.Nodes[index].Released)
            {
                return order.Nodes[index].NodeId;
            }
        }

        return null;
    }

    private async Task<Guid> ResolveAgvIdAsync(string serialNumber, CancellationToken ct)
    {
        var robot = await FindAgvAsync(serialNumber, ct).ConfigureAwait(false);
        return robot?.Id ?? Guid.Empty;
    }

    private async Task WaitFreeAsync(string serialNumber, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(20);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (!await orders.HasActiveOrderAsync(serialNumber, ct).ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Проверяет, что робот свободен для нового заказа: <c>driving=false</c> и нет действий
    /// в состояниях <c>PENDING</c>/<c>RUNNING</c>. Пустое либо чужое значение <c>orderId</c>
    /// публикации не мешает: робот хранит идентификатор последнего заказа постоянно.
    /// </summary>
    /// <remarks>
    /// Отсутствие свежего <c>state</c> ожиданием не считается: о занятости робот не сообщал.
    /// Ожидание идет в фоновом исполнении задачи, цикл выдачи задач не блокируется.
    /// </remarks>
    /// <param name="task">Задача WMS.</param>
    /// <param name="serialNumber">Робот, которому предназначен заказ.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Готовность робота и <c>orderId</c> из его последнего состояния.</returns>
    private async Task<RobotReadiness> WaitRobotReadyAsync(WmsTask task, string serialNumber, CancellationToken ct)
    {
        var poll = StatePollValue;
        var startedAt = DateTimeOffset.UtcNow;
        while (true)
        {
            var snapshot = await orders.GetRobotStateAsync(serialNumber, ct).ConfigureAwait(false);
            var waited = DateTimeOffset.UtcNow - startedAt;
            if (snapshot is null || IsRobotIdle(snapshot))
            {
                if (waited > TimeSpan.Zero)
                {
                    logger.LogInformation(
                        "Задача {TaskId}: робот {Serial} свободен, ожидание занятости {Wait:F1} с",
                        task.TaskId,
                        serialNumber,
                        waited.TotalSeconds);
                }

                return new RobotReadiness(true, snapshot?.OrderId, waited.TotalSeconds);
            }

            if (waited >= RobotBusyWait)
            {
                logger.LogWarning(
                    "Задача {TaskId}: робот {Serial} занят (driving={Driving}, действий {Actions}) дольше {Wait:F1} с, "
                    + "заказ {OrderId} не опубликован, задача возвращается в очередь",
                    task.TaskId,
                    serialNumber,
                    snapshot.Driving,
                    ActiveActionCount(snapshot),
                    waited.TotalSeconds,
                    TaskOrderId(task.TaskId));
                return new RobotReadiness(false, snapshot.OrderId, waited.TotalSeconds);
            }

            var left = RobotBusyWait - waited;
            await Task.Delay(left < poll ? left : poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Робот свободен: не движется и не исполняет незавершенных действий. Ошибку
    /// <c>AGV have not FINISHED Actions</c> проверять нельзя: симулятор оставляет ее в
    /// <c>state.errors</c> навсегда (с привязкой к отклоненному заказу) и сам не снимает,
    /// из-за чего ожидание превратилось бы в вечную блокировку.
    /// </summary>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <returns><c>true</c>, если публиковать заказ можно.</returns>
    private static bool IsRobotIdle(RobotSnapshot snapshot) =>
        !snapshot.Driving
        && ActiveActionCount(snapshot) == 0;

    /// <summary>Сколько действий робота в состоянии <c>PENDING</c>, <c>WAITING</c>, <c>INITIALIZING</c> или <c>RUNNING</c>.</summary>
    /// <param name="snapshot">Последнее состояние робота.</param>
    /// <returns>Число активных действий.</returns>
    private static int ActiveActionCount(RobotSnapshot snapshot) =>
        snapshot.ActionStates?.Count(IsActiveAction) ?? 0;

    /// <summary>
    /// Действие держит робота: исполняется либо ждет исполнения. Служебные действия самого
    /// сервиса (зарядка, позиционирование, отмена) занятостью не считаются: симулятор держит
    /// их в состоянии как активные и без этого новый заказ не публикуется никогда.
    /// </summary>
    /// <param name="action">Действие из <c>state.actionStates</c>.</param>
    /// <returns><c>true</c>, если действие занято и не служебное.</returns>
    private static bool IsActiveAction(RobotActionState action) =>
        !IsServiceAction(action.ActionType) && IsActiveStatus(action.ActionStatus);

    /// <summary>Служебное действие сервиса, а не работа с грузом или движение.</summary>
    /// <param name="type">Тип действия из <c>state.actionStates</c>.</param>
    /// <returns><c>true</c> для зарядки, позиционирования и отмены.</returns>
    private static bool IsServiceAction(string? type) =>
        string.Equals(type, "startCharging", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "stopCharging", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "initPosition", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "cancelOrder", StringComparison.OrdinalIgnoreCase);

    /// <summary>Статус действия означает, что оно еще не завершено.</summary>
    /// <param name="status">Статус действия из <c>state.actionStates</c>.</param>
    /// <returns><c>true</c> для <c>PENDING</c>, <c>WAITING</c>, <c>INITIALIZING</c> и <c>RUNNING</c>.</returns>
    private static bool IsActiveStatus(string? status) =>
        string.Equals(status, ActionStatePending, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, ActionStateWaiting, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, ActionStateInitializing, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, ActionStateRunning, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// У робота уже есть незавершенное действие <c>stopCharging</c>. Симулятор оставляет его
    /// в статусе <c>WAITING</c> и до завершения отклоняет новые заказы, поэтому повторная
    /// отправка только копит незавершенные действия.
    /// </summary>
    /// <param name="snapshot">Состояние робота.</param>
    /// <returns><c>true</c>, если незавершенное действие есть.</returns>
    private static bool HasPendingStopCharging(RobotSnapshot snapshot) =>
        snapshot.ActionStates?.Any(action =>
            string.Equals(action.ActionType, ChargingNodeAction.StopActionType, StringComparison.OrdinalIgnoreCase)
            && IsActiveStatus(action.ActionStatus)) ?? false;

    /// <summary>Шаг опроса состояния робота перед публикацией заказа.</summary>
    private TimeSpan StatePollValue
    {
        get
        {
            if (StatePollInterval is { } interval && interval > TimeSpan.Zero)
            {
                return interval;
            }

            var seconds = _chargingOptions.Value.PollSeconds;
            return TimeSpan.FromSeconds(seconds > 0 ? seconds : 1);
        }
    }

    private async Task RunForkAsync(string serialNumber, bool pick, CancellationToken ct)
    {
        if (!_orderOptions.Value.Order.SendForkActions)
        {
            logger.LogInformation("Действия вил выключены настройкой SendForkActions");
            return;
        }

        var actionType = pick ? "pick" : "drop";
        var actionId = await orders.TriggerForkAsync(serialNumber, actionType, ct).ConfigureAwait(false);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var status = await orders.GetActionStatusAsync(serialNumber, actionId, ct).ConfigureAwait(false);
            if (string.Equals(status, "FINISHED", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("Действие {Action} {ActionId} выполнено", actionType, actionId);
                return;
            }

            if (string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Действие {actionType} завершилось ошибкой.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        logger.LogWarning("Действие {Action} {ActionId} не завершилось за 120 секунд", actionType, actionId);
    }

    private async Task<(string Status, string OrderId)> WaitCompletionAsync(
        string orderId,
        string? taskId,
        CancellationToken ct)
    {
        var currentOrderId = orderId;
        var deadline = DateTimeOffset.UtcNow.AddMinutes(15);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var order = await orders.GetOrderAsync(currentOrderId, ct).ConfigureAwait(false);
            if (order is null)
            {
                return (RobotOrderStatuses.Failed, currentOrderId);
            }

            // Completed -> Finished, любой иной терминальный статус -> Failed (Д-6).
            if (order.Status is RobotOrderStatuses.Completed or RobotOrderStatuses.Failed
                or RobotOrderStatuses.Cancelled or RobotOrderStatuses.Rejected)
            {
                var followed = await TryFollowRecoveryAsync(taskId, currentOrderId, order.Status, ct)
                    .ConfigureAwait(false);
                currentOrderId = followed.OrderId;
                if (followed.Continue)
                {
                    continue;
                }

                return (order.Status, currentOrderId);
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        return (RobotOrderStatuses.Failed, currentOrderId);
    }

    /// <summary>Публикует событие задачи в <c>tasks-events</c>.</summary>
    private Task PublishAsync(object payload, CancellationToken ct) => _events.PublishAsync(payload, ct);

    /// <summary>Публикует отказ задачи: статус <c>Failed</c> и причина (О-8).</summary>
    private Task PublishFailedAsync(string taskId, string reason, CancellationToken ct) =>
        PublishAsync(new { TaskId = taskId, Status = "Failed", Reason = reason }, ct);

    /// <summary>Запущенное исполнение: робот и задача фона.</summary>
    /// <param name="SerialNumber">Робот, исполняющий задачу.</param>
    /// <param name="Completion">Задача фона, по ней идет ожидание при остановке.</param>
    private sealed record RunningExecution(string SerialNumber, Task Completion);

    /// <summary>Итог проверки готовности робота к публикации заказа.</summary>
    /// <param name="Idle">Робот свободен: не движется и не исполняет активных действий.</param>
    /// <param name="RobotOrderId"><c>orderId</c> из последнего состояния робота либо <c>null</c>.</param>
    /// <param name="WaitedSeconds">Сколько длился опрос.</param>
    private sealed record RobotReadiness(bool Idle, string? RobotOrderId, double WaitedSeconds);
}
