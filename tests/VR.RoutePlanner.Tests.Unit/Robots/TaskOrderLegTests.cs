using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Legacy;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Tasks;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Один заказ на задачу WMS, плечи как order update (spec-order-updates, критерии 1-3):
/// нумерация от базы, поза робота в первом узле, действие вил только в цели плеча.
/// </summary>
public sealed class TaskOrderBuilderTests
{
    [Fact]
    public void SequenceIdBase_ContinuesNumbering()
    {
        var (graph, first, second, a, _, _) = OrderFixtures.TwoEdgeGraph();
        var route = OrderFixtures.Route(first.EdgeId, second.EdgeId);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(
            route,
            graph,
            orderUpdateId: 1,
            robotX: a.X,
            robotY: a.Y,
            sequenceIdBase: 12,
            firstNodeIsPose: false));

        Assert.Equal([12, 14, 16], Sequences(order, "nodes"));
        Assert.Equal([13, 15], Sequences(order, "edges"));
    }

    [Fact]
    public void SequenceIdBase_WithVirtualStart_VirtualNodeTakesBase()
    {
        var (graph, first, second, a, _, _) = OrderFixtures.TwoEdgeGraph();
        var route = OrderFixtures.Route(first.EdgeId, second.EdgeId);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(
            route,
            graph,
            orderUpdateId: 1,
            robotX: a.X - 5,
            robotY: a.Y,
            sequenceIdBase: 12,
            firstNodeIsPose: false));

        var nodes = order["nodes"]!.AsArray();
        Assert.Equal(12, nodes[0]!["sequenceId"]!.GetValue<int>());
        Assert.Equal(a.X - 5, nodes[0]!["nodePosition"]!["x"]!.GetValue<double>(), 9);
        Assert.Equal(a.NodeId, nodes[1]!["nodeId"]!.GetValue<string>());
        Assert.Equal(14, nodes[1]!["sequenceId"]!.GetValue<int>());
        Assert.Equal(13, order["edges"]!.AsArray()[0]!["sequenceId"]!.GetValue<int>());
    }

    [Fact]
    public void UpdateWithPose_FirstNodeIsRobotPoseWithWideDeviation()
    {
        var (graph, first, second, a, _, _) = OrderFixtures.TwoEdgeGraph();
        var route = OrderFixtures.Route(first.EdgeId, second.EdgeId);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(
            route,
            graph,
            orderUpdateId: 1,
            firstNodeTheta: true,
            robotX: a.X + 0.2,
            robotY: a.Y - 0.1,
            robotTheta: 1.25,
            sequenceIdBase: 12,
            firstNodeIsPose: true));

        var nodes = order["nodes"]!.AsArray();
        var pose = nodes[0]!["nodePosition"]!;
        Assert.Equal(12, nodes[0]!["sequenceId"]!.GetValue<int>());
        Assert.Equal(a.X + 0.2, pose["x"]!.GetValue<double>(), 9);
        Assert.Equal(a.Y - 0.1, pose["y"]!.GetValue<double>(), 9);
        Assert.Equal(1.25, pose["theta"]!.GetValue<double>(), 9);
        Assert.Equal(VdaOrderBuilder.FirstNodeDeviationXy, pose["allowedDeviationXY"]!.GetValue<double>(), 9);
        Assert.Equal(VdaOrderBuilder.FirstNodeDeviationTheta, pose["allowedDeviationTheta"]!.GetValue<double>(), 9);

        foreach (var node in nodes.Skip(1))
        {
            Assert.Equal(VdaOrderBuilder.NodeDeviationXy, node!["nodePosition"]!["allowedDeviationXY"]!.GetValue<double>(), 9);
            Assert.Equal(VdaOrderBuilder.NodeDeviationTheta, node["nodePosition"]!["allowedDeviationTheta"]!.GetValue<double>(), 9);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("detectObject")]
    public void UpdateToWorkingNode_ForkActionOnlyInLastNode(string? terminal)
    {
        var (graph, edge, start, _) = OrderFixtures.SlotGraph("LOADING");
        var route = OrderFixtures.Route([(edge.EdgeId, RouteEdgeDirection.Forward)]);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(
            route,
            graph,
            orderUpdateId: 1,
            robotX: start.X,
            robotY: start.Y,
            targetActionType: "pick",
            terminalActionType: terminal,
            sequenceIdBase: 12,
            firstNodeIsPose: true));

        var nodes = order["nodes"]!.AsArray();
        var withActions = nodes.Where(node => node!["actions"]!.AsArray().Count > 0).ToList();
        Assert.Single(withActions);
        Assert.Same(nodes[^1], withActions[0]);

        var types = ActionTypes(nodes[^1]!);
        Assert.Contains("pick", types);
        Assert.Equal(terminal is not null, types.Contains("detectObject"));
    }

    [Fact]
    public void FirstMessage_NoActions()
    {
        // Сообщение 0 задачи действий не несет: робот только едет к узлу-якорю.
        var (graph, edge, _, _) = OrderFixtures.SlotGraph("LOADING");
        var route = OrderFixtures.Route([(edge.EdgeId, RouteEdgeDirection.Forward)]);

        var order = VdaOrderBuilder.Build(OrderFixtures.Request(route, graph));

        Assert.All(order["nodes"]!.AsArray(), node => Assert.Empty(node!["actions"]!.AsArray()));
    }

    internal static int[] Sequences(JsonObject order, string array) =>
        order[array]!.AsArray().Select(item => item!["sequenceId"]!.GetValue<int>()).ToArray();

    internal static List<string> ActionTypes(JsonNode node) =>
        node["actions"]!.AsArray().Select(action => action!["actionType"]!.GetValue<string>()).ToList();
}

/// <summary>
/// Граф задачи: старт <c>wa500</c> (0, 0) -> подбор <c>wo-5-1</c> (4, 0) -> <c>wa501</c> (4, 3)
/// -> выгрузка <c>wo-5-3</c> (8, 3). Планировщик отдает маршруты по настоящим ребрам.
/// </summary>
internal sealed class TaskOrderStand
{
    /// <summary>Отступ точки остановки у рабочего узла (длина корпуса).</summary>
    public const double StopOffset = 1.475;

    public TaskOrderStand(OrderOptions? order = null, Application.Traffic.SegmentOrderFlow? segmentFlow = null)
    {
        Start = OrderFixtures.Node("wa500", 0, 0);
        Pick = OrderFixtures.Node("wo-5-1", 4, 0, "LOADING");
        Middle = OrderFixtures.Node("wa501", 4, 3);
        Drop = OrderFixtures.Node("wo-5-3", 8, 3, "UNLOADING");
        var toPick = OrderFixtures.Edge(Start, Pick, "801-wa500-wo-5-1");
        var toMiddle = OrderFixtures.Edge(Pick, Middle, "801-wo-5-1-wa501");
        var toDrop = OrderFixtures.Edge(Middle, Drop, "801-wa501-wo-5-3");
        var graph = OrderFixtures.Graph([Start, Pick, Middle, Drop], [toPick, toMiddle, toDrop]);

        Planner.Routes[(Start.Id, Pick.Id)] = OrderFixtures.Route([(toPick.EdgeId, RouteEdgeDirection.Forward)]);
        Planner.Routes[(Pick.Id, Drop.Id)] = OrderFixtures.Route(
            [(toMiddle.EdgeId, RouteEdgeDirection.Forward), (toDrop.EdgeId, RouteEdgeDirection.Forward)]);

        var created = RobotOrderServiceTests.CreateWithTraffic(
            order: order ?? new OrderOptions(),
            graph: graph,
            composer: new VdaOrderComposer(),
            publisher: Publisher,
            planner: Planner,
            numbers: Numbers,
            segmentFlow: segmentFlow);
        Service = created.Service;
        Orders = created.Orders;
        Time = created.Time;
        States = created.States;
        Traffic = created.Traffic;
        OperatorTasks = OperatorQueueFixtures.Service(
            OperatorQueueFixtures.Relocation(graph, created.Orders, created.States, created.Service, created.Time),
            created.Service,
            created.Orders,
            created.Time);
    }

    public WarehouseNode Start { get; }

    public WarehouseNode Pick { get; }

    public WarehouseNode Middle { get; }

    public WarehouseNode Drop { get; }

    public TablePlanner Planner { get; } = new();

    public FakePublisher Publisher { get; } = new();

    public FakeNumberSource Numbers { get; } = new();

    public RobotOrderService Service { get; }

    public FakeOrderRepository Orders { get; }

    public TestTimeProvider Time { get; }

    public FakeStateReader States { get; }

    public FakeTrafficCoordinator Traffic { get; }

    public OperatorTaskService OperatorTasks { get; }

    /// <summary>State робота: узел, позиция, заказ.</summary>
    public RobotSnapshot State(
        string lastNodeId,
        double x,
        double y,
        string? orderId = null,
        int orderUpdateId = 0,
        bool driving = false,
        int? lastNodeSequenceId = null) =>
        States.Snapshots[OrderTestData.Serial] = OrderTestData.Snapshot(
            orderId,
            orderUpdateId,
            driving,
            receivedAt: Time.Now,
            lastNodeId: lastNodeId,
            lastNodeSequenceId: lastNodeSequenceId,
            positionX: x,
            positionY: y);

    /// <summary>Робот стоит в точке остановки у узла подбора, первое плечо подтверждено.</summary>
    public RobotSnapshot AtPick(string orderId, int orderUpdateId = 0, bool driving = false) =>
        State(Pick.NodeId, Pick.X - StopOffset, Pick.Y, orderId, orderUpdateId, driving, lastNodeSequenceId: 2);

    /// <summary>Первое плечо задачи: старт -> подбор, цель задачи - выгрузка. Действий нет.</summary>
    public async Task<RobotOrder> CreateFirstLegAsync()
    {
        State(Start.NodeId, Start.X, Start.Y);
        return await Service.CreateTaskOrderAsync(
            OrderFixtures.MapId,
            OrderTestData.Serial,
            Pick.NodeId,
            false,
            Drop.NodeId,
            targetActionType: null,
            CancellationToken.None);
    }

    public JsonObject Message(int index) => JsonNode.Parse(Publisher.Orders[index].Payload)!.AsObject();
}

/// <summary>
/// Сервис заказа задачи (spec-order-updates-2, критерии 1-9): сообщение 0 без действий,
/// сообщение плеча N начинается тройкой узла-якоря, плечи публикуются подряд.
/// </summary>
public sealed class TaskOrderServiceTests
{
    [Fact]
    public async Task CreateTaskOrder_PublishesOneMessageWithoutActions_KeepsFinalTarget()
    {
        var stand = new TaskOrderStand();

        var order = await stand.CreateFirstLegAsync();

        var message = stand.Message(0);
        Assert.Single(stand.Publisher.Orders);
        Assert.Equal(0, message["orderUpdateId"]!.GetValue<int>());
        Assert.Equal(order.OrderId, message["orderId"]!.GetValue<string>());
        Assert.Equal(stand.Drop.NodeId, order.TargetNodeId);
        Assert.Equal(RobotOrderStatuses.Sent, order.Status);
        Assert.Equal(1, stand.Numbers.Calls);

        // П-2: сообщение 0 задачи действий не несет, робот только едет к узлу-якорю.
        Assert.All(message["nodes"]!.AsArray(), node => Assert.Empty(node!["actions"]!.AsArray()));
        var last = message["nodes"]!.AsArray()[^1]!;
        Assert.Equal(stand.Pick.NodeId, last["nodeId"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateTaskOrder_TrafficBlocked_DoesNotReleaseRobotHold()
    {
        var stand = new TaskOrderStand();
        stand.State(stand.Start.NodeId, stand.Start.X, stand.Start.Y);
        stand.Traffic.Blocked[OrderTestData.Serial] =
            (Guid.NewGuid(), "98002", "801-tusk-forklift-1102-CZ-wa104");

        await Assert.ThrowsAsync<OrderRejectedException>(() => stand.Service.CreateTaskOrderAsync(
            OrderFixtures.MapId,
            OrderTestData.Serial,
            stand.Pick.NodeId,
            false,
            stand.Drop.NodeId,
            targetActionType: null,
            CancellationToken.None));

        // Стоянка снимается только транзакцией выдачи: при отказе чужим резервом она остается.
        Assert.Empty(stand.Traffic.Releases);
    }

    [Fact]
    public async Task CreateTaskOrder_SaveFails_DoesNotPublishToRobot()
    {
        var stand = new TaskOrderStand();
        stand.State(stand.Start.NodeId, stand.Start.X, stand.Start.Y);
        stand.Orders.SaveError = new InvalidOperationException("22001: value too long for type character varying(32)");

        await Assert.ThrowsAsync<InvalidOperationException>(() => stand.Service.CreateTaskOrderAsync(
            OrderFixtures.MapId,
            OrderTestData.Serial,
            stand.Pick.NodeId,
            false,
            stand.Drop.NodeId,
            targetActionType: null,
            CancellationToken.None));

        // Заказ не сохранен — сообщение роботу не уходит и в базе заказа нет.
        Assert.Empty(stand.Publisher.Orders);
        Assert.Empty(stand.Orders.Snapshot());
    }

    [Fact]
    public async Task AppendLeg_SaveFails_DoesNotPublishToRobot()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();
        Assert.Single(stand.Publisher.Orders);

        stand.Orders.SaveError = new InvalidOperationException("22001: value too long for type character varying(32)");

        await Assert.ThrowsAsync<InvalidOperationException>(() => stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: null,
            targetActionType: "drop",
            CancellationToken.None));

        // Плечо не записано в vrt_RobotOrder — второго сообщения роботу нет.
        Assert.Single(stand.Publisher.Orders);
        Assert.Equal(0, stand.Orders.Orders[first.OrderId].OrderUpdateId);
    }

    [Fact]
    public async Task AppendLeg_StartsWithAnchorTripleAndRoute()
    {
        // Весь план одним сообщением: чанк по умолчанию (3 узла) кончается на тройке.
        var stand = new TaskOrderStand(new OrderOptions { ReleasedNodes = 0 });
        var first = await stand.CreateFirstLegAsync();
        var firstLast = TaskOrderBuilderTests.Sequences(stand.Message(0), "nodes")[^1];
        stand.AtPick(first.OrderId);

        var updated = await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: "pick",
            targetActionType: "drop",
            CancellationToken.None);

        Assert.Equal(2, stand.Publisher.Orders.Count);
        var message = stand.Message(1);
        var nodes = message["nodes"]!.AsArray();
        var edges = message["edges"]!.AsArray();

        Assert.Equal(first.OrderId, message["orderId"]!.GetValue<string>());
        Assert.Equal(1, message["orderUpdateId"]!.GetValue<int>());

        // П-3: первый узел — узел-якорь, координаты карты (точка остановки), курса нет, 0.3/3.14.
        var anchor = nodes[0]!;
        Assert.Equal(stand.Pick.NodeId, anchor["nodeId"]!.GetValue<string>());
        Assert.Equal(firstLast, anchor["sequenceId"]!.GetValue<int>());
        Assert.Empty(anchor["actions"]!.AsArray());
        Assert.Equal(stand.Pick.X - TaskOrderStand.StopOffset, anchor["nodePosition"]!["x"]!.GetValue<double>(), 9);
        Assert.Null(anchor["nodePosition"]!["theta"]);
        Assert.Equal(0.3, anchor["nodePosition"]!["allowedDeviationXY"]!.GetValue<double>(), 9);
        Assert.Equal(3.14, anchor["nodePosition"]!["allowedDeviationTheta"]!.GetValue<double>(), 9);

        // П-2: виртуальное ребро от узла к нему же, без поворота и без ориентации.
        var virtualEdge = edges[0]!;
        Assert.Equal("VIRTUAL_START_" + stand.Pick.NodeId, virtualEdge["edgeId"]!.GetValue<string>());
        Assert.Equal(firstLast + 1, virtualEdge["sequenceId"]!.GetValue<int>());
        Assert.Equal(stand.Pick.NodeId, virtualEdge["startNodeId"]!.GetValue<string>());
        Assert.Equal(stand.Pick.NodeId, virtualEdge["endNodeId"]!.GetValue<string>());
        Assert.False(virtualEdge["rotationAllowed"]!.GetValue<bool>());
        Assert.Null(virtualEdge["orientation"]);
        Assert.Null(virtualEdge["orientationType"]);

        // Дубль узла: курс к паллете, узкие допуски, действие вил начала плеча.
        var duplicate = nodes[1]!;
        Assert.Equal(stand.Pick.NodeId, duplicate["nodeId"]!.GetValue<string>());
        Assert.Equal(firstLast + 2, duplicate["sequenceId"]!.GetValue<int>());
        Assert.Equal(0.0, duplicate["nodePosition"]!["theta"]!.GetValue<double>(), 9);
        Assert.Equal(VdaOrderBuilder.WorkingNodeActionDeviationXy, duplicate["nodePosition"]!["allowedDeviationXY"]!.GetValue<double>(), 9);
        Assert.Equal(VdaOrderBuilder.WorkingNodeActionDeviationTheta, duplicate["nodePosition"]!["allowedDeviationTheta"]!.GetValue<double>(), 9);
        Assert.Equal(["pick"], TaskOrderBuilderTests.ActionTypes(duplicate));

        // За дублем — маршрут до цели плеча с действием drop.
        Assert.Equal(stand.Drop.NodeId, nodes[^1]!["nodeId"]!.GetValue<string>());
        Assert.Contains("drop", TaskOrderBuilderTests.ActionTypes(nodes[^1]!));
        Assert.Equal(
            [firstLast, firstLast + 2, firstLast + 4, firstLast + 6],
            TaskOrderBuilderTests.Sequences(message, "nodes"));
        Assert.Equal(1, updated.OrderUpdateId);
        Assert.Equal(stand.Drop.NodeId, updated.TargetNodeId);
        Assert.Equal(1, stand.Numbers.Calls);
    }

    [Fact]
    public async Task AppendLeg_PublishesWithoutWaitingForConfirmation()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();

        // Робот еще едет и стоит в первом узле первого сообщения: подтверждения нет,
        // но плечо публикуется сразу (П-1), а маршрут строится от цели прошлого плеча (П-5).
        stand.State(stand.Start.NodeId, stand.Start.X, stand.Start.Y, first.OrderId, driving: true);

        var updated = await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: "pick",
            targetActionType: "drop",
            CancellationToken.None);

        Assert.Equal(2, stand.Publisher.Orders.Count);
        Assert.Equal(1, updated.OrderUpdateId);
        var request = stand.Planner.Requests[^1];
        Assert.Equal(stand.Pick.Id, request.FromNodeId);
        Assert.Equal(stand.Drop.Id, request.ToNodeId);
    }

    [Fact]
    public async Task AppendLeg_NoActionTypes_HasNoActions()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();
        stand.AtPick(first.OrderId);

        await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: null,
            targetActionType: null,
            CancellationToken.None);

        // hasLoad = true не делает из узла drop: тип действия задает задача, а не груз.
        Assert.All(
            stand.Message(1)["nodes"]!.AsArray(),
            node => Assert.Empty(node!["actions"]!.AsArray()));
    }

    [Fact]
    public async Task AppendLeg_RobotAlreadyInAnchor_PublishesAnchorMessageOnly()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();
        var firstLast = TaskOrderBuilderTests.Sequences(stand.Message(0), "nodes")[^1];
        stand.AtPick(first.OrderId);

        // Робот уже в узле-якоре, маршрута нет: порожнее плечо не публикуется,
        // сообщение с действием собрано по П-2.
        await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Pick.NodeId,
            hasLoad: false,
            anchorActionType: "pick",
            targetActionType: null,
            CancellationToken.None);

        var message = stand.Message(1);
        var nodes = message["nodes"]!.AsArray();
        Assert.Equal(2, nodes.Count);
        Assert.All(nodes, node => Assert.Equal(stand.Pick.NodeId, node!["nodeId"]!.GetValue<string>()));
        Assert.Empty(nodes[0]!["actions"]!.AsArray());
        Assert.Equal(["pick"], TaskOrderBuilderTests.ActionTypes(nodes[1]!));
        Assert.Equal([firstLast, firstLast + 2], TaskOrderBuilderTests.Sequences(message, "nodes"));

        var edge = Assert.Single(message["edges"]!.AsArray())!;
        Assert.Equal(firstLast + 1, edge["sequenceId"]!.GetValue<int>());
        Assert.Equal("VIRTUAL_START_" + stand.Pick.NodeId, edge["edgeId"]!.GetValue<string>());
    }

    [Fact]
    public async Task AppendLeg_NoMovementAndNoAction_NotPublished()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();
        stand.AtPick(first.OrderId);

        var order = await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Pick.NodeId,
            hasLoad: false,
            anchorActionType: null,
            targetActionType: null,
            CancellationToken.None);

        Assert.Single(stand.Publisher.Orders);
        Assert.Equal(0, order.OrderUpdateId);
    }

    [Fact]
    public async Task CheckTimeouts_UpdateNotAcceptedInTime_FailsAndReleasesTraffic()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();
        stand.Time.Now += TimeSpan.FromSeconds(5);
        stand.AtPick(first.OrderId);
        await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: "pick",
            targetActionType: "drop",
            CancellationToken.None);

        // Через 7 с робот еще не принял последнюю версию.
        stand.Time.Now += TimeSpan.FromSeconds(7);
        stand.AtPick(first.OrderId);
        Assert.Equal(0, await stand.Service.CheckTimeoutsAsync(CancellationToken.None));

        // Через 11 с orderUpdateId в state так и остался 0.
        stand.Time.Now += TimeSpan.FromSeconds(4);
        stand.AtPick(first.OrderId);
        Assert.Equal(1, await stand.Service.CheckTimeoutsAsync(CancellationToken.None));

        var order = stand.Orders.Orders[first.OrderId];
        Assert.Equal(RobotOrderStatuses.Failed, order.Status);
        Assert.Equal(RobotOrderService.ReasonUpdateNotAccepted, order.FailureReason);
        Assert.Contains(OrderTestData.Serial, stand.Traffic.Releases);
        Assert.Equal(2, stand.Publisher.Orders.Count);
        Assert.Empty(stand.Publisher.Actions);
    }

    [Fact]
    public async Task CheckTimeouts_UpdateAccepted_KeepsOrder()
    {
        var stand = new TaskOrderStand();
        var first = await stand.CreateFirstLegAsync();
        stand.Time.Now += TimeSpan.FromSeconds(5);
        stand.AtPick(first.OrderId);
        await stand.Service.AppendLegAsync(
            first.OrderId,
            stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: "pick",
            targetActionType: "drop",
            CancellationToken.None);

        stand.Time.Now += TimeSpan.FromSeconds(11);
        stand.AtPick(first.OrderId, orderUpdateId: 1, driving: true);

        Assert.Equal(0, await stand.Service.CheckTimeoutsAsync(CancellationToken.None));
        Assert.NotEqual(RobotOrderStatuses.Failed, stand.Orders.Orders[first.OrderId].Status);
    }

    [Fact]
    public async Task CreateOrder_RobotKeepsPreviousOrderId_PublishesWithoutCancelAndDelay()
    {
        var stand = new TaskOrderStand();
        var started = stand.Time.Now;
        stand.State(stand.Start.NodeId, stand.Start.X, stand.Start.Y, orderId: "ORD_00001", orderUpdateId: 3);

        var order = await stand.Service.CreateOrderAsync(
            OrderFixtures.MapId,
            OrderTestData.Serial,
            stand.Pick.NodeId,
            false,
            CancellationToken.None);

        Assert.Empty(stand.Publisher.Actions);
        Assert.Single(stand.Publisher.Orders);
        Assert.Equal(started, stand.Time.Now);
        Assert.Equal(RobotOrderStatuses.Sent, order.Status);
        Assert.Equal(stand.Pick.NodeId, order.TargetNodeId);
    }

    [Fact]
    public void EnsureTaskOrder_ForeignOrder_ThrowsAndKeepsForeignRow()
    {
        // Плечи задачи продолжаются только в собственном заказе TSK:<taskId> (О-7).
        var stand = new TaskOrderStand();
        var foreign = OrderTestData.Order("ORD_00077", RobotOrderStatuses.Executing);
        stand.Orders.Orders[foreign.OrderId] = foreign;

        var exception = Assert.Throws<OrderRejectedException>(
            () => stand.Service.EnsureTaskOrder(foreign, "TSK:T-1"));

        Assert.Equal(RobotOrderService.ReasonOrderNotOwned, exception.Reason);

        // Чужой заказ не изменяется: ни статуса, ни версии, ни плана.
        var row = Assert.Single(stand.Orders.Snapshot());
        Assert.Equal(foreign.OrderId, row.OrderId);
        Assert.Equal(RobotOrderStatuses.Executing, row.Status);
        Assert.Equal(foreign.OrderUpdateId, row.OrderUpdateId);
        Assert.Equal(foreign.PlanJson, row.PlanJson);
        Assert.Empty(stand.Publisher.Orders);
    }

    [Fact]
    public async Task CreateTaskOrder_TaskOrderIdOwnedByAnotherRobot_RejectedAndRowKept()
    {
        // Ошибка конфигурации: идентификатор задачи уже занят строкой другого робота.
        var stand = new TaskOrderStand();
        var foreign = OrderTestData.Order("TSK:T-1", RobotOrderStatuses.Executing) with
        {
            AgvSerialNumber = "11111",
        };
        stand.Orders.Orders[foreign.OrderId] = foreign;
        stand.State(stand.Start.NodeId, stand.Start.X, stand.Start.Y);

        var exception = await Assert.ThrowsAsync<OrderRejectedException>(() => stand.Service.CreateTaskOrderAsync(
            OrderFixtures.MapId,
            OrderTestData.Serial,
            stand.Pick.NodeId,
            false,
            stand.Drop.NodeId,
            targetActionType: null,
            CancellationToken.None,
            orderIdOverride: "TSK:T-1"));

        Assert.Equal(RobotOrderService.ReasonOrderNotOwned, exception.Reason);
        Assert.Equal("11111", stand.Orders.Orders["TSK:T-1"].AgvSerialNumber);
        Assert.Equal(RobotOrderStatuses.Executing, stand.Orders.Orders["TSK:T-1"].Status);
        Assert.Empty(stand.Publisher.Orders);
    }
}

/// <summary>
/// Обработчик задач WMS (spec-order-updates-2, критерий 6): задача из двух действий дает
/// один заказ, сообщение 0 без действий, второе действие уходит обновлением того же заказа
/// сразу после первого плеча, без ожидания подтверждения.
/// </summary>
public sealed class SimpleTaskWorkerLegTests
{
    [Fact]
    public async Task PublishLegs_TwoActions_OneOrderTwoMessages()
    {
        // Весь план плеча одним сообщением, чтобы проверять раскладку узлов и действий.
        var stand = new TaskOrderStand(new OrderOptions { ReleasedNodes = 0 });

        // Первое чтение state - робот в старте без заказа; дальше он уже в узле подбора
        // под детерминированным заказом задачи TSK:<taskId> (О-7).
        stand.States.Sequence.Enqueue(OrderTestData.Snapshot(
            null,
            receivedAt: stand.Time.Now,
            lastNodeId: stand.Start.NodeId,
            positionX: stand.Start.X,
            positionY: stand.Start.Y));
        stand.AtPick("TSK:T-1");
        CompletePickOnPublish(stand);
        var agvs = new FakeAgvRepository();
        var agvAtPick = agvs.Add(OrderTestData.Serial, stand.Pick.X, stand.Pick.Y, hasLoad: true);
        agvAtPick.LastNodeId = stand.Pick.NodeId;

        var worker = new SimpleTaskWorker(
            new FixedOptions<KafkaOptions>(new KafkaOptions()),
            stand.Service,
            agvs,
            stand.Orders,
            new FakeGraphRepository(OrderFixtures.TwoEdgeGraph().Graph),
            new RobotTaskQueue(new FixedOptions<TaskQueueOptions>(new TaskQueueOptions()), stand.Time),
            new RobotTaskRegistry(stand.Time),
            new RobotOperationLock(),
            stand.OperatorTasks,
            new FakeTaskEventPublisher(),
            new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options()),
            new FixedOptions<ChargingOptions>(new ChargingOptions()),
            new TaskOffsetTracker(),
            stand.Time,
            NullLogger<SimpleTaskWorker>.Instance)
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
        };
        var task = new WmsTask(
            "T-1",
            OrderFixtures.MapId,
            stand.Time.Now,
            [
                new WmsTaskAction(1, stand.Pick.NodeId, WmsTaskParser.PickUp),
                new WmsTaskAction(2, stand.Drop.NodeId, WmsTaskParser.DropOff),
            ]);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var order = await worker.PublishLegsAsync(task, OrderTestData.Serial, timeout.Token);

        // Заказ задачи детерминирован (О-7): номер счётчика не занимается.
        Assert.Equal("TSK:T-1", order.OrderId);
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Equal(2, stand.Publisher.Orders.Count);
        Assert.All(
            [stand.Message(0), stand.Message(1)],
            message => Assert.Equal(order.OrderId, message["orderId"]!.GetValue<string>()));
        Assert.Equal(0, stand.Message(0)["orderUpdateId"]!.GetValue<int>());
        Assert.Equal(1, stand.Message(1)["orderUpdateId"]!.GetValue<int>());
        Assert.Equal(1, order.OrderUpdateId);
        Assert.Equal(stand.Drop.NodeId, order.TargetNodeId);
        Assert.Single(stand.Orders.Orders);

        // Сообщение 0: действие pick уже в целевом узле первого плеча, чтобы робот выполнил
        // его сразу по прибытии и не ждал следующего обновления.
        var firstNodes = stand.Message(0)["nodes"]!.AsArray();
        var pickNode = firstNodes[^1]!;
        Assert.Equal(stand.Pick.NodeId, pickNode["nodeId"]!.GetValue<string>());
        Assert.Equal(["pick"], TaskOrderBuilderTests.ActionTypes(pickNode));

        // Сообщение 1 начинается на узле-якоре: дубликата pick на узле-якоре нет, drop в цели плеча.
        var nodes = stand.Message(1)["nodes"]!.AsArray();
        Assert.Equal(stand.Pick.NodeId, nodes[0]!["nodeId"]!.GetValue<string>());
        Assert.Empty(nodes[0]!["actions"]!.AsArray());
        Assert.Equal(stand.Pick.NodeId, nodes[1]!["nodeId"]!.GetValue<string>());
        Assert.Empty(nodes[1]!["actions"]!.AsArray());
        Assert.Equal(stand.Drop.NodeId, nodes[^1]!["nodeId"]!.GetValue<string>());
        Assert.Contains("drop", TaskOrderBuilderTests.ActionTypes(nodes[^1]!));
        Assert.Equal(
            "VIRTUAL_START_" + stand.Pick.NodeId,
            stand.Message(1)["edges"]!.AsArray()[0]!["edgeId"]!.GetValue<string>());
    }

    private sealed class EmptyAgvRepository : ILegacyAgvRepository
    {
        public Task<IReadOnlyList<LegacyAgvRecord>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LegacyAgvRecord>>([]);

        public Task<LegacyAgvRecord?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<LegacyAgvRecord?>(null);
    }

    [Fact]
    public async Task PublishLegs_FirstLegWithoutMovement_SecondLegCreatesOwnTaskOrder()
    {
        // Весь план плеча одним сообщением: продолжение видит выпущенный узел сразу.
        var stand = new TaskOrderStand(new OrderOptions { ReleasedNodes = 0 });

        // Робот уже стоит в узле подбора: первое плечо не требует движения и закрывается сразу.
        stand.State(stand.Pick.NodeId, stand.Pick.X, stand.Pick.Y);

        // Заказ другого источника, закрытый ранее: его плечо задачи не должно ни взять, ни изменить.
        var foreign = OrderTestData.Order("ORD_00001", RobotOrderStatuses.Completed) with
        {
            CreatedAt = stand.Time.Now - TimeSpan.FromMinutes(5),
        };
        stand.Orders.Orders[foreign.OrderId] = foreign;

        CompletePickOnPublish(stand);
        var worker = CreateWorker(stand);
        var task = TwoActionTask(stand);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var order = await worker.PublishLegsAsync(task, OrderTestData.Serial, timeout.Token);

        // Заказ задачи один: TSK:<taskId>, второй номер заказа не создается (О-7).
        Assert.Equal("TSK:T-1", order.OrderId);
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Equal(2, stand.Publisher.Orders.Count);
        Assert.Equal("TSK:T-1", stand.Message(0)["orderId"]!.GetValue<string>());
        Assert.Equal(0, stand.Message(0)["orderUpdateId"]!.GetValue<int>());

        // В хранилище ровно одна строка задачи, а не две (первое плечо и продолжение).
        var taskRow = Assert.Single(
            stand.Orders.Snapshot(),
            item => item.OrderId.StartsWith("TSK:", StringComparison.Ordinal));
        Assert.Equal(RobotOrderStatuses.Sent, taskRow.Status);
        Assert.Equal(stand.Drop.NodeId, taskRow.TargetNodeId);

        // Чужая строка заказа не изменяется.
        var foreignRow = stand.Orders.Orders[foreign.OrderId];
        Assert.Equal(RobotOrderStatuses.Completed, foreignRow.Status);
        Assert.Equal(foreign.OrderUpdateId, foreignRow.OrderUpdateId);
        Assert.Equal(foreign.PlanJson, foreignRow.PlanJson);
        Assert.Empty(stand.Orders.Deleted);
    }

    [Fact]
    public async Task PublishLegs_ContinuationKeepsTaskOrder_WhenForeignOrderBecomesActive()
    {
        var stand = new TaskOrderStand(new OrderOptions { ReleasedNodes = 0 });
        stand.State(stand.Start.NodeId, stand.Start.X, stand.Start.Y);

        // Между плечами у робота появляется активный заказ автопереезда: продолжение плеча
        // идет по заказу задачи, а не по «текущему активному заказу робота».
        stand.Publisher.AfterPublish = payload =>
        {
            stand.Publisher.AfterPublish = null;
            stand.Orders.Orders["ORD_00002"] = OrderTestData.Order("ORD_00002", RobotOrderStatuses.Executing);
            FinishPickAction(stand, payload);
        };

        var worker = CreateWorker(stand);
        var task = TwoActionTask(stand);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var order = await worker.PublishLegsAsync(task, OrderTestData.Serial, timeout.Token);

        Assert.Equal("TSK:T-1", order.OrderId);
        Assert.Equal(1, order.OrderUpdateId);
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Equal(2, stand.Publisher.Orders.Count);
        Assert.All(
            [stand.Message(0), stand.Message(1)],
            message => Assert.Equal("TSK:T-1", message["orderId"]!.GetValue<string>()));

        // Чужой активный заказ остался в прежнем состоянии: ни версии, ни статуса.
        var foreignRow = stand.Orders.Orders["ORD_00002"];
        Assert.Equal(RobotOrderStatuses.Executing, foreignRow.Status);
        Assert.Equal(0, foreignRow.OrderUpdateId);
        Assert.Equal("{}", foreignRow.PlanJson);
        Assert.Single(stand.Orders.Snapshot(), item => item.OrderId == "TSK:T-1");
    }

    private static WmsTask TwoActionTask(TaskOrderStand stand) => new(
        "T-1",
        OrderFixtures.MapId,
        stand.Time.Now,
        [
            new WmsTaskAction(1, stand.Pick.NodeId, WmsTaskParser.PickUp),
            new WmsTaskAction(2, stand.Drop.NodeId, WmsTaskParser.DropOff),
        ]);

    /// <summary>
    /// Отмечает действие pick из опубликованного плана как FINISHED: продолжение плеча
    /// ждет терминальный статус действия в свежем state, а не только HasLoad/LastNode.
    /// </summary>
    private static void CompletePickOnPublish(TaskOrderStand stand) =>
        stand.Publisher.AfterPublish = payload => FinishPickAction(stand, payload);

    private static void FinishPickAction(TaskOrderStand stand, string payload)
    {
        var nodes = JsonNode.Parse(payload)?["nodes"]?.AsArray();
        if (nodes is null)
        {
            return;
        }

        foreach (var node in nodes)
        {
            if (node?["actions"] is not JsonArray actions)
            {
                continue;
            }

            foreach (var action in actions)
            {
                if (!string.Equals(
                        action?["actionType"]?.GetValue<string>(),
                        "pick",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var actionId = action?["actionId"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(actionId))
                {
                    continue;
                }

                var current = stand.States.Snapshots[OrderTestData.Serial];
                var rest = (current.ActionStates ?? [])
                    .Where(item => !string.Equals(item.ActionId, actionId, StringComparison.Ordinal))
                    .ToList();
                rest.Add(new RobotActionState(actionId, "pick", "FINISHED"));
                stand.States.Snapshots[OrderTestData.Serial] = current with { ActionStates = rest };
                return;
            }
        }
    }

    private static SimpleTaskWorker CreateWorker(TaskOrderStand stand)
    {
        var agvs = new FakeAgvRepository();
        var row = agvs.Add(OrderTestData.Serial, stand.Pick.X, stand.Pick.Y, hasLoad: true);
        row.LastNodeId = stand.Pick.NodeId;

        return new SimpleTaskWorker(
            new FixedOptions<KafkaOptions>(new KafkaOptions()),
            stand.Service,
            agvs,
            stand.Orders,
            new FakeGraphRepository(OrderFixtures.TwoEdgeGraph().Graph),
            new RobotTaskQueue(new FixedOptions<TaskQueueOptions>(new TaskQueueOptions()), stand.Time),
            new RobotTaskRegistry(stand.Time),
            new RobotOperationLock(),
            stand.OperatorTasks,
            new FakeTaskEventPublisher(),
            new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options()),
            new FixedOptions<ChargingOptions>(new ChargingOptions()),
            new TaskOffsetTracker(),
            stand.Time,
            NullLogger<SimpleTaskWorker>.Instance)
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
        };
    }
}
