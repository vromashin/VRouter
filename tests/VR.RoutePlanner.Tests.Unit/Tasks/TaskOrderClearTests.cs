using System.Text.Json;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Робот держит <c>orderId</c> прошлого заказа в <c>state</c> и отклоняет новый заказ
/// (<c>NO_ACCEPT</c>). Перед публикацией заказа состояние проверяется на уровне протокола:
/// пусто или совпадает — публикация сразу, устаревший идентификатор — ожидание очистки
/// с <c>cancelOrder</c> после первой выдержки, не дождались — возврат в очередь по О-15
/// с причиной <c>ORDER_NOT_CLEARED</c>.
/// </summary>
public sealed class TaskOrderClearTests
{
    private const string TaskId = "T-CLEAR";

    private const string SecondTaskId = "T-CLEAR-2";

    private const string SecondSerial = "98002";

    private const string StaleOrderId = "TSK:OLDORDER";

    private static readonly string TaskOrderId = "TSK:" + TaskId;

    [Fact]
    public async Task Execute_EmptyRobotOrderId_PublishesImmediately()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Equal(TaskOrderId, order.OrderId);

        // Состояние робота чистое: ни ожидания, ни cancelOrder.
        Assert.Single(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);

        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_RobotClearsOrderId_PublishesAfterWait()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Робот отдает прежний orderId три опроса подряд, затем очищает состояние.
        var reads = 0;
        stand.States.Provider = serialNumber => Interlocked.Increment(ref reads) <= 3
            ? stand.Snapshot(serialNumber) with { OrderId = StaleOrderId }
            : stand.Snapshot(serialNumber);

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Equal(TaskOrderId, order.OrderId);

        // Заказ опубликован после ожидания, cancelOrder не понадобился.
        Assert.Single(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("свободен", StringComparison.Ordinal));

        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_LongClear_SendsCancelOrderAndPublishes()
    {
        var stand = new WorkerStand(kafkaOptions: new KafkaOptions { OrderAcceptTimeoutSeconds = 0.2 });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Состояние не очищается до первого cancelOrder: выдержка истекает, роботу уходит отмена.
        stand.States.Provider = serialNumber => stand.Publisher.Actions.Count == 0
            ? stand.Snapshot(serialNumber) with { OrderId = StaleOrderId }
            : stand.Snapshot(serialNumber);

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Equal(TaskOrderId, order.OrderId);

        var action = Assert.Single(stand.Publisher.Actions);
        Assert.Equal(OrderTestData.Serial, action.Serial);
        Assert.Contains("cancelOrder", action.Payload, StringComparison.Ordinal);
        Assert.Single(stand.Publisher.Orders);

        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_OrderIdNotCleared_RequeuesWithOrderNotCleared()
    {
        var stand = new WorkerStand(kafkaOptions: new KafkaOptions { OrderAcceptTimeoutSeconds = 0.05 });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Состояние не очищается ни до, ни после cancelOrder.
        stand.States.Provider = serialNumber => stand.Snapshot(serialNumber) with { OrderId = StaleOrderId };
        var enqueuedAt = stand.Time.Now;

        await stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token, enqueuedAt);

        // Заказ не опубликован, Failed не отправлен, отмена роботу ушла.
        Assert.Empty(stand.Publisher.Orders);
        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));
        Assert.Contains(
            stand.Publisher.Actions,
            action => action.Payload.Contains("cancelOrder", StringComparison.Ordinal));

        // Строки заказа нет: создавать и удалять было нечего.
        Assert.Empty(stand.Orders.Snapshot());

        // Задача вернулась в очередь с прежним временем ожидания, реестр не держит ее терминальной.
        var item = Assert.Single(stand.Queue.Snapshot(stand.Time.Now));
        Assert.Equal(RobotTaskQueueItem.WmsKey(TaskId), item.Key);
        Assert.Equal(enqueuedAt, item.EnqueuedAt);
        Assert.False(stand.Registry.Contains(TaskId));

        // В журнале видно, чем закончилось ожидание.
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains(RobotTaskQueue.CodeOrderNotCleared, StringComparison.Ordinal));
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("не принял заказ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dispatch_FirstTaskWaitsForClear_SecondTaskStillDispatched()
    {
        var stand = new WorkerStand(kafkaOptions: new KafkaOptions { OrderAcceptTimeoutSeconds = 5 });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Второй робот на дальнем узле: первая задача уходит первому, ближнему к узлу подбора.
        stand.Agvs.Add(SecondSerial, stand.ChargingNode.X, stand.ChargingNode.Y);
        stand.States.Provider = serialNumber => string.Equals(serialNumber, OrderTestData.Serial, StringComparison.Ordinal)
            ? stand.Snapshot(serialNumber) with { OrderId = StaleOrderId }
            : stand.Snapshot(serialNumber);

        await stand.Worker.EnqueueTaskAsync(TaskPayload(TaskId), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload(SecondTaskId), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        // Пока первый робот ждет очистки состояния, заказ второго робота уже опубликован:
        // цикл выдачи не блокируется ожиданием фонового исполнения.
        await WaitAsync(() => stand.Publisher.Orders.Exists(order =>
            string.Equals(order.Serial, SecondSerial, StringComparison.Ordinal)));
        Assert.DoesNotContain(
            stand.Publisher.Orders,
            order => string.Equals(order.Serial, OrderTestData.Serial, StringComparison.Ordinal));

        // Робот освобождается, обе задачи доходят до завершения.
        stand.States.Provider = null;
        Assert.Empty(stand.Queue.Snapshot(stand.Time.Now));

        await WaitAsync(() => stand.Orders.Snapshot().Count == 2);
        foreach (var order in stand.Orders.Snapshot())
        {
            await stand.Orders.SaveAsync(
                order with
                {
                    Status = RobotOrderStatuses.Completed,
                    CompletedAt = stand.Time.Now,
                    AcceptedAt = stand.Time.Now,
                },
                cts.Token);
        }

        await stand.Worker.DrainAsync();
    }

    private static async Task CompleteAndWaitAsync(
        WorkerStand stand,
        RobotOrder order,
        Task running,
        CancellationToken ct)
    {
        await stand.Orders.SaveAsync(
            order with
            {
                Status = RobotOrderStatuses.Completed,
                CompletedAt = stand.Time.Now,
                AcceptedAt = stand.Time.Now,
            },
            ct);
        await running;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5);
        }

        Assert.Fail("Условие не выполнено за 15 секунд");
    }

    private static WmsTask TaskMessage(string taskId) => new(
        taskId,
        OrderFixtures.MapId,
        DateTimeOffset.MinValue,
        [new WmsTaskAction(1, WorkerStand.PickNodeId, WmsTaskParser.PickUp)]);

    private static string TaskPayload(string taskId) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["taskId"] = taskId,
        ["areaWmsId"] = OrderFixtures.MapId,
        ["actions"] = new List<Dictionary<string, object>>
        {
            new()
            {
                ["actionOrder"] = 1,
                ["location"] = WorkerStand.PickNodeId,
                ["actionType"] = WmsTaskParser.PickUp,
            },
        },
    });

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand, string orderId)
    {
        RobotOrder? found = null;
        await WaitAsync(() =>
        {
            found = stand.Orders.Snapshot().FirstOrDefault(order =>
                string.Equals(order.OrderId, orderId, StringComparison.Ordinal));
            return found is not null;
        });

        return found!;
    }
}
