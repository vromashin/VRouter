using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Фоновый сервис автопереездов (Д-6): низкий заряд — на ближайший свободный узел <c>CHARGING</c>,
/// простой — на ближайший свободный узел <c>PARKING</c>. Тик обслуживает роботов пакетом:
/// сначала зарядка (сортировка по заряду), затем парковка (сортировка по длительности простоя),
/// затем снятие резервов. В памяти живут только таймеры простоя, защёлки событий, счётчики
/// попыток и резервы узлов: состояние робота выводится заново из базы и <c>state</c>.
/// </summary>
public sealed class RobotRelocationWorker : BackgroundService
{
    /// <summary>Причина занятости: у робота есть активный заказ в <c>vrt_RobotOrder</c>.</summary>
    private const string BusyActiveOrder = "активный заказ";

    /// <summary>Причина занятости: робот исполняет задачу очереди по реестру диспетчера.</summary>
    private const string BusyQueueTask = "исполняемая задача очереди";

    /// <summary>Статус действия, при котором робот не готов принять новый заказ: действие исполняется.</summary>
    private const string ActionStateRunning = "RUNNING";

    /// <summary>Статус действия, при котором робот не готов принять новый заказ: действие ждет исполнения.</summary>
    private const string ActionStatePending = "PENDING";

    /// <summary>Статус действия, при котором робот не готов принять новый заказ: действие в очереди узла.</summary>
    private const string ActionStateWaiting = "WAITING";

    /// <summary>Статус действия, при котором робот не готов принять новый заказ: действие готовится к запуску.</summary>
    private const string ActionStateInitializing = "INITIALIZING";

    /// <summary>Причина отказа: робот не принял заказ переезда (<c>NO_ACCEPT</c>).</summary>
    private const string OrderNotAcceptedReason = "NO_ACCEPT";

    /// <summary>Состояние связи робота, при котором автопереезд разрешен.</summary>
    private const string OnlineState = "ONLINE";

    private readonly IRobotStateReader _states;
    private readonly IRobotOrderRepository _orders;
    private readonly RobotRelocationService _relocation;
    private readonly RobotTaskQueue _queue;
    private readonly RobotTaskRegistry _registry;
    private readonly IRobotOperationLock _robotLock;
    private readonly IOptions<ChargingOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RobotRelocationWorker> _logger;
    private readonly EvacuationService? _evacuation;

    /// <summary>Начало простоя робота: по нему считается ожидание до парковки.</summary>
    private readonly Dictionary<string, DateTimeOffset> _idleSince = new(StringComparer.Ordinal);

    /// <summary>Момент последней попытки автопереезда, успешной или нет.</summary>
    private readonly Dictionary<string, DateTimeOffset> _lastAttempt = new(StringComparer.Ordinal);

    /// <summary>Подряд отложенные попытки на робота.</summary>
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);

    /// <summary>Триггер, к которому относятся текущие попытки: зарядка или парковка.</summary>
    private readonly Dictionary<string, string> _attemptTrigger = new(StringComparer.Ordinal);

    /// <summary>Роботы, у которых попытки прекращены по <c>MaxAttempts</c>: одно предупреждение.</summary>
    private readonly HashSet<string> _attemptsStopped = new(StringComparer.Ordinal);

    /// <summary>Защёлка события завершения заряда на робота.</summary>
    private readonly HashSet<string> _completedSent = new(StringComparer.Ordinal);

    /// <summary>
    /// Созданные заказы автопереездов: робот → заказ и тип узла. По ним убирается строка
    /// заказа, который робот не принял (<c>NO_ACCEPT</c>): иначе она остается в базе мусором.
    /// </summary>
    private readonly Dictionary<string, RelocationOrder> _relocationOrders = new(StringComparer.Ordinal);

    /// <summary>
    /// Окно выборки мусорных строк заказов автопереездов: созданные за последние сутки.
    /// Память процесса не авторитетна, поэтому старые строки ищутся в базе.
    /// </summary>
    internal TimeSpan RelocationOrderSweepWindow { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Сколько мусорных строк заказов автопереездов удаляется за один тик.</summary>
    internal int RelocationOrderSweepLimit { get; init; } = 50;

    /// <summary>
    /// Сколько планировщик ждет освобождения робота, занятого диспетчером задач.
    /// Не дождался — переезд не создается, повтор на следующем тике.
    /// </summary>
    internal TimeSpan RobotLockWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Сколько ждать готовности робота к новому заказу так же, как это делает диспетчер задач:
    /// <c>driving == false</c> и нет действий <c>PENDING</c>/<c>RUNNING</c>. Не дождались —
    /// переезд не создается, повтор на следующем тике. На стенде переезд стартовал сразу после
    /// задачи WMS, и робот отвечал <c>NO_ACCEPT</c>.
    /// </summary>
    internal TimeSpan RobotReadyWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Шаг опроса состояния робота в ожидании готовности.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Создает сервис автопереездов.
    /// </summary>
    /// <param name="states">Последние состояния роботов.</param>
    /// <param name="orders">Хранилище заказов: авторитетная занятость узлов.</param>
    /// <param name="relocation">Сервис автопереездов.</param>
    /// <param name="queue">Очередь задач робота: непустая очередь отменяет парковку по простою (О-14).</param>
    /// <param name="registry">Реестр задач: робот с исполняемой задачей не получает автопереезд.</param>
    /// <param name="robotLock">Эксклюзивная работа с роботом: блокировка общая с диспетчером задач.</param>
    /// <param name="options">Параметры <c>Routing:Charging</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    /// <param name="evacuation">Автоматическая эвакуация из циклов отказов; <c>null</c> отключает ее.</param>
    public RobotRelocationWorker(
        IRobotStateReader states,
        IRobotOrderRepository orders,
        RobotRelocationService relocation,
        RobotTaskQueue queue,
        RobotTaskRegistry registry,
        IRobotOperationLock robotLock,
        IOptions<ChargingOptions> options,
        TimeProvider time,
        ILogger<RobotRelocationWorker> logger,
        EvacuationService? evacuation = null)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(relocation);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(robotLock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _states = states;
        _orders = orders;
        _relocation = relocation;
        _queue = queue;
        _registry = registry;
        _robotLock = robotLock;
        _options = options;
        _time = time;
        _logger = logger;
        _evacuation = evacuation;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _options.Value;
        if (!options.Enabled)
        {
            _logger.LogInformation("Автопереезды на зарядку и парковку выключены");
            return;
        }

        var poll = TimeSpan.FromSeconds(Math.Max(options.PollSeconds, 0.1));
        _logger.LogInformation(
            "Автопереезды включены: опрос {Poll:F0} с, зарядка ниже {Lower:F0}%, парковка после {Waiting:F0} мин простоя",
            poll.TotalSeconds,
            options.LowerLimit,
            options.WaitingMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Одна ошибка не останавливает сервис и не блокирует остальных роботов.
                _logger.LogError(exception, "Тик автопереездов завершился ошибкой");
            }

            try
            {
                await Task.Delay(poll, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Один тик: состояния роботов, события заряда, пакеты зарядки и парковки, резервы узлов.
    /// Исключение по одному роботу ловится локально и логируется с серийником.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    public async Task TickAsync(CancellationToken ct)
    {
        var options = _options.Value;
        var now = _time.GetUtcNow();

        // Строки заказов переездов, которые робот так и не принял (NO_ACCEPT), убираются до пакетов:
        // это мусор, а пауза и счетчик попыток ставятся тем же механизмом, что у обычных отказов.
        await DropNotAcceptedAsync(now, options, ct).ConfigureAwait(false);

        var states = await _states.GetAllAsync(ct).ConfigureAwait(false);

        // Автопереезд создается только роботу в сети: роботу в OFFLINE заказ не доставляется,
        // и строка заказа остается в базе мусором (стенд: ORD_00322 создан роботу 98002 в OFFLINE).
        // Одна строка на тик: причина и роботы, ошибкой это не является.
        var offline = states
            .Where(snapshot => !IsOnline(snapshot))
            .Select(snapshot => snapshot.SerialNumber)
            .OrderBy(serial => serial, StringComparer.Ordinal)
            .ToList();
        if (offline.Count > 0)
        {
            _logger.LogDebug(
                "Автопереезды не создаются: роботы не в сети (состояние не {State}): {Robots}",
                OnlineState,
                string.Join(", ", offline));
        }

        var activeOrders = await _orders.GetActiveAsync(ct).ConfigureAwait(false);
        var activeBySerial = activeOrders
            .GroupBy(order => order.AgvSerialNumber, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        // Занятость роботов на тик: активный заказ в базе либо исполняемая задача диспетчера.
        // Робот, занятый заказом WMS, не принимает VDA-заказ переезда (стенд: NO_ACCEPT).
        var busy = BusyRobots(activeBySerial);

        // Карты тика: один запрос на карту, дальше кэш репозитория графов.
        var graphs = await LoadGraphsAsync(states, ct).ConfigureAwait(false);

        // 1. Состояние автомата и таймер простоя по каждому роботу.
        var machines = new Dictionary<string, RobotRelocationState>(StringComparer.Ordinal);
        foreach (var snapshot in states.OrderBy(item => item.SerialNumber, StringComparer.Ordinal))
        {
            try
            {
                var graph = graphs.GetValueOrDefault(_relocation.ResolveMapId(snapshot));
                activeBySerial.TryGetValue(snapshot.SerialNumber, out var activeOrder);
                var state = RobotRelocationStateMachine.Determine(
                    snapshot,
                    activeOrder,
                    graph,
                    options.IdleNodeToleranceMeters);
                // Простой считается и для заряженного робота на станции: иначе он никогда
                // не освободит зарядку, а второй робот будет ждать вхолостую.
                var countsAsIdle = state == RobotRelocationState.Idle
                    || (state == RobotRelocationState.Charging && snapshot.BatteryCharge >= options.TargetLimit);
                TrackIdle(snapshot.SerialNumber, countsAsIdle, now);
                machines[snapshot.SerialNumber] = state;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(
                    exception,
                    "Робот {Serial}: состояние автомата не определено",
                    snapshot.SerialNumber);
            }
        }

        // 2. Событие завершения заряда по каждому роботу в состоянии Charging.
        await PublishChargingCompletedAsync(states, machines, graphs, options, ct).ConfigureAwait(false);

        var occupancy = _relocation.BuildOccupancy(states, activeOrders);

        // 3. Пакет зарядки: заявки → сортировка по заряду и серийнику → выдача по одной.
        var charged = await ChargeBatchAsync(states, machines, busy, occupancy, now, options, ct)
            .ConfigureAwait(false);

        // 4. Пакет парковки: роботы в Idle, у кого истекло WaitingMinutes и кто не получил
        //    заказ на зарядку в этом тике.
        await ParkingBatchAsync(states, machines, busy, occupancy, charged, now, options, ct)
            .ConfigureAwait(false);

        // 5. Резервы терминальных заказов и ушедших роботов.
        var released = _relocation.ReleaseReservations(activeOrders, states, now);
        if (released > 0)
        {
            _logger.LogDebug("Снято резервов узлов: {Count}", released);
        }

        // 6. Автоматическая эвакуация свободных роботов из циклов CAPACITY_BLOCKED.
        await TickEvacuationAsync(ct).ConfigureAwait(false);
    }

    private async Task TickEvacuationAsync(CancellationToken ct)
    {
        if (_evacuation is null)
        {
            return;
        }

        try
        {
            var result = await _evacuation.TickAsync(ct).ConfigureAwait(false);
            if (result.Diagnostics > 0 || result.CandidatesChecked > 0)
            {
                _logger.LogDebug(
                    "Эвакуация: циклов {Cycles}, кандидатов {Candidates}, заказов {Orders}, пауз {Paused}, эскалаций {Escalated}, прибытий {Arrived}, диагностик {Diagnostics}",
                    result.CyclesFound,
                    result.CandidatesChecked,
                    result.OrdersCreated,
                    result.Paused,
                    result.Escalated,
                    result.Arrived,
                    result.Diagnostics);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Тик автоматической эвакуации завершился ошибкой");
        }
    }

    private async Task<HashSet<string>> ChargeBatchAsync(
        IReadOnlyCollection<RobotSnapshot> states,
        Dictionary<string, RobotRelocationState> machines,
        IReadOnlyDictionary<string, string> busy,
        RelocationOccupancy occupancy,
        DateTimeOffset now,
        ChargingOptions options,
        CancellationToken ct)
    {
        var charged = new HashSet<string>(StringComparer.Ordinal);

        // Д-3.5: первым едет робот с самым низким зарядом, тай-брейк по серийному номеру.
        // Стоящий в парковке робот тоже кандидат: состояние Parked не мешает зарядке,
        // иначе разряженный робот остался бы в парковке навсегда (проверено на стенде).
        var candidates = states
            .Where(IsOnline)
            .Where(snapshot => IsFreeForCharge(machines, snapshot.SerialNumber))
            .Where(snapshot => snapshot.BatteryCharge < options.LowerLimit)
            .Where(snapshot => !busy.ContainsKey(snapshot.SerialNumber))
            .Where(snapshot => RetryAllowed(snapshot.SerialNumber, RelocationNodeTypes.Charging, now, options))
            .OrderBy(snapshot => snapshot.BatteryCharge)
            .ThenBy(snapshot => snapshot.SerialNumber, StringComparer.Ordinal)
            .ToList();

        foreach (var snapshot in candidates)
        {
            if (await TryRelocateLockedAsync(
                    snapshot,
                    RelocationNodeTypes.Charging,
                    occupancy,
                    busy,
                    now,
                    options,
                    ct).ConfigureAwait(false))
            {
                charged.Add(snapshot.SerialNumber);
            }
        }

        return charged;
    }

    private async Task ParkingBatchAsync(
        IReadOnlyCollection<RobotSnapshot> states,
        Dictionary<string, RobotRelocationState> machines,
        IReadOnlyDictionary<string, string> busy,
        RelocationOccupancy occupancy,
        HashSet<string> charged,
        DateTimeOffset now,
        ChargingOptions options,
        CancellationToken ct)
    {
        var waiting = TimeSpan.FromMinutes(options.WaitingMinutes);

        // О-14: пока в очереди есть задачи WMS, переезд в парковку по простою не создается:
        // иначе робот уезжает парковаться вместо того, чтобы взять задачу. Автозарядка
        // по низкому заряду этим не ограничена, она идет в ChargeBatchAsync.
        var queued = _queue.Count;
        if (queued > 0)
        {
            _logger.LogDebug("Парковка по простою не создается: в очереди {Count} задач", queued);
            return;
        }

        // Д-3.5: первым паркуется тот, кто дольше простаивает, тай-брейк по серийному номеру.
        // Робот с зарядом ниже LowerLimit в парковку не попадает: зарядка приоритетнее, иначе
        // он попеременно дергал бы оба триггера и сбрасывал счетчик попыток.
        // Заряженный робот на станции освобождает ее: иначе единственная зарядка занята вечно,
        // а второй робот с низким зарядом ждет без пользы (проверено разбором кода).
        var candidates = states
            .Where(IsOnline)
            .Where(snapshot => IsParkingCandidate(machines, snapshot, options))
            .Where(snapshot => snapshot.BatteryCharge >= options.LowerLimit)
            .Where(snapshot => !charged.Contains(snapshot.SerialNumber))
            .Where(snapshot => !busy.ContainsKey(snapshot.SerialNumber))
            .Where(snapshot => _idleSince.TryGetValue(snapshot.SerialNumber, out var idleSince)
                && now - idleSince >= waiting)
            .Where(snapshot => RetryAllowed(snapshot.SerialNumber, RelocationNodeTypes.Parking, now, options))
            .OrderBy(snapshot => _idleSince[snapshot.SerialNumber])
            .ThenBy(snapshot => snapshot.SerialNumber, StringComparer.Ordinal)
            .ToList();

        foreach (var snapshot in candidates)
        {
            _ = await TryRelocateLockedAsync(
                    snapshot,
                    RelocationNodeTypes.Parking,
                    occupancy,
                    busy,
                    now,
                    options,
                    ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Карта занятости роботов на тик: серийный номер → причина, по которой автопереезд запрещен.
    /// Активный заказ берется из тика, исполняемая задача — из реестра диспетчера.
    /// </summary>
    /// <param name="activeBySerial">Активные заказы тика по роботам.</param>
    /// <returns>Занятые роботы и причина.</returns>
    private Dictionary<string, string> BusyRobots(IReadOnlyDictionary<string, RobotOrder> activeBySerial)
    {
        var busy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var serial in activeBySerial.Keys)
        {
            busy[serial] = BusyActiveOrder;
        }

        foreach (var run in _registry.Running())
        {
            busy.TryAdd(run.SerialNumber, BusyQueueTask);
        }

        return busy;
    }

    /// <summary>
    /// Создает автопереезд под эксклюзивной блокировкой робота: внутри блокировки занятость
    /// проверяется повторно и сразу создается заказ, поэтому диспетчер задач не может выдать
    /// тому же роботу задачу в этот же момент. Без блокировки на стенде робот получал два
    /// заказа сразу: переезд получал NO_ACCEPT.
    /// </summary>
    /// <param name="snapshot">Состояние робота.</param>
    /// <param name="nodeType">Тип узла: <c>CHARGING</c> либо <c>PARKING</c>.</param>
    /// <param name="occupancy">Занятость узлов карты.</param>
    /// <param name="busy">Занятость роботов на тик.</param>
    /// <param name="now">Текущее время тика.</param>
    /// <param name="options">Параметры автопереездов.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если заказ автопереезда создан.</returns>
    private async Task<bool> TryRelocateLockedAsync(
        RobotSnapshot snapshot,
        string nodeType,
        RelocationOccupancy occupancy,
        IReadOnlyDictionary<string, string> busy,
        DateTimeOffset now,
        ChargingOptions options,
        CancellationToken ct)
    {
        var serial = snapshot.SerialNumber;
        var held = await _robotLock.TryEnterAsync(serial, RobotLockWait, ct).ConfigureAwait(false);
        if (held is null)
        {
            _logger.LogDebug(
                "Робот {Serial}: переезд на {Type} отложен, робот занят другим компонентом",
                serial,
                nodeType);
            return false;
        }

        await using (held.ConfigureAwait(false))
        {
            if (await SkipBusyAsync(serial, nodeType, busy, ct).ConfigureAwait(false))
            {
                return false;
            }

            // Заказ переезда создается только готовому роботу: сразу после задачи WMS он еще
            // не принимает новый заказ и отвечает NO_ACCEPT (стенд: ORD_00240–ORD_00243).
            if (!await WaitReadyAsync(serial, nodeType, ct).ConfigureAwait(false))
            {
                return false;
            }

            var result = await TryRelocateAsync(snapshot, nodeType, occupancy, now, options, ct)
                .ConfigureAwait(false);
            return result.Success;
        }
    }

    /// <summary>
    /// Проверяет занятость робота прямо перед созданием автопереезда и пишет одну строку
    /// уровня Debug: ошибкой это не является, повтор будет на следующем тике обычным порядком.
    /// </summary>
    /// <param name="serial">Серийный номер робота.</param>
    /// <param name="nodeType">Тип узла: <c>CHARGING</c> либо <c>PARKING</c>.</param>
    /// <param name="busy">Занятость роботов на тик.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если робот занят и переезд создавать нельзя.</returns>
    private async Task<bool> SkipBusyAsync(
        string serial,
        string nodeType,
        IReadOnlyDictionary<string, string> busy,
        CancellationToken ct)
    {
        if (!busy.TryGetValue(serial, out var reason))
        {
            // Перепроверка перед заказом: между началом тика и выдачей переезда диспетчер
            // мог выдать роботу задачу WMS, и его заказ уже в базе.
            var active = await _orders.GetActiveForRobotAsync(serial, ct).ConfigureAwait(false);
            if (active is null)
            {
                return false;
            }

            reason = BusyActiveOrder;
        }

        _logger.LogDebug(
            "Робот {Serial}: переезд на {Type} не создается, робот занят ({Reason})",
            serial,
            nodeType,
            reason);
        return true;
    }

    private async Task<RobotRelocationResult> TryRelocateAsync(
        RobotSnapshot snapshot,
        string nodeType,
        RelocationOccupancy occupancy,
        DateTimeOffset now,
        ChargingOptions options,
        CancellationToken ct)
    {
        var serial = snapshot.SerialNumber;
        RobotRelocationResult result;

        try
        {
            result = await _relocation
                .TryRelocateAsync(snapshot, nodeType, null, occupancy, ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Робот {Serial}: автопереезд на {Type} не создан", serial, nodeType);
            result = RobotRelocationResult.Failure("RELOCATION_FAILED");
        }

        // Пауза между попытками считается и после отказа: иначе тик будет дергать заказ каждые
        // PollSeconds и спамить в журнал (Д-5).
        _lastAttempt[serial] = now;

        if (result.Success)
        {
            _attempts[serial] = 0;
            _attemptsStopped.Remove(serial);
            if (!string.IsNullOrWhiteSpace(result.OrderId))
            {
                await RememberRelocationAsync(serial, result.OrderId!, nodeType, ct).ConfigureAwait(false);
            }

            return result;
        }

        RecordFailure(serial, nodeType, result.Message, now, options);
        return result;
    }

    /// <summary>
    /// Учет неудачной попытки автопереезда: счетчик до <c>MaxAttempts</c> и пауза
    /// <c>RetryDelaySeconds</c> перед следующей. После исчерпания попыток новые строки заказов
    /// не создаются, а в журнал пишется последняя причина отказа.
    /// </summary>
    /// <param name="serial">Серийный номер робота.</param>
    /// <param name="nodeType">Тип узла: <c>CHARGING</c> либо <c>PARKING</c>.</param>
    /// <param name="reason">Причина отказа.</param>
    /// <param name="now">Текущее время тика.</param>
    /// <param name="options">Параметры автопереездов.</param>
    private void RecordFailure(
        string serial,
        string nodeType,
        string reason,
        DateTimeOffset now,
        ChargingOptions options)
    {
        _lastAttempt[serial] = now;

        _attempts.TryGetValue(serial, out var attempts);
        attempts++;
        _attempts[serial] = attempts;

        if (attempts >= options.MaxAttempts)
        {
            if (_attemptsStopped.Add(serial))
            {
                _logger.LogWarning(
                    "Релокация {Serial} приостановлена после {Attempts} попыток на {Type}: причина {Reason}",
                    serial,
                    attempts,
                    nodeType,
                    reason);
            }

            return;
        }

        _logger.LogInformation(
            "Робот {Serial}: автопереезд на {Type} отложен ({Reason}, попытка {Attempt}/{Max})",
            serial,
            nodeType,
            reason,
            attempts,
            options.MaxAttempts);
    }

    /// <summary>
    /// Убирает строки заказов автопереездов, которые робот не принял (<c>NO_ACCEPT</c>):
    /// сервис удаляет строку, здесь ставится пауза и растет счетчик попыток. <c>Failed</c>
    /// наружу не публикуется, переезд повторяется на следующем разрешенном тике.
    /// Очистка не опирается на память процесса: сначала обрабатываются заказы, запомненные
    /// этим процессом (по ним считается пауза), затем из базы выбираются все прочие строки
    /// в окне <see cref="RelocationOrderSweepWindow"/>.
    /// </summary>
    /// <param name="now">Текущее время тика.</param>
    /// <param name="options">Параметры автопереездов.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task DropNotAcceptedAsync(DateTimeOffset now, ChargingOptions options, CancellationToken ct)
    {
        foreach (var (serial, order) in _relocationOrders.ToList())
        {
            bool dropped;
            try
            {
                dropped = await _relocation.DropNotAcceptedAsync(order.OrderId, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(
                    exception,
                    "Робот {Serial}: строка заказа переезда {OrderId} не проверена",
                    serial,
                    order.OrderId);
                continue;
            }

            if (!dropped)
            {
                continue;
            }

            _relocationOrders.Remove(serial);
            RecordFailure(serial, order.NodeType, OrderNotAcceptedReason, now, options);
        }

        // Строки, которые процесс уже не помнит: запись робота перезаписана следующим переездом.
        // Каждую такую строку сервис удаляет и пишет одной строкой в журнал.
        await _relocation
            .DropNotAcceptedRowsAsync(
                now - RelocationOrderSweepWindow,
                RelocationOrderSweepLimit,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Запоминает заказ переезда робота, не теряя прежний: прежняя запись сначала обрабатывается
    /// (строка непринятого заказа удаляется), затем заменяется новой. Иначе неудачная строка
    /// осталась бы в базе до выборки по окну.
    /// </summary>
    /// <param name="serial">Серийный номер робота.</param>
    /// <param name="orderId">Идентификатор нового заказа.</param>
    /// <param name="nodeType">Тип узла: <c>CHARGING</c> либо <c>PARKING</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    internal async Task RememberRelocationAsync(
        string serial,
        string orderId,
        string nodeType,
        CancellationToken ct)
    {
        if (_relocationOrders.Remove(serial, out var previous))
        {
            try
            {
                await _relocation.DropNotAcceptedAsync(previous.OrderId, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(
                    exception,
                    "Робот {Serial}: строка прежнего заказа переезда {OrderId} не проверена",
                    serial,
                    previous.OrderId);
            }
        }

        _relocationOrders[serial] = new RelocationOrder(orderId, nodeType);
    }

    /// <summary>
    /// Ждет готовности робота к новому заказу так же, как диспетчер задач: <c>driving == false</c>
    /// и нет действий <c>PENDING</c>/<c>RUNNING</c>. Ожидание не дольше <see cref="RobotReadyWait"/>.
    /// </summary>
    /// <param name="serial">Серийный номер робота.</param>
    /// <param name="nodeType">Тип узла: <c>CHARGING</c> либо <c>PARKING</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если робот готов принять заказ.</returns>
    private async Task<bool> WaitReadyAsync(string serial, string nodeType, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.Add(RobotReadyWait);
        while (true)
        {
            var snapshot = await _states.GetLatestAsync(serial, ct).ConfigureAwait(false);
            if (IsReady(snapshot))
            {
                return true;
            }

            var left = deadline - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                _logger.LogInformation(
                    "Робот {Serial}: переезд на {Type} отложен, робот не готов принять заказ за {Wait:F1} с",
                    serial,
                    nodeType,
                    RobotReadyWait.TotalSeconds);
                return false;
            }

            await Task
                .Delay(left < ReadyPollInterval ? left : ReadyPollInterval, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Робот готов принять заказ: не едет и не исполняет действий. Отсутствие состояния
    /// ожиданием не считается: ждать нечего, решение принимает сервис переезда.
    /// Ошибка <c>AGV have not FINISHED Actions</c> не проверяется: симулятор оставляет ее
    /// в <c>state.errors</c> навсегда, и ожидание стало бы вечной блокировкой.
    /// </summary>
    /// <param name="snapshot">Последнее состояние робота либо <c>null</c>.</param>
    /// <returns><c>true</c>, если робот готов принять заказ.</returns>
    private static bool IsReady(RobotSnapshot? snapshot) =>
        snapshot is null
        || (!snapshot.Driving && !HasActiveActions(snapshot));

    /// <summary>
    /// Есть ли у робота действия в статусах <c>PENDING</c>, <c>WAITING</c>,
    /// <c>INITIALIZING</c> или <c>RUNNING</c>.
    /// </summary>
    /// <param name="snapshot">Состояние робота.</param>
    /// <returns><c>true</c>, если робот еще исполняет действия.</returns>
    private static bool HasActiveActions(RobotSnapshot snapshot) =>
        snapshot.ActionStates?.Any(IsActiveAction) ?? false;

    /// <summary>
    /// Действие держит робота. Служебные действия сервиса (зарядка, позиционирование, отмена)
    /// занятостью не считаются: симулятор держит их активными после завершения команды.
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

    private async Task PublishChargingCompletedAsync(
        IReadOnlyCollection<RobotSnapshot> states,
        Dictionary<string, RobotRelocationState> machines,
        Dictionary<string, WarehouseGraph?> graphs,
        ChargingOptions options,
        CancellationToken ct)
    {
        foreach (var snapshot in states.OrderBy(item => item.SerialNumber, StringComparer.Ordinal))
        {
            var serial = snapshot.SerialNumber;

            // Защёлка снимается, когда заряд упал ниже LowerLimit: следующий заезд снова даст событие.
            if (snapshot.BatteryCharge < options.LowerLimit)
            {
                _completedSent.Remove(serial);
                continue;
            }

            if (!IsCharging(machines, serial) || _completedSent.Contains(serial))
            {
                continue;
            }

            try
            {
                var graph = graphs.GetValueOrDefault(_relocation.ResolveMapId(snapshot));
                var published = await _relocation
                    .PublishChargingCompletedAsync(snapshot, graph, ct)
                    .ConfigureAwait(false);
                if (published)
                {
                    _completedSent.Add(serial);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(
                    exception,
                    "Робот {Serial}: событие завершения заряда не отправлено",
                    serial);
            }
        }
    }

    private async Task<Dictionary<string, WarehouseGraph?>> LoadGraphsAsync(
        IReadOnlyCollection<RobotSnapshot> states,
        CancellationToken ct)
    {
        var result = new Dictionary<string, WarehouseGraph?>(StringComparer.Ordinal);
        foreach (var snapshot in states)
        {
            var mapId = _relocation.ResolveMapId(snapshot);
            if (result.ContainsKey(mapId))
            {
                continue;
            }

            try
            {
                result[mapId] = await _relocation.LoadGraphAsync(snapshot, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Карта {Map}: граф недоступен", mapId);
                result[mapId] = null;
            }
        }

        return result;
    }

    private bool RetryAllowed(string serial, string nodeType, DateTimeOffset now, ChargingOptions options)
    {
        // Смена триггера сбрасывает счетчик попыток (Д-5).
        if (_attemptTrigger.TryGetValue(serial, out var trigger)
            && !string.Equals(trigger, nodeType, StringComparison.Ordinal))
        {
            ResetAttempts(serial);
        }

        _attemptTrigger[serial] = nodeType;

        if (_attemptsStopped.Contains(serial))
        {
            return false;
        }

        return !_lastAttempt.TryGetValue(serial, out var last)
            || now - last >= TimeSpan.FromSeconds(options.RetryDelaySeconds);
    }

    private void TrackIdle(string serial, bool countsAsIdle, DateTimeOffset now)
    {
        if (countsAsIdle)
        {
            _idleSince.TryAdd(serial, now);
            return;
        }

        _idleSince.Remove(serial);
        ResetAttempts(serial);
    }

    private void ResetAttempts(string serial)
    {
        _lastAttempt.Remove(serial);
        _attempts.Remove(serial);
        _attemptTrigger.Remove(serial);
        _attemptsStopped.Remove(serial);
    }

    private static bool IsIdle(Dictionary<string, RobotRelocationState> machines, string serial) =>
        machines.TryGetValue(serial, out var state) && state == RobotRelocationState.Idle;

    /// <summary>
    /// Робот в сети: автопереезд создается только такому роботу, иначе заказ уходит в никуда
    /// и строкой в базе остается мусор. Неизвестное состояние (<c>null</c>) считается офлайн:
    /// без подтвержденной связи заказ робот не получит.
    /// </summary>
    /// <param name="snapshot">Состояние робота.</param>
    /// <returns><c>true</c>, если состояние связи <c>ONLINE</c>.</returns>
    private static bool IsOnline(RobotSnapshot snapshot) =>
        string.Equals(snapshot.ConnectionState, OnlineState, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Робот свободен для переезда на зарядку: простаивает либо уже стоит в парковке.
    /// </summary>
    /// <param name="machines">Состояния роботов.</param>
    /// <param name="serial">Серийный номер робота.</param>
    /// <returns><c>true</c>, если робота можно отправлять на зарядку.</returns>
    private static bool IsFreeForCharge(Dictionary<string, RobotRelocationState> machines, string serial) =>
        machines.TryGetValue(serial, out var state)
        && state is RobotRelocationState.Idle or RobotRelocationState.Parked;

    /// <summary>
    /// Робот может ехать в парковку: простаивает либо зарядился на станции.
    /// Второй случай нужен, чтобы освобождать станцию, когда зарядка одна на несколько роботов.
    /// </summary>
    /// <param name="machines">Состояния роботов.</param>
    /// <param name="snapshot">Состояние робота.</param>
    /// <param name="options">Параметры автопереездов.</param>
    /// <returns><c>true</c>, если робот может ехать в парковку.</returns>
    private static bool IsParkingCandidate(
        Dictionary<string, RobotRelocationState> machines,
        RobotSnapshot snapshot,
        ChargingOptions options)
    {
        if (!machines.TryGetValue(snapshot.SerialNumber, out var state))
        {
            return false;
        }

        return state switch
        {
            RobotRelocationState.Idle => true,
            RobotRelocationState.Charging => snapshot.BatteryCharge >= options.TargetLimit,
            _ => false,
        };
    }

    private static bool IsCharging(Dictionary<string, RobotRelocationState> machines, string serial) =>
        machines.TryGetValue(serial, out var state) && state == RobotRelocationState.Charging;

    /// <summary>
    /// Заказ автопереезда, выданный роботу: идентификатор и тип узла, к которому он едет.
    /// </summary>
    /// <param name="OrderId">Идентификатор заказа.</param>
    /// <param name="NodeType">Тип целевого узла: <c>CHARGING</c> либо <c>PARKING</c>.</param>
    private sealed record RelocationOrder(string OrderId, string NodeType);
}
