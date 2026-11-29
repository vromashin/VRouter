using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Перед публикацией заказа проверяется только занятость робота: <c>driving</c> и действия
/// в <c>PENDING</c>/<c>RUNNING</c>. Робот хранит <c>orderId</c> последнего выполненного заказа
/// постоянно (штатное поведение VDA5050), поэтому чужой <c>orderId</c> публикации не мешает:
/// ожидания очистки состояния и <c>cancelOrder</c> нет. Не дождались освобождения — заказ
/// не публикуется, задача возвращается в очередь по О-15 с прежней причиной отказа принятия.
/// </summary>
public sealed class TaskOrderReadinessTests
{
    private const string TaskId = "T-READY";

    private const string ForeignOrderId = "TSK:OLDORDER";

    private static readonly string TaskOrderId = "TSK:" + TaskId;

    [Fact]
    public async Task Execute_ForeignRobotOrderId_PublishesImmediately()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Робот держит orderId прошлого заказа: это не блокирует публикацию нового.
        stand.States.Provider = serialNumber => stand.Snapshot(serialNumber) with { OrderId = ForeignOrderId };

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Equal(TaskOrderId, order.OrderId);

        // Ни ожидания, ни cancelOrder: робот свободен, проверка прошла с первого опроса.
        Assert.Single(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);

        stand.States.Provider = null;
        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_RobotDriving_WaitsForIdleThenPublishes()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Робот едет три опроса подряд, затем останавливается.
        var reads = 0;
        stand.States.Provider = serialNumber => Interlocked.Increment(ref reads) <= 3
            ? stand.Snapshot(serialNumber) with { Driving = true }
            : stand.Snapshot(serialNumber);

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Equal(TaskOrderId, order.OrderId);

        // Заказ опубликован после остановки робота, отмена роботу не отправлялась.
        Assert.Single(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("свободен", StringComparison.Ordinal));

        stand.States.Provider = null;
        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_ActiveRobotAction_WaitsForFinishThenPublishes()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Робот исполняет действие: пока оно RUNNING или PENDING, заказ не публикуется.
        var reads = 0;
        stand.States.Provider = serialNumber =>
        {
            var status = Interlocked.Increment(ref reads) switch
            {
                1 => "RUNNING",
                2 => "PENDING",
                _ => "FINISHED",
            };
            return stand.Snapshot(serialNumber) with
            {
                ActionStates = [new RobotActionState("act-1", "pick", status)],
            };
        };

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Single(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);

        stand.States.Provider = null;
        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_WaitingOrInitializingAction_WaitsForFinishThenPublishes()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Действие уже объявлено, но еще не исполняется: WAITING и INITIALIZING тоже занятость.
        var reads = 0;
        stand.States.Provider = serialNumber =>
        {
            var status = Interlocked.Increment(ref reads) switch
            {
                1 => "WAITING",
                2 => "INITIALIZING",
                _ => "FINISHED",
            };
            return stand.Snapshot(serialNumber) with
            {
                ActionStates = [new RobotActionState("act-1", "drop", status)],
            };
        };

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Single(stand.Publisher.Orders);

        stand.States.Provider = null;
        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_UnfinishedActionsErrorInState_DoesNotBlockPublication()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Запись «AGV have not FINISHED Actions» остается в state.errors навсегда (симулятор
        // не снимает ее до приема нового заказа): на готовность она не влияет.
        stand.States.Provider = serialNumber => stand.Snapshot(serialNumber) with
        {
            Errors = ["WARNING|AGV have not FINISHED Actions"],
        };

        var running = stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        var order = await WaitOrderAsync(stand, TaskOrderId);
        Assert.Equal(TaskOrderId, order.OrderId);
        Assert.Single(stand.Publisher.Orders);

        stand.States.Provider = null;
        await CompleteAndWaitAsync(stand, order, running, cts.Token);
    }

    [Fact]
    public async Task Execute_SameOrderIdAlreadyHeld_DoesNotPublishTwice()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Робот уже держит публикуемый заказ: повторной публикации нет.
        stand.States.Provider = serialNumber => stand.Snapshot(serialNumber) with { OrderId = TaskOrderId };

        await stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token);

        Assert.Empty(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("уже держит orderId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_RobotStaysBusy_RequeuesWithoutCancelOrder()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Робот занят все время ожидания: движение и активное действие.
        stand.States.Provider = serialNumber => stand.Snapshot(serialNumber) with
        {
            Driving = true,
            ActionStates = [new RobotActionState("act-1", "pick", "RUNNING")],
        };
        var enqueuedAt = stand.Time.Now;

        await stand.Worker.ExecuteAsync(TaskMessage(TaskId), OrderTestData.Serial, cts.Token, enqueuedAt);

        // Заказ не опубликован, Failed не отправлен, cancelOrder роботу не уходил.
        Assert.Empty(stand.Publisher.Orders);
        Assert.Empty(stand.Publisher.Actions);
        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));

        // Строки заказа нет: создавать и удалять было нечего.
        Assert.Empty(stand.Orders.Snapshot());

        // Задача вернулась в очередь с прежним временем ожидания, реестр не держит ее терминальной.
        var item = Assert.Single(stand.Queue.Snapshot(stand.Time.Now));
        Assert.Equal(RobotTaskQueueItem.WmsKey(TaskId), item.Key);
        Assert.Equal(enqueuedAt, item.EnqueuedAt);
        Assert.False(stand.Registry.Contains(TaskId));

        // В журнале видно, что робот остался занят и задача вернулась по О-15.
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("занят", StringComparison.Ordinal));
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("не принял заказ", StringComparison.Ordinal));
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
