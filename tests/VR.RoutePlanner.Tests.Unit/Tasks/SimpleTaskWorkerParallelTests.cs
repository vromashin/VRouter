using System.Text.Json;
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
/// Параллельная выдача задач (О-6, О-12): диспетчер ведет учет занятых роботов, исполняет
/// задачи в фоне и выдает следующую задачу сразу, как только освобождается робот.
/// </summary>
public sealed class SimpleTaskWorkerParallelTests
{
    private const string FirstSerial = OrderTestData.Serial;

    private const string SecondSerial = "98002";

    [Fact]
    public async Task Dispatch_TwoFreeRobots_StartsBothTasks()
    {
        var stand = TwoRobots();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", priority: 0), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-2", priority: 0), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 2);

        Assert.Equal(0, stand.Queue.Count);
        Assert.Equal(
            [FirstSerial, SecondSerial],
            stand.Orders.Snapshot()
                .Select(order => order.AgvSerialNumber)
                .OrderBy(serial => serial, StringComparer.Ordinal)
                .ToList());
        Assert.Equal(
            ["T-1", "T-2"],
            stand.Registry.Running().Select(run => run.TaskId).OrderBy(id => id, StringComparer.Ordinal).ToList());

        await StopAsync(stand, cts);
    }

    [Fact]
    public async Task Dispatch_TwoTasksOneRobot_SecondStaysQueued()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", priority: 0), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-2", priority: 0), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        // Второго робота нет: вторая задача ждет освобождения первого.
        Assert.Equal(1, stand.Queue.Count);
        var run = Assert.Single(stand.Registry.Running());
        Assert.Equal(FirstSerial, run.SerialNumber);

        // Заказ закрывается только после последнего плеча: иначе исполнение создаст следующий.
        MarkAtPick(stand);
        await WaitLastLegAsync(stand);
        MarkUnloaded(stand);
        var order = Assert.Single(stand.Orders.Snapshot());
        await stand.Orders.SaveAsync(order with { Status = RobotOrderStatuses.Completed }, cts.Token);

        // Робот освобождается: вторая задача выдается тому же роботу.
        await WaitDispatchedAsync(stand, cts.Token);
        await WaitAsync(() => stand.Orders.Snapshot().Count == 2);
        Assert.Equal(0, stand.Queue.Count);

        await StopAsync(stand, cts);
    }

    [Fact]
    public async Task Dispatch_ReleasedRobot_TakesNextTaskByPriority()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-A", priority: 0), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-B", priority: 5), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-C", priority: 1), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);
        Assert.Equal(2, stand.Queue.Count);

        MarkAtPick(stand);
        await WaitLastLegAsync(stand);
        MarkUnloaded(stand);
        var first = Assert.Single(stand.Orders.Snapshot());
        Assert.Equal("TSK:T-A", first.OrderId);
        await stand.Orders.SaveAsync(first with { Status = RobotOrderStatuses.Completed }, cts.Token);

        await WaitDispatchedAsync(stand, cts.Token);
        await WaitAsync(() => stand.Orders.Snapshot().Count == 2);

        // Порядок выдачи не изменился: после T-A берется T-C (приоритет 1), а не T-B (5).
        var orderIds = stand.Orders.Snapshot().Select(order => order.OrderId).ToList();
        Assert.Contains("TSK:T-C", orderIds);
        Assert.DoesNotContain("TSK:T-B", orderIds);
        Assert.Equal("T-C", Assert.Single(stand.Registry.Running()).TaskId);
        Assert.Equal(RobotTaskRunState.Finished, stand.Registry.Find("T-A")!.State);

        await StopAsync(stand, cts);
    }

    [Fact]
    public async Task Cancel_FindsRobotExecutingTheTask()
    {
        var stand = TwoRobots();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", priority: 0), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-2", priority: 0), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Registry.Running().Count == 2);

        // Отменяется вторая задача: робот берется из реестра, а не из общего признака занятости.
        var run = stand.Registry.Find("T-2");
        Assert.NotNull(run);
        Assert.Equal(SecondSerial, run.SerialNumber);

        var worker = CancellationWorker(stand);
        await worker.HandleEventAsync(Event("T-2"), CancellationToken.None);

        var action = Assert.Single(stand.Publisher.Actions);
        Assert.Equal(run.SerialNumber, action.Serial);
        Assert.Contains("cancelOrder", action.Payload, StringComparison.Ordinal);
        Assert.Equal(FirstSerial, stand.Registry.Find("T-1")!.SerialNumber);
        Assert.False(stand.Registry.IsCancelRequested("T-1"));

        await StopAsync(stand, cts);
    }

    [Fact]
    public async Task Stop_DoesNotFailRunningTasks()
    {
        var stand = TwoRobots();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-1", priority: 0), cts.Token);
        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-2", priority: 0), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Registry.Running().Count == 2);

        // Останов хоста: токен диспетчера отменяется, задачи дожидаются в DrainAsync.
        cts.Cancel();
        await stand.Worker.DrainAsync();

        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("остановкой сервиса", StringComparison.Ordinal));
        Assert.All(stand.Registry.Running(), run => Assert.Equal(RobotTaskRunState.Running, run.State));
    }

    /// <summary>Робот доехал до точки подбора и взял груз: следующее плечо можно публиковать.</summary>
    private static void MarkAtPick(WorkerStand stand)
    {
        var row = stand.Agvs.Rows.First();
        row.LastNodeId = stand.Pick.NodeId;
        row.Driving = false;
        row.HasLoad = true;
    }

    /// <summary>Робот доехал до точки выгрузки и снял груз: робот свободен.</summary>
    private static void MarkUnloaded(WorkerStand stand)
    {
        var row = stand.Agvs.Rows.First();
        row.LastNodeId = stand.Drop.NodeId;
        row.Driving = false;
        row.HasLoad = false;
    }

    /// <summary>Стенд с двумя свободными роботами в начале карты.</summary>
    private static WorkerStand TwoRobots()
    {
        var stand = new WorkerStand();
        stand.Agvs.Rows.Clear();
        stand.Agvs.Add(FirstSerial, stand.Start.X, stand.Start.Y);
        stand.Agvs.Add(SecondSerial, stand.Start.X, stand.Start.Y);
        stand.States.Snapshots[SecondSerial] = stand.Snapshot(SecondSerial);
        return stand;
    }

    /// <summary>Останавливает задачи стенда: отмена токена и ожидание запущенных исполнений.</summary>
    private static async Task StopAsync(WorkerStand stand, CancellationTokenSource cts)
    {
        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    private static TaskCancellationWorker CancellationWorker(WorkerStand stand) =>
        new(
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

    /// <summary>Ждет, пока исполнение задачи опубликует последнее плечо.</summary>
    private static Task WaitLastLegAsync(WorkerStand stand) =>
        WaitAsync(() => stand.Log.Entries.Any(entry =>
            entry.Message.Contains($"шаг {WorkerStand.DropNodeId}", StringComparison.Ordinal)));

    private static async Task WaitDispatchedAsync(WorkerStand stand, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (await stand.Worker.DispatchOnceAsync(ct))
            {
                return;
            }

            await Task.Delay(10, ct);
        }

        Assert.Fail("Задача не выдана за 10 секунд");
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

    /// <summary>Событие отмены задачи в том же виде, что публикует обработчик задач.</summary>
    private static string Event(string taskId) => JsonSerializer.Serialize(new
    {
        TaskId = taskId,
        Status = "Cancelled",
    });

    /// <summary>Сообщение задачи WMS: действия подбора и выгрузки.</summary>
    private static string TaskPayload(string taskId, int priority)
    {
        var items = new[] { WorkerStand.PickNodeId, WorkerStand.DropNodeId }
            .Select((location, index) => new Dictionary<string, object>
            {
                ["actionOrder"] = index + 1,
                ["location"] = location,
                ["actionType"] = index == 0 ? WmsTaskParser.PickUp : WmsTaskParser.DropOff,
            })
            .ToList();

        var body = new Dictionary<string, object>
        {
            ["taskId"] = taskId,
            ["areaWmsId"] = OrderFixtures.MapId,
            ["priority"] = priority,
            ["actions"] = items,
        };

        return JsonSerializer.Serialize(body);
    }
}
