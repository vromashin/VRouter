using System.Text.Json;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Диспетчер задач при конфликте резерва трафика (этап 3): сначала пробуется следующий
/// кандидат, а когда кандидатов нет — задача возвращается в очередь с причиной
/// <c>CAPACITY_BLOCKED</c> и паузой того же типа, что у отказа принятия заказа.
/// </summary>
public sealed class TaskTrafficCapacityTests
{
    [Fact]
    public async Task Dispatch_CorridorBlocked_TakesNextCandidate()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Второй робот стенда свободен и на связи, но дальше от узла подбора.
        stand.Agvs.Add("98003", 0, 8);
        stand.States.Snapshots["98003"] = stand.Snapshot("98003");

        // Первому кандидату коридор занят чужим резервом трафика.
        stand.Traffic.Blocked["98001"] = (Guid.NewGuid(), "98009", "C-801-wa500-wa501");

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        var order = Assert.Single(stand.Orders.Snapshot());
        Assert.Equal("98003", order.AgvSerialNumber);

        // Первый робот получил отказ, второй выдан: задача ушла без возврата в очередь.
        Assert.Equal(["98001", "98003"], stand.Traffic.Reservations.Select(item => item.Serial));
        Assert.Equal(0, stand.Queue.Count);

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Dispatch_NoCandidateLeft_RequeuesWithCapacityBlocked()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Единственный робот: следующих кандидатов нет.
        stand.Traffic.Blocked["98001"] = (Guid.NewGuid(), "98009", "C-801-wa500-wa501");

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-2"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        await WaitAsync(() => stand.Log.Warnings.Any(message =>
            message.Contains(RobotTaskQueue.CodeCapacityBlocked, StringComparison.Ordinal)));

        Assert.Empty(stand.Orders.Snapshot());
        Assert.Equal(1, stand.Queue.Count);
        Assert.Equal(
            ["T-2"],
            stand.Queue.Snapshot(stand.Time.Now)
                .Select(item => Assert.IsType<WmsTask>(item.Payload).TaskId));

        // Пауза робота того же типа, что у отказа принятия заказа: повторной выдачи сразу нет.
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
    }

    /// <summary>
    /// Очередь направления этапа 6 (шаг 4): заказ не публикуется, задача возвращается в очередь
    /// с причиной <c>DIRECTION_QUEUE</c>, событие <c>Failed</c> не уходит, а повтор выдается
    /// следующим проходом после освобождения ресурса.
    /// </summary>
    [Fact]
    public async Task Dispatch_DirectionQueue_WaitsInQueueAndRetriesAfterRelease()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Направленный ресурс держит встречный робот: разрешение проезда не выдано.
        stand.Traffic.DirectionQueue["98001"] = (Guid.NewGuid(), "C-801-wa500-wa501", 1);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-3"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        await WaitAsync(() => stand.Log.Warnings.Any(message =>
            message.Contains(RobotTaskQueue.CodeDirectionQueue, StringComparison.Ordinal)));

        // Задача не провалилась: заказа нет, Failed не опубликован, задача снова в очереди.
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Empty(stand.Events.Payloads);
        Assert.Equal(1, stand.Queue.Count);

        // Ресурс освободился, пауза робота прошла: повтор выдает заказ.
        stand.Traffic.DirectionQueue.Clear();
        stand.Time.Now = stand.Time.Now.AddMinutes(2);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        Assert.Single(stand.Orders.Snapshot());
        Assert.Equal(0, stand.Queue.Count);
        Assert.DoesNotContain(stand.Events.Payloads, payload => payload.Contains("Failed", StringComparison.Ordinal));

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Dispatch_CorridorQueue_RequeuesWithoutAttemptGrowthOrFailed()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Узкий коридор занят: очередь коридора не выдала разрешение проезда.
        stand.Traffic.CorridorQueue["98001"] = (Guid.NewGuid(), "CORRIDOR:wa140", "98002", 2);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-6"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        await WaitAsync(() => stand.Log.Warnings.Any(message =>
            message.Contains(RobotTaskQueue.CodeCorridorQueue, StringComparison.Ordinal)
            && message.Contains("CORRIDOR:wa140", StringComparison.Ordinal)
            && message.Contains("позиция в очереди 2", StringComparison.Ordinal)));

        // Задача не провалилась: заказа нет, Failed не опубликован, задача снова в очереди.
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Empty(stand.Events.Payloads);
        Assert.Equal(1, stand.Queue.Count);

        // Попытка не расходуется: счетчик попыток задачи не создан и не увеличен.
        var attemptsField = typeof(SimpleTaskWorker).GetField(
            "_taskAttempts",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var attempts = (System.Collections.Concurrent.ConcurrentDictionary<string, int>)attemptsField
            .GetValue(stand.Worker)!;
        Assert.False(attempts.ContainsKey("T-6"));

        // Коридор освободился, короткая пауза прошла: повтор выдает заказ.
        stand.Traffic.CorridorQueue.Clear();
        stand.Time.Now = stand.Time.Now.AddSeconds(3);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        Assert.Single(stand.Orders.Snapshot());
        Assert.Equal(0, stand.Queue.Count);
        Assert.DoesNotContain(stand.Events.Payloads, payload => payload.Contains("Failed", StringComparison.Ordinal));

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    /// <summary>Ожидание условия в фоне: исполнение задачи идет вне цикла диспетчера.</summary>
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

    /// <summary>Сообщение задачи WMS: одно действие подбора в узле <see cref="WorkerStand.PickNodeId"/>.</summary>
    private static string TaskPayload(string taskId)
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
                    ["location"] = WorkerStand.PickNodeId,
                    ["actionType"] = WmsTaskParser.PickUp,
                },
            },
        };

        return JsonSerializer.Serialize(body);
    }
}
