using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>
/// Публикация событий задач в Kafka: ключ сообщения — собственный <c>Guid</c> на публикацию,
/// как было в обработчике задач до выноса продюсера в отдельный класс.
/// </summary>
public sealed class KafkaTaskEventPublisher : ITaskEventPublisher, IDisposable
{
    /// <summary>
    /// Предел ожидания доставки: цикл диспетчера не должен стоять на недоступном брокере.
    /// </summary>
    private const int DeliveryTimeoutMs = 5000;

    private readonly IProducer<string, string> _producer;
    private readonly IOptions<KafkaOptions> _options;
    private readonly ILogger<KafkaTaskEventPublisher> _logger;

    /// <summary>
    /// Создает публикатор событий задач.
    /// </summary>
    /// <param name="options">Параметры <c>Routing:Kafka</c>: брокер и топик событий.</param>
    /// <param name="logger">Журнал.</param>
    public KafkaTaskEventPublisher(
        IOptions<KafkaOptions> options,
        ILogger<KafkaTaskEventPublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _logger = logger;
        _producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = options.Value.BootstrapServers,
            MessageTimeoutMs = DeliveryTimeoutMs,
            RequestTimeoutMs = DeliveryTimeoutMs,
        }).Build();
    }

    /// <inheritdoc />
    public async Task PublishAsync(object payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);

        ct.ThrowIfCancellationRequested();

        var settings = _options.Value;
        var result = await _producer
            .ProduceAsync(settings.EventsTopic, new Message<string, string>
            {
                Key = Guid.NewGuid().ToString("N"),
                Value = JsonSerializer.Serialize(payload),
            }, ct)
            .ConfigureAwait(false);

        _logger.LogDebug(
            "Событие задачи доставлено в {Topic}, партиция {Partition}, смещение {Offset}",
            result.Topic,
            result.Partition.Value,
            result.Offset.Value);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(DeliveryTimeoutMs / 1000.0));
        _producer.Dispose();
    }
}
