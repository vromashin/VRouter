using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Legacy;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Отмена задач WMS по событию <c>Status = "Cancelled"</c> из топика событий задач (О-10).
/// Читает тот же <c>tasks-events</c>, что и публикует обработчик задач, и реагирует только
/// на отмену:
/// задача в очереди — снимается по ключу, заказ не создается и обратно ничего не публикуется;
/// задача исполняется — роботу уходит <c>cancelOrder</c>, наружу публикуется <c>Cancelled</c>;
/// задача завершена или неизвестна — только журнал.
/// </summary>
public sealed class TaskCancellationWorker : BackgroundService
{
    /// <summary>Мгновенное действие отмены заказа (Д-9): тот же путь, что у оператора.</summary>
    private const string CancelOrderAction = "cancelOrder";

    private readonly IOptions<KafkaOptions> _kafka;
    private readonly RobotTaskQueue _queue;
    private readonly RobotTaskRegistry _registry;
    private readonly TaskOffsetTracker _offsets;
    private readonly RobotOrderService _orders;
    private readonly ILegacyAgvRepository _agvs;
    private readonly ITaskEventPublisher _events;
    private readonly IDirectionalQueue _directions;
    private readonly TimeProvider _time;
    private readonly ILogger<TaskCancellationWorker> _logger;

    /// <summary>
    /// Создает обработчик отмен задач.
    /// </summary>
    /// <param name="kafka">Параметры <c>Routing:Kafka</c>: брокер, топик событий, группа чтения.</param>
    /// <param name="queue">Очередь задач робота: отмена снимает из нее ожидающую задачу.</param>
    /// <param name="registry">Реестр диспетчера: кто из роботов какую задачу исполняет.</param>
    /// <param name="offsets">
    /// Трекер офсетов читателя задач: снятая из очереди задача получает итог и ее офсет
    /// подтверждается. Экземпляр должен быть тем же, что у читателя задач.
    /// </param>
    /// <param name="orders">Заказы роботам: отправка <c>cancelOrder</c> существующим путем.</param>
    /// <param name="agvs">Чтение роботов из legacy-таблицы <c>Agvs</c>: идентификатор для события.</param>
    /// <param name="events">Публикация события <c>Cancelled</c> в топик событий задач.</param>
    /// <param name="directions">
    /// Очередь направлений этапа 6: отмена снимает ожидание задачи, иначе снятая задача
    /// продолжала бы держать направление за роботом, который за ней не поедет.
    /// </param>
    /// <param name="time">Источник времени: ожидание снятой задачи в журнале.</param>
    /// <param name="logger">Журнал.</param>
    public TaskCancellationWorker(
        IOptions<KafkaOptions> kafka,
        RobotTaskQueue queue,
        RobotTaskRegistry registry,
        TaskOffsetTracker offsets,
        RobotOrderService orders,
        ILegacyAgvRepository agvs,
        ITaskEventPublisher events,
        IDirectionalQueue directions,
        TimeProvider time,
        ILogger<TaskCancellationWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(kafka);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(agvs);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(directions);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _kafka = kafka;
        _queue = queue;
        _registry = registry;
        _offsets = offsets;
        _orders = orders;
        _agvs = agvs;
        _events = events;
        _directions = directions;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = _kafka.Value;
        if (!settings.Enabled)
        {
            _logger.LogInformation("Отмена задач WMS выключена");
            return;
        }

        await Task.Yield();

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = settings.BootstrapServers,
            GroupId = settings.CancellationGroupId,
            AutoOffsetReset = Enum.TryParse<AutoOffsetReset>(settings.AutoOffsetReset, ignoreCase: true, out var reset)
                ? reset
                : AutoOffsetReset.Latest,
            EnableAutoCommit = true,
        }).Build();

        consumer.Subscribe(settings.EventsTopic);
        _logger.LogInformation(
            "Отмена задач WMS включена: {Topic} через {Brokers}, группа {Group}",
            settings.EventsTopic,
            settings.BootstrapServers,
            settings.CancellationGroupId);

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try
            {
                result = consumer.Consume(TimeSpan.FromSeconds(1));
            }
            catch (ConsumeException exception)
            {
                _logger.LogWarning(exception, "Ошибка чтения событий задач");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (result?.Message?.Value is null)
            {
                continue;
            }

            try
            {
                await HandleEventAsync(result.Message.Value, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Одно событие не останавливает чтение остальных.
                _logger.LogError(exception, "Событие задачи не обработано");
            }
        }

        consumer.Close();
    }

    /// <summary>
    /// Обрабатывает одно сообщение топика событий: на отмену реагирует, остальные статусы
    /// игнорирует (О-10, О-11).
    /// </summary>
    /// <param name="payload">Тело сообщения.</param>
    /// <param name="ct">Токен отмены.</param>
    internal async Task HandleEventAsync(string payload, CancellationToken ct)
    {
        var message = TaskEventParser.Parse(payload);
        if (message is null)
        {
            _logger.LogWarning("Событие задачи не разобрано: {Payload}", payload);
            return;
        }

        if (!message.IsCancelled)
        {
            return;
        }

        await CancelAsync(message, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Отменяет задачу: снимает из очереди, отправляет <c>cancelOrder</c> исполняющему роботу
    /// либо пишет в журнал, что отменять нечего.
    /// </summary>
    /// <param name="message">Событие отмены.</param>
    /// <param name="ct">Токен отмены.</param>
    internal async Task CancelAsync(TaskEventMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        var run = _registry.Find(message.TaskId);
        if (run is not null && run.IsRunning)
        {
            // Пометка ставится до отправки: два одновременных события отмены по одной задаче
            // не должны дать два cancelOrder. При ошибке отправки пометка снимается.
            if (!_registry.TryRequestCancel(message.TaskId))
            {
                _logger.LogInformation(
                    "Задача {TaskId}: отмена уже отправлена роботу {Serial}, повтор игнорируется",
                    message.TaskId,
                    run.SerialNumber);
                return;
            }

            try
            {
                var actionId = await _orders
                    .SendInstantActionAsync(run.SerialNumber, CancelOrderAction, Guid.NewGuid().ToString("N"), ct)
                    .ConfigureAwait(false);
                _logger.LogInformation(
                    "Задача {TaskId}: роботу {Serial} отправлен {Action} {ActionId} по заказу {OrderId}",
                    message.TaskId,
                    run.SerialNumber,
                    CancelOrderAction,
                    actionId,
                    run.OrderId ?? "-");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _registry.ResetCancelRequest(message.TaskId);
                _logger.LogError(
                    exception,
                    "Задача {TaskId}: {Action} роботу {Serial} не отправлен",
                    message.TaskId,
                    CancelOrderAction,
                    run.SerialNumber);
                return;
            }

            await _events
                .PublishAsync(
                    new
                    {
                        TaskId = message.TaskId,
                        Status = TaskEventMessage.CancelledStatus,
                        AgvId = await ResolveAgvIdAsync(run.SerialNumber, ct).ConfigureAwait(false),
                        AgvSerialNumber = run.SerialNumber,
                    },
                    ct)
                .ConfigureAwait(false);
            return;
        }

        var removed = _queue.Remove(RobotTaskQueueItem.WmsKey(message.TaskId));
        if (removed is not null)
        {
            var wait = (_time.GetUtcNow() - removed.EnqueuedAt).TotalSeconds;

            // Задача стояла в очереди направления этапа 6 (причина DIRECTION_QUEUE): ее ожидание
            // снимается вместе с задачей, иначе направление держалось бы за роботом, который
            // за этой задачей уже не поедет.
            var dropped = _directions.DropTask(removed.Key);
            if (dropped > 0)
            {
                _logger.LogInformation(
                    "Задача {TaskId}: снята из очереди направления, записей {Count}",
                    message.TaskId,
                    dropped);
            }

            _logger.LogWarning(
                "Задача {TaskId}: снята с очереди по отмене WMS, ожидание {Wait:F1} с, заказ не создается",
                message.TaskId,
                wait);

            // Задача снята окончательно: она уже не будет выдана, и ее сообщение получило итог.
            // Тем же путем, что и у исполнителя, подтверждается офсет, иначе граница коммита
            // партиции стоит на этой задаче до рестарта.
            if (!_offsets.Complete(message.TaskId))
            {
                _logger.LogDebug(
                    "Задача {TaskId}: офсет сообщения неизвестен, подтверждать нечего",
                    message.TaskId);
            }

            return;
        }

        if (run is not null)
        {
            _logger.LogInformation(
                "Задача {TaskId}: уже завершена со статусом {State}, отмена игнорируется",
                message.TaskId,
                run.State);
            return;
        }

        _logger.LogWarning(
            "Задача {TaskId}: не найдена ни в очереди, ни в реестре, отмена игнорируется",
            message.TaskId);
    }

    private async Task<Guid> ResolveAgvIdAsync(string serialNumber, CancellationToken ct)
    {
        var rows = await _agvs.ListAsync(ct).ConfigureAwait(false);
        var robot = rows.FirstOrDefault(row => string.Equals(row.SerialNumber, serialNumber, StringComparison.Ordinal));
        return robot?.Id ?? Guid.Empty;
    }
}
