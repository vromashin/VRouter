using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Очередь задач в обработчике WMS (О-6, О-12, критерий 9): пока задача исполняется,
/// следующие ставятся в очередь, а выдача идет по приоритету; снятые по таймауту задачи
/// публикуются как <c>Failed</c> с причиной <c>QUEUE_TIMEOUT</c>.
/// </summary>
public sealed class SimpleTaskWorkerQueueTests
{
    [Fact]
    public async Task Dispatch_WhileTaskRuns_NextTasksQueuedInPriorityOrder()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-A", priority: 0), cts.Token);

        // Диспетчер забирает задачу и запускает исполнение в фоне: цикл заказа не ждет.
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        // Пока T-A исполняется, приходят следующие: чтение их не ждет (критерий 9).
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-B", priority: 5), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-C", priority: 1), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-D", highest: true), cts.Token);

        Assert.Equal(3, stand.Queue.Count);
        Assert.Equal(
            ["wms:T-D", "wms:T-C", "wms:T-B"],
            stand.Queue.Snapshot(stand.Time.Now).Select(item => item.Key));
        Assert.Equal(
            ["T-D", "T-C", "T-B"],
            stand.Queue.Snapshot(stand.Time.Now)
                .Select(item => Assert.IsType<WmsTask>(item.Payload).TaskId));

        // Свободного робота нет: единственный занят задачей T-A, очередь не разбирается.
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(3, stand.Queue.Count);

        // Освобождаем робота: заказ закрыт, задача дописывает событие Finished.
        var order = Assert.Single(stand.Orders.Snapshot());
        await stand.Orders.SaveAsync(order with { Status = RobotOrderStatuses.Completed }, cts.Token);

        await WaitAsync(() => stand.Events.Payloads.Any(payload =>
            payload.Contains("\"Finished\"", StringComparison.Ordinal)
            && payload.Contains("T-A", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PurgeExpired_RemovesTaskAndPublishesFailedQueueTimeout()
    {
        var stand = new WorkerStand(new TaskQueueOptions { MaxWaitMinutes = 1 });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1"), cts.Token);
        stand.Time.Now += TimeSpan.FromMinutes(2);

        await stand.Worker.PurgeExpiredAsync(cts.Token);

        Assert.Equal(0, stand.Queue.Count);
        var failed = Assert.Single(stand.Events.Payloads);
        using var document = JsonDocument.Parse(failed);
        Assert.Equal("T-1", document.RootElement.GetProperty("TaskId").GetString());
        Assert.Equal("Failed", document.RootElement.GetProperty("Status").GetString());
        Assert.Equal(RobotTaskQueue.CodeQueueTimeout, document.RootElement.GetProperty("Reason").GetString());
    }

    [Fact]
    public async Task Dispatch_SeveralActions_TakesNearestEmptyRobot()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 98002 ближе к узлу подбора, но везет груз; 98003 порожний и дальше.
        stand.Agvs.Rows.Clear();
        stand.Agvs.Add("98002", 3.9, 0, hasLoad: true);
        stand.Agvs.Add("98003", 0, 0);
        stand.States.Snapshots["98003"] = stand.Snapshot("98003");

        await stand.Worker.EnqueueTaskAsync(
            TaskPayload("T-2", locations: [WorkerStand.PickNodeId, WorkerStand.DropNodeId]),
            cts.Token);

        var running = stand.Worker.DispatchOnceAsync(cts.Token);
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        var order = Assert.Single(stand.Orders.Snapshot());
        Assert.Equal("98003", order.AgvSerialNumber);
        Assert.True(await running);

        // Дальше проверять нечего: исполнение в фоне снимается остановкой диспетчера.
        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Dispatch_NoFreeRobot_LeavesTaskInQueue()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Робот занят активным заказом: задача не снимается с очереди (О-12).
        stand.Orders.Orders["ORD_09999"] = OrderTestData.Order(
            orderId: "ORD_09999",
            status: RobotOrderStatuses.Executing);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-3"), cts.Token);

        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Single(stand.Orders.Orders.Values);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5);
        }

        Assert.Fail("Условие не выполнено за 10 секунд");
    }

    /// <summary>Сообщение задачи WMS: действия подбора и выгрузки.</summary>
    [Fact]
    public async Task Execute_StuckRecoveryReplacesOrder_WatcherSwitchesAndPublishesFinished()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-REC"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        var oldOrder = Assert.Single(stand.Orders.Snapshot());
        var serial = oldOrder.AgvSerialNumber;
        var stuck = stand.Snapshot(serial) with
        {
            OrderId = oldOrder.OrderId,
            OrderUpdateId = 0,
            Driving = true,
            LastNodeId = stand.Start.NodeId,
            LastNodeSequenceId = 0,
            PositionX = stand.Start.X + 0.2,
            PositionY = stand.Start.Y,
            ReceivedAt = stand.Time.Now,
        };
        stand.States.Snapshots[serial] = stuck;
        await stand.Service.ApplyStateAsync(stuck, cts.Token);

        // Второй замер через окно застревания запускает recovery: cancelOrder старого заказа.
        stand.Time.Now += TimeSpan.FromSeconds(6);
        var second = stuck with { ReceivedAt = stand.Time.Now };
        stand.States.Snapshots[serial] = second;
        await stand.Service.ApplyStateAsync(second, cts.Token);
        Assert.Equal(RobotOrderStatuses.Cancelled, stand.Orders.Orders[oldOrder.OrderId].Status);

        // Спокойное состояние: recovery публикует новый ORD_ заказ и связывает его со старым.
        var calm = stand.Snapshot(serial) with
        {
            OrderId = oldOrder.OrderId,
            Driving = false,
            LastNodeId = stand.Start.NodeId,
            LastNodeSequenceId = 0,
            PositionX = stand.Start.X,
            PositionY = stand.Start.Y,
            ReceivedAt = stand.Time.Now,
        };
        stand.States.Snapshots[serial] = calm;
        await stand.Service.ApplyStateAsync(calm, cts.Token);

        var newOrderId = stand.Service.GetReplacementOrderId(oldOrder.OrderId);
        Assert.NotNull(newOrderId);
        Assert.NotEqual(oldOrder.OrderId, newOrderId);
        var newOrder = await stand.Orders.GetAsync(newOrderId!, cts.Token);
        Assert.NotNull(newOrder);
        await stand.Orders.SaveAsync(
            newOrder! with { Status = RobotOrderStatuses.Completed, CompletedAt = stand.Time.Now },
            cts.Token);

        await WaitAsync(() => stand.Events.Payloads.Any(payload =>
            payload.Contains("\"Finished\"", StringComparison.Ordinal)
            && payload.Contains("T-REC", StringComparison.Ordinal)));

        Assert.DoesNotContain(stand.Events.Payloads, payload =>
            payload.Contains("\"Failed\"", StringComparison.Ordinal)
            || payload.Contains("\"Cancelled\"", StringComparison.Ordinal));
    }

    private static string TaskPayload(
        string taskId,
        int? priority = null,
        bool highest = false,
        params string[] locations)
    {
        var items = (locations.Length == 0 ? [WorkerStand.PickNodeId] : locations)
            .Select((location, index) => new Dictionary<string, object>
            {
                ["actionOrder"] = index + 1,
                ["location"] = location,
                ["actionType"] = index == 0 ? WmsTaskParser.PickUp : WmsTaskParser.DropOff,
            })
            .ToList();

        var body = new Dictionary<string, object>
        {
            ["taskId"] = taskId,
            ["areaWmsId"] = OrderFixtures.MapId,
            ["actions"] = items,
        };

        if (priority is not null)
        {
            body["priority"] = priority.Value;
        }

        if (highest)
        {
            body["isHighestPriority"] = true;
        }

        return JsonSerializer.Serialize(body);
    }
}

/// <summary>
/// Стенд обработчика: граф <c>wa500</c> (0, 0) → подбор <c>wa501</c> (4, 0) → выгрузка
/// <c>wa502</c> (8, 0), робот <c>98001</c> на связи и свободен в начале карты.
/// </summary>
internal sealed class WorkerStand
{
    public const string PickNodeId = "wa501";
    public const string DropNodeId = "wa502";

    /// <summary>Узел <c>CHARGING</c> стенда: робот на нем считается заряжающимся (О-14).</summary>
    public const string ChargingNodeId = "ch1";

    /// <summary>Узел <c>PARKING</c> стенда (О-14).</summary>
    public const string ParkingNodeId = "pk1";

    public WorkerStand(
        TaskQueueOptions? queueOptions = null,
        ChargingOptions? chargingOptions = null,
        KafkaOptions? kafkaOptions = null)
    {
        Charging = chargingOptions ?? new ChargingOptions();
        Start = OrderFixtures.Node("wa500", 0, 0);
        Pick = OrderFixtures.Node(PickNodeId, 4, 0, "WORKING");
        Drop = OrderFixtures.Node(DropNodeId, 8, 0, "WORKING");
        ChargingNode = OrderFixtures.Node(ChargingNodeId, 12, 0, RelocationNodeTypes.Charging);
        ParkingNode = OrderFixtures.Node(ParkingNodeId, 14, 0, RelocationNodeTypes.Parking);
        var toPick = OrderFixtures.Edge(Start, Pick, "801-wa500-wa501");
        var toDrop = OrderFixtures.Edge(Pick, Drop, "801-wa501-wa502");

        // Выезд с парковки и со станции на узел подбора: робот в этих узлах тоже получает задачи,
        // и маршрут к первому действию должен существовать (О-14).
        var fromParking = OrderFixtures.Edge(ParkingNode, Pick, "801-pk1-wa501");
        var fromCharging = OrderFixtures.Edge(ChargingNode, Pick, "801-ch1-wa501");
        Graph = OrderFixtures.Graph(
            [Start, Pick, Drop, ChargingNode, ParkingNode],
            [toPick, toDrop, fromParking, fromCharging]);

        Planner.Routes[(Start.Id, Pick.Id)] = OrderFixtures.Route([(toPick.EdgeId, RouteEdgeDirection.Forward)]);
        Planner.Routes[(Start.Id, Drop.Id)] = OrderFixtures.Route(
            [(toPick.EdgeId, RouteEdgeDirection.Forward), (toDrop.EdgeId, RouteEdgeDirection.Forward)]);
        Planner.Routes[(Pick.Id, Drop.Id)] = OrderFixtures.Route([(toDrop.EdgeId, RouteEdgeDirection.Forward)]);
        Planner.Routes[(ParkingNode.Id, Pick.Id)] = OrderFixtures.Route([(fromParking.EdgeId, RouteEdgeDirection.Forward)]);
        Planner.Routes[(ChargingNode.Id, Pick.Id)] = OrderFixtures.Route([(fromCharging.EdgeId, RouteEdgeDirection.Forward)]);

        var created = RobotOrderServiceTests.CreateWithTraffic(
            order: new OrderOptions { ReleasedNodes = 0 },
            graph: Graph,
            composer: new VdaOrderComposer(),
            publisher: Publisher,
            planner: Planner,
            numbers: Numbers);

        Orders = created.Orders;
        Time = created.Time;
        States = created.States;
        Service = created.Service;
        Traffic = created.Traffic;
        States.Snapshots[OrderTestData.Serial] = Snapshot(OrderTestData.Serial);

        Agvs = new FakeAgvRepository();
        Agvs.Add(OrderTestData.Serial, Start.X, Start.Y);
        Events = new FakeTaskEventPublisher();
        Queue = new RobotTaskQueue(new FixedOptions<TaskQueueOptions>(queueOptions ?? new TaskQueueOptions()), Time);
        Registry = new RobotTaskRegistry(Time);

        // Офсеты задач общие: читатель задач и обработчик отмены делят один экземпляр.
        Offsets = new TaskOffsetTracker();
        RobotLock = new RobotOperationLock();
        OperatorTasks = OperatorQueueFixtures.Service(
            OperatorQueueFixtures.Relocation(Graph, Orders, States, created.Service, Time),
            created.Service,
            Orders,
            Time,
            Queue);
        Worker = new SimpleTaskWorker(
            new FixedOptions<KafkaOptions>(kafkaOptions ?? new KafkaOptions()),
            created.Service,
            Agvs,
            Orders,
            new FakeGraphRepository(Graph),
            Queue,
            Registry,
            RobotLock,
            OperatorTasks,
            Events,
            new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options()),
            new FixedOptions<ChargingOptions>(Charging),
            Offsets,
            Time,
            Log)
        {
            PollInterval = TimeSpan.FromMilliseconds(5),
            BusyDelay = TimeSpan.FromMilliseconds(5),
            IdleDelay = TimeSpan.FromMilliseconds(5),
            StatePollInterval = TimeSpan.FromMilliseconds(5),
            RobotBusyWait = TimeSpan.FromMilliseconds(500),
            Committer = Committer,
        };
    }

    public WarehouseNode Start { get; }

    public WarehouseNode Pick { get; }

    public WarehouseNode Drop { get; }

    /// <summary>Узел <c>CHARGING</c> стенда (О-14).</summary>
    public WarehouseNode ChargingNode { get; }

    /// <summary>Узел <c>PARKING</c> стенда (О-14).</summary>
    public WarehouseNode ParkingNode { get; }

    /// <summary>Параметры <c>Routing:Charging</c> стенда.</summary>
    public ChargingOptions Charging { get; }

    public WarehouseGraph Graph { get; }

    public TablePlanner Planner { get; } = new();

    public FakePublisher Publisher { get; } = new();

    public FakeNumberSource Numbers { get; } = new();

    public FakeOrderRepository Orders { get; }

    public TestTimeProvider Time { get; }

    public FakeStateReader States { get; }

    public FakeAgvRepository Agvs { get; }

    public FakeTaskEventPublisher Events { get; }

    /// <summary>Подтверждение офсетов задач: запоминает коммиты вместо Kafka.</summary>
    public FakeOffsetCommitter Committer { get; } = new();

    public RobotTaskQueue Queue { get; }

    public RobotTaskRegistry Registry { get; }

    /// <summary>Офсеты задач: общий экземпляр читателя задач и обработчика отмены.</summary>
    public TaskOffsetTracker Offsets { get; }

    /// <summary>Блокировка робота: общая для диспетчера задач и автопереездов.</summary>
    public IRobotOperationLock RobotLock { get; }
    public RobotOrderService Service { get; }

    /// <summary>Подставной трафик: позволяет отказать конкретному роботу в резерве.</summary>
    public FakeTrafficCoordinator Traffic { get; }

    /// <summary>Журнал обработчика: по нему проверяются причины отказов.</summary>
    public RecordingLogger<SimpleTaskWorker> Log { get; } = new();

    public OperatorTaskService OperatorTasks { get; }

    public SimpleTaskWorker Worker { get; }

    /// <summary>Состояние робота в начале карты без заказа.</summary>
    public RobotSnapshot Snapshot(string serialNumber) =>
        OrderTestData.Snapshot(
            null,
            receivedAt: Time.Now,
            lastNodeId: Start.NodeId,
            positionX: Start.X,
            positionY: Start.Y) with
        {
            SerialNumber = serialNumber,
        };
}
