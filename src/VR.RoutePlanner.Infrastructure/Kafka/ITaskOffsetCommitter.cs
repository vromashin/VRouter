using Confluent.Kafka;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>
/// Подтверждение офсетов задач WMS в Kafka. Отделен от консьюмера, чтобы правило
/// «офсет подтверждается только после итога задачи» проверялось без брокера.
/// </summary>
internal interface ITaskOffsetCommitter
{
    /// <summary>Коммитит офсеты; исключение означает, что подтверждение не прошло.</summary>
    /// <param name="offsets">Офсеты к коммиту (значение — следующий читаемый офсет).</param>
    void Commit(IReadOnlyList<TopicPartitionOffset> offsets);
}

/// <summary>Подтверждение офсетов через консьюмер топика задач.</summary>
/// <param name="consumer">Консьюмер топика задач.</param>
internal sealed class ConsumerOffsetCommitter(IConsumer<string, string> consumer) : ITaskOffsetCommitter
{
    /// <inheritdoc />
    public void Commit(IReadOnlyList<TopicPartitionOffset> offsets) => consumer.Commit(offsets);
}
