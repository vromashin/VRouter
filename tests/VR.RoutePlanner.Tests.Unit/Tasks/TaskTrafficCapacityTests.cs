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
