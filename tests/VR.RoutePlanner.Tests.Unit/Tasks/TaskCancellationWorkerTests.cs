using System.Text.Json;
using Microsoft.Extensions.Logging;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using VR.RoutePlanner.Workers;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Отмена задачи WMS по событию <c>Status = "Cancelled"</c> (О-10, критерии 3 и 4): задача
/// в очереди снимается, исполняемая отменяется через <c>cancelOrder</c> с публикацией
/// <c>Cancelled</c>, неизвестная и завершенная игнорируются без публикации.
/// </summary>
public sealed class TaskCancellationWorkerTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Cancel_QueuedTask_RemovedAndNothingPublished()
    {
        var stand = new WorkerStand();
        var worker = CreateWorker(stand, out var log);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-QUEUED"), Ct);
        Assert.Equal(1, stand.Queue.Count);

        await worker.HandleEventAsync(Event("T-QUEUED", "Cancelled"), Ct);

        Assert.Equal(0, stand.Queue.Count);
        Assert.Empty(stand.Events.Payloads);
        Assert.Empty(stand.Publisher.Actions);
        Assert.Empty(stand.Publisher.Orders);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("снята с очереди", StringComparison.Ordinal));
        Assert.False(stand.Registry.Contains("T-QUEUED"));
    }

    [Fact]
    public async Task Cancel_RunningTask_SendsCancelOrderAndPublishesCancelled()
    {
        var stand = new WorkerStand();
        var worker = CreateWorker(stand, out _);

        // Задача выдана роботу: реестр знает робота и заказ.
        const string OrderId = "ORD_04331";
        stand.Orders.Orders[OrderId] = OrderTestData.Order(orderId: OrderId, status: RobotOrderStatuses.Executing);
        Assert.True(stand.Registry.TryStart("T-RUN", OrderTestData.Serial));
        stand.Registry.SetOrderId("T-RUN", OrderId);

        await worker.HandleEventAsync(Event("T-RUN", "Cancelled"), Ct);

        var action = Assert.Single(stand.Publisher.Actions);
        Assert.Equal(OrderTestData.Serial, action.Serial);
        Assert.Contains("cancelOrder", action.Payload, StringComparison.Ordinal);
        Assert.True(stand.Registry.IsCancelRequested("T-RUN"));

        var published = Assert.Single(stand.Events.Payloads);
        using var document = JsonDocument.Parse(published);
        Assert.Equal("T-RUN", document.RootElement.GetProperty("TaskId").GetString());
        Assert.Equal("Cancelled", document.RootElement.GetProperty("Status").GetString());
        Assert.Equal(OrderTestData.Serial, document.RootElement.GetProperty("AgvSerialNumber").GetString());
    }

    [Fact]
    public async Task Cancel_TwoEventsSameRunningTask_OneCancelOrderAndOneCancelled()
    {
        var stand = new WorkerStand();
        var worker = CreateWorker(stand, out _);

        const string OrderId = "ORD_04332";
        stand.Orders.Orders[OrderId] = OrderTestData.Order(orderId: OrderId, status: RobotOrderStatuses.Executing);
        Assert.True(stand.Registry.TryStart("T-TWICE", OrderTestData.Serial));
        stand.Registry.SetOrderId("T-TWICE", OrderId);

        // Два события отмены по одной задаче: повторная доставка Kafka или гонка обработчиков.
        await worker.HandleEventAsync(Event("T-TWICE", "Cancelled"), Ct);
        await worker.HandleEventAsync(Event("T-TWICE", "Cancelled"), Ct);

        Assert.Single(stand.Publisher.Actions);
        Assert.Single(stand.Events.Payloads);
    }

    [Fact]
    public async Task Cancel_UnknownTask_OnlyLogged()
    {
        var stand = new WorkerStand();
        var worker = CreateWorker(stand, out var log);

        await worker.HandleEventAsync(Event("T-UNKNOWN", "Cancelled"), Ct);

        Assert.Equal(0, stand.Queue.Count);
        Assert.Empty(stand.Events.Payloads);
        Assert.Empty(stand.Publisher.Actions);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("не найдена", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_FinishedTask_IgnoredWithReason()
    {
        var stand = new WorkerStand();
        var worker = CreateWorker(stand, out var log);

        Assert.True(stand.Registry.TryStart("T-DONE", OrderTestData.Serial));
        stand.Registry.Finish("T-DONE", RobotTaskRunState.Finished);

        await worker.HandleEventAsync(Event("T-DONE", "Cancelled"), Ct);

        Assert.Empty(stand.Events.Payloads);
        Assert.Empty(stand.Publisher.Actions);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("уже завершена", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Enqueue_FinishedTaskId_RefusedAsDuplicate()
    {
        var stand = new WorkerStand();
        Assert.True(stand.Registry.TryStart("T-DONE", OrderTestData.Serial));
        stand.Registry.Finish("T-DONE", RobotTaskRunState.Failed);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-DONE"), Ct);

        Assert.Equal(0, stand.Queue.Count);
        Assert.Empty(stand.Events.Payloads);
        Assert.Empty(stand.Orders.Orders);
        Assert.Contains(stand.Log.Entries, entry =>
            entry.Message.Contains("DUPLICATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_OtherStatus_Ignored()
    {
        var stand = new WorkerStand();
        var worker = CreateWorker(stand, out _);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-RUN"), Ct);
        await worker.HandleEventAsync(Event("T-RUN", "Running"), Ct);

        Assert.Equal(1, stand.Queue.Count);
        Assert.Empty(stand.Events.Payloads);
    }

    [Fact]
    public async Task Cancel_TaskWaitingInDirectionQueue_RemovesDirectionQueueEntry()
    {
        var stand = new WorkerStand();
        var directions = new DirectionalQueue(new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options()));
        var worker = CreateWorker(stand, out _, directions);

        await stand.Worker.EnqueueTaskAsync(TaskPayload("T-DIR"), Ct);

        // Задача ждала разрешения проезда: робот стоит в очереди направления по ключу задачи.
        var acquired = directions.Acquire(
            new DirectionalQueueRequest(
                Guid.NewGuid(),
                OrderTestData.Serial,
                ReservationDirections.AlongAxis,
                RobotTaskSource.Wms,
                TaskKey: RobotTaskQueueItem.WmsKey("T-DIR")),
            stand.Time.Now);

        Assert.True(acquired.Granted);
        Assert.NotEmpty(directions.Snapshot(stand.Time.Now).Resources);

        await worker.HandleEventAsync(Event("T-DIR", "Cancelled"), Ct);

        // Задача снята и с очереди задач, и с очереди направления: направление за роботом,
        // который за этой задачей не поедет, не держится.
        Assert.Equal(0, stand.Queue.Count);
        Assert.Empty(directions.Snapshot(stand.Time.Now).Resources);
        Assert.Empty(stand.Events.Payloads);
    }

    private static TaskCancellationWorker CreateWorker(
        WorkerStand stand,
        out RecordingLogger<TaskCancellationWorker> log,
        DirectionalQueue? directions = null)
    {
        log = new RecordingLogger<TaskCancellationWorker>();
        return new TaskCancellationWorker(
            new FixedOptions<KafkaOptions>(new KafkaOptions()),
            stand.Queue,
            stand.Registry,
            stand.Offsets,
            stand.Service,
            stand.Agvs,
            stand.Events,
            directions ?? new DirectionalQueue(new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options())),
            stand.Time,
            log);
    }

    /// <summary>Сообщение задачи WMS: одно действие подбора.</summary>
    private static string TaskPayload(string taskId)
    {
        var body = new Dictionary<string, object>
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
        };

        return JsonSerializer.Serialize(body);
    }

    /// <summary>Событие задачи в том же виде, что публикует обработчик задач.</summary>
    private static string Event(string taskId, string status) => JsonSerializer.Serialize(new
    {
        TaskId = taskId,
        Status = status,
    });
}
