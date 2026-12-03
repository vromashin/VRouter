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
    /// Читает активные резервы (<c>RESERVED</c>, <c>OCCUPIED</c>) по версии карты, набору ресурсов
    /// и интервалу времени: вход безопасных интервалов этапа 4.
    /// </summary>
    /// <param name="query">Версия карты, ресурсы и интервал интереса.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Активные резервы, пересекающиеся с интервалом; пустой список, если их нет.</returns>
    Task<IReadOnlyList<ActiveReservation>> GetActiveAsync(ActiveReservationQuery query, CancellationToken ct);

    /// <summary>
    /// Читает все активные резервы (<c>RESERVED</c>, <c>OCCUPIED</c>) без отбора по карте.
    /// Нужно детектору блокировок: по ним строится граф «кто кого ждет» и видно, стоит ли
    /// робот внутри ребра.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Активные резервы; пустой список, если их нет.</returns>
    Task<IReadOnlyList<ActiveReservation>> GetAllActiveAsync(CancellationToken ct);

    /// <summary>
    /// Читает роботов, у которых есть активные резервы (<c>RESERVED</c>, <c>OCCUPIED</c>).
    /// Нужно сторожу офлайна: он сверяет владельцев резервов с живыми состояниями роботов.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Серийные номера роботов без повторов; пустой список, если резервов нет.</returns>
    Task<IReadOnlyList<string>> GetActiveRobotIdsAsync(CancellationToken ct);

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

    /// <summary>
    /// Обновляет отметку у резервов-стоянок (<c>HOLD:</c>): у робота без заказа узел остается
    /// закрепленным, иначе свип истечет стоянку и другой робот сочтет узел свободным.
    /// </summary>
    /// <param name="now">Текущий момент.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько стоянок обновлено.</returns>
    Task<int> RefreshHoldsAsync(DateTimeOffset now, CancellationToken ct);
}
