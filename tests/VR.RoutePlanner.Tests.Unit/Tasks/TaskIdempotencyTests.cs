using System.Text.Json;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Идемпотентность задач WMS по TaskId (О-7, критерий 10): заказ задачи детерминирован —
/// <c>TSK:&lt;taskId&gt;</c>, — и повторная доставка второй заказ не создает.
/// </summary>
public sealed class TaskIdempotencyTests
{
    private const string TaskId = "T-1";

    private static readonly string TaskOrderId = "TSK:" + TaskId;

    [Fact]
    public async Task CreateTaskOrder_ExplicitOrderId_UsesItAndKeepsCounter()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var order = await stand.Service.CreateTaskOrderAsync(
            OrderFixtures.MapId,
            OrderTestData.Serial,
            WorkerStand.PickNodeId,
            hasLoad: false,
            WorkerStand.PickNodeId,
            "pick",
            cts.Token,
            orderIdOverride: TaskOrderId);

        Assert.Equal(TaskOrderId, order.OrderId);
        Assert.Equal(RobotOrderStatuses.Sent, order.Status);

        // Номер счётчика не занимается: он остался заказам без явного идентификатора.
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Same(order, stand.Orders.Orders[TaskOrderId]);
    }

    [Fact]
    public async Task Execute_OrderAlreadyCompleted_SkipsAndDoesNotPublishFinished()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SeedOrder(stand, RobotOrderStatuses.Completed);

        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        // Ни Running, ни Finished: WMS уже получила результат задачи.
        Assert.Empty(stand.Events.Payloads);
        Assert.Single(stand.Orders.Orders);
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("задача уже выполнена", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RobotOrderStatuses.Sent)]
    [InlineData(RobotOrderStatuses.Accepted)]
    [InlineData(RobotOrderStatuses.Executing)]
    public async Task Execute_OrderActive_SkipsWithoutEvents(string status)
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SeedOrder(stand, status);

        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        Assert.Empty(stand.Events.Payloads);
        Assert.Single(stand.Orders.Orders);
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("задача уже исполняется", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RobotOrderStatuses.Failed)]
    [InlineData(RobotOrderStatuses.Cancelled)]
    public async Task Execute_OrderFailed_PublishesDuplicateWithoutNewOrder(string status)
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SeedOrder(stand, status);

        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        var payload = Assert.Single(stand.Events.Payloads);
        using var document = JsonDocument.Parse(payload);
        Assert.Equal(TaskId, document.RootElement.GetProperty("TaskId").GetString());
        Assert.Equal("Failed", document.RootElement.GetProperty("Status").GetString());
        Assert.Equal(RobotTaskQueue.CodeDuplicate, document.RootElement.GetProperty("Reason").GetString());

        // Новый заказ не создается: в хранилище только прежний.
        Assert.Single(stand.Orders.Orders);
        Assert.Equal(0, stand.Numbers.Calls);
    }

    [Fact]
    public async Task Execute_NoOrder_CreatesOrderWithTaskId()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand);
        Assert.Equal(TaskOrderId, order.OrderId);
        Assert.Equal(0, stand.Numbers.Calls);

        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = stand.Time.Now,
        };
        await running;
    }

    private static void SeedOrder(WorkerStand stand, string status) =>
        stand.Orders.Orders[TaskOrderId] = OrderTestData.Order(orderId: TaskOrderId, status: status) with
        {
            CreatedAt = stand.Time.Now,
            CompletedAt = status == RobotOrderStatuses.Completed ? stand.Time.Now : null,
        };

    private static WmsTask TaskMessage() => new(
        TaskId,
        OrderFixtures.MapId,
        DateTimeOffset.MinValue,
        [new WmsTaskAction(1, WorkerStand.PickNodeId, WmsTaskParser.PickUp)]);

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (stand.Orders.Orders.TryGetValue(TaskOrderId, out var order))
            {
                return order;
            }

            await Task.Delay(5);
        }

        Assert.Fail("Заказ задачи не создан за 10 секунд");
        throw new InvalidOperationException();
    }
}
