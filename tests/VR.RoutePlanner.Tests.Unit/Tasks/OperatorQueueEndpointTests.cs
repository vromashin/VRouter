using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using VR.RoutePlanner.Api.Controllers;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Смотрелка очереди <c>GET /api/tasks/queue</c> (О-8) и операторские запросы через очередь
/// (О-1, критерий 4): свободный робот исполняет сразу, занятый — получает элемент очереди
/// с источником <see cref="RobotTaskSource.Operator"/> и ответ с <c>queued: true</c>.
/// </summary>
public sealed class OperatorQueueEndpointTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task MoveToNode_BusyRobot_QueuedAndReturnsSuccessWithFlag()
    {
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial);
        harness.Repository.Orders["ORD_05000"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_05000",
            RobotOrderStatuses.Executing,
            "wa100");
        var queue = CreateQueue(harness.Time);
        var controller = CreateController(harness, queue);

        var result = await controller.MoveToNodeAsync(
            RelocationFixtures.Serial,
            "wa101",
            null,
            OrderFixtures.MapId,
            Ct);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.True((bool)Property(body, "success")!);
        Assert.True((bool)Property(body, "queued")!);
        Assert.Null(Property(body, "orderId"));
        Assert.Equal(RelocationFixtures.Serial, (string?)Property(body, "agvSerialNumber"));

        var item = Assert.Single(queue.Snapshot(harness.Time.Now));
        Assert.Equal(RobotTaskSource.Operator, item.Source);
        Assert.Equal(RobotTaskQueueItem.OperatorPriority, item.Priority);
        Assert.Equal(RelocationFixtures.Serial, item.SerialNumber);
        Assert.Equal("wa101", item.Target);
        Assert.Single(harness.Repository.Orders);
    }

    [Fact]
    public async Task MoveToCharge_BusyRobot_QueuedAndReturnsSuccessWithFlag()
    {
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 15);
        harness.Repository.Orders["ORD_05000"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_05000",
            RobotOrderStatuses.Executing,
            "wa100");
        var queue = CreateQueue(harness.Time);
        var controller = CreateController(harness, queue);

        var result = await controller.MoveToChargeAsync(RelocationFixtures.Serial, null, Ct);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.True((bool)Property(body, "success")!);
        Assert.True((bool)Property(body, "queued")!);
        Assert.Null(Property(body, "orderId"));
        Assert.Equal(RobotTaskKind.MoveToCharge, Assert.Single(queue.Snapshot(harness.Time.Now)).Kind);
        Assert.Single(harness.Repository.Orders);
    }

    [Fact]
    public async Task MoveToParking_FreeRobot_ExecutesImmediatelyWithoutQueueFlag()
    {
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 90);
        var queue = CreateQueue(harness.Time);
        var controller = CreateController(harness, queue);

        var result = await controller.MoveToParkingAsync(RelocationFixtures.Serial, "pk2", Ct);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.True((bool)Property(body, "success")!);
        Assert.False((bool)Property(body, "queued")!);
        Assert.NotNull(Property(body, "orderId"));
        Assert.Empty(queue.Snapshot(harness.Time.Now));
        Assert.Equal("pk2", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task GetQueue_ReturnsDispatchOrderAndRunningTasks()
    {
        var stand = new WorkerStand();
        var queue = CreateQueue(stand.Time);

        queue.Enqueue(RobotTaskQueueItem.Wms(
            "T-PLAIN",
            stand.Time.Now,
            priority: 5,
            payload: Task("T-PLAIN")));
        queue.Enqueue(RobotTaskQueueItem.Wms(
            "T-TOP",
            stand.Time.Now,
            priority: 50,
            isHighestPriority: true,
            payload: Task("T-TOP")));
        stand.Registry.TryStart("T-RUN", OrderTestData.Serial);
        stand.Registry.SetOrderId("T-RUN", "ORD_00042");
        var controller = new TaskQueueController(queue, stand.Registry, stand.Time);

        var result = controller.GetQueue();

        var view = Assert.IsType<TaskQueueSnapshotView>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(2, view.Count);
        Assert.Equal(["wms:T-TOP", "wms:T-PLAIN"], view.Queue.Select(item => item.Key));
        Assert.Equal([1, 2], view.Queue.Select(item => item.Position));
        Assert.All(view.Queue, item => Assert.Equal(nameof(RobotTaskSource.Wms), item.Source));
        Assert.True(view.Queue[0].IsHighestPriority);
        Assert.Equal(5, view.Queue[1].Priority);
        Assert.Equal(WorkerStand.PickNodeId, view.Queue[0].Target);

        var robot = Assert.Single(view.Robots);
        Assert.Equal(OrderTestData.Serial, robot.SerialNumber);
        Assert.Equal("T-RUN", robot.TaskId);
        Assert.Equal("ORD_00042", robot.OrderId);
        Assert.Equal(nameof(RobotTaskRunState.Running), robot.State);
    }

    [Fact]
    public void GetQueue_EmptyQueueAndNoRunningTasks_ReturnsEmptySnapshot()
    {
        var time = new TestTimeProvider(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var controller = new TaskQueueController(CreateQueue(time), new RobotTaskRegistry(time), time);

        var view = Assert.IsType<TaskQueueSnapshotView>(Assert.IsType<OkObjectResult>(controller.GetQueue().Result).Value);

        Assert.Equal(0, view.Count);
        Assert.Empty(view.Queue);
        Assert.Empty(view.Robots);
    }

    private static RobotTaskQueue CreateQueue(TestTimeProvider time) =>
        new(new FixedOptions<TaskQueueOptions>(new TaskQueueOptions()), time);

    private static LegacyOrderController CreateController(RelocationFixtures.Harness harness, RobotTaskQueue queue) =>
        new(
            harness.Orders,
            OperatorQueueFixtures.Service(
                harness.Service,
                harness.Orders,
                harness.Repository,
                harness.Time,
                queue));

    /// <summary>Задача WMS для снимка очереди: одно действие подбора.</summary>
    private static WmsTask Task(string taskId) =>
        new(
            taskId,
            OrderFixtures.MapId,
            DateTimeOffset.MinValue,
            [new WmsTaskAction(1, WorkerStand.PickNodeId, WmsTaskParser.PickUp)]);

    private static object? Property(object body, string name) =>
        body.GetType().GetProperty(name)!.GetValue(body);
}
