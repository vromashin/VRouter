using System.Text.Json;
using Confluent.Kafka;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using VR.RoutePlanner.Workers;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Подтверждение офсетов задач WMS: автокоммит выключен, офсет коммитится только после итога
/// задачи и только непрерывной последовательностью по партиции.
/// </summary>
public sealed class TaskOffsetCommitTests
{
    private const string TaskId = "T-OFFSET";

    private static readonly TopicPartition Partition = new("simple-tasks", 0);

    [Fact]
    public async Task Enqueue_DoesNotCommitOffset()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));
        stand.Worker.CommitPending();

        // Задача стоит в очереди и итога не получила: офсет не подтверждается.
        Assert.Equal(1, stand.Queue.Count);
        Assert.Equal(0, stand.Committer.Commits);
    }

    [Fact]
    public async Task Finished_CommitsOffset()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));

        var running = stand.Worker.ExecuteAsync(Message(TaskId), OrderTestData.Serial, cts.Token);
        var order = await WaitOrderAsync(stand);

        // Задача исполняется, итога нет: подтверждать нечего.
        stand.Worker.CommitPending();
        Assert.Equal(0, stand.Committer.Commits);

        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = stand.Time.Now,
        };
        await running;
        stand.Worker.CommitPending();

        var committed = Assert.Single(stand.Committer.Committed);
        Assert.Equal(Partition, committed.TopicPartition);

        // Коммитится следующий читаемый офсет: после рестарта задача не доставится снова.
        Assert.Equal(11, committed.Offset.Value);
    }

    [Fact]
    public async Task NotAccepted_Requeue_DoesNotCommitOffset()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));

        var running = stand.Worker.ExecuteAsync(Message(TaskId), OrderTestData.Serial, cts.Token);
        var order = await WaitOrderAsync(stand);
        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Failed,
            FailureReason = RobotOrderService.ReasonNoAccept,
        };
        await running;

        stand.Worker.CommitPending();

        // О-15: задача вернулась в очередь, итога нет — офсет не подтверждается.
        Assert.Equal(1, stand.Queue.Count);
        Assert.Equal(0, stand.Committer.Commits);
    }

    [Fact]
    public void ParallelDelivery_CommitsOnlyContinuousSequence()
    {
        var tracker = new TaskOffsetTracker();
        tracker.Track(At(10));
        tracker.Track(At(11));

        tracker.Associate("T-late", At(11));
        Assert.True(tracker.Complete("T-late"));

        // Второй офсет подтвержден, первый еще нет: коммитить нечего, иначе первый потеряется.
        Assert.Empty(tracker.Pending());

        tracker.Associate("T-early", At(10));
        Assert.True(tracker.Complete("T-early"));

        var pending = Assert.Single(tracker.Pending());
        Assert.Equal(12, pending.Offset.Value);

        tracker.Confirmed([pending]);
        Assert.Empty(tracker.Pending());
    }

    [Fact]
    public async Task DuplicateAfterRestart_NoSecondOrderAndCommitsOffset()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var orderId = SimpleTaskWorker.TaskOrderId(TaskId);
        stand.Orders.Orders[orderId] = OrderTestData.Order(orderId: orderId, status: RobotOrderStatuses.Completed) with
        {
            CreatedAt = stand.Time.Now,
            CompletedAt = stand.Time.Now,
        };

        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));
        await stand.Worker.ExecuteAsync(Message(TaskId), OrderTestData.Serial, cts.Token);
        stand.Worker.CommitPending();

        // Второй заказ не создан, повтор помечен DUPLICATE в журнале, офсет подтвержден.
        Assert.Single(stand.Orders.Orders);
        Assert.Equal(0, stand.Numbers.Calls);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains(RobotTaskQueue.CodeDuplicate, StringComparison.Ordinal));
        var committed = Assert.Single(stand.Committer.Committed);
        Assert.Equal(11, committed.Offset.Value);
    }

    /// <summary>
    /// Отмена задачи, стоящей в очереди (О-10): она снимается, ее сообщение получило итог,
    /// и граница подтверждения партиции проходит через ее офсет без итога исполнения.
    /// </summary>
    [Fact]
    public async Task Cancel_QueuedTask_CompletesOffset()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));
        Assert.Equal(1, stand.Queue.Count);

        await Cancellation(stand).HandleEventAsync(Event(TaskId, "Cancelled"), cts.Token);

        // Задача снята с очереди: итог получен, офсет готов к подтверждению.
        Assert.Equal(0, stand.Queue.Count);
        var pending = Assert.Single(stand.Offsets.Pending());
        Assert.Equal(11, pending.Offset.Value);

        stand.Worker.CommitPending();
        var committed = Assert.Single(stand.Committer.Committed);
        Assert.Equal(11, committed.Offset.Value);
        Assert.Empty(stand.Offsets.Pending());
    }

    /// <summary>
    /// Отмена исполняемой задачи офсет не подтверждает: <c>cancelOrder</c> уходит роботу,
    /// а офсет закрывается только итогом исполнения, как и до правки.
    /// </summary>
    [Fact]
    public async Task Cancel_RunningTask_CompletesOffsetOnlyByOutcome()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));

        // Задача выдана роботу: из очереди снята, реестр считает ее исполняемой.
        Assert.NotNull(stand.Queue.Remove(RobotTaskQueueItem.WmsKey(TaskId)));
        Assert.True(stand.Registry.TryStart(TaskId, OrderTestData.Serial));

        var running = stand.Worker.ExecuteAsync(Message(TaskId), OrderTestData.Serial, cts.Token);
        var order = await WaitOrderAsync(stand);

        await Cancellation(stand).HandleEventAsync(Event(TaskId, "Cancelled"), cts.Token);

        // Исполняемая задача: cancelOrder отправлен, офсет завершает итог, а не отмена.
        // Момент «итога еще нет» наблюдать нельзя: cancelOrder гасит заказ синхронно и фоновый
        // опрос сразу видит завершение, поэтому промежуточное состояние не проверяем.
        Assert.Contains(stand.Publisher.Actions, action => action.Payload.Contains("cancelOrder", StringComparison.Ordinal));

        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Cancelled,
            CompletedAt = stand.Time.Now,
        };
        await running;
        stand.Worker.CommitPending();

        var committed = Assert.Single(stand.Committer.Committed);
        Assert.Equal(11, committed.Offset.Value);
    }

    /// <summary>
    /// Граница коммита не перескакивает через неподтвержденный ранний офсет: первая задача
    /// снята из очереди отменой, вторая исполнена до конца (О-10, О-15).
    /// </summary>
    [Fact]
    public async Task Cancel_FirstQueuedThenFinished_CommitsBothOffsets()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload("T-FIRST"), cts.Token, At(10));
        await stand.Worker.EnqueueTaskAsync(Payload("T-SECOND"), cts.Token, At(11));

        await Cancellation(stand).HandleEventAsync(Event("T-FIRST", "Cancelled"), cts.Token);

        // Первый офсет закрыт отменой из очереди: граница дошла ровно до второго.
        var pending = Assert.Single(stand.Offsets.Pending());
        Assert.Equal(11, pending.Offset.Value);

        var running = stand.Worker.ExecuteAsync(Message("T-SECOND"), OrderTestData.Serial, cts.Token);
        var order = await WaitOrderAsync(stand, "T-SECOND");
        stand.Orders.Orders[order.OrderId] = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = stand.Time.Now,
        };
        await running;

        stand.Worker.CommitPending();
        var committed = Assert.Single(stand.Committer.Committed);
        Assert.Equal(12, committed.Offset.Value);
        Assert.Empty(stand.Offsets.Pending());
    }

    /// <summary>
    /// Отмена поздней задачи из очереди не сдвигает границу через неподтвержденную раннюю:
    /// коммитить нечего, пока ранняя задача стоит в очереди.
    /// </summary>
    [Fact]
    public async Task Cancel_LaterQueuedTask_DoesNotJumpOverEarlierOffset()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload("T-EARLY"), cts.Token, At(10));
        await stand.Worker.EnqueueTaskAsync(Payload("T-LATE"), cts.Token, At(11));

        await Cancellation(stand).HandleEventAsync(Event("T-LATE", "Cancelled"), cts.Token);

        // Поздний офсет закрыт, ранний еще нет: подтверждать нечего.
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Offsets.Pending());
        stand.Worker.CommitPending();
        Assert.Equal(0, stand.Committer.Commits);
    }

    [Fact]
    public async Task Shutdown_DoesNotCommitActiveTask()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stand.Worker.EnqueueTaskAsync(Payload(TaskId), cts.Token, At(10));

        using var stop = new CancellationTokenSource();
        var running = stand.Worker.ExecuteAsync(Message(TaskId), OrderTestData.Serial, stop.Token);
        await WaitOrderAsync(stand);
        stop.Cancel();
        await running;

        stand.Worker.CommitPending();

        // Остановка хоста: задача итога не получила, после рестарта она должна вернуться.
        Assert.Equal(0, stand.Committer.Commits);
    }

    private static TopicPartitionOffset At(long offset) => new(Partition, new Offset(offset));

    /// <summary>Обработчик отмены на том же стенде: трекер офсетов общий с читателем задач.</summary>
    private static TaskCancellationWorker Cancellation(WorkerStand stand) => new(
        new FixedOptions<KafkaOptions>(new KafkaOptions()),
        stand.Queue,
        stand.Registry,
        stand.Offsets,
        stand.Service,
        stand.Agvs,
        stand.Events,
        TestDirectionalQueues.Empty(),
        stand.Time,
        new RecordingLogger<TaskCancellationWorker>());

    /// <summary>Событие задачи в том же виде, что публикует обработчик задач.</summary>
    private static string Event(string taskId, string status) => JsonSerializer.Serialize(new
    {
        TaskId = taskId,
        Status = status,
    });

    private static WmsTask Message(string taskId) => new(
        taskId,
        OrderFixtures.MapId,
        DateTimeOffset.MinValue,
        [new WmsTaskAction(1, WorkerStand.PickNodeId, WmsTaskParser.PickUp)]);

    private static string Payload(string taskId) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["taskId"] = taskId,
        ["areaWmsId"] = OrderFixtures.MapId,
        ["actions"] = new[]
        {
            new Dictionary<string, object>
            {
                ["actionOrder"] = 1,
                ["location"] = WorkerStand.PickNodeId,
                ["actionType"] = WmsTaskParser.PickUp,
            },
        },
    });

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand) =>
        await WaitOrderAsync(stand, TaskId);

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand, string taskId)
    {
        var expected = SimpleTaskWorker.TaskOrderId(taskId);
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
