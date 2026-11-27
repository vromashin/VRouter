using System.Text.Json;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Legacy;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Пороги заряда при выдаче задачи WMS роботу в парковке и на зарядке, отправка
/// <c>stopCharging</c> и ожидание снятия признака заряда (О-14).
/// </summary>
public sealed class SimpleTaskWorkerChargingTests
{
    [Fact]
    public async Task Dispatch_RobotInParkingAboveLowerLimit_TakesTask()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var row = SetRobot(stand, WorkerStand.ParkingNodeId, battery: 50);

        await stand.Worker.EnqueueTaskAsync(Payload("T-P1"), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);
        Assert.Equal(0, stand.Queue.Count);
        Assert.Equal(row.SerialNumber, Assert.Single(stand.Orders.Snapshot()).AgvSerialNumber);

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Dispatch_RobotInParkingBelowLowerLimit_DoesNotTakeTask()
    {
        // Разряженного робота в парковке забирает автозарядка: задачу он не получает.
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SetRobot(stand, WorkerStand.ParkingNodeId, battery: 10);

        await stand.Worker.EnqueueTaskAsync(Payload("T-P2"), cts.Token);

        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Orders.Snapshot());
    }

    [Fact]
    public async Task Dispatch_RobotOnChargingBelowTargetLimit_DoesNotTakeTask()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SetRobot(stand, WorkerStand.ChargingNodeId, battery: 50, charging: true);

        await stand.Worker.EnqueueTaskAsync(Payload("T-C1"), cts.Token);

        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Empty(stand.Publisher.Actions);
    }

    [Fact]
    public async Task Dispatch_RobotOnOrdinaryNodeLowBattery_TakesTask()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        SetRobot(stand, stand.Start.NodeId, battery: 5);

        await stand.Worker.EnqueueTaskAsync(Payload("T-N1"), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Execute_RobotOnCharging_SendsStopChargingBeforeOrder()
    {
        var stand = new WorkerStand(chargingOptions: new ChargingOptions
        {
            PollSeconds = 0.1,
            StopChargingTimeoutSeconds = 5,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var row = SetRobot(stand, WorkerStand.ChargingNodeId, battery: 90, charging: true);

        await stand.Worker.EnqueueTaskAsync(Payload("T-C2"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        // Первым уходит stopCharging, заказа до снятия признака заряда нет.
        await WaitAsync(() => stand.Publisher.Actions.Count == 1);
        var action = stand.Publisher.Actions[0];
        Assert.Equal(row.SerialNumber, action.Serial);
        Assert.Contains($"\"actionType\":\"{ChargingNodeAction.StopActionType}\"", action.Payload);
        Assert.Empty(stand.Orders.Snapshot());

        // Робот снял признак заряда: заказ создается, задача исполняется.
        row.IsCharging = false;
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("снял признак зарядки", StringComparison.Ordinal));

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    [Fact]
    public async Task Execute_ChargingNotStopped_ReturnsTaskToQueueWithReason()
    {
        var stand = new WorkerStand(chargingOptions: new ChargingOptions
        {
            PollSeconds = 0.1,
            StopChargingTimeoutSeconds = 0.2,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        SetRobot(stand, WorkerStand.ChargingNodeId, battery: 90, charging: true);

        await stand.Worker.EnqueueTaskAsync(Payload("T-C3"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        // Признак заряда не снялся: заказа нет, задача вернулась в очередь с причиной.
        await WaitAsync(() => stand.Queue.Count == 1);
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Contains(
            stand.Log.Warnings,
            message => message.Contains(RobotTaskQueue.CodeChargingNotStopped, StringComparison.Ordinal));

        // Робот пропускается паузой: повторной выдачи тому же роботу нет.
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
    }

    /// <summary>Ставит робота стенда в заданный узел с зарядом.</summary>
    private static LegacyAgvRecord SetRobot(
        WorkerStand stand,
        string nodeId,
        double battery,
        bool charging = false)
    {
        var row = Assert.Single(stand.Agvs.Rows);
        row.LastNodeId = nodeId;
        row.BatteryCharge = battery;
        row.IsCharging = charging;
        return row;
    }

    /// <summary>Сообщение задачи WMS с одним действием подбора.</summary>
    private static string Payload(string taskId) => JsonSerializer.Serialize(
        new Dictionary<string, object>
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
}
