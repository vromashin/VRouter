using System.Text.Json;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Legacy;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using VR.RoutePlanner.Workers;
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
    public async Task Execute_RobotOnCharging_DoesNotSendStopChargingByDefault()
    {
        var stand = new WorkerStand(chargingOptions: new ChargingOptions
        {
            PollSeconds = 0.1,
            StopChargingTimeoutSeconds = 5,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        SetRobot(stand, WorkerStand.ChargingNodeId, battery: 90, charging: true);

        await stand.Worker.EnqueueTaskAsync(Payload("T-C4"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        // По умолчанию служебная команда не отправляется: симулятор оставляет ее в WAITING
        // и после этого отклоняет заказы. Заказ создается сразу.
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);
        Assert.Empty(stand.Publisher.Actions);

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
            SendStopCharging = true,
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
            SendStopCharging = true,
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

    /// <summary>
    /// Свежее состояние переопределяет строку <c>Agvs</c>: строка еще показывает прежний заряд,
    /// а робот уже разряжен, и задачу он не получает (О-14).
    /// </summary>
    [Fact]
    public async Task Dispatch_FreshStateBelowLowerLimit_OverridesParkingRow()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var row = SetRobot(stand, WorkerStand.ParkingNodeId, battery: 90);
        stand.States.Snapshots[row.SerialNumber!] = State(stand, row, WorkerStand.ParkingNodeId, 15);

        await stand.Worker.EnqueueTaskAsync(Payload("T-F1"), cts.Token);

        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Orders.Snapshot());
    }

    /// <summary>
    /// Свежее состояние переопределяет строку <c>Agvs</c> и в обратную сторону: строка еще
    /// показывает разряд, а робот уже заряжен, и задачу он получает (О-14).
    /// </summary>
    [Fact]
    public async Task Dispatch_FreshStateAboveLowerLimit_OverridesParkingRow()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var row = SetRobot(stand, WorkerStand.ParkingNodeId, battery: 5);
        stand.States.Snapshots[row.SerialNumber!] = State(stand, row, WorkerStand.ParkingNodeId, 90);

        await stand.Worker.EnqueueTaskAsync(Payload("T-F2"), cts.Token);

        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);
        Assert.Equal(row.SerialNumber, Assert.Single(stand.Orders.Snapshot()).AgvSerialNumber);

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    /// <summary>
    /// Устаревшее состояние заменяется строкой <c>Agvs</c> с предупреждением в журнале, и это
    /// предупреждение пишется один раз на робота, а не на каждый проход диспетчера (О-14).
    /// </summary>
    [Fact]
    public async Task Dispatch_StaleState_FallsBackToAgvsRowWithSingleWarning()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var row = SetRobot(stand, WorkerStand.ParkingNodeId, battery: 10);

        // Состояние получено больше Routing:Kafka:StateFreshSeconds назад: решает строка Agvs,
        // где заряд 10 и парковка, а не устаревшие 90.
        stand.States.Snapshots[row.SerialNumber!] = State(stand, row, WorkerStand.ParkingNodeId, 90)
            with { ReceivedAt = stand.Time.Now - TimeSpan.FromMinutes(1) };

        await stand.Worker.EnqueueTaskAsync(Payload("T-S1"), cts.Token);

        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Orders.Snapshot());
        Assert.Single(stand.Log.Warnings, message =>
            message.Contains("состояние устарело", StringComparison.Ordinal));
    }

    /// <summary>
    /// Возврат из зарядки идет общим путем возврата в очередь: реестр задачу забывает (она снова
    /// ожидает, а не исполняется), а ожидание в очереди продолжается с первой постановки (О-15).
    /// </summary>
    [Fact]
    public async Task Execute_ChargingNotStopped_ForgetsRegistryAndKeepsWait()
    {
        var stand = ChargingStandWithStop();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        SetRobot(stand, WorkerStand.ChargingNodeId, battery: 90, charging: true);

        var first = stand.Time.Now;
        await stand.Worker.EnqueueTaskAsync(Payload("T-C5"), cts.Token);

        // Выдача происходит позже первой постановки: без сохранения enqueuedAt ожидание обнулилось бы.
        stand.Time.Now = first.AddSeconds(5);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));

        await WaitAsync(() => stand.Queue.Count == 1);
        Assert.Empty(stand.Orders.Snapshot());

        // Реестр задачу не держит: отмена WMS уйдет в ветку «в очереди», а не «исполняется».
        Assert.DoesNotContain(stand.Registry.Running(), run => run.TaskId == "T-C5");
        Assert.False(stand.Registry.Contains("T-C5"));

        var requeued = stand.Queue.Remove(RobotTaskQueueItem.WmsKey("T-C5"));
        Assert.NotNull(requeued);
        Assert.Equal(first, requeued.EnqueuedAt);

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    /// <summary>
    /// Отмена WMS задачи, возвращенной из зарядки (О-10): заказа у робота нет, cancelOrder
    /// не отправляется, задача снимается с очереди и повторно не выдается. Повторное событие
    /// отмены ничего не публикует: задача уже снята.
    /// </summary>
    [Fact]
    public async Task Cancel_ChargingRequeue_NoCancelOrderAndNoRedelivery()
    {
        var stand = ChargingStandWithStop();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        SetRobot(stand, WorkerStand.ChargingNodeId, battery: 90, charging: true);

        await stand.Worker.EnqueueTaskAsync(Payload("T-C6"), cts.Token);
        Assert.True(await stand.Worker.DispatchOnceAsync(cts.Token));
        await WaitAsync(() => stand.Queue.Count == 1);

        var cancellation = Cancellation(stand);
        var actionsBefore = stand.Publisher.Actions.Count;
        await cancellation.HandleEventAsync(CancelEvent("T-C6"), cts.Token);

        // Робот заказа не получал: cancelOrder не уходит, наружу ничего не публикуется.
        Assert.Equal(actionsBefore, stand.Publisher.Actions.Count);
        Assert.DoesNotContain(
            stand.Publisher.Actions,
            action => action.Payload.Contains("cancelOrder", StringComparison.Ordinal));
        Assert.Empty(stand.Events.Payloads);
        Assert.Equal(0, stand.Queue.Count);

        // Повторная выдача не происходит, повтор события отмены ничего не меняет.
        Assert.False(await stand.Worker.DispatchOnceAsync(cts.Token));
        await cancellation.HandleEventAsync(CancelEvent("T-C6"), cts.Token);
        Assert.Empty(stand.Events.Payloads);
        Assert.Equal(0, stand.Queue.Count);
        Assert.Equal(actionsBefore, stand.Publisher.Actions.Count);

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    /// <summary>Стенд с включенной отправкой <c>stopCharging</c> и коротким таймаутом ожидания.</summary>
    private static WorkerStand ChargingStandWithStop() => new(chargingOptions: new ChargingOptions
    {
        PollSeconds = 0.1,
        StopChargingTimeoutSeconds = 0.2,
        SendStopCharging = true,
    });

    /// <summary>Обработчик отмены на том же стенде: очередь, реестр и трекер офсетов общие.</summary>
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

    /// <summary>Событие отмены задачи в том же виде, что публикует обработчик задач.</summary>
    private static string CancelEvent(string taskId) => JsonSerializer.Serialize(new
    {
        TaskId = taskId,
        Status = "Cancelled",
    });

    /// <summary>
    /// Пороги О-14 считаются по свежему состоянию: парковка 15 и 90, станция 60 и 85,
    /// обычный узел с низким зарядом.
    /// </summary>
    [Theory]
    [InlineData(WorkerStand.ParkingNodeId, 15, false)]
    [InlineData(WorkerStand.ParkingNodeId, 90, true)]
    [InlineData(WorkerStand.ChargingNodeId, 60, false)]
    [InlineData(WorkerStand.ChargingNodeId, 85, true)]
    [InlineData("wa500", 5, true)]
    public async Task Dispatch_ChargePolicy_IsBuiltOnFreshState(string nodeId, double battery, bool expected)
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var row = Assert.Single(stand.Agvs.Rows);

        // Строка Agvs намеренно противоречит состоянию: решение принимается по состоянию.
        row.LastNodeId = nodeId;
        row.BatteryCharge = expected ? 0 : 100;
        stand.States.Snapshots[row.SerialNumber!] = State(stand, row, nodeId, battery);

        await stand.Worker.EnqueueTaskAsync(Payload($"T-TH-{nodeId}-{battery:F0}"), cts.Token);

        Assert.Equal(expected, await stand.Worker.DispatchOnceAsync(cts.Token));

        await cts.CancelAsync();
        await stand.Worker.DrainAsync();
    }

    /// <summary>
    /// Ставит робота стенда в заданный узел с зарядом: свежее состояние робота (О-14) и строка
    /// <c>Agvs</c> получают одинаковые значения.
    /// </summary>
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
        stand.States.Snapshots[row.SerialNumber!] = State(stand, row, nodeId, battery, charging);
        return row;
    }

    /// <summary>
    /// Свежее состояние робота стенда в узле с зарядом. Позиция берется из узла: стартовый узел
    /// заказа определяется по <c>lastNodeId</c>, только если робот стоит рядом с ним.
    /// </summary>
    private static RobotSnapshot State(
        WorkerStand stand,
        LegacyAgvRecord row,
        string nodeId,
        double battery,
        bool charging = false)
    {
        var node = stand.Graph.Nodes.Values.First(candidate => candidate.NodeId == nodeId);
        return stand.Snapshot(row.SerialNumber!) with
        {
            LastNodeId = nodeId,
            PositionX = node.X,
            PositionY = node.Y,
            BatteryCharge = battery,
            Charging = charging,
        };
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
