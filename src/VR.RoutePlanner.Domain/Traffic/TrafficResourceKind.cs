namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Вид ресурса для классификации по ширине проезда (колонка <c>Kind</c> таблиц
/// <c>vrt_TrafficResourceNode</c> и <c>vrt_TrafficResourceEdge</c>).
/// Числа совпадают с smallint в базе, менять их нельзя.
/// </summary>
public enum TrafficResourceKind
{
    /// <summary>Полное исключение: одновременно не больше одного робота.</summary>
    EXCLUSIVE = 1,

    /// <summary>Движение в одном направлении: встречные потоки запрещены.</summary>
    DIRECTIONAL = 2,

    /// <summary>Параллельное движение: допускается <c>Capacity</c> роботов одновременно.</summary>
    PARALLEL = 3,

    /// <summary>Синтетический ресурс узкого коридора: один робот на весь проезд.</summary>
    NARROW_CORRIDOR = 4,
}
