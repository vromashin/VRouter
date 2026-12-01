namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>
/// Публикация событий задач WMS в топик <c>tasks-events</c>: статусы <c>Running</c>,
/// <c>Finished</c>, <c>Failed</c> и отказы очереди с причиной (О-8).
/// </summary>
public interface ITaskEventPublisher
{
    /// <summary>
    /// Публикует событие задачи.
    /// </summary>
    /// <param name="payload">Тело события: сериализуется как есть.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Задача публикации.</returns>
    Task PublishAsync(object payload, CancellationToken ct);
}
