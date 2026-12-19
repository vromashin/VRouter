using System.Text.Json;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Подставные хранилища, транспорт и время для тестов заказов.
/// </summary>
internal sealed class FakeOrderRepository : IRobotOrderRepository
{
    /// <summary>Замок: исполнения задач в фоне пишут заказы параллельно с проверками теста.</summary>
    private readonly object _gate = new();

    public Dictionary<string, RobotOrder> Orders { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Ошибка сохранения: подставной репозиторий падает, как настоящий при нарушении схемы
    /// (например, PostgreSQL 22001 — <c>OrderId</c> длиннее <c>varchar(32)</c>).
    /// </summary>
    public Exception? SaveError { get; set; }

    /// <summary>Снимок заказов: безопасен при параллельных записях исполнителей.</summary>
    /// <returns>Заказы на момент вызова.</returns>
    public IReadOnlyList<RobotOrder> Snapshot()
    {
        lock (_gate)
        {
            return Orders.Values.ToList();
        }
    }

    /// <summary>Удаленные заказы: по ним проверяется снятие строки непринятого заказа (О-15).</summary>
    public IReadOnlyList<string> Deleted
    {
        get
        {
            lock (_gate)
            {
                return DeletedOrders.ToList();
            }
        }
    }

    private List<string> DeletedOrders { get; } = new();

    /// <summary>
    /// Заказы, которые еще не видны снимку <see cref="GetActiveAsync"/>, но видны точечному
    /// <see cref="GetActiveForRobotAsync"/>: так воспроизводится гонка между началом тика
    /// автопереездов и выдачей задачи WMS.
    /// </summary>
    public HashSet<string> InvisibleToActiveList { get; } = new(StringComparer.Ordinal);

    public Task SaveAsync(RobotOrder order, CancellationToken ct)
    {
        if (SaveError is not null)
        {
            throw SaveError;
        }

        lock (_gate)
        {
            Orders[order.OrderId] = order;
        }

        return Task.CompletedTask;
    }

    public Task<RobotOrder?> GetAsync(string orderId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(Orders.GetValueOrDefault(orderId));
        }
    }

    public Task DeleteAsync(string orderId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Orders.Remove(orderId))
            {
                DeletedOrders.Add(orderId);
            }
        }

        return Task.CompletedTask;
    }

    public Task<RobotOrder?> GetLatestAsync(string agvSerialNumber, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(Orders.Values
                .Where(order => order.AgvSerialNumber == agvSerialNumber)
                .OrderByDescending(order => order.CreatedAt)
                .FirstOrDefault());
        }
    }

    public Task<IReadOnlyList<RobotOrder>> GetActiveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string[] active = [RobotOrderStatuses.Draft, RobotOrderStatuses.Sent, RobotOrderStatuses.Accepted, RobotOrderStatuses.Executing];
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RobotOrder>>(
                Orders.Values
                    .Where(order => active.Contains(order.Status)
                        && !InvisibleToActiveList.Contains(order.OrderId))
                    .ToList());
        }
    }

    public Task<RobotOrder?> GetActiveForRobotAsync(string agvSerialNumber, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string[] active = [RobotOrderStatuses.Draft, RobotOrderStatuses.Sent, RobotOrderStatuses.Accepted, RobotOrderStatuses.Executing];
        lock (_gate)
        {
            return Task.FromResult(Orders.Values
                .Where(order => order.AgvSerialNumber == agvSerialNumber && active.Contains(order.Status))
                .OrderByDescending(order => order.CreatedAt)
                .FirstOrDefault());
        }
    }

    public Task<IReadOnlyList<RobotOrder>> GetNotAcceptedRelocationAsync(
        DateTimeOffset since,
        int limit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<RobotOrder>>(
                Orders.Values
                    .Where(order => order.OrderId.StartsWith("ORD_", StringComparison.Ordinal)
                        && order.CreatedAt >= since
                        && (string.Equals(order.FailureReason, RobotOrderService.ReasonNoAccept, StringComparison.Ordinal)
                            || string.Equals(order.Status, RobotOrderStatuses.Rejected, StringComparison.Ordinal)))
                    .OrderBy(order => order.CreatedAt)
                    .ThenBy(order => order.OrderId, StringComparer.Ordinal)
                    .Take(Math.Max(limit, 0))
                    .ToList());
        }
    }
}

internal sealed class FakeStateReader : IRobotStateReader
{
    public Dictionary<string, RobotSnapshot> Snapshots { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Очередь состояний: выдается раньше словаря, нужна сценариям очистки перед новым заказом.
    /// </summary>
    public Queue<RobotSnapshot?> Sequence { get; } = new();

    /// <summary>
    /// Обработчик чтения по серийному номеру: вызывается раньше очереди и словаря, когда задан.
    /// Нужен сценариям, где состояние меняется между опросами.
    /// </summary>
    public Func<string, RobotSnapshot?>? Provider { get; set; }

    /// <summary>
    /// Состояния, которые известны только из базы: живой телеметрии нет (сервис только поднялся).
    /// </summary>
    public Dictionary<string, RobotSnapshot> LastKnown { get; } = new(StringComparer.Ordinal);

    public Task<RobotSnapshot?> GetLastKnownAsync(string serialNumber, CancellationToken ct) =>
        Task.FromResult(Snapshots.GetValueOrDefault(serialNumber) ?? LastKnown.GetValueOrDefault(serialNumber));

    public Task<RobotSnapshot?> GetLatestAsync(string serialNumber, CancellationToken ct)
    {
        if (Provider is not null)
        {
            return Task.FromResult(Provider(serialNumber));
        }

        if (Sequence.Count > 0)
        {
            return Task.FromResult(Sequence.Dequeue());
        }

        return Task.FromResult(Snapshots.GetValueOrDefault(serialNumber));
    }

    public Task<IReadOnlyCollection<RobotSnapshot>> GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<RobotSnapshot>>(Snapshots.Values.ToList());

    public Task<IReadOnlyDictionary<string, DateTimeOffset>> GetLastSeenAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset>>(Snapshots
            .ToDictionary(pair => pair.Key, pair => pair.Value.ReceivedAt, StringComparer.Ordinal));
}

internal sealed class FakeNumberSource : IRobotOrderNumberSource
{
    public long Next { get; set; } = 4331;

    /// <summary>Сколько раз запрошен номер заказа.</summary>
    public int Calls { get; private set; }

    public Task<long> NextAsync(CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(Next++);
    }
}

/// <summary>
/// Планировщик по таблице: маршрут для пары (откуда, куда). Нужен тестам с настоящим сборщиком,
/// которому требуются ребра графа.
/// </summary>
internal sealed class TablePlanner : Application.Planning.IPathPlanner
{
    public Dictionary<(Guid From, Guid To), PlannedRoute> Routes { get; } = new();

    public List<Application.Planning.RoutePlanRequest> Requests { get; } = new();

    public Task<RoutePlanResult> PlanAsync(Application.Planning.RoutePlanRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(Routes.TryGetValue((request.FromNodeId, request.ToNodeId), out var route)
            ? RoutePlanResult.Success(route, null)
            : RoutePlanResult.NotFound(RoutePlanReason.NoPath));
    }
}

internal sealed class FakePublisher : IRobotOrderPublisher
{
    private readonly object _gate = new();

    public List<(string Manufacturer, string Serial, string Payload)> Orders { get; } = new();

    public List<(string Serial, string Payload)> Actions { get; } = new();

    public Task PublishAsync(string manufacturer, string serialNumber, string orderJson, CancellationToken ct)
    {
        lock (_gate)
        {
            Orders.Add((manufacturer, serialNumber, orderJson));
        }

        AfterPublish?.Invoke(orderJson);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Обработчик после публикации сообщения: тест вставляет событие между плечами задачи
    /// (например, заказ автопереезда, появившийся после первого плеча).
    /// </summary>
    public Action<string>? AfterPublish { get; set; }

    public Task PublishInstantActionAsync(string manufacturer, string serialNumber, string payload, CancellationToken ct)
    {
        lock (_gate)
        {
            Actions.Add((serialNumber, payload));
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeComposer : IVdaOrderComposer
{
    /// <summary>Запросы сборки, которые получил подставной сборщик.</summary>
    public List<VdaOrderRequest> Requests { get; } = new();

    public string Compose(VdaOrderRequest request)
    {
        Requests.Add(request);

        // Как настоящий сборщик: узлов на один больше, чем сегментов маршрута,
        // нумерация сквозная (узел 2i, ребро 2i + 1).
        var all = new List<object>();
        for (var index = 0; index <= request.Route.Segments.Count; index++)
        {
            all.Add(new
            {
                nodeId = $"wa{index * 2}",
                sequenceId = index * 2,
                released = true,
                actions = Array.Empty<object>(),
            });
        }

        var start = Math.Clamp(request.SliceStartIndex, 0, Math.Max(0, all.Count - 1));
        var count = request.SliceNodeCount <= 0
            ? all.Count - start
            : Math.Min(request.SliceNodeCount, all.Count - start);
        var taken = all.Skip(start).Take(count).ToList();
        var edges = Enumerable.Range(start, Math.Max(0, taken.Count - 1))
            .Select(index => new
            {
                edgeId = $"801-e{index}",
                sequenceId = (index * 2) + 1,
                startNodeId = $"wa{index * 2}",
                endNodeId = $"wa{(index + 1) * 2}",
                released = true,
            })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            headerId = request.HeaderId,
            version = "2.1.0",
            manufacturer = request.Manufacturer,
            serialNumber = request.SerialNumber,
            orderId = request.OrderId,
            orderUpdateId = request.OrderUpdateId,
            nodes = taken,
            edges,
        });
    }
}

internal sealed class FakePlanner(int nodes) : Application.Planning.IPathPlanner
{
    public List<Application.Planning.RoutePlanRequest> Requests { get; } = [];

    public Task<RoutePlanResult> PlanAsync(Application.Planning.RoutePlanRequest request, CancellationToken ct)
    {
        Requests.Add(request);

        // Как настоящий планировщик: маршрут из nodes узлов состоит из nodes - 1 сегментов.
        var segments = Enumerable.Range(0, Math.Max(0, nodes - 1))
            .Select(_ => new RouteSegment(
                "801-a-b",
                RouteEdgeDirection.Forward,
                1,
                1,
                1,
                1,
                1,
                false,
                Guid.NewGuid(),
                true))
            .ToList();

        var route = new PlannedRoute(segments, nodes, nodes, nodes, 0, 1, false, null);
        return Task.FromResult(RoutePlanResult.Success(route, null));
    }
}

internal sealed class HeaderIds : IHeaderIdSource
{
    private long _last;

    public long Next() => ++_last;
}

internal sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// Подставной диспетчер трафика: запоминает вызовы и позволяет задать отказ.
/// </summary>
internal sealed class FakeTrafficCoordinator : Application.Traffic.ITrafficCoordinator
{
    public List<(string Serial, string? PlanJson)> Reservations { get; } = [];

    /// <summary>Времена ресурсов, переданные при выдаче заказа (этап 4, шаг 3).</summary>
    public List<Application.Traffic.RouteTimeline?> Timelines { get; } = [];

    public List<(string Serial, string? PlanJson)> States { get; } = [];

    public List<string> Releases { get; } = [];

    /// <summary>Стоянки, закрепленные за роботами: серийный номер → узел.</summary>
    public Dictionary<string, string> Holds { get; } = new(StringComparer.Ordinal);

    public Task<bool> HoldAsync(string serialNumber, string mapId, string nodeId, CancellationToken ct)
    {
        Holds[serialNumber] = nodeId;
        return Task.FromResult(true);
    }

    public int Sweeps { get; private set; }

    public Application.Traffic.TrafficReservationResult OrderResult { get; set; } =
        Application.Traffic.TrafficReservationResult.Accept();

    public Application.Traffic.TrafficReservationResult StateResult { get; set; } =
        Application.Traffic.TrafficReservationResult.Accept();

    /// <summary>
    /// Роботы, которым трафик отказывает в резерве: серийный номер → ресурс, владелец и код
    /// ресурса в отказе (этап 3: конфликт резерва при выдаче заказа).
    /// </summary>
    public Dictionary<string, (Guid ResourceId, string Owner, string ResourceCode)> Blocked { get; } =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Роботы, которым очередь направления не выдает разрешение (этап 6, шаг 4):
    /// серийный номер → ресурс, код ресурса и место в очереди.
    /// </summary>
    public Dictionary<string, (Guid ResourceId, string ResourceCode, int Position)> DirectionQueue { get; } =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Роботы, которым очередь узкого коридора не выдает разрешение (этап 6.1, шаг 3):
    /// серийный номер → ресурс, код ресурса, владелец и место в очереди.
    /// </summary>
    public Dictionary<string, (Guid ResourceId, string ResourceCode, string? Owner, int? Position)> CorridorQueue { get; } =
        new(StringComparer.Ordinal);

    /// <summary>Приоритеты задач, переданные при выдаче заказа (этап 6, шаг 4).</summary>
    public List<Application.Traffic.TrafficTaskPriority?> Priorities { get; } = [];

    public Task<Application.Traffic.TrafficReservationResult> TryReserveForOrderAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct,
        Application.Traffic.RouteTimeline? timeline = null,
        Application.Traffic.TrafficTaskPriority? priority = null,
        string? fullPlanJson = null)
    {
        Reservations.Add((snapshot.SerialNumber, planJson));
        Timelines.Add(timeline);
        Priorities.Add(priority);

        if (DirectionQueue.TryGetValue(snapshot.SerialNumber, out var waiting))
        {
            return Task.FromResult(Application.Traffic.TrafficReservationResult.DirectionQueue(
                waiting.ResourceId,
                waiting.ResourceCode,
                waiting.Position));
        }

        if (CorridorQueue.TryGetValue(snapshot.SerialNumber, out var corridor))
        {
            return Task.FromResult(Application.Traffic.TrafficReservationResult.CorridorQueue(
                corridor.ResourceId,
                corridor.ResourceCode,
                corridor.Owner,
                corridor.Position));
        }

        if (Blocked.TryGetValue(snapshot.SerialNumber, out var blocked))
        {
            return Task.FromResult(Application.Traffic.TrafficReservationResult.Blocked(
                blocked.Owner,
                blocked.ResourceId,
                blocked.ResourceCode));
        }

        return Task.FromResult(OrderResult);
    }

    public Task<Application.Traffic.TrafficReservationResult> OnStateAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct)
    {
        States.Add((snapshot.SerialNumber, planJson));
        return Task.FromResult(StateResult);
    }

    public Task<int> ReleaseAsync(string agvSerialNumber, CancellationToken ct)
    {
        Releases.Add(agvSerialNumber);
        return Task.FromResult(1);
    }

    public Task<int> SweepAsync(DateTimeOffset now, CancellationToken ct)
    {
        Sweeps++;
        return Task.FromResult(0);
    }
}

/// <summary>
/// Вспомогательные данные заказов.
/// </summary>
internal static class OrderTestData
{
    public const string Serial = "98001";

    public static RobotSnapshot Snapshot(
        string? orderId,
        int orderUpdateId = 0,
        bool driving = false,
        IEnumerable<(string NodeId, int Sequence, bool Released)>? nodes = null,
        IEnumerable<string>? errors = null,
        DateTimeOffset? receivedAt = null,
        string? lastNodeId = null,
        int? lastNodeSequenceId = null,
        bool newBaseRequest = false,
        IEnumerable<(string EdgeId, int Sequence, bool Released)>? edges = null,
        double positionX = 1,
        double positionY = 2) => new(
        Serial,
        "ONLINE",
        driving,
        orderId,
        orderUpdateId,
        positionX,
        positionY,
        0,
        "801",
        80,
        errors?.ToList() ?? [],
        nodes?.Select(node => new RobotNodeState(node.NodeId, node.Sequence, node.Released)).ToList() ?? [],
        receivedAt ?? DateTimeOffset.UtcNow,
        "2.1.0",
        lastNodeId ?? "wa0",
        lastNodeSequenceId,
        newBaseRequest,
        null,
        edges?.Select(edge => new RobotEdgeState(edge.EdgeId, edge.Sequence, edge.Released)).ToList());

    public static RobotOrder Order(
        string orderId = "ORD_04331",
        string status = RobotOrderStatuses.Sent,
        DateTimeOffset? sentAt = null,
        DateTimeOffset? acceptedAt = null,
        IReadOnlyList<RobotOrderNode>? nodes = null,
        string planJson = "{}",
        int orderUpdateId = 0,
        string? targetNodeId = "wa4")
    {
        var created = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        return new RobotOrder(
            orderId,
            Serial,
            orderUpdateId,
            status,
            planJson,
            2,
            targetNodeId,
            null,
            created,
            sentAt ?? created,
            acceptedAt,
            null,
            null,
            nodes ?? [Node(orderId, 0, "wa0"), Node(orderId, 2, "wa2"), Node(orderId, 4, "wa4")]);
    }

    /// <summary>
    /// План из <paramref name="nodeCount"/> узлов: узлы <c>wa0, wa2, ...</c>, ребра между ними.
    /// </summary>
    public static string Plan(int nodeCount, int firstSequence = 0)
    {
        var nodes = Enumerable.Range(0, nodeCount)
            .Select(index => new
            {
                nodeId = $"wa{firstSequence + (index * 2)}",
                sequenceId = firstSequence + (index * 2),
                released = true,
                actions = Array.Empty<object>(),
            })
            .ToList();

        var edges = Enumerable.Range(0, Math.Max(0, nodeCount - 1))
            .Select(index => new
            {
                edgeId = $"801-e{index}",
                sequenceId = firstSequence + (index * 2) + 1,
                released = true,
            })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            headerId = 1,
            version = "2.1.0",
            manufacturer = "Tuskrobots",
            serialNumber = Serial,
            orderId = "ORD_04331",
            orderUpdateId = 0,
            nodes,
            edges,
        });
    }

    public static RobotOrderNode Node(string orderId, int sequence, string nodeId, bool released = true, bool reached = false) =>
        new(orderId, sequence, nodeId, released, reached, 0);

    /// <summary>
    /// План из двух узлов, на последнем (<c>wa4</c>) действие <paramref name="actionId"/>:
    /// по нему проверяется закрытие заказа только после <c>FINISHED</c>.
    /// </summary>
    public static string PlanWithAction(string actionId) =>
        JsonSerializer.Serialize(new
        {
            headerId = 1,
            version = "2.1.0",
            manufacturer = "Tuskrobots",
            serialNumber = Serial,
            orderId = "ORD_04331",
            orderUpdateId = 0,
            nodes = new object[]
            {
                new
                {
                    nodeId = "wa0",
                    sequenceId = 0,
                    released = true,
                    actions = Array.Empty<object>(),
                },
                new
                {
                    nodeId = "wa4",
                    sequenceId = 4,
                    released = true,
                    actions = new object[]
                    {
                        new { actionId, actionType = "drop", blockingType = "HARD" },
                    },
                },
            },
            edges = new object[]
            {
                new { edgeId = "801-e0", sequenceId = 1, released = true },
            },
        });
}
