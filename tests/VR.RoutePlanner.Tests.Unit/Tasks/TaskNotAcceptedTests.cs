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
/// О-15: робот не принял заказ — задача не получает <c>Failed</c> и не отменяется, а возвращается
/// в очередь с прежними <c>TaskId</c>, приоритетом и <c>CreatedAt</c>; строка неудавшегося заказа
/// удаляется, повтор создает ее заново с тем же <c>TSK:</c>-идентификатором.
/// </summary>
public sealed class TaskNotAcceptedTests
{
    private const string TaskId = "T-1";

    private static readonly string TaskOrderId = "TSK:" + TaskId;

    [Fact]
    public async Task Execute_SaveFailsBeforePublish_RequeuesWithoutFailed()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        stand.Orders.SaveError = new InvalidOperationException("22001: value too long for type character varying(32)");
        var enqueuedAt = stand.Time.Now;

        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token, enqueuedAt);

        // Роботу не ушло ни заказа, ни мгновенного действия: отменять нечего.
        Assert.Empty(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);
        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));

        // Задача вернулась в очередь с тем же TaskId и прежним временем ожидания.
        var item = Assert.Single(stand.Queue.Snapshot(stand.Time.Now));
        Assert.Equal(RobotTaskQueueItem.WmsKey(TaskId), item.Key);
        Assert.Equal(TaskId, Assert.IsType<WmsTask>(item.Payload).TaskId);
        Assert.Equal(enqueuedAt, item.EnqueuedAt);

        // Реестр не держит задачу в терминальном состоянии: повторная выдача возможна.
        Assert.False(stand.Registry.Contains(TaskId));
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("не принял заказ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_NoAccept_DeletesOrderAndRequeues()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);
        var created = await WaitOrderAsync(stand);
        Assert.Equal(TaskOrderId, created.OrderId);

        // Робот заказ не подтвердил: монитор закрыл его с причиной NO_ACCEPT, AcceptedAt пуст.
        await stand.Orders.SaveAsync(
            created with
            {
                Status = RobotOrderStatuses.Failed,
                FailureReason = RobotOrderService.ReasonNoAccept,
            },
            cts.Token);

        await running;

        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));

        // Строка неудавшегося заказа удалена: повтор создаст ее заново под тем же TSK:-идентификатором.
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Equal([TaskOrderId], stand.Orders.Deleted);
        Assert.Single(stand.Queue.Snapshot(stand.Time.Now));
        Assert.False(stand.Registry.Contains(TaskId));
    }

    [Theory]
    [InlineData(RobotOrderStatuses.Failed, RobotOrderService.ReasonProgressTimeout)]
    [InlineData(RobotOrderStatuses.Failed, RobotOrderService.ReasonStateSilence)]
    [InlineData(RobotOrderStatuses.Failed, RobotOrderService.ReasonUpdateNotAccepted)]
    public async Task Execute_AcceptedThenFailed_KeepsFailedAndOrder(string status, string reason)
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);
        var created = await WaitOrderAsync(stand);

        // Заказ принят роботом и провалился: прежние правила О-15, задача получает Failed.
        await stand.Orders.SaveAsync(
            created with
            {
                Status = status,
                FailureReason = reason,
                AcceptedAt = stand.Time.Now,
            },
            cts.Token);

        await running;

        var payload = Assert.Single(
            stand.Events.Payloads,
            item => item.Contains("\"Failed\"", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(payload);
        Assert.Equal(TaskId, document.RootElement.GetProperty("TaskId").GetString());
        Assert.Equal("Failed", document.RootElement.GetProperty("Status").GetString());

        // Строка заказа остается, задача не возвращается в очередь.
        Assert.Single(stand.Orders.Snapshot());
        Assert.Empty(stand.Orders.Deleted);
        Assert.Empty(stand.Queue.Snapshot(stand.Time.Now));
    }

    [Fact]
    public async Task Execute_Rejected_DeletesOrderAndRequeues()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);
        var created = await WaitOrderAsync(stand);

        // Робот отказался от заказа до первого сдвига: статус Rejected, приема не было.
        await stand.Orders.SaveAsync(
            created with
            {
                Status = RobotOrderStatuses.Rejected,
                FailureReason = RobotOrderService.ReasonRobotError,
            },
            cts.Token);

        await running;

        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Equal([TaskOrderId], stand.Orders.Deleted);
        Assert.Single(stand.Queue.Snapshot(stand.Time.Now));
        Assert.False(stand.Registry.Contains(TaskId));
    }

    [Fact]
    public async Task Execute_RejectedOrderInStore_DeletesItAndCreatesOrderAgain()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Повторная доставка TaskId: в хранилище осталась строка отказанного заказа.
        await stand.Orders.SaveAsync(
            OrderTestData.Order(orderId: TaskOrderId, status: RobotOrderStatuses.Rejected),
            cts.Token);

        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        await WaitAsync(() => stand.Orders.Snapshot().Any(order =>
            order.OrderId == TaskOrderId && order.Status != RobotOrderStatuses.Rejected));
        var created = Assert.Single(stand.Orders.Snapshot());

        // Строка отказанного заказа удалена, заказ создан заново под тем же идентификатором.
        Assert.Equal(TaskOrderId, created.OrderId);
        Assert.Equal([TaskOrderId], stand.Orders.Deleted);
        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));

        await stand.Orders.SaveAsync(
            created with { Status = RobotOrderStatuses.Completed, CompletedAt = stand.Time.Now },
            cts.Token);
        await running;
    }

    [Fact]
    public async Task Dispatch_AfterAcceptancePause_CreatesOrderAgain()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        stand.Orders.SaveError = new InvalidOperationException("ошибка сохранения до публикации");
        await stand.Worker.EnqueueTaskAsync(TaskPayload(TaskId), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Queue.Count == 1 && !stand.Registry.Contains(TaskId));
        await WaitAsync(() => stand.Log.Entries.Any(entry =>
            entry.Message.Contains("возвращена в очередь", StringComparison.Ordinal)));
        await Task.Delay(50);

        // Робот на паузе: пока она не истекла, задача ему не выдается.
        stand.Orders.SaveError = null;
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Equal(1, stand.Queue.Count);

        // Пауза истекла: повтор создает заказ заново с тем же детерминированным идентификатором.
        stand.Time.Now += TimeSpan.FromMinutes(6);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        var order = await WaitOrderAsync(stand);
        Assert.Equal(TaskOrderId, order.OrderId);

        // Исполнение завершается, чтобы фоновая задача не пережила тест.
        await stand.Orders.SaveAsync(
            order with { Status = RobotOrderStatuses.Completed, CompletedAt = stand.Time.Now },
            cts.Token);
        await WaitAsync(() => stand.Events.Payloads.Any(payload =>
            payload.Contains("\"Finished\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RequeuedTask_KeepsOriginalWaitAndTimesOutWithQueueTimeout()
    {
        var stand = new WorkerStand(new TaskQueueOptions { MaxWaitMinutes = 30 });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        stand.Orders.SaveError = new InvalidOperationException("ошибка сохранения до публикации");
        var enqueuedAt = stand.Time.Now;

        await stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token, enqueuedAt);

        // Возврат в очередь не обнулил ожидание: срок жизни задачи считается от первой постановки.
        stand.Time.Now = enqueuedAt.AddMinutes(31);
        await stand.Worker.PurgeExpiredAsync(cts.Token);

        Assert.Equal(0, stand.Queue.Count);
        var payload = Assert.Single(
            stand.Events.Payloads,
            item => item.Contains("\"Failed\"", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(payload);
        Assert.Equal(TaskId, document.RootElement.GetProperty("TaskId").GetString());
        Assert.Equal("Failed", document.RootElement.GetProperty("Status").GetString());
        Assert.Equal(RobotTaskQueue.CodeQueueTimeout, document.RootElement.GetProperty("Reason").GetString());
    }

    [Fact]
    public async Task Execute_RobotHasForeignActiveOrder_DoesNotAdoptAndCreatesOwnTaskOrder()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Параллельный заказ другого источника уже держит робота.
        var foreign = OrderTestData.Order("ORD_00001", RobotOrderStatuses.Executing);
        await stand.Orders.SaveAsync(foreign, cts.Token);

        var running = stand.Worker.ExecuteAsync(TaskMessage(), OrderTestData.Serial, cts.Token);

        // Задача ждет освобождения робота: чужой заказ не перехвачен и не изменен.
        await Task.Delay(200);
        Assert.Empty(stand.Publisher.Orders);
        Assert.Equal(RobotOrderStatuses.Executing, stand.Orders.Orders[foreign.OrderId].Status);

        // Робот освободился: заказ создается заново под идентификатором задачи (О-7).
        await stand.Orders.SaveAsync(
            foreign with { Status = RobotOrderStatuses.Completed, CompletedAt = stand.Time.Now },
            cts.Token);
        var created = await WaitOrderAsync(stand);
        Assert.Equal(TaskOrderId, created.OrderId);

        // Чужая строка заказа не изменяется ни продолжением, ни удалением.
        Assert.Equal(foreign.PlanJson, stand.Orders.Orders[foreign.OrderId].PlanJson);
        Assert.Equal(foreign.OrderUpdateId, stand.Orders.Orders[foreign.OrderId].OrderUpdateId);
        Assert.Empty(stand.Orders.Deleted);

        // Исполнение завершается, чтобы фоновая задача не пережила тест.
        await stand.Orders.SaveAsync(
            created with
            {
                Status = RobotOrderStatuses.Completed,
                CompletedAt = stand.Time.Now,
                AcceptedAt = stand.Time.Now,
            },
            cts.Token);
        await WaitAsync(() => stand.Events.Payloads.Any(payload =>
            payload.Contains("\"Finished\"", StringComparison.Ordinal)));
        await running;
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

    private static WmsTask TaskMessage() => new(
        TaskId,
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

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var order = stand.Orders.Snapshot().FirstOrDefault(item => item.OrderId == TaskOrderId);
            if (order is not null)
            {
                return order;
            }

            await Task.Delay(5);
        }

        Assert.Fail($"Заказ {TaskOrderId} не создан за 10 секунд");
        throw new InvalidOperationException();
    }
}
