namespace VR.RoutePlanner.Application.Robots;

/// <summary>
/// Провал активного заказа робота по внешней причине: разбор блокировок трафика и подобные
/// случаи, когда решение принимает не таймаут заказа. Узкий контракт нужен, чтобы разбор
/// блокировок не тянул в зависимости весь сервис заказов.
/// </summary>
public interface IRobotOrderFailure
{
    /// <summary>
    /// Читает номер активного заказа робота: по нему определяется приоритет выхода
    /// при разборе взаимной блокировки.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Номер заказа (<c>TSK:</c> для задач WMS, <c>ORD_</c> для внутренних) либо <c>null</c>.</returns>
    Task<string?> GetActiveOrderIdAsync(string serialNumber, CancellationToken ct);

    /// <summary>
    /// Проваливает активный заказ робота и освобождает его участки и резервы.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <param name="reason">Код причины для <c>vrt_RobotOrder.FailureReason</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если активный заказ был и провален.</returns>
    Task<bool> FailOrderAsync(string serialNumber, string reason, CancellationToken ct);
}
