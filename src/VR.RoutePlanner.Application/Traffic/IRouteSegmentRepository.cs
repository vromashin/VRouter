using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Хранилище участков маршрута (<c>vrt_RouteSegment</c>).
/// </summary>
public interface IRouteSegmentRepository
{
    /// <summary>
    /// Участок по идентификатору.
    /// </summary>
    /// <param name="id">Идентификатор участка.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок либо <c>null</c>, если строки нет.</returns>
    Task<RouteSegmentEntry?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Участок по ключу идемпотентности.
    /// </summary>
    /// <param name="idempotencyKey">Ключ выдачи.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок либо <c>null</c>, если ключа в базе нет.</returns>
    Task<RouteSegmentEntry?> GetByKeyAsync(string idempotencyKey, CancellationToken ct);

    /// <summary>
    /// Вставляет участок, не падая на дубле ключа идемпотентности.
    /// </summary>
    /// <param name="segment">Участок для вставки.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>null</c>, если строка вставлена; иначе уже существующий участок с тем же ключом.</returns>
    Task<RouteSegmentEntry?> AddAsync(RouteSegmentEntry segment, CancellationToken ct);

    /// <summary>
    /// Меняет статус участка, если текущий статус в базе совпадает с ожидаемым.
    /// </summary>
    /// <param name="segment">Участок с новым статусом, временами и <c>UpdatedAt</c>.</param>
    /// <param name="expectedStatus">Статус, который должен быть в базе.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если строка обновлена; <c>false</c>, если статус в базе уже другой.</returns>
    Task<bool> TryChangeStatusAsync(
        RouteSegmentEntry segment,
        RouteSegmentStatus expectedStatus,
        CancellationToken ct);

    /// <summary>
    /// Участки заказа по возрастанию номера участка.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участки заказа; пустой список, если их нет.</returns>
    Task<IReadOnlyList<RouteSegmentEntry>> GetByOrderAsync(string orderId, CancellationToken ct);
}
