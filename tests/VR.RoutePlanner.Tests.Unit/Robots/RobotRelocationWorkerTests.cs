using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Support;
using VR.RoutePlanner.Workers;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Тик фонового сервиса автопереездов: пакет зарядки (приоритет по заряду), пакет парковки
/// после простоя, пауза между попытками, событие завершения заряда на робота.
/// </summary>
public sealed class RobotRelocationWorkerTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task TickAsync_ChargePriority_LowestBatteryGoesFirst()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 18);
        harness.States.Snapshots[RelocationFixtures.OtherSerial] = RelocationFixtures.Snapshot(
            RelocationFixtures.OtherSerial,
            battery: 10,
            lastNodeId: "wa101",
            y: 20);

        await CreateWorker(harness).TickAsync(Ct);

        var order = Assert.Single(harness.Repository.Orders).Value;
        Assert.Equal(RelocationFixtures.OtherSerial, order.AgvSerialNumber);
        Assert.Equal("ch1", order.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_TwoTicksInARow_ProduceSingleOrder()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 15);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        await worker.TickAsync(Ct);

        Assert.Single(harness.Repository.Orders);
        Assert.Single(harness.Composer.Requests);
    }

    [Fact]
    public async Task TickAsync_BusyStation_WaitsRetryDelayBeforeNextAttempt()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 15);
        harness.States.Snapshots[RelocationFixtures.OtherSerial] = RelocationFixtures.Snapshot(
            RelocationFixtures.OtherSerial,
            battery: 90,
            lastNodeId: "ch1",
            x: 5,
            y: 0);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        Assert.Empty(harness.Repository.Orders);

        // Станция освободилась, но пауза повтора 60 с еще не истекла: заказ не создается.
        harness.States.Snapshots.Remove(RelocationFixtures.OtherSerial);
        harness.Time.Now = harness.Time.Now.AddSeconds(5);
        await worker.TickAsync(Ct);
        Assert.Empty(harness.Repository.Orders);

        harness.Time.Now = harness.Time.Now.AddSeconds(61);
        await worker.TickAsync(Ct);
        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_MaxAttempts_StopsRetryLoop()
    {
        var options = new ChargingOptions { MaxAttempts = 2, RetryDelaySeconds = 0 };
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1), options);
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 15);
        harness.States.Snapshots[RelocationFixtures.OtherSerial] = RelocationFixtures.Snapshot(
            RelocationFixtures.OtherSerial,
            battery: 90,
            lastNodeId: "ch1",
            x: 5,
            y: 0);
        var worker = CreateWorker(harness, options);

        for (var tick = 0; tick < 4; tick++)
        {
            await worker.TickAsync(Ct);
        }

        // После MaxAttempts попыток заказы не создаются и сборщик не вызывается.
        Assert.Empty(harness.Repository.Orders);
        Assert.Empty(harness.Composer.Requests);
    }

    [Fact]
    public async Task TickAsync_BusyRobot_DoesNotBlockOtherRobot()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 15);
        harness.States.Snapshots[RelocationFixtures.OtherSerial] = RelocationFixtures.Snapshot(
            RelocationFixtures.OtherSerial,
            battery: 5,
            lastNodeId: "wa101",
            y: 20);
        harness.Repository.Orders["ORD_05000"] = RelocationFixtures.Order(
            RelocationFixtures.OtherSerial,
            "ORD_05000",
            RobotOrderStatuses.Executing,
            "wa101");

        await CreateWorker(harness).TickAsync(Ct);

        var order = Assert.Single(
            harness.Repository.Orders.Values,
            item => item.OrderId != "ORD_05000");
        Assert.Equal(RelocationFixtures.Serial, order.AgvSerialNumber);
    }

    [Fact]
    public async Task TickAsync_ChargingCompleted_IndependentEventsPerRobot()
    {
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 85,
            charging: true,
            lastNodeId: "ch1",
            x: 5,
            y: 0);
        harness.States.Snapshots[RelocationFixtures.OtherSerial] = RelocationFixtures.Snapshot(
            RelocationFixtures.OtherSerial,
            battery: 88,
            charging: true,
            lastNodeId: "ch2",
            x: 5,
            y: 20);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);

        Assert.Equal(2, harness.Events.Published.Count);
        Assert.Equal(2, harness.Events.Published.Select(item => item.Payload.EventId).Distinct().Count());
        Assert.Equal(
            [RelocationFixtures.Serial, RelocationFixtures.OtherSerial],
            harness.Events.Published.Select(item => item.Payload.AgvSerialNumber).OrderBy(item => item, StringComparer.Ordinal));
        Assert.All(harness.Events.Published, item =>
        {
            Assert.Equal("agv-charging-completed", item.Topic);
            Assert.Equal("OK", item.Payload.Status);
            Assert.Equal(80, item.Payload.Threshold);
        });

        // Защёлка на робота: повторный тик новых событий не дает.
        await worker.TickAsync(Ct);
        Assert.Equal(2, harness.Events.Published.Count);

        // Автоматический stopCharging по умолчанию выключен.
        Assert.Empty(harness.Publisher.Actions);
    }

    [Fact]
    public async Task TickAsync_ChargeDropsBelowLowerLimit_LatchResetsAndEventRepeats()
    {
        var harness = RelocationFixtures.Create();
        var charging = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 85,
            charging: true,
            lastNodeId: "ch1",
            x: 5,
            y: 0);
        harness.States.Snapshots[RelocationFixtures.Serial] = charging;
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        Assert.Single(harness.Events.Published);

        harness.States.Snapshots[RelocationFixtures.Serial] = charging with { BatteryCharge = 10 };
        await worker.TickAsync(Ct);
        Assert.Single(harness.Events.Published);

        harness.States.Snapshots[RelocationFixtures.Serial] = charging with { BatteryCharge = 82 };
        await worker.TickAsync(Ct);
        Assert.Equal(2, harness.Events.Published.Count);
        Assert.NotEqual(
            harness.Events.Published[0].Payload.EventId,
            harness.Events.Published[1].Payload.EventId);
    }

    [Fact]
    public async Task TickAsync_AutoStopChargingEnabled_SendsStopCharging()
    {
        var options = new ChargingOptions { AutoStopCharging = true };
        var harness = RelocationFixtures.Create(charging: options);
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 85,
            charging: true,
            lastNodeId: "ch1",
            x: 5,
            y: 0);

        await CreateWorker(harness, options).TickAsync(Ct);

        var action = Assert.Single(harness.Publisher.Actions);
        Assert.Contains("\"actionType\":\"stopCharging\"", action.Payload);
        Assert.Single(harness.Events.Published);
    }

    [Fact]
    public async Task TickAsync_Parking_AfterWaitingMinutes()
    {
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 90);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        Assert.Empty(harness.Repository.Orders);

        harness.Time.Now = harness.Time.Now.AddMinutes(6);
        await worker.TickAsync(Ct);

        Assert.Equal("pk1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_ParkedRobotWithLowBattery_GoesToCharge()
    {
        // Робот уже стоит в парковке и разрядился: зарядка важнее, он должен поехать на станцию.
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial, battery: 10, lastNodeId: "pk1", x: 10, y: 0);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);

        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_ChargedOnStation_GoesToParkingAndFreesCharger()
    {
        // Зарядился на единственной станции: должен уехать в парковку и освободить зарядку.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial, battery: 95, lastNodeId: "ch1", x: 5, y: 0);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        Assert.Empty(harness.Repository.Orders);

        harness.Time.Now = harness.Time.Now.AddMinutes(6);
        await worker.TickAsync(Ct);

        Assert.Equal("pk1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task ExecuteAsync_WhenDisabled_DoesNotRelocate()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        var worker = CreateWorker(harness, new ChargingOptions { Enabled = false });

        await worker.StartAsync(Ct);
        await worker.StopAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
    }

    [Fact]
    public async Task TickAsync_QueueNotEmpty_DoesNotParkOnIdle()
    {
        // О-14: пока в очереди есть задачи WMS, парковка по простою не создается.
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 90);
        harness.Queue.Enqueue(RobotTaskQueueItem.Wms("T-1", harness.Time.Now));
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        harness.Time.Now = harness.Time.Now.AddMinutes(6);
        await worker.TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);

        // Очередь опустела: парковка по простою снова создается.
        harness.Queue.Remove(RobotTaskQueueItem.WmsKey("T-1"));
        harness.Time.Now = harness.Time.Now.AddMinutes(1);
        await worker.TickAsync(Ct);

        Assert.Equal("pk1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_QueueNotEmpty_LowBatteryStillGoesToCharge()
    {
        // Автозарядка по низкому заряду не ограничена непустой очередью (О-14).
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        harness.Queue.Enqueue(RobotTaskQueueItem.Wms("T-1", harness.Time.Now));

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_QueueTaskRunning_DoesNotParkIdleRobot()
    {
        // Робот исполняет задачу очереди: переезд в парковку не создается, иначе VDA-заказ
        // переезда получит отказ (стенд: NO_ACCEPT на ORD_00223..ORD_00225).
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 90);
        harness.Registry.TryStart("T-1", RelocationFixtures.Serial);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        harness.Time.Now = harness.Time.Now.AddMinutes(6);
        await worker.TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
    }

    [Fact]
    public async Task TickAsync_QueueTaskRunning_DoesNotSendRobotToCharge()
    {
        // Занятому задачей роботу не создается и переезд на зарядку.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        harness.Registry.TryStart("T-1", RelocationFixtures.Serial);

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
    }

    [Fact]
    public async Task TickAsync_OrderAppearedAfterTickSnapshot_DoesNotPark()
    {
        // Заказ появился между снимком активных заказов и выдачей переезда: перед созданием
        // заказа занятость перепроверяется точечным запросом.
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 90);
        harness.Repository.Orders["ORD_00223"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_00223",
            RobotOrderStatuses.Executing,
            "wa101");
        harness.Repository.InvisibleToActiveList.Add("ORD_00223");
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        harness.Time.Now = harness.Time.Now.AddMinutes(6);
        await worker.TickAsync(Ct);

        Assert.Equal("ORD_00223", Assert.Single(harness.Repository.Orders).Key);
    }

    [Fact]
    public async Task TickAsync_OrderAppearedAfterTickSnapshot_DoesNotCharge()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        harness.Repository.Orders["ORD_00224"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_00224",
            RobotOrderStatuses.Executing,
            "wa101");
        harness.Repository.InvisibleToActiveList.Add("ORD_00224");

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Equal("ORD_00224", Assert.Single(harness.Repository.Orders).Key);
    }

    [Fact]
    public async Task TickAsync_RobotDriving_DoesNotCreateOrderAndWaits()
    {
        // Робот еще едет после задачи WMS: заказ переезда не создается, иначе робот отвечает
        // NO_ACCEPT (стенд: ORD_00240–ORD_00243). Состояние машины автомата тут тоже Busy,
        // поэтому проверяется отсутствие заказа.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 10,
            driving: true);

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
        Assert.Empty(harness.Composer.Requests);
    }

    [Fact]
    public async Task TickAsync_ReadyRobot_GetsRelocation()
    {
        // Готовый робот (не едет, действий нет) получает переезд в том же тике.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_OfflineRobot_DoesNotGetChargeOrder()
    {
        // Стенд: робот 98002 был в OFFLINE, а RobotRelocationWorker создал ему заказ ORD_00322.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10)
                with { ConnectionState = "OFFLINE" };
        var log = new RecordingLogger<RobotRelocationWorker>();

        await CreateWorker(harness, log: log).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
        Assert.Empty(harness.Composer.Requests);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("не в сети", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TickAsync_OnlineRobot_GetsChargeOrder()
    {
        // ONLINE-робот переезд получает: проверка связи не выключает автопереезды целиком.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10)
                with { ConnectionState = "ONLINE" };

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_UnknownConnectionState_DoesNotGetRelocation()
    {
        // Неизвестное состояние связи считается офлайн: без подтвержденной связи заказ не создается.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10)
                with { ConnectionState = null! };

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
    }

    [Fact]
    public async Task TickAsync_OfflineRobot_DoesNotParkAndLogsOncePerTick()
    {
        // Парковка по простою офлайн-роботу тоже не создается, причина пишется один раз на тик.
        var harness = RelocationFixtures.Create();
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10)
                with { ConnectionState = "OFFLINE" };
        var log = new RecordingLogger<RobotRelocationWorker>();
        var worker = CreateWorker(harness, log: log);

        await worker.TickAsync(Ct);
        harness.Time.Now = harness.Time.Now.AddMinutes(6);
        await worker.TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
        Assert.Equal(
            2,
            log.Entries.Count(entry => entry.Message.Contains("не в сети", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TickAsync_RobotHasRunningAction_DoesNotCreateOrder()
    {
        // Действие в статусе RUNNING: робот занят, новый заказ не принимается.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 10,
            actions: [("A-1", "pick", "RUNNING")]);
        var log = new RecordingLogger<RobotRelocationWorker>();

        await CreateWorker(harness, log: log).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("не готов", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TickAsync_RobotHasPendingAction_DoesNotCreateOrder()
    {
        // Действие в статусе PENDING тоже считается занятостью.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 10,
            actions: [("A-2", "drop", "PENDING")]);

        await CreateWorker(harness, log: new RecordingLogger<RobotRelocationWorker>()).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
    }

    [Fact]
    public async Task TickAsync_RobotHasInitializingAction_DoesNotCreateOrder()
    {
        // Действие в статусе INITIALIZING: робот уже начал drop, новый заказ не принимается.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] = RelocationFixtures.Snapshot(
            RelocationFixtures.Serial,
            battery: 10,
            actions: [("A-3", "drop", "INITIALIZING")]);
        var log = new RecordingLogger<RobotRelocationWorker>();

        await CreateWorker(harness, log: log).TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("не готов", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TickAsync_RobotBecameReadyDuringWait_CreatesOrder()
    {
        // Состояние обновилось, пока планировщик ждал готовности: заказ создается в том же тике.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        var ready = RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        harness.States.Snapshots[RelocationFixtures.Serial] = ready;
        var calls = 0;
        harness.States.Provider = _ => ++calls <= 2 ? ready with { Driving = true } : ready;

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_OrderNotAccepted_RowDeletedAndRetryAfterPause()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        var worker = CreateWorker(harness);

        await worker.TickAsync(Ct);
        var orderId = Assert.Single(harness.Repository.Orders).Key;

        // Робот заказ не принял: служба таймаутов поставила Failed с причиной NO_ACCEPT.
        MarkNotAccepted(harness);

        await worker.TickAsync(Ct);

        // Строка не осталась мусором, пауза повтора еще идет, второго заказа нет.
        Assert.Empty(harness.Repository.Orders);
        Assert.Contains(orderId, harness.Repository.Deleted);
        Assert.Single(harness.Publisher.Orders);

        // Пауза RetryDelaySeconds истекла: переезд повторяется новой строкой.
        harness.Time.Now = harness.Time.Now.AddSeconds(61);
        await worker.TickAsync(Ct);

        Assert.Equal("ch1", Assert.Single(harness.Repository.Orders).Value.TargetNodeId);
    }

    [Fact]
    public async Task TickAsync_MaxAttemptsAfterNoAccept_NoNewRowsAndReasonLogged()
    {
        // Одна попытка до исчерпания: после отказа робота новых строк заказов нет, причина в журнале.
        var options = new ChargingOptions { MaxAttempts = 1, RetryDelaySeconds = 0 };
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1), options);
        harness.States.Snapshots[RelocationFixtures.Serial] =
            RelocationFixtures.Snapshot(RelocationFixtures.Serial, battery: 10);
        var log = new RecordingLogger<RobotRelocationWorker>();
        var worker = CreateWorker(harness, options, log);

        // Попытка 1: заказ создан, робот его не принял.
        await worker.TickAsync(Ct);
        Assert.Single(harness.Repository.Orders);
        MarkNotAccepted(harness);

        // Тик удаляет строку, исчерпывает попытки и новых строк не создает.
        await worker.TickAsync(Ct);
        await worker.TickAsync(Ct);

        Assert.Empty(harness.Repository.Orders);
        Assert.Single(harness.Composer.Requests);
        Assert.Contains(
            log.Warnings,
            message => message.Contains("NO_ACCEPT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TickAsync_FailedNoAcceptRow_DeletedWithoutMemory()
    {
        // Свежий воркер после рестарта ничего не помнит о прежних переездах: строка Failed
        // с причиной NO_ACCEPT все равно удаляется, потому что выбирается из хранилища.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.Repository.Orders["ORD_00252"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_00252",
            RobotOrderStatuses.Failed,
            "ch1",
            failureReason: RobotOrderService.ReasonNoAccept,
            createdAt: harness.Time.Now.AddMinutes(-5));

        await CreateWorker(harness).TickAsync(Ct);

        Assert.DoesNotContain("ORD_00252", harness.Repository.Orders.Keys);
        Assert.Contains("ORD_00252", harness.Repository.Deleted);
    }

    [Fact]
    public async Task TickAsync_SentRow_NotDeleted()
    {
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.Repository.Orders["ORD_00253"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_00253",
            RobotOrderStatuses.Sent,
            "ch1",
            createdAt: harness.Time.Now.AddMinutes(-5));

        await CreateWorker(harness).TickAsync(Ct);

        Assert.Contains("ORD_00253", harness.Repository.Orders.Keys);
        Assert.DoesNotContain("ORD_00253", harness.Repository.Deleted);
    }

    [Fact]
    public async Task RememberRelocation_ReplacesEntryAndDropsPreviousRow()
    {
        // Второй переезд робота не теряет первый: строка непринятого заказа удаляется при замене.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.Repository.Orders["ORD_00254"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_00254",
            RobotOrderStatuses.Failed,
            "ch1",
            failureReason: RobotOrderService.ReasonNoAccept,
            createdAt: harness.Time.Now.AddMinutes(-5));
        var worker = CreateWorker(harness);

        await worker.RememberRelocationAsync(RelocationFixtures.Serial, "ORD_00254", "CHARGING", Ct);
        await worker.RememberRelocationAsync(RelocationFixtures.Serial, "ORD_00255", "CHARGING", Ct);

        Assert.DoesNotContain("ORD_00254", harness.Repository.Orders.Keys);
        Assert.Contains("ORD_00254", harness.Repository.Deleted);
    }

    [Fact]
    public async Task TickAsync_Sweep_RespectsWindowAndLimit()
    {
        // Выборка ограничена окном 24 часа и лимитом строк за тик: старая строка не удаляется,
        // за один тик убирается не больше лимита.
        var harness = RelocationFixtures.Create(RelocationFixtures.Graph(chargingCount: 1));
        harness.Repository.Orders["ORD_00001"] = RelocationFixtures.Order(
            RelocationFixtures.Serial,
            "ORD_00001",
            RobotOrderStatuses.Failed,
            "ch1",
            failureReason: RobotOrderService.ReasonNoAccept,
            createdAt: harness.Time.Now - TimeSpan.FromHours(48));

        for (var index = 2; index <= 4; index++)
        {
            var orderId = $"ORD_0000{index}";
            harness.Repository.Orders[orderId] = RelocationFixtures.Order(
                RelocationFixtures.Serial,
                orderId,
                RobotOrderStatuses.Failed,
                "ch1",
                failureReason: RobotOrderService.ReasonNoAccept,
                createdAt: harness.Time.Now.AddMinutes(-5));
        }

        var worker = CreateWorker(harness, sweepLimit: 2);

        await worker.TickAsync(Ct);

        Assert.Equal(2, harness.Repository.Deleted.Count);
        Assert.Contains("ORD_00001", harness.Repository.Orders.Keys);

        await worker.TickAsync(Ct);

        Assert.Equal(3, harness.Repository.Deleted.Count);
        Assert.Contains("ORD_00001", harness.Repository.Orders.Keys);
    }

    /// <summary>Помечает единственный заказ стенда как не принятый роботом.</summary>
    private static void MarkNotAccepted(RelocationFixtures.Harness harness)
    {
        var orderId = Assert.Single(harness.Repository.Orders).Key;
        harness.Repository.Orders[orderId] = harness.Repository.Orders[orderId] with
        {
            Status = RobotOrderStatuses.Failed,
            FailureReason = RobotOrderService.ReasonNoAccept,
        };
    }

    private static RobotRelocationWorker CreateWorker(
        RelocationFixtures.Harness harness,
        ChargingOptions? options = null,
        RecordingLogger<RobotRelocationWorker>? log = null,
        int sweepLimit = 50)
    {
        ILogger<RobotRelocationWorker> logger = log is null
            ? NullLogger<RobotRelocationWorker>.Instance
            : log;
        return new(
            harness.States,
            harness.Repository,
            harness.Service,
            harness.Queue,
            harness.Registry,
            harness.RobotLock,
            new FixedOptions<ChargingOptions>(options ?? harness.Charging),
            harness.Time,
            logger)
        {
            // Ожидание готовности в тестах короткое: проверяется сам факт ожидания.
            RobotReadyWait = TimeSpan.FromMilliseconds(300),
            ReadyPollInterval = TimeSpan.FromMilliseconds(20),
            RelocationOrderSweepLimit = sweepLimit,
        };
    }
}
