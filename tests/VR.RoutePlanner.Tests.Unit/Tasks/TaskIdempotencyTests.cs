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

    [Fact]
    public void TaskOrderId_LongGuid_FitsColumnAndIsDeterministic()
    {
        var taskId = Guid.NewGuid().ToString();

        var orderId = SimpleTaskWorker.TaskOrderId(taskId);

        // Один и тот же TaskId дает один и тот же orderId: повтор ловится по О-7.
        Assert.Equal(orderId, SimpleTaskWorker.TaskOrderId(taskId));
        Assert.Equal(orderId, SimpleTaskWorker.TaskOrderId(taskId.ToUpperInvariant()));

        // Колонка vrt_RobotOrder.OrderId — varchar(32): "TSK:" + GUID (40) туда не влезает.
        Assert.StartsWith("TSK:", orderId, StringComparison.Ordinal);
        Assert.True(orderId.Length <= 32, $"orderId '{orderId}' длиннее varchar(32)");
    }

    [Fact]
    public async Task Execute_LongTaskId_SavesOrderWithIdFittingColumn()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var taskId = Guid.NewGuid().ToString();
        var expected = SimpleTaskWorker.TaskOrderId(taskId);

        var running = stand.Worker.ExecuteAsync(TaskMessage(taskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, expected);
        Assert.Equal(expected, order.OrderId);
        Assert.True(order.OrderId.Length <= 32, $"orderId '{order.OrderId}' длиннее varchar(32)");

        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = stand.Time.Now,
        };
        await running;
    }

    [Fact]
    public async Task Execute_SaveFails_DoesNotPublishOrderToRobot()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        stand.Orders.SaveError = new InvalidOperationException("22001: value too long for type character varying(32)");

        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        // Заказ не сохранился: роботу не ушло ни одного заказа. О-15: задача возвращается
        // в очередь, а не закрывается отказом.
        Assert.Empty(stand.Publisher.Orders);
        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("не принял заказ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_RepeatedDispatch_PublishesRunningOnce()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Первая выдача: заказ не сохранился, задача вернулась в очередь (О-15).
        stand.Orders.SaveError = new InvalidOperationException("сохранение заказа не удалось");
        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        // Вторая выдача того же TaskId после возврата в очередь: Running второй раз не шлется.
        stand.Orders.SaveError = null;
        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand);
        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = stand.Time.Now,
        };
        await running;

        Assert.Single(stand.Events.Payloads, payload => payload.Contains("\"Running\"", StringComparison.Ordinal));
        Assert.Single(stand.Events.Payloads, payload => payload.Contains("\"Finished\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SkipDuplicate_ForeignSerial_DoesNotBlockTask()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Строка того же TSK:-идентификатора выдана другому роботу: это не наш заказ.
        stand.Orders.Orders[TaskOrderId] = OrderTestData.Order(
            orderId: TaskOrderId,
            status: RobotOrderStatuses.Executing) with
        {
            AgvSerialNumber = "98002",
            CreatedAt = stand.Time.Now,
        };

        Assert.False(await stand.Worker.SkipDuplicateAsync(TaskMessage(), OrderTestData.Serial, cts.Token));
    }

    [Fact]
    public async Task SkipDuplicate_OwnSerial_StillBlocks()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SeedOrder(stand, RobotOrderStatuses.Executing);

        Assert.True(await stand.Worker.SkipDuplicateAsync(TaskMessage(), OrderTestData.Serial, cts.Token));
    }

    private static void SeedOrder(WorkerStand stand, string status) =>
        stand.Orders.Orders[TaskOrderId] = OrderTestData.Order(orderId: TaskOrderId, status: status) with
        {
            CreatedAt = stand.Time.Now,
            CompletedAt = status == RobotOrderStatuses.Completed ? stand.Time.Now : null,
        };

    private static WmsTask TaskMessage(string taskId = TaskId) => new(
        taskId,
        OrderFixtures.MapId,
        DateTimeOffset.MinValue,
        [new WmsTaskAction(1, WorkerStand.PickNodeId, WmsTaskParser.PickUp)]);

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand, string? orderId = null)
    {
        var expected = orderId ?? TaskOrderId;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (stand.Orders.Orders.TryGetValue(expected, out var order))
            {
                return order;
            }

            await Task.Delay(5);
        }

        Assert.Fail($"Заказ {expected} не создан за 10 секунд");
        throw new InvalidOperationException();
    }
}
