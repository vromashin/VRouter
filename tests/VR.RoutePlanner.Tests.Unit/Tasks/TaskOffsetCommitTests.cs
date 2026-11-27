using System.Text.Json;
using Confluent.Kafka;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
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

    private static async Task<RobotOrder> WaitOrderAsync(WorkerStand stand)
    {
        var expected = SimpleTaskWorker.TaskOrderId(TaskId);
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
