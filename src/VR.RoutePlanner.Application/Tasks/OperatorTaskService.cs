using Microsoft.Extensions.Logging;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Application.Tasks;

/// <summary>
/// Операторский запрос как элемент очереди: параметры, по которым диспетчер повторит вызов,
/// когда робот освободится.
/// </summary>
/// <param name="SerialNumber">Робот, которому адресован запрос.</param>
/// <param name="Kind">Вид запроса: узел, зарядка, парковка.</param>
/// <param name="MapId">Карта запроса.</param>
/// <param name="TargetNodeId">Целевой узел: явный либо <c>null</c>, если узел выбирает сервис.</param>
public sealed record OperatorTaskRequest(
    string SerialNumber,
    RobotTaskKind Kind,
    string MapId,
    string? TargetNodeId);

/// <summary>Итог операторского запроса.</summary>
public enum OperatorTaskStatus
{
    /// <summary>Запрос выполнен сразу: робот был свободен.</summary>
    Immediate = 0,

    /// <summary>Робот занят, запрос поставлен в очередь.</summary>
    Queued = 1,

    /// <summary>Запрос не принят: причина в <see cref="OperatorTaskResult.Message"/>.</summary>
    Failed = 2,
}

/// <summary>
/// Итог операторского запроса: заказ или действие при немедленном исполнении, ключ элемента
/// при постановке в очередь, текст отказа при отказе.
/// </summary>
/// <param name="Status">Что произошло с запросом.</param>
/// <param name="Message">Текст для админки; у отказа начинается с кода.</param>
/// <param name="Order">Созданный заказ при немедленном исполнении.</param>
/// <param name="Relocation">Итог автопереезда при немедленном исполнении.</param>
/// <param name="QueueKey">Ключ элемента очереди, когда запрос поставлен в очередь.</param>
public sealed record OperatorTaskResult(
    OperatorTaskStatus Status,
    string? Message = null,
    RobotOrder? Order = null,
    RobotRelocationResult? Relocation = null,
    string? QueueKey = null)
{
    /// <summary>Запрос выполнен сразу и создал заказ.</summary>
    /// <param name="order">Заказ.</param>
    /// <returns>Итог немедленного исполнения.</returns>
    public static OperatorTaskResult ImmediateOrder(RobotOrder order) =>
        new(OperatorTaskStatus.Immediate, Order: order);

    /// <summary>Запрос выполнен сразу сервисом автопереезда.</summary>
    /// <param name="result">Итог автопереезда, в том числе неуспешный: отказ пришел сразу.</param>
    /// <returns>Итог немедленного исполнения.</returns>
    public static OperatorTaskResult ImmediateRelocation(RobotRelocationResult result) =>
        new(OperatorTaskStatus.Immediate, result.Message, Relocation: result);

    /// <summary>Запрос поставлен в очередь: робот занят.</summary>
    /// <param name="key">Ключ элемента очереди.</param>
    /// <param name="message">Текст для админки.</param>
    /// <returns>Итог постановки в очередь.</returns>
    public static OperatorTaskResult Queued(string key, string message) =>
        new(OperatorTaskStatus.Queued, message, QueueKey: key);

    /// <summary>Запрос отклонен.</summary>
    /// <param name="message">Причина отказа.</param>
    /// <returns>Итог отказа.</returns>
    public static OperatorTaskResult Failure(string message) =>
        new(OperatorTaskStatus.Failed, message);
}

/// <summary>
/// Операторские запросы через очередь (О-1): свободный робот получает заказ сразу, как раньше,
/// занятый — элемент очереди с источником <see cref="RobotTaskSource.Operator"/> и базовым
/// приоритетом <see cref="RobotTaskQueueItem.OperatorPriority"/>, который исполнит диспетчер.
/// </summary>
public sealed class OperatorTaskService
{
    private readonly RobotTaskQueue _queue;
    private readonly IRobotOrderRepository _orderRepository;
    private readonly RobotOrderService _orders;
    private readonly RobotRelocationService _relocation;
    private readonly TimeProvider _time;
    private readonly ILogger<OperatorTaskService> _logger;

    /// <summary>
    /// Создает сервис операторских запросов.
    /// </summary>
    /// <param name="queue">Очередь задач робота: одна на все источники (О-1).</param>
    /// <param name="orderRepository">Хранилище заказов: активный заказ делает робота занятым.</param>
    /// <param name="orders">Заказы роботам: немедленное исполнение и отказы.</param>
    /// <param name="relocation">Автопереезды на зарядку и парковку.</param>
    /// <param name="time">Источник времени: время постановки в очередь.</param>
    /// <param name="logger">Журнал.</param>
    public OperatorTaskService(
        RobotTaskQueue queue,
        IRobotOrderRepository orderRepository,
        RobotOrderService orders,
        RobotRelocationService relocation,
        TimeProvider time,
        ILogger<OperatorTaskService> logger)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(orderRepository);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(relocation);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _queue = queue;
        _orderRepository = orderRepository;
        _orders = orders;
        _relocation = relocation;
        _time = time;
        _logger = logger;
    }

    /// <summary>Операторский заказ на узел: <c>POST api/Order/move-to-node</c>.</summary>
    /// <param name="mapId">Карта запроса.</param>
    /// <param name="serialNumber">Робот.</param>
    /// <param name="nodeId">Целевой узел.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог: заказ сразу либо элемент очереди.</returns>
    public Task<OperatorTaskResult> MoveToNodeAsync(
        string mapId,
        string serialNumber,
        string nodeId,
        CancellationToken ct) =>
        RunAsync(
            new OperatorTaskRequest(serialNumber, RobotTaskKind.MoveToNode, mapId, nodeId),
            token => OrderAsync(mapId, serialNumber, nodeId, token),
            ct);

    /// <summary>Операторский переезд на зарядку: <c>POST api/Order/move-to-charge</c>.</summary>
    /// <param name="mapId">Карта запроса.</param>
    /// <param name="serialNumber">Робот.</param>
    /// <param name="nodeId">Явный узел <c>CHARGING</c> либо <c>null</c>: ближайший свободный.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог: заказ сразу либо элемент очереди.</returns>
    public Task<OperatorTaskResult> MoveToChargeAsync(
        string mapId,
        string serialNumber,
        string? nodeId,
        CancellationToken ct) =>
        RunAsync(
            new OperatorTaskRequest(serialNumber, RobotTaskKind.MoveToCharge, mapId, nodeId),
            async token => OperatorTaskResult.ImmediateRelocation(
                await _relocation.MoveToChargeAsync(serialNumber, nodeId, token).ConfigureAwait(false)),
            ct);

    /// <summary>Операторский переезд на парковку: <c>POST api/Order/move-to-parking</c>.</summary>
    /// <param name="mapId">Карта запроса.</param>
    /// <param name="serialNumber">Робот.</param>
    /// <param name="nodeId">Явный узел <c>PARKING</c> либо <c>null</c>: ближайший свободный.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог: заказ сразу либо элемент очереди.</returns>
    public Task<OperatorTaskResult> MoveToParkingAsync(
        string mapId,
        string serialNumber,
        string? nodeId,
        CancellationToken ct) =>
        RunAsync(
            new OperatorTaskRequest(serialNumber, RobotTaskKind.MoveToParking, mapId, nodeId),
            async token => OperatorTaskResult.ImmediateRelocation(
                await _relocation.MoveToParkingAsync(serialNumber, nodeId, token).ConfigureAwait(false)),
            ct);

    /// <summary>
    /// Исполняет операторский элемент, снятый с очереди диспетчером. Свободного робота уже
    /// выбрал диспетчер, поэтому проверки занятости здесь нет; отказы уходят в журнал.
    /// </summary>
    /// <param name="request">Параметры запроса из элемента очереди.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог исполнения; <see cref="OperatorTaskStatus.Failed"/> при отказе.</returns>
    public async Task<OperatorTaskResult> ExecuteQueuedAsync(OperatorTaskRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var result = request.Kind switch
            {
                RobotTaskKind.MoveToNode => await OrderAsync(
                    request.MapId, request.SerialNumber, request.TargetNodeId!, ct).ConfigureAwait(false),
                RobotTaskKind.MoveToCharge => OperatorTaskResult.ImmediateRelocation(
                    await _relocation.MoveToChargeAsync(request.SerialNumber, request.TargetNodeId, ct).ConfigureAwait(false)),
                RobotTaskKind.MoveToParking => OperatorTaskResult.ImmediateRelocation(
                    await _relocation.MoveToParkingAsync(request.SerialNumber, request.TargetNodeId, ct).ConfigureAwait(false)),
                _ => OperatorTaskResult.Failure($"UNKNOWN_KIND: {request.Kind}"),
            };

            if (result.Status == OperatorTaskStatus.Failed
                || (result.Relocation is not null && !result.Relocation.Success))
            {
                _logger.LogWarning(
                    "Операторский запрос {Kind} робота {Serial} из очереди отклонен: {Message}",
                    request.Kind,
                    request.SerialNumber,
                    result.Relocation?.Message ?? result.Message);
            }
            else
            {
                _logger.LogInformation(
                    "Операторский запрос {Kind} робота {Serial} из очереди исполнен",
                    request.Kind,
                    request.SerialNumber);
            }

            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "Операторский запрос {Kind} робота {Serial} из очереди не исполнен",
                request.Kind,
                request.SerialNumber);
            return OperatorTaskResult.Failure(exception.Message);
        }
    }

    /// <summary>
    /// Общее правило операторского запроса: занятый робот — очередь, свободный — немедленное
    /// исполнение тем же путем, что и раньше.
    /// </summary>
    private async Task<OperatorTaskResult> RunAsync(
        OperatorTaskRequest request,
        Func<CancellationToken, Task<OperatorTaskResult>> execute,
        CancellationToken ct)
    {
        var active = await _orderRepository
            .GetActiveForRobotAsync(request.SerialNumber, ct)
            .ConfigureAwait(false);
        if (active is not null)
        {
            return Enqueue(request, $"у робота активен заказ {active.OrderId}");
        }

        try
        {
            return await execute(ct).ConfigureAwait(false);
        }
        catch (OrderInProgressException exception)
        {
            // Заказ успел появиться между проверкой и вызовом: запрос уходит в очередь.
            return Enqueue(request, exception.Message);
        }
        catch (OrderRejectedException exception) when (
            string.Equals(exception.Reason, TrafficReservationResult.ReasonDirectionQueue, StringComparison.Ordinal))
        {
            // Очередь направления этапа 6 не выдала разрешение проезда: это внутренняя причина
            // ожидания, а не ошибка запроса. Запрос встает в очередь задач и повторяется,
            // когда робот получит разрешение.
            _logger.LogInformation(
                "Операторский запрос {Kind} робота {Serial}: ждет разрешения направления ({Message}), в очереди",
                request.Kind,
                request.SerialNumber,
                exception.Message);
            return Enqueue(request, "робот ждёт разрешения направления проезда");
        }
    }

    private OperatorTaskResult Enqueue(OperatorTaskRequest request, string reason)
    {
        var item = RobotTaskQueueItem.Operator(
            request.SerialNumber,
            request.Kind,
            request.TargetNodeId,
            _time.GetUtcNow(),
            request);

        var result = _queue.Enqueue(item);
        if (result.Queued)
        {
            _logger.LogInformation(
                "Операторский запрос {Kind} робота {Serial} ({Reason}): в очереди, ключ {Key}, размер {Size}, позиция {Position}",
                request.Kind,
                request.SerialNumber,
                reason,
                result.Item.Key,
                _queue.Count,
                PositionOf(result.Item.Key));
            return OperatorTaskResult.Queued(result.Item.Key, "Запрос поставлен в очередь: робот занят");
        }

        if (string.Equals(result.Reason, RobotTaskQueue.CodeDuplicate, StringComparison.Ordinal))
        {
            // Такой запрос уже стоит в очереди: для админки это успех, второй элемент не нужен.
            _logger.LogInformation(
                "Операторский запрос {Kind} робота {Serial}: повтор не поставлен, причина {Reason}",
                request.Kind,
                request.SerialNumber,
                RobotTaskQueue.CodeDuplicate);
            return OperatorTaskResult.Queued(result.Item.Key, "Запрос уже стоит в очереди");
        }

        _logger.LogWarning(
            "Операторский запрос {Kind} робота {Serial}: не поставлен в очередь, причина {Reason}",
            request.Kind,
            request.SerialNumber,
            result.Reason);
        return OperatorTaskResult.Failure(result.Reason!);
    }

    private async Task<OperatorTaskResult> OrderAsync(
        string mapId,
        string serialNumber,
        string nodeId,
        CancellationToken ct)
    {
        var order = await _orders
            .CreateOrderAsync(mapId, serialNumber, nodeId, hasLoad: false, ct)
            .ConfigureAwait(false);
        return OperatorTaskResult.ImmediateOrder(order);
    }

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
}
