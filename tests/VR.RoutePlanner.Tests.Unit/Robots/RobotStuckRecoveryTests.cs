using System.Text.Json;
using Microsoft.Extensions.Logging;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Восстановление застрявшего на ребре робота: обнаружение по неподвижной позиции при
/// <c>driving=true</c>, отмена старого заказа через <c>cancelOrder</c>, ожидание спокойного
/// состояния и публикация нового заказа от ближайшего узла к цели исходного заказа.
/// </summary>
public sealed class RobotStuckRecoveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private const string OldOrderId = "ORD_04331";
    private const string NewOrderId = "ORD_04400";

    [Fact]
    public async Task Stuck_StaticPositionWithDrivingAndOrder_SendsCancelOrderInsteadOfRotate()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(), Now);
        Assert.Empty(harness.Publisher.Actions);

        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(4));
        Assert.Empty(harness.Publisher.Actions);

        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        var published = Assert.Single(harness.Publisher.Actions);
        Assert.Equal(OrderTestData.Serial, published.Serial);
        Assert.DoesNotContain("rotate", published.Payload, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(published.Payload);
        var action = Assert.Single(document.RootElement.GetProperty("actions").EnumerateArray());
        Assert.Equal("cancelOrder", action.GetProperty("actionType").GetString());
        Assert.False(string.IsNullOrWhiteSpace(action.GetProperty("actionId").GetString()));

        Assert.Equal(RobotOrderStatuses.Cancelled, harness.Orders.Orders[OldOrderId].Status);
        Assert.Empty(harness.Publisher.Orders);
        Assert.Equal(1, harness.Service.StuckDetectedCount);
        Assert.Equal(1, harness.Service.StuckCancelsSentCount);
        Assert.Equal(0, harness.Service.StuckRecoveredCount);
        Assert.Equal(0, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Contains(
            harness.Logger.Warnings,
            warning => warning.Contains("застрял", StringComparison.Ordinal)
                && warning.Contains("cancelOrder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stuck_MovingRobot_DoesNotTrigger()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(x: 9.4, y: 0), Now);
        await harness.ApplyAsync(Snapshot(x: 9.8, y: 0), Now.AddSeconds(5));

        Assert.Empty(harness.Publisher.Actions);
        Assert.Empty(harness.Publisher.Orders);
        Assert.Empty(harness.Logger.Warnings);
    }

    [Fact]
    public async Task Stuck_DrivingFalse_DoesNotTrigger()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(driving: false), Now);
        await harness.ApplyAsync(Snapshot(driving: false), Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Actions);
    }

    [Fact]
    public async Task Stuck_NoActiveOrder_DoesNotTrigger()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(orderId: null), Now);
        await harness.ApplyAsync(Snapshot(orderId: null), Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Actions);
    }

    [Fact]
    public async Task Stuck_RobotErrors_DoesNotTrigger()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(errors: ["E|ошибка привода"]), Now);
        await harness.ApplyAsync(Snapshot(errors: ["E|ошибка привода"]), Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Actions);
    }

    [Theory]
    [InlineData("RUNNING")]
    [InlineData("INITIALIZING")]
    [InlineData("WAITING")]
    public async Task Stuck_ActiveAction_DoesNotTrigger(string status)
    {
        var harness = Create();
        var snapshot = Snapshot(actions: [new RobotActionState("act-1", "pick", status)]);

        await harness.ApplyAsync(snapshot, Now);
        await harness.ApplyAsync(snapshot, Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Actions);
    }

    [Fact]
    public async Task Recovery_WaitsForCalmStateBeforePublishingNewOrder()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        Assert.Single(harness.Publisher.Actions);

        // Старый заказ отменен, но робот еще движется или держит orderId: публиковать рано.
        await harness.ApplyAsync(Snapshot(driving: true), Now.AddSeconds(6));
        Assert.Empty(harness.Publisher.Orders);
        await harness.ApplyAsync(Snapshot(driving: false), Now.AddSeconds(7));
        Assert.Single(harness.Publisher.Orders);
        Assert.Single(harness.Publisher.Actions);
        Assert.Equal(NewOrderId, harness.LastPublishedOrderId());
        Assert.Equal(RobotOrderStatuses.Sent, harness.Orders.Orders[NewOrderId].Status);
        Assert.Equal(RobotOrderStatuses.Cancelled, harness.Orders.Orders[OldOrderId].Status);
    }

    [Fact]
    public async Task Recovery_PublishesRouteFromNearestNodeToTargetWithSavedForkAction()
    {
        var harness = Create(targetAction: "drop");

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));

        var plannerRequest = Assert.Single(harness.Planner.Requests);
        Assert.Equal(harness.Node("wa2").Id, plannerRequest.FromNodeId);
        Assert.Equal(harness.Node("wa4").Id, plannerRequest.ToNodeId);
        Assert.True(plannerRequest.HasLoad);

        var composerRequest = Assert.Single(harness.Composer.Requests);
        Assert.Equal(NewOrderId, composerRequest.OrderId);
        Assert.Equal("drop", composerRequest.TargetActionType);
        Assert.Null(composerRequest.TargetNodeActionType);
        Assert.Equal("detectObject", composerRequest.TerminalActionType);
        Assert.True(composerRequest.VirtualStartRecovery);
        Assert.False(composerRequest.FirstNodeIsPose);
        Assert.Equal(9.4, composerRequest.RobotX);
        Assert.Equal(0, composerRequest.RobotY);

        Assert.Equal(NewOrderId, harness.LastPublishedOrderId());
        Assert.Equal("wa4", harness.Orders.Orders[NewOrderId].TargetNodeId);
        Assert.Equal(1, harness.Service.StuckRecoveredCount);
        Assert.Single(harness.Traffic.Reservations);
        Assert.Contains(OrderTestData.Serial, harness.Traffic.Releases);
        Assert.Empty(harness.Traffic.Holds);
    }

    [Fact]
    public async Task Recovery_PreservesChargingTargetNodeAction()
    {
        var harness = Create(targetNodeAction: "startCharging");

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));

        var composerRequest = Assert.Single(harness.Composer.Requests);
        Assert.Null(composerRequest.TargetActionType);
        Assert.Null(composerRequest.TerminalActionType);
        Assert.True(composerRequest.VirtualStartRecovery);
        Assert.Equal("startCharging", composerRequest.TargetNodeActionType);
        Assert.Equal("SOFT", composerRequest.TargetNodeActionBlockingType);
        Assert.NotNull(composerRequest.TargetNodeActionParameters);
        Assert.Equal("CHG-1", composerRequest.TargetNodeActionParameters!["chg_id"]);
        Assert.Equal(21.2, composerRequest.TargetNodeActionParameters["chargerX"]);
        Assert.False(harness.Planner.Requests.Single().HasLoad);
    }

    [Fact]
    public async Task Recovery_AmbiguousPosition_EscalatesWithoutCancelOrPublication()
    {
        var harness = Create();

        // Позиция далеко от всех узлов: допуск 0.75 м не выполняется.
        await harness.ApplyAsync(Snapshot(x: 5, y: 1), Now);
        await harness.ApplyAsync(Snapshot(x: 5, y: 1), Now.AddSeconds(5));

        Assert.Empty(harness.Publisher.Actions);
        Assert.Empty(harness.Publisher.Orders);
        Assert.Equal(RobotOrderStatuses.Executing, harness.Orders.Orders[OldOrderId].Status);
        Assert.Equal(0, harness.Service.StuckCancelsSentCount);
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("фактический узел не определен", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recovery_ReservationFailure_DoesNotPublishAndHoldsActualNode()
    {
        var harness = Create(configureTraffic: traffic => traffic.Blocked[OrderTestData.Serial] =
            (Guid.NewGuid(), "98002", "res-1"));

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Orders);
        Assert.False(harness.Orders.Orders.ContainsKey(NewOrderId));
        Assert.Equal(RobotOrderStatuses.Cancelled, harness.Orders.Orders[OldOrderId].Status);
        Assert.Equal("wa2", harness.Traffic.Holds[OrderTestData.Serial]);
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("новый заказ отклонен", StringComparison.Ordinal));

        // Повторное спокойное состояние не запускает бесконечную публикацию.
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(7));
        Assert.Empty(harness.Publisher.Orders);
        Assert.Equal("wa2", harness.Traffic.Holds[OrderTestData.Serial]);
    }

    [Fact]
    public async Task Recovery_PlanFailure_DoesNotPublishAndHoldsActualNode()
    {
        var harness = Create(planner: new NoRoutePlanner());

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Orders);
        Assert.Equal("wa2", harness.Traffic.Holds[OrderTestData.Serial]);
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
    }

    [Fact]
    public async Task Recovery_CalmTimeout_EscalatesWithoutPublication()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        Assert.Single(harness.Publisher.Actions);

        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(21));
        Assert.Empty(harness.Publisher.Orders);
        Assert.Single(harness.Publisher.Actions);
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("не пришло спокойное состояние", StringComparison.Ordinal));

        // После эскалации восстановление снято: спокойное состояние новый заказ не публикует.
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(22));
        Assert.Empty(harness.Publisher.Orders);
    }

    [Fact]
    public async Task Recovery_PublishedJsonHasVirtualRecoveryNodeShiftedRouteAndTargetAction()
    {
        var nodes = new[]
        {
            OrderFixtures.Node("wa0", 0, 0),
            OrderFixtures.Node("wa2", 10, 0),
            OrderFixtures.Node("wa4", 20, 0, "WORKING"),
        };
        var edge = OrderFixtures.Edge(nodes[1], nodes[2], "801-e1");
        var graph = OrderFixtures.Graph(nodes, [edge]);
        var orders = new FakeOrderRepository();
        orders.Orders[OldOrderId] = OrderTestData.Order(
            orderId: OldOrderId,
            status: RobotOrderStatuses.Executing,
            sentAt: Now,
            acceptedAt: Now,
            planJson: Plan("drop", null),
            targetNodeId: "wa4") with
        {
            CreatedAt = Now.AddMinutes(-5),
        };

        var time = new TestTimeProvider(Now);
        var publisher = new FakePublisher();
        var logger = new RecordingLogger<RobotOrderService>();
        var traffic = new FakeTrafficCoordinator();
        var options = PlanningFixtures.Options();
        options.Order = new OrderOptions { ReleasedNodes = 0, TerminalActionType = "detectObject" };
        var service = new RobotOrderService(
            new SingleEdgePlanner(edge.EdgeId, nodes[1].Id, nodes[2].Id),
            new VdaOrderComposer(),
            new HeaderIds(),
            new FakeGraphRepository(graph),
            new FakeNumberSource { Next = 4400 },
            publisher,
            orders,
            new FakeStateReader(),
            new FixedOptions<RoutePlannerOptions>(options),
            time,
            logger,
            traffic);

        time.Now = Now;
        await service.ApplyStateAsync(Snapshot(), CancellationToken.None);
        time.Now = Now.AddSeconds(5);
        await service.ApplyStateAsync(Snapshot(), CancellationToken.None);
        time.Now = Now.AddSeconds(6);
        await service.ApplyStateAsync(CalmSnapshot(), CancellationToken.None);

        var payload = Assert.Single(publisher.Orders).Payload;
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        Assert.Equal(NewOrderId, root.GetProperty("orderId").GetString());
        Assert.Equal(0, root.GetProperty("orderUpdateId").GetInt32());

        var publishedNodes = root.GetProperty("nodes").EnumerateArray().ToList();
        var publishedEdges = root.GetProperty("edges").EnumerateArray().ToList();
        Assert.Equal(3, publishedNodes.Count);
        Assert.Equal(2, publishedEdges.Count);

        var virtualNode = publishedNodes[0];
        Assert.Equal("VIRTUAL_START_RECOVER_wa2", virtualNode.GetProperty("nodeId").GetString());
        Assert.Equal(0, virtualNode.GetProperty("sequenceId").GetInt32());
        Assert.True(virtualNode.GetProperty("released").GetBoolean());
        Assert.Empty(virtualNode.GetProperty("actions").EnumerateArray());
        var position = virtualNode.GetProperty("nodePosition");
        Assert.Equal(9.4, position.GetProperty("x").GetDouble(), 9);
        Assert.Equal(0.0, position.GetProperty("y").GetDouble(), 9);
        Assert.Equal(0.0, position.GetProperty("theta").GetDouble(), 9);
        Assert.Equal(0.05, position.GetProperty("allowedDeviationXY").GetDouble(), 9);
        Assert.Equal(0.05, position.GetProperty("allowedDeviationTheta").GetDouble(), 9);
        Assert.Equal("801", position.GetProperty("mapId").GetString());

        var virtualEdge = publishedEdges[0];
        Assert.Equal("VIRTUAL_START_RECOVER_wa2", virtualEdge.GetProperty("edgeId").GetString());
        Assert.Equal(1, virtualEdge.GetProperty("sequenceId").GetInt32());
        Assert.True(virtualEdge.GetProperty("released").GetBoolean());
        Assert.Equal("VIRTUAL_START_RECOVER_wa2", virtualEdge.GetProperty("startNodeId").GetString());
        Assert.Equal("wa2", virtualEdge.GetProperty("endNodeId").GetString());
        Assert.False(virtualEdge.TryGetProperty("trajectory", out _));

        Assert.Equal("wa2", publishedNodes[1].GetProperty("nodeId").GetString());
        Assert.Equal(2, publishedNodes[1].GetProperty("sequenceId").GetInt32());
        Assert.Equal("wa4", publishedNodes[2].GetProperty("nodeId").GetString());
        Assert.Equal(4, publishedNodes[2].GetProperty("sequenceId").GetInt32());
        Assert.Equal("801-e1", publishedEdges[1].GetProperty("edgeId").GetString());
        Assert.Equal(3, publishedEdges[1].GetProperty("sequenceId").GetInt32());
        Assert.Equal("wa2", publishedEdges[1].GetProperty("startNodeId").GetString());
        Assert.Equal("wa4", publishedEdges[1].GetProperty("endNodeId").GetString());

        var targetActions = publishedNodes[2].GetProperty("actions").EnumerateArray()
            .Select(action => action.GetProperty("actionType").GetString())
            .ToList();
        Assert.Equal(["drop", "detectObject"], targetActions);

        // Прогресс и продолжения читают сохраненный PlanJson: виртуальный узел и сдвиг номеров там же.
        using var plan = JsonDocument.Parse(orders.Orders[NewOrderId].PlanJson!);
        Assert.Equal(
            ["VIRTUAL_START_RECOVER_wa2", "wa2", "wa4"],
            plan.RootElement.GetProperty("nodes").EnumerateArray()
                .Select(node => node.GetProperty("nodeId").GetString()));
        Assert.Equal(
            [0, 2, 4],
            plan.RootElement.GetProperty("nodes").EnumerateArray()
                .Select(node => node.GetProperty("sequenceId").GetInt32()));
        Assert.Equal(1, service.StuckRecoveredCount);
        Assert.Empty(traffic.Holds);
    }

    [Fact]
    public async Task Recovery_MapMismatchInCalmState_EscalatesWithoutPublication()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot() with { MapId = "999" }, Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Orders);
        Assert.False(harness.Orders.Orders.ContainsKey(NewOrderId));
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("карта робота 999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recovery_NonFiniteRobotPosition_EscalatesWithoutPublication()
    {
        var harness = Create();

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot() with { PositionX = double.NaN }, Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Orders);
        Assert.False(harness.Orders.Orders.ContainsKey(NewOrderId));
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("поза робота в спокойном state неизвестна", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recovery_AttemptsLimitedToThree_ThenEscalates()
    {
        var harness = Create();

        // Попытка 1: застревание на ORD_04331 -> cancelOrder -> новый заказ ORD_04400.
        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        Assert.Single(harness.Publisher.Actions);
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));
        Assert.Single(harness.Publisher.Orders);

        // Застревание уже на новом заказе ORD_04400 -> попытка 2 -> ORD_04401.
        await harness.ApplyAsync(Snapshot(orderId: NewOrderId), Now.AddSeconds(7));
        await harness.ApplyAsync(Snapshot(orderId: NewOrderId), Now.AddSeconds(12));
        Assert.Equal(2, harness.Publisher.Actions.Count);
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(13));
        Assert.Equal(2, harness.Publisher.Orders.Count);

        // Застревание на ORD_04401 -> попытка 3 -> ORD_04402.
        await harness.ApplyAsync(Snapshot(orderId: "ORD_04401"), Now.AddSeconds(14));
        await harness.ApplyAsync(Snapshot(orderId: "ORD_04401"), Now.AddSeconds(19));
        Assert.Equal(3, harness.Publisher.Actions.Count);
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(20));
        Assert.Equal(3, harness.Publisher.Orders.Count);

        // Застревание на ORD_04402: лимит 3 исчерпан, cancelOrder и публикации нет.
        await harness.ApplyAsync(Snapshot(orderId: "ORD_04402"), Now.AddSeconds(21));
        await harness.ApplyAsync(Snapshot(orderId: "ORD_04402"), Now.AddSeconds(26));
        Assert.Equal(3, harness.Publisher.Actions.Count);
        Assert.Equal(3, harness.Publisher.Orders.Count);
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Equal(3, harness.Service.StuckCancelsSentCount);
        Assert.Equal(3, harness.Service.StuckRecoveredCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("лимит попыток", StringComparison.Ordinal));
        Assert.All(harness.Publisher.Actions, action =>
            Assert.DoesNotContain("rotate", action.Payload, StringComparison.Ordinal));

        // Дальнейшие state не дают бесконечных повторов.
        await harness.ApplyAsync(Snapshot(orderId: "ORD_04402"), Now.AddSeconds(31));
        Assert.Equal(3, harness.Publisher.Actions.Count);
        Assert.Equal(3, harness.Publisher.Orders.Count);
    }

    [Fact]
    public async Task Recovery_StuckBeforePickOnMultiLeg_WalksToPickNodeWithPickActionNotFinalDrop()
    {
        var harness = Create(planJson: MultiLegPlan(withDrop: false));

        // Застрял на пути к pick: конечная цель заказа wa4 (drop), но текущее плечо ведет в wa2.
        await harness.ApplyAsync(Snapshot(x: 0.4), Now);
        await harness.ApplyAsync(Snapshot(x: 0.4), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(x: 0.4, lastNodeId: "wa0", lastNodeSequenceId: 0), Now.AddSeconds(6));

        var request = Assert.Single(harness.Composer.Requests);
        Assert.Equal("pick", request.TargetActionType);
        Assert.Null(request.TerminalActionType);
        var planned = Assert.Single(harness.Planner.Requests);
        Assert.Equal(harness.Node("wa2").Id, planned.ToNodeId);
        var recovered = harness.Orders.Orders[NewOrderId];
        Assert.Equal("wa4", recovered.TargetNodeId);
        Assert.Equal(RobotOrderStatuses.Cancelled, harness.Orders.Orders[OldOrderId].Status);
        Assert.Equal(1, harness.Service.StuckRecoveredCount);
    }

    [Fact]
    public async Task Recovery_StuckAfterPickOnMultiLeg_WalksToDropNodeWithDropAction()
    {
        var harness = Create(planJson: MultiLegPlan(withDrop: true));
        var finishedPick = new RobotActionState("act-pick", "pick", "FINISHED");

        await harness.ApplyAsync(Snapshot(actions: [finishedPick]), Now);
        await harness.ApplyAsync(Snapshot(actions: [finishedPick]), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));

        var request = Assert.Single(harness.Composer.Requests);
        Assert.Equal("drop", request.TargetActionType);
        var planned = Assert.Single(harness.Planner.Requests);
        Assert.Equal(harness.Node("wa4").Id, planned.ToNodeId);
        Assert.Equal(1, harness.Service.StuckRecoveredCount);
    }

    [Fact]
    public async Task Recovery_LegCannotBeResolved_EscalatesWithoutCancelOrPublication()
    {
        var harness = Create(planJson: "{}");

        await harness.ApplyAsync(Snapshot(), Now);
        await harness.ApplyAsync(Snapshot(), Now.AddSeconds(5));
        await harness.ApplyAsync(CalmSnapshot(), Now.AddSeconds(6));

        Assert.Empty(harness.Publisher.Actions);
        Assert.Empty(harness.Publisher.Orders);
        Assert.Equal(RobotOrderStatuses.Executing, harness.Orders.Orders[OldOrderId].Status);
        Assert.Equal(1, harness.Service.StuckRecoveryEscalatedCount);
        Assert.Equal(0, harness.Service.StuckRecoveredCount);
        Assert.Contains(
            harness.Logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("цель текущего плеча", StringComparison.Ordinal));
    }

    private static string MultiLegPlan(bool withDrop)
    {
        var nodes = new List<object>
        {
            new { nodeId = "wa0", sequenceId = 0, released = true, actions = Array.Empty<object>() },
            new
            {
                nodeId = "wa2",
                sequenceId = 2,
                released = true,
                actions = new object[]
                {
                    new { actionId = "act-pick", actionType = "pick", blockingType = "SOFT" },
                },
            },
        };
        if (withDrop)
        {
            nodes.Add(new
            {
                nodeId = "wa4",
                sequenceId = 4,
                released = true,
                actions = new object[]
                {
                    new { actionId = "act-drop", actionType = "drop", blockingType = "SOFT" },
                    new { actionId = "act-terminal", actionType = "detectObject", blockingType = "SOFT" },
                },
            });
        }

        return JsonSerializer.Serialize(new
        {
            headerId = 1,
            version = "2.1.0",
            manufacturer = "Tuskrobots",
            serialNumber = OrderTestData.Serial,
            orderId = OldOrderId,
            orderUpdateId = 0,
            nodes,
            edges = new object[]
            {
                new { edgeId = "801-e0", sequenceId = 1, released = true },
                new { edgeId = "801-e1", sequenceId = 3, released = true },
            },
        });
    }

    private static Harness Create(
        WarehouseGraph? graph = null,
        string? targetAction = null,
        string? targetNodeAction = null,
        Action<FakeTrafficCoordinator>? configureTraffic = null,
        IPathPlanner? planner = null,
        string? planJson = null,
        string? targetNodeId = null)
    {
        var orders = new FakeOrderRepository();
        var order = OrderTestData.Order(
            orderId: OldOrderId,
            status: RobotOrderStatuses.Executing,
            sentAt: Now,
            acceptedAt: Now,
            planJson: planJson ?? Plan(targetAction, targetNodeAction),
            targetNodeId: targetNodeId ?? "wa4") with
        {
            CreatedAt = Now.AddMinutes(-5),
        };
        orders.Orders[order.OrderId] = order;

        var states = new FakeStateReader();
        var time = new TestTimeProvider(Now);
        var publisher = new FakePublisher();
        var logger = new RecordingLogger<RobotOrderService>();
        var traffic = new FakeTrafficCoordinator();
        configureTraffic?.Invoke(traffic);
        var numbers = new FakeNumberSource { Next = 4400 };
        var composer = new FakeComposer();
        var fakePlanner = new FakePlanner(3);
        var options = PlanningFixtures.Options();
        options.Order = new OrderOptions { ReleasedNodes = 0, TerminalActionType = "detectObject" };
        var resolvedGraph = graph ?? Graph();

        var service = new RobotOrderService(
            planner ?? fakePlanner,
            composer,
            new HeaderIds(),
            new FakeGraphRepository(resolvedGraph),
            numbers,
            publisher,
            orders,
            states,
            new FixedOptions<RoutePlannerOptions>(options),
            time,
            logger,
            traffic);

        return new Harness(service, orders, publisher, logger, time, traffic, composer, fakePlanner, resolvedGraph);
    }

    private static RobotSnapshot Snapshot(
        bool driving = true,
        double x = 9.4,
        double y = 0,
        IEnumerable<string>? errors = null,
        IReadOnlyList<RobotActionState>? actions = null,
        string? orderId = OldOrderId,
        string lastNodeId = "wa0",
        int? lastNodeSequenceId = 0) =>
        OrderTestData.Snapshot(
            orderId: orderId,
            orderUpdateId: 0,
            driving: driving,
            errors: errors,
            receivedAt: Now,
            lastNodeId: lastNodeId,
            lastNodeSequenceId: lastNodeSequenceId,
            positionX: x,
            positionY: y) with
        {
            ActionStates = actions,
        };

    private static RobotSnapshot CalmSnapshot(
        double x = 9.4,
        string lastNodeId = "wa2",
        int lastNodeSequenceId = 2) => Snapshot(
        driving: false,
        x: x,
        orderId: null,
        lastNodeId: lastNodeId,
        lastNodeSequenceId: lastNodeSequenceId);

    private static string Plan(string? targetAction, string? targetNodeAction)
    {
        var actions = new List<object>();
        if (!string.IsNullOrWhiteSpace(targetAction))
        {
            actions.Add(new
            {
                actionId = "act-fork",
                actionType = targetAction,
                blockingType = "SOFT",
            });
            actions.Add(new
            {
                actionId = "act-terminal",
                actionType = "detectObject",
                blockingType = "SOFT",
            });
        }

        if (string.Equals(targetNodeAction, "startCharging", StringComparison.Ordinal))
        {
            actions.Add(new
            {
                actionId = "act-charge",
                actionType = targetNodeAction,
                blockingType = "SOFT",
                actionParameters = new object[]
                {
                    new { key = "chg_id", value = "CHG-1" },
                    new { key = "chargerX", value = 21.2 },
                },
            });
        }

        return JsonSerializer.Serialize(new
        {
            headerId = 1,
            version = "2.1.0",
            manufacturer = "Tuskrobots",
            serialNumber = OrderTestData.Serial,
            orderId = OldOrderId,
            orderUpdateId = 0,
            nodes = new object[]
            {
                new { nodeId = "wa0", sequenceId = 0, released = true, actions = Array.Empty<object>() },
                new { nodeId = "wa2", sequenceId = 2, released = true, actions = Array.Empty<object>() },
                new { nodeId = "wa4", sequenceId = 4, released = true, actions = actions.ToArray() },
            },
            edges = new object[]
            {
                new { edgeId = "801-e0", sequenceId = 1, released = true },
                new { edgeId = "801-e1", sequenceId = 3, released = true },
            },
        });
    }

    private static WarehouseGraph Graph()
    {
        var nodes = new[]
        {
            PlanningFixtures.Node(Guid.NewGuid(), "wa0", 0, 0),
            PlanningFixtures.Node(Guid.NewGuid(), "wa2", 10, 0),
            PlanningFixtures.Node(Guid.NewGuid(), "wa4", 20, 0),
        };

        return PlanningFixtures.Graph(nodes, []);
    }

    private sealed class NoRoutePlanner : IPathPlanner
    {
        public Task<RoutePlanResult> PlanAsync(RoutePlanRequest request, CancellationToken ct) =>
            Task.FromResult(RoutePlanResult.NotFound(RoutePlanReason.NoPath));
    }

    private sealed class SingleEdgePlanner(string edgeId, Guid fromId, Guid toId) : IPathPlanner
    {
        public Task<RoutePlanResult> PlanAsync(RoutePlanRequest request, CancellationToken ct)
        {
            Assert.Equal(fromId, request.FromNodeId);
            Assert.Equal(toId, request.ToNodeId);
            var segment = new RouteSegment(
                edgeId,
                RouteEdgeDirection.Forward,
                10,
                1,
                1.5,
                10,
                10,
                false,
                Guid.NewGuid(),
                true);
            var route = new PlannedRoute([segment], 10, 10, 10, 0, 1, false, null);
            return Task.FromResult(RoutePlanResult.Success(route, null));
        }
    }

    private sealed record Harness(
        RobotOrderService Service,
        FakeOrderRepository Orders,
        FakePublisher Publisher,
        RecordingLogger<RobotOrderService> Logger,
        TestTimeProvider Time,
        FakeTrafficCoordinator Traffic,
        FakeComposer Composer,
        FakePlanner Planner,
        WarehouseGraph Graph)
    {
        public Task<RobotOrder?> ApplyAsync(RobotSnapshot snapshot, DateTimeOffset now)
        {
            Time.Now = now;
            return Service.ApplyStateAsync(snapshot, CancellationToken.None);
        }

        public WarehouseNode Node(string nodeId) =>
            Graph.Nodes.Values.Single(node => string.Equals(node.NodeId, nodeId, StringComparison.Ordinal));

        public string? LastPublishedOrderId()
        {
            if (Publisher.Orders.Count == 0)
            {
                return null;
            }

            using var document = JsonDocument.Parse(Publisher.Orders[^1].Payload);
            return document.RootElement.TryGetProperty("orderId", out var orderId)
                ? orderId.GetString()
                : null;
        }
    }
}
