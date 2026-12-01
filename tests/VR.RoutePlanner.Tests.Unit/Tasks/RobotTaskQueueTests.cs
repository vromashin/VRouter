using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Tests.Unit.Robots;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Проверки очереди задач робота: порядок выдачи (О-2), дедупликация (О-3), голодание (О-4)
/// и пределы (О-5). Критерии приемки спеки 1-8.
/// </summary>
public sealed class RobotTaskQueueTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TryDequeue_HighestPriorityBeatsNumber()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        queue.Enqueue(RobotTaskQueueItem.Wms("plain", Start, priority: -500, payload: "plain"));
        queue.Enqueue(RobotTaskQueueItem.Wms("top", Start, priority: 100, isHighestPriority: true, payload: "top"));

        Assert.Equal("top|plain", Order(queue, Start));
    }

    [Fact]
    public void TryDequeue_SamePriority_OrderedByCreatedAtThenBySequence()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        queue.Enqueue(RobotTaskQueueItem.Wms("t-1", Start.AddMinutes(-5), payload: "early"));
        queue.Enqueue(RobotTaskQueueItem.Wms("t-2", Start.AddMinutes(-1), payload: "first-of-pair"));
        queue.Enqueue(RobotTaskQueueItem.Wms("t-3", Start.AddMinutes(-1), payload: "second-of-pair"));

        Assert.Equal("early|first-of-pair|second-of-pair", Order(queue, Start));
    }

    [Fact]
    public void Enqueue_SameTaskIdTwice_RefusedAsDuplicate()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);

        var first = queue.Enqueue(RobotTaskQueueItem.Wms("task-1", Start));
        var second = queue.Enqueue(RobotTaskQueueItem.Wms("task-1", Start));

        Assert.True(first.Queued);
        Assert.False(second.Queued);
        Assert.Equal(RobotTaskQueue.CodeDuplicate, second.Reason);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void Enqueue_OperatorRequest_DeduplicatedBySerialKindAndTarget()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);

        Assert.True(EnqueueOperator(queue, "98001", RobotTaskKind.MoveToNode, "n-1"));
        Assert.False(EnqueueOperator(queue, "98001", RobotTaskKind.MoveToNode, "n-1"));
        Assert.True(EnqueueOperator(queue, "98001", RobotTaskKind.MoveToNode, "n-2"));
        Assert.True(EnqueueOperator(queue, "98002", RobotTaskKind.MoveToNode, "n-1"));
        Assert.True(EnqueueOperator(queue, "98001", RobotTaskKind.MoveToCharge, "n-1"));
        Assert.True(EnqueueOperator(queue, "98001", RobotTaskKind.MoveToNode, null));

        Assert.Equal(5, queue.Count);
    }

    [Fact]
    public void Enqueue_AutoRequest_DeduplicatedBySerialAndKind()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);

        Assert.True(queue.Enqueue(RobotTaskQueueItem.Auto("98001", RobotTaskKind.MoveToCharge, Start)).Queued);
        Assert.False(queue.Enqueue(RobotTaskQueueItem.Auto("98001", RobotTaskKind.MoveToCharge, Start)).Queued);
        Assert.True(queue.Enqueue(RobotTaskQueueItem.Auto("98001", RobotTaskKind.MoveToParking, Start)).Queued);
        Assert.True(queue.Enqueue(RobotTaskQueueItem.Auto("98002", RobotTaskKind.MoveToCharge, Start)).Queued);

        Assert.Equal(3, queue.Count);
    }

    [Fact]
    public void TryDequeue_AgedTaskOvertakesFreshOneButNotHighest()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        queue.Enqueue(RobotTaskQueueItem.Wms("aged", Start, priority: 5, payload: "aged"));

        // Ожидание 20 минут при AgingAfterMinutes=10 и AgingStep=1: эффективный приоритет 5 - 10 = -5.
        time.Now = Start.AddMinutes(20);
        queue.Enqueue(RobotTaskQueueItem.Wms("fresh", time.Now, priority: 0, payload: "fresh"));
        queue.Enqueue(RobotTaskQueueItem.Wms("top", time.Now, priority: 100, isHighestPriority: true, payload: "top"));

        Assert.Equal("top|aged|fresh", Order(queue, time.Now));
    }

    [Fact]
    public void TryDequeue_EffectivePriority_StopsAtConfiguredMinimum()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        queue.Enqueue(RobotTaskQueueItem.Wms("old", Start, priority: 0, payload: "old"));

        // 20 часов ожидания дают сдвиг 1190, но эффективный приоритет ограничен -1000.
        time.Now = Start.AddHours(20);
        queue.Enqueue(RobotTaskQueueItem.Wms("low", time.Now, priority: -1050, payload: "low"));

        Assert.Equal("low|old", Order(queue, time.Now));
    }

    [Fact]
    public void Enqueue_OverMaxQueueLength_RefusedAsQueueFull()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time, options => options.MaxQueueLength = 2);

        Assert.True(queue.Enqueue(RobotTaskQueueItem.Wms("t-1", Start)).Queued);
        Assert.True(queue.Enqueue(RobotTaskQueueItem.Wms("t-2", Start)).Queued);
        var third = queue.Enqueue(RobotTaskQueueItem.Wms("t-3", Start));

        Assert.False(third.Queued);
        Assert.Equal(RobotTaskQueue.CodeQueueFull, third.Reason);
        Assert.Equal(2, queue.Count);
    }

    [Fact]
    public void PurgeExpired_AfterMaxWaitMinutes_RemovesTaskAsTimeout()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        queue.Enqueue(RobotTaskQueueItem.Wms("t-1", Start, payload: "t-1"));

        Assert.Empty(queue.PurgeExpired(Start.AddMinutes(29)));
        Assert.Equal(1, queue.Count);

        var removed = queue.PurgeExpired(Start.AddMinutes(30));

        var single = Assert.Single(removed);
        Assert.Equal(RobotTaskQueue.CodeQueueTimeout, single.Reason);
        Assert.Equal("t-1", single.Item.Payload);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void Snapshot_ReturnsSameOrderAsTryDequeue()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        queue.Enqueue(RobotTaskQueueItem.Wms("t-1", Start.AddMinutes(-3), priority: 10, payload: "ten-early"));
        queue.Enqueue(RobotTaskQueueItem.Wms("t-2", Start.AddMinutes(-2), priority: 10, payload: "ten-late"));
        queue.Enqueue(RobotTaskQueueItem.Wms("t-3", Start, priority: -5, payload: "minus-five"));
        queue.Enqueue(RobotTaskQueueItem.Wms("t-4", Start, priority: 100, isHighestPriority: true, payload: "top"));

        var snapshot = queue.Snapshot(Start);

        Assert.Equal(
            "top|minus-five|ten-early|ten-late",
            string.Join('|', snapshot.Select(item => item.Payload as string)));
        Assert.Equal(4, queue.Count);
        Assert.Equal("top|minus-five|ten-early|ten-late", Order(queue, Start));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void Remove_TakesTaskByKey()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);
        var kept = queue.Enqueue(RobotTaskQueueItem.Wms("t-1", Start, payload: "kept"));
        var cancelled = queue.Enqueue(RobotTaskQueueItem.Wms("t-2", Start, payload: "cancelled"));

        var removed = queue.Remove(cancelled.Item.Key);

        Assert.NotNull(removed);
        Assert.Equal("cancelled", removed!.Payload);
        Assert.Equal(1, queue.Count);
        Assert.Null(queue.Remove(cancelled.Item.Key));
        Assert.Equal("kept", queue.TryDequeue(Start)!.Payload);
        Assert.Equal("kept", kept.Item.Payload);
    }

    [Fact]
    public void Enqueue_FillsEnqueuedAtAndSequence()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time);

        var first = queue.Enqueue(RobotTaskQueueItem.Wms("t-1", Start.AddHours(-1)));
        time.Now = Start.AddMinutes(3);
        var second = queue.Enqueue(RobotTaskQueueItem.Wms("t-2", Start.AddHours(-1)));

        Assert.Equal(Start, first.Item.EnqueuedAt);
        Assert.Equal(Start.AddMinutes(3), second.Item.EnqueuedAt);
        Assert.True(first.Item.Sequence < second.Item.Sequence);
    }

    [Fact]
    public async Task Enqueue_FromManyThreads_KeepsEveryUniqueTask()
    {
        var time = new TestTimeProvider(Start);
        var queue = Create(time, options => options.MaxQueueLength = 400);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var index = 0; index < 25; index++)
            {
                queue.Enqueue(RobotTaskQueueItem.Wms($"t-{worker}-{index}", Start));
            }
        })));

        var snapshot = queue.Snapshot(Start);
        Assert.Equal(200, queue.Count);
        Assert.Equal(200, snapshot.Count);
        Assert.Equal(200, snapshot.Select(item => item.Sequence).Distinct().Count());
    }

    private static RobotTaskQueue Create(TestTimeProvider time, Action<TaskQueueOptions>? configure = null)
    {
        var options = new TaskQueueOptions();
        configure?.Invoke(options);
        return new RobotTaskQueue(Options.Create(options), time);
    }

    private static bool EnqueueOperator(RobotTaskQueue queue, string serial, RobotTaskKind kind, string? target) =>
        queue.Enqueue(RobotTaskQueueItem.Operator(serial, kind, target, Start)).Queued;

    /// <summary>Порядок выдачи очереди: полезные нагрузки через <c>|</c>.</summary>
    private static string Order(RobotTaskQueue queue, DateTimeOffset now)
    {
        var order = new List<string?>();
        while (queue.TryDequeue(now) is { } item)
        {
            order.Add(item.Payload as string);
        }

        return string.Join('|', order);
    }
}
