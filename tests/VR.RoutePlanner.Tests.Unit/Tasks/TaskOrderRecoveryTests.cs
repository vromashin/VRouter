using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Обратимый идентификатор заказа задачи WMS и восстановление досмотра заказов после рестарта
/// воркера: робот доезжает, заказ становится <c>Completed</c>, и <c>Finished</c> уходит
/// в <c>tasks-events</c> даже если задачу выдал прежний процесс.
/// </summary>
public sealed class TaskOrderRecoveryTests
{
    private static readonly string ShortTaskId = "T-1";

    [Fact]
    public void TaskOrderId_GuidTask_RoundTripsAndFitsColumn()
    {
        var taskId = Guid.NewGuid().ToString();

        var orderId = SimpleTaskWorker.TaskOrderId(taskId);

        // "TSK:" + 26 символов base32: колонка vrt_RobotOrder.OrderId — varchar(32).
        Assert.Equal(30, orderId.Length);
        Assert.True(orderId.Length <= 32, $"orderId '{orderId}' длиннее varchar(32)");
        Assert.StartsWith("TSK:", orderId, StringComparison.Ordinal);

        // Идентификатор детерминирован: повтор из Kafka находит тот же заказ.
        Assert.Equal(orderId, SimpleTaskWorker.TaskOrderId(taskId.ToUpperInvariant()));

        Assert.True(TaskOrderIdCodec.TryDecode(orderId, out var restored));
        Assert.Equal(Guid.Parse(taskId), Guid.Parse(restored));
    }

    [Fact]
    public void TryDecode_ShortTaskId_ReturnsItAsIs()
    {
        var orderId = SimpleTaskWorker.TaskOrderId(ShortTaskId);

        Assert.Equal("TSK:T-1", orderId);
        Assert.True(TaskOrderIdCodec.TryDecode(orderId, out var restored));
        Assert.Equal(ShortTaskId, restored);
    }

    [Fact]
    public void TryDecode_LegacyTruncatedGuid_IsNotRestorable()
    {
        // Прежний формат: "TSK:" + первые 28 hex-символов GUID. TaskId потерян.
        var legacy = "TSK:" + Guid.NewGuid().ToString("N")[..28];

        Assert.Equal(32, legacy.Length);
        Assert.False(TaskOrderIdCodec.TryDecode(legacy, out var restored));
        Assert.Equal(string.Empty, restored);

        // Нестандартный длинный TaskId сжимался детерминированным хешем — тоже необратимо.
        var hashed = SimpleTaskWorker.TaskOrderIdLegacy(new string('x', 60));
        Assert.Equal(32, hashed.Length);
        Assert.False(TaskOrderIdCodec.TryDecode(hashed, out _));
    }

    [Fact]
    public void TryDecode_ForeignOrderId_ReturnsFalse()
    {
        Assert.False(TaskOrderIdCodec.TryDecode("ORD_04331", out _));
        Assert.False(TaskOrderIdCodec.TryDecode("TSK:", out _));
    }

    [Fact]
    public async Task Recovery_ExecutingOrder_PublishesFinishedAfterCompleted()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var taskId = Guid.NewGuid().ToString();
        var orderId = SimpleTaskWorker.TaskOrderId(taskId);
        SeedOrder(stand, orderId, RobotOrderStatuses.Executing);

        var recovered = await stand.Worker.RecoverActiveOrdersAsync(cts.Token);

        Assert.Equal(1, recovered);
        var run = stand.Registry.Find(taskId);
        Assert.NotNull(run);
        var known = run!;
        Assert.True(known.IsRunning);
        Assert.Equal(orderId, known.OrderId);

        // Заказ исполнялся до рестарта: событий задачи не было и до финала не появляется.
        Assert.Empty(stand.Events.Payloads);

        Complete(stand, orderId);

        var payload = await WaitPayloadAsync(stand, "Finished");
        Assert.Contains("\"TaskId\":\"" + taskId + "\"", payload, StringComparison.Ordinal);
        await WaitStateAsync(stand, taskId, RobotTaskRunState.Finished);

        // Задача закрыта в реестре: второй Finished не публикуется.
        Assert.Single(stand.Events.Payloads);
    }

    [Fact]
    public async Task Recovery_LegacyOrderId_WarnsAndClosesWithoutTaskEvent()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var legacy = "TSK:" + Guid.NewGuid().ToString("N")[..28];
        SeedOrder(stand, legacy, RobotOrderStatuses.Executing);

        var recovered = await stand.Worker.RecoverActiveOrdersAsync(cts.Token);

        // TaskId не восстановлен: под наблюдение задача в реестре не ставится.
        Assert.Equal(0, recovered);
        Assert.Equal(0, stand.Registry.Count);
        Assert.Contains(
            stand.Log.Entries,
            entry => entry.Message.Contains("Задача WMS неизвестна", StringComparison.Ordinal));

        Complete(stand, legacy);

        // Заказ доведен до терминального статуса, но событие задачи не публикуется: TaskId неизвестен.
        await WaitLogAsync(stand, "событие задачи не публикуется");
        Assert.Empty(stand.Events.Payloads);
    }

    [Fact]
    public async Task Recovery_DuplicateDeliveryAfterRecovery_DoesNotCreateSecondOrder()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var taskId = Guid.NewGuid().ToString();
        var orderId = SimpleTaskWorker.TaskOrderId(taskId);
        SeedOrder(stand, orderId, RobotOrderStatuses.Executing);
        await stand.Worker.RecoverActiveOrdersAsync(cts.Token);

        // Повторная доставка той же задачи из Kafka: заказ уже исполняется, второй не создается.
        await stand.Worker.ExecuteAsync(TaskMessage(taskId), OrderTestData.Serial, cts.Token);

        Assert.Single(stand.Orders.Orders);
        Assert.Empty(stand.Events.Payloads);

        Complete(stand, orderId);
        await WaitPayloadAsync(stand, "Finished");
        await WaitStateAsync(stand, taskId, RobotTaskRunState.Finished);
        Assert.Single(stand.Events.Payloads);
    }

    /// <summary>Заказ задачи в заданном статусе: как он выглядит в <c>vrt_RobotOrder</c>.</summary>
    /// <param name="stand">Стенд обработчика.</param>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <param name="status">Статус заказа.</param>
    private static void SeedOrder(WorkerStand stand, string orderId, string status) =>
        stand.Orders.Orders[orderId] = OrderTestData.Order(orderId: orderId, status: status) with
        {
            CreatedAt = stand.Time.Now,
        };

    /// <summary>Робот доехал: заказ закрыт выполнением.</summary>
    /// <param name="stand">Стенд обработчика.</param>
    /// <param name="orderId">Идентификатор заказа.</param>
    private static void Complete(WorkerStand stand, string orderId)
    {
        var order = stand.Orders.Orders[orderId];
        stand.Orders.Orders[orderId] = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = stand.Time.Now,
        };
    }

    private static WmsTask TaskMessage(string taskId) => new(
        taskId,
        OrderFixtures.MapId,
        DateTimeOffset.MinValue,
        [new WmsTaskAction(1, WorkerStand.PickNodeId, WmsTaskParser.PickUp)]);

    private static async Task<string> WaitPayloadAsync(WorkerStand stand, string status)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var payload in stand.Events.Payloads.ToArray())
            {
                if (payload.Contains($"\"Status\":\"{status}\"", StringComparison.Ordinal))
                {
                    return payload;
                }
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Событие {status} не опубликовано за 10 секунд");
        throw new InvalidOperationException();
    }

    private static async Task WaitLogAsync(WorkerStand stand, string fragment)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (stand.Log.Entries.Any(entry => entry.Message.Contains(fragment, StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Запись журнала «{fragment}» не появилась за 10 секунд");
    }

    private static async Task WaitStateAsync(WorkerStand stand, string taskId, RobotTaskRunState state)    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (stand.Registry.Find(taskId)?.State == state)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"Задача {taskId} не перешла в состояние {state} за 10 секунд");
    }
}
