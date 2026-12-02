using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Направление резерва из <c>vrt_Reservation.Direction</c>: 1 - по оси ребра,
/// 2 - против оси. Ось ребра хранится в <c>vrt_TrafficResourceEdge.AxisDirection</c>,
/// направление перегона задает узел входа из плана заказа.
/// </summary>
public static class ReservationDirections
{
    /// <summary>Движение в сторону оси ребра.</summary>
    public const short AlongAxis = 1;

    /// <summary>Движение против оси ребра.</summary>
    public const short AgainstAxis = 2;

    /// <summary>
    /// Направление резерва: сравнение оси ребра с направлением перегона. Направление нужно
    /// направленному и параллельному ресурсу: встречное движение на параллельном запрещено,
    /// вместимость больше единицы разрешает только попутное движение. Для эксклюзивного
    /// ресурса возвращается <c>null</c>.
    /// </summary>
    /// <param name="kind">Вид ресурса.</param>
    /// <param name="axisDirection">Ось ребра из <c>vrt_TrafficResourceEdge.AxisDirection</c>, градусы.</param>
    /// <param name="legDirection">
    /// Направление перегона внутри ребра: <c>FORWARD</c> - вдоль хранения ребра, <c>BACKWARD</c> - против.
    /// </param>
    /// <returns>1 или 2; <c>null</c>, если ресурс эксклюзивный или направление перегона неизвестно.</returns>
    public static short? Resolve(
        TrafficResourceKind kind,
        double? axisDirection,
        RouteEdgeDirection? legDirection)
    {
        if (legDirection is not { } direction)
        {
            return null;
        }

        var along = direction == RouteEdgeDirection.Forward;

        if (kind == TrafficResourceKind.EXCLUSIVE)
        {
            return null;
        }

        // Ось ребра неизвестна: направление перегона внутри ресурса уже задано знаком.
        if (axisDirection is not { } axis || double.IsNaN(axis))
        {
            return along ? AlongAxis : AgainstAxis;
        }

        // Перегон против хранения ребра сдвигает направление движения на 180 градусов.
        var bearing = Normalize(along ? axis : axis + 180);
        var difference = Normalize(bearing - Normalize(axis));

        return difference < 90 || difference > 270 ? AlongAxis : AgainstAxis;
    }

    /// <summary>Приводит угол к диапазону <c>[0, 360)</c>.</summary>
    /// <param name="degrees">Угол в градусах.</param>
    /// <returns>Угол в диапазоне <c>[0, 360)</c>.</returns>
    public static double Normalize(double degrees)
    {
        var value = degrees % 360;

        return value < 0 ? value + 360 : value;
    }
}
