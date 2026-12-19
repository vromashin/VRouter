using System.Text.Json;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Правило узла действия: задачи с одним узлом pick/drop не исполняются одновременно разными
/// роботами. Активный чужой заказ с тем же <c>TargetNodeId</c> держит вторую задачу в очереди
/// без заказа и без занятия робота; после завершения заказа задача выдается.
/// </summary>
public sealed class SimpleTaskWorkerActionNodeConflictTests
{
    private const string BlockingOrderId = "ORD_04777";

    private const string BlockingRobot = "98009";

    [Fact]
    public async Task Dispatch_ActiveOrderOnSameNode_BlocksTaskWithoutOrderOrRobot()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        stand.Orders.Orders[BlockingOrderId] =
            BlockingOrder(RobotOrderStatuses.Executing, WorkerStand.PickNodeId);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", WorkerStand.PickNodeId), cts.Token);
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));

        // Заказ задачи не создан: в хранилище только блокирующий заказ, робот не занят.
        Assert.Equal([BlockingOrderId], stand.Orders.Snapshot().Select(order => order.OrderId));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Events.Payloads);
        Assert.Empty(stand.Registry.Running());

        var warning = Assert.Single(
            stand.Log.Warnings,
            message => message.Contains(RobotTaskQueue.CodeNodeBusy, StringComparison.Ordinal));
        Assert.Contains("T-1", warning, StringComparison.Ordinal);
        Assert.Contains(WorkerStand.PickNodeId, warning, StringComparison.Ordinal);
        Assert.Contains(BlockingOrderId, warning, StringComparison.Ordinal);

        // Активный заказ завершен: тот же робот получает задачу, заказ задачи публикуется.
        stand.Orders.Orders[BlockingOrderId] =
            BlockingOrder(RobotOrderStatuses.Completed, WorkerStand.PickNodeId);
        stand.Time.Now += TimeSpan.FromMinutes(2);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Any(order => order.OrderId == "TSK:T-1"));

        var order = stand.Orders.Snapshot().Single(item => item.OrderId == "TSK:T-1");
        Assert.Equal(OrderTestData.Serial, order.AgvSerialNumber);
        Assert.Equal(0, stand.Queue.Count);
        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Dispatch_BlockedNode_DoesNotPublishOrLogOnEveryPass()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        stand.Orders.Orders[BlockingOrderId] =
            BlockingOrder(RobotOrderStatuses.Accepted, WorkerStand.PickNodeId);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", WorkerStand.PickNodeId), cts.Token);

        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));

        // Повторные проходы до конца паузы: заказ не создается, журнал не растет.
        for (var pass = 0; pass < 3; pass++)
        {
            Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        }

        Assert.Equal(1, stand.Log.Warnings.Count(message => message.Contains(RobotTaskQueue.CodeNodeBusy, StringComparison.Ordinal)));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Equal([BlockingOrderId], stand.Orders.Snapshot().Select(order => order.OrderId));
        Assert.Empty(stand.Registry.Running());

        // Пауза прошла, узел все еще занят: новая попытка с увеличенной паузой и одно предупреждение.
        stand.Time.Now += TimeSpan.FromMinutes(1);
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(2, stand.Log.Warnings.Count(message => message.Contains(RobotTaskQueue.CodeNodeBusy, StringComparison.Ordinal)));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Registry.Running());
        Assert.Equal([BlockingOrderId], stand.Orders.Snapshot().Select(order => order.OrderId));
    }

    [Fact]
    public async Task Dispatch_ActiveOrderOnOtherNode_DoesNotBlock()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        stand.Orders.Orders[BlockingOrderId] =
            BlockingOrder(RobotOrderStatuses.Executing, WorkerStand.DropNodeId);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", WorkerStand.PickNodeId), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Any(order => order.OrderId == "TSK:T-1"));

        Assert.DoesNotContain(
            stand.Log.Warnings,
            message => message.Contains(RobotTaskQueue.CodeNodeBusy, StringComparison.Ordinal));

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Dispatch_TwoRobotsSameActionNode_SecondStaysQueued()
    {
        var stand = new WorkerStand();
        stand.Agvs.Add("98002", stand.Start.X, stand.Start.Y);
        stand.States.Snapshots["98002"] = stand.Snapshot("98002");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", WorkerStand.PickNodeId), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-2", WorkerStand.PickNodeId), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Any(order => order.OrderId == "TSK:T-1"));

        // Второй робот свободен, но узел действия занят выданной задачей: второго заказа нет.
        Assert.Equal(1, stand.Queue.Count);
        Assert.Single(stand.Registry.Running());
        Assert.DoesNotContain(stand.Orders.Snapshot(), order => order.OrderId == "TSK:T-2");

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task FindBlocker_OwnOrderOrEmptyTargetOrNoActions_DoesNotBlock()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var task = WmsTaskParser.Parse(TaskPayload("T-1", WorkerStand.PickNodeId))!;

        // Свой заказ задачи не блокирует.
        stand.Orders.Orders["TSK:T-1"] =
            OrderTestData.Order(
                orderId: "TSK:T-1",
                status: RobotOrderStatuses.Executing,
                targetNodeId: WorkerStand.PickNodeId) with
            {
                AgvSerialNumber = BlockingRobot,
            };
        Assert.Null(await stand.Worker.FindActionLocationBlockerAsync(task, cts.Token));

        // Пустой TargetNodeId не блокирует.
        stand.Orders.Orders.Clear();
        stand.Orders.Orders[BlockingOrderId] =
            BlockingOrder(RobotOrderStatuses.Executing, targetNodeId: null);
        Assert.Null(await stand.Worker.FindActionLocationBlockerAsync(task, cts.Token));

        // Черновик не активен и не блокирует.
        stand.Orders.Orders[BlockingOrderId] =
            BlockingOrder(RobotOrderStatuses.Draft, WorkerStand.PickNodeId);
        Assert.Null(await stand.Worker.FindActionLocationBlockerAsync(task, cts.Token));

        // Задача без действий не блокируется.
        var emptyTask = new WmsTask("T-2", OrderFixtures.MapId, DateTimeOffset.MinValue, []);
        Assert.Null(await stand.Worker.FindActionLocationBlockerAsync(emptyTask, cts.Token));
    }

    /// <summary>Чужой заказ в статусе <paramref name="status"/> с целью <paramref name="targetNodeId"/>.</summary>
    private static RobotOrder BlockingOrder(string status, string? targetNodeId) =>
        OrderTestData.Order(orderId: BlockingOrderId, status: status, targetNodeId: targetNodeId) with
        {
            AgvSerialNumber = BlockingRobot,
        };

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

    /// <summary>Сообщение задачи WMS: одно действие подбора в узле <paramref name="location"/>.</summary>
    private static string TaskPayload(string taskId, string location)
    {
        var body = new Dictionary<string, object>
        {
            ["taskId"] = taskId,
            ["areaWmsId"] = OrderFixtures.MapId,
            ["actions"] = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["actionOrder"] = 1,
                    ["location"] = location,
                    ["actionType"] = WmsTaskParser.PickUp,
                },
            },
        };

        return JsonSerializer.Serialize(body);
    }
}
