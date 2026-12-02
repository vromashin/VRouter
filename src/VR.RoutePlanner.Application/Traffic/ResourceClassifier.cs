using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Классификация ресурсов по консервативным габаритам робота: вид, вместимость,
/// направление оси и признак конфликтной точки.
/// </summary>
public static class ResourceClassifier
{
    /// <summary>Степень узла, начиная с которой узел считается перекрёстком (конфликтной точкой).</summary>
    public const int ConflictPointMinDegree = 3;

    private static readonly string[] SpecialNodeTypes = { "PARKING", "CHARGING", "WORKING" };

    /// <summary>
    /// Вид коридора по фактической ширине проезда: уже <c>RobotWidth + Clearance</c> -
    /// направленный, иначе параллельный с расчётной вместимостью. Неизвестная ширина
    /// (не измерена по данным карты) даёт направленный ресурс с вместимостью 1: широким
    /// коридором он считается только по посчитанной ширине.
    /// </summary>
    /// <param name="passageWidthMeters">Фактическая ширина проезда, метры; <c>null</c> - ширина неизвестна.</param>
    /// <param name="options">Параметры <c>Routing:Traffic</c>.</param>
    /// <param name="capacity">Вместимость ресурса: 1 для направленного, расчётная для параллельного.</param>
    /// <returns>Вид ресурса.</returns>
    public static TrafficResourceKind ClassifyCorridor(double? passageWidthMeters, TrafficOptions options, out int capacity)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (passageWidthMeters is not { } width || !double.IsFinite(width) || width <= 0)
        {
            capacity = 1;
            return TrafficResourceKind.DIRECTIONAL;
        }

        if (width < options.RequiredPassageWidthMeters)
        {
            capacity = 1;
            return TrafficResourceKind.DIRECTIONAL;
        }

        capacity = ParallelCapacity(width, options);
        return TrafficResourceKind.PARALLEL;
    }

    /// <summary>
    /// Вместимость параллельного коридора: <c>floor(ширина / (RobotWidth + Clearance))</c>, минимум 1.
    /// </summary>
    /// <param name="passageWidthMeters">Фактическая ширина проезда, метры.</param>
    /// <param name="options">Параметры <c>Routing:Traffic</c>.</param>
    /// <returns>Количество роботов, которые помещаются в коридор одновременно.</returns>
    public static int ParallelCapacity(double passageWidthMeters, TrafficOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var required = options.RequiredPassageWidthMeters;
        if (required <= 0)
        {
            throw new InvalidOperationException(
                $"RobotWidth + Clearance должны быть больше нуля, получено {options.RobotWidthMeters} + {options.ClearanceMeters}.");
        }

        var raw = Math.Floor(passageWidthMeters / required);
        if (double.IsNaN(raw) || raw < 1)
        {
            return 1;
        }

        return raw >= int.MaxValue ? int.MaxValue : (int)raw;
    }

    /// <summary>
    /// Классификация узлового ресурса: рабочие точки, парковка, зарядка и перекрёстки
    /// всегда эксклюзивны с вместимостью 1.
    /// </summary>
    /// <param name="nodeType">Тип узла карты: <c>WAYPOINT</c>, <c>WORKING</c>, <c>PARKING</c>, <c>CHARGING</c>.</param>
    /// <param name="degree">Степень узла: число инцидентных рёбер.</param>
    /// <returns>Вид, вместимость и признак конфликтной точки.</returns>
    public static NodeClassification ClassifyNode(string? nodeType, int degree)
    {
        _ = nodeType;
        return new NodeClassification(TrafficResourceKind.EXCLUSIVE, 1, IsConflictPoint(degree));
    }

    /// <summary>
    /// Признак особого узла: рабочая точка, парковка или зарядка.
    /// </summary>
    /// <param name="nodeType">Тип узла карты.</param>
    /// <returns><c>true</c>, если тип входит в список особых.</returns>
    public static bool IsSpecialNode(string? nodeType) =>
        nodeType is not null
        && SpecialNodeTypes.Contains(nodeType.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Признак перекрёстка: у узла три ребра и больше.
    /// </summary>
    /// <param name="degree">Степень узла.</param>
    /// <returns><c>true</c>, если узел является потенциальной конфликтной точкой.</returns>
    public static bool IsConflictPoint(int degree) => degree >= ConflictPointMinDegree;

    /// <summary>
    /// Направление оси ребра по геометрии траектории в градусах, 0..360.
    /// </summary>
    /// <param name="points">Точки траектории ребра.</param>
    /// <returns>Угол оси либо <c>null</c>, если точек меньше двух.</returns>
    public static double? AxisDirection(IReadOnlyList<MapPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count < 2)
        {
            return null;
        }

        var first = points[0];
        var last = points[points.Count - 1];
        var degrees = Math.Atan2(last.Y - first.Y, last.X - first.X) * 180.0 / Math.PI;
        if (degrees < 0)
        {
            degrees += 360.0;
        }

        return degrees;
    }

    /// <summary>
    /// Направление оси для обратного обхода ребра: ось, повёрнутая на 180 градусов.
    /// </summary>
    /// <param name="axisDirection">Направление прямого обхода в градусах.</param>
    /// <returns>Направление обратного обхода в градусах 0..360 либо <c>null</c>.</returns>
    public static double? OppositeAxisDirection(double? axisDirection)
    {
        if (axisDirection is null)
        {
            return null;
        }

        var value = axisDirection.Value + 180.0;
        return value >= 360.0 ? value - 360.0 : value;
    }
}

/// <summary>
/// Результат классификации узлового ресурса.
/// </summary>
/// <param name="Kind">Вид ресурса: для узлов всегда <c>EXCLUSIVE</c>.</param>
/// <param name="Capacity">Вместимость: для узлов всегда 1.</param>
/// <param name="IsConflictPoint">Признак перекрёстка: степень три и больше.</param>
public readonly record struct NodeClassification(
    TrafficResourceKind Kind,
    int Capacity,
    bool IsConflictPoint);
