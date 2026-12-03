namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Стоянка робота без активного заказа: узел, на котором робот стоит, закрепляется за ним
/// резервом с этим <c>OrderId</c>. Так другой робот видит узел занятым и не планирует через
/// него, даже если у стоящего робота нет заказа.
/// </summary>
public static class TrafficHold
{
    /// <summary>Префикс идентификатора заказа у резерва-стоянки.</summary>
    public const string OrderIdPrefix = "HOLD:";

    /// <summary>
    /// Строит идентификатор стоянки для робота: по нему резерв отличается от заказов WMS
    /// и от операторских.
    /// </summary>
    /// <param name="serialNumber">Серийный номер робота.</param>
    /// <returns>Идентификатор заказа для резерва-стоянки.</returns>
    public static string OrderId(string serialNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        return OrderIdPrefix + serialNumber;
    }
}
