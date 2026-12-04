namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Вид конфликта пары ресурсов (колонка <c>Kind</c> таблицы <c>vrt_TrafficConflict</c>).
/// Числа совпадают с smallint в базе, менять их нельзя.
/// </summary>
public enum TrafficConflictKind
{
    /// <summary>Встречные потоки на одном ресурсе: два направления одновременно недопустимы.</summary>
    OppositeFlows = 1,

    /// <summary>Пересечение траекторий: ресурсы геометрически ближе ширины робота.</summary>
    Intersection = 2,

    /// <summary>Узкое место: узкий участок или перекрёсток рядом с другим ресурсом.</summary>
    NarrowSection = 3,

    /// <summary>
    /// Зона разворота: узлы ближе радиуса разворота робота. Стоящий рядом робот попадает
    /// в заметаемый круг и мешает вращению на месте, поэтому такие пары не занимаются вместе.
    /// </summary>
    RotationZone = 4,
}
