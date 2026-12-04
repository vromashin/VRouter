using System.Collections.Concurrent;
using VR.RoutePlanner.Application.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Очередь состояния роботов: сообщения одного робота обрабатываются по порядку,
/// разные роботы идут параллельно, ошибка одного сообщения не убивает очередь.
/// </summary>
public sealed class RobotStateQueueTests
{
    [Fact]
    public async Task Enqueue_SameRobot_ProcessedInArrivalOrder()
    {
        var processed = new ConcurrentQueue<string>();
        var done = new TaskCompletionSource();
        var total = 20;

        await using var queue = new RobotStateQueue<string>(
            key: message => "98001",
            handler: (message, _) =>
            {
                processed.Enqueue(message);
                if (processed.Count == total)
                {
                    done.TrySetResult();
                }

                return Task.CompletedTask;
            },
            stopping: CancellationToken.None);

        for (var index = 0; index < total; index++)
        {
            queue.Enqueue($"painting-{index}");
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            Enumerable.Range(0, total).Select(index => $"painting-{index}"),
            processed);
    }

    [Fact]
    public async Task Enqueue_DifferentRobots_ProcessedInParallel()
    {
        var started = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        foreach (var serial in new[] { "98001", "98002", "98003" })
        {
            started[serial] = new TaskCompletionSource();
        }

        await using var queue = new RobotStateQueue<string>(
            key: message => message,
            handler: async (message, ct) =>
            {
                started[message].TrySetResult();

                // Ждем остальных: параллельная обработка разблокирует всех.
                await Task.WhenAll(started.Values.Select(item => item.Task))
                    .WaitAsync(TimeSpan.FromSeconds(5), ct);
            },
            stopping: CancellationToken.None);

        foreach (var serial in started.Keys)
        {
            queue.Enqueue(serial);
        }

        await Task.WhenAll(started.Values.Select(item => item.Task)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Enqueue_HandlerThrows_QueueKeepsWorking()
    {
        var processed = new ConcurrentQueue<string>();
        var done = new TaskCompletionSource();

        await using var queue = new RobotStateQueue<string>(
            key: _ => "98001",
            handler: (message, _) =>
            {
                if (message == "плохое")
                {
                    throw new InvalidOperationException("сбой обработки");
                }

                processed.Enqueue(message);
                done.TrySetResult();
                return Task.CompletedTask;
            },
            stopping: CancellationToken.None);

        queue.Enqueue("плохое");
        queue.Enqueue("хорошее");

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["хорошее"], processed);
    }

    [Fact]
    public async Task DisposeAsync_waitsForPendingMessages()
    {
        var processed = new ConcurrentQueue<string>();
        var queue = new RobotStateQueue<string>(
            key: _ => "98001",
            handler: async (message, _) =>
            {
                await Task.Delay(20);
                processed.Enqueue(message);
            },
            stopping: CancellationToken.None);

        queue.Enqueue("первое");
        queue.Enqueue("второе");

        await queue.DisposeAsync();

        Assert.Equal(["первое", "второе"], processed);
    }
}
