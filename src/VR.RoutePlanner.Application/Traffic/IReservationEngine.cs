namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Движок резервов на PostgreSQL: таблица <c>vrt_Reservation</c> и ограничение
/// <c>EX_vrt_Reservation_Resource_Time</c> вместо памяти процесса.
/// </summary>
public interface IReservationEngine
{
    /// <summary>
    /// Пытается выдать резервы на все окна одной транзакцией.
    /// </summary>
    /// <param name="request">Робот, заказ, версия карты и окна ресурсов.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Результат: выдан либо <c>Blocked</c> с ресурсом и владельцем.</returns>
    Task<ReservationResult> TryReserveAsync(ReservationRequest request, CancellationToken ct);

    /// <summary>
    /// Переводит резервы робота в <c>OCCUPIED</c> по пройденному узлу и освобождает пройденные.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="lastNodeSequenceId">Номер последнего пройденного узла в плане заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько резервов изменило состояние.</returns>
    Task<int> MarkOccupiedAsync(string robotId, int lastNodeSequenceId, CancellationToken ct);

    /// <summary>
    /// Освобождает все активные резервы робота.
    /// </summary>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="reason">Причина освобождения.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько резервов освобождено.</returns>
    Task<int> ReleaseAsync(string robotId, ReservationReleaseReason reason, CancellationToken ct);

    /// <summary>
    /// Переводит просроченные резервы в <c>EXPIRED</c> с записью предупреждения.
    /// </summary>
    /// <param name="now">Текущий момент.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько резервов истекло.</returns>
    Task<int> SweepExpiredAsync(DateTimeOffset now, CancellationToken ct);
}
