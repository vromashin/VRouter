namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Границы участка маршрута в узлах планера: участок выдается роботу целиком, а не по ребрам.
/// </summary>
/// <param name="Sequence">Номер участка в заказе, начиная с единицы.</param>
/// <param name="FirstNodeIndex">Индекс первого узла участка в маршруте планера.</param>
/// <param name="LastNodeIndex">Индекс последнего узла участка в маршруте планера.</param>
/// <param name="StartSeconds">Время от старта маршрута до первого узла участка, секунды.</param>
/// <param name="EndSeconds">Время от старта маршрута до последнего узла участка, секунды.</param>
public sealed record RouteSegmentRange(
    int Sequence,
    int FirstNodeIndex,
    int LastNodeIndex,
    double StartSeconds,
    double EndSeconds);

/// <summary>
/// Разбиение маршрута на участки по <c>Routing:Segments:HorizonSeconds</c>: участок режется
/// в ближайшей безопасной точке ожидания (<see cref="SafeWaitPoint"/>), а не в середине ребра,
/// поэтому робот всегда может остановиться на границе участка и ждать продолжения.
///
/// Последний участок заканчивается концом маршрута. Безопасных точек на маршруте может не быть:
/// тогда весь маршрут остается одним участком.
/// </summary>
public static class RouteSegmentSplitter
{
    /// <summary>
    /// Делит маршрут на участки по горизонту.
    /// </summary>
    /// <param name="legs">Ребра маршрута по порядку движения.</param>
    /// <param name="nodeArrivals">
    /// Время прибытия в каждый узел маршрута: первый узел и далее по одному на ребро
    /// (<see cref="RouteTimelineCalculator.NodeArrivals"/>).
    /// </param>
    /// <param name="horizonSeconds">Горизонт участка: до ближайшей безопасной точки за ним, секунды.</param>
    /// <param name="maxSegments">Предохранитель: предельное число участков на заказ.</param>
    /// <returns>Участки в порядке проезда; пустой список для маршрута без ребер.</returns>
    public static IReadOnlyList<RouteSegmentRange> Split(
        IReadOnlyList<RouteTimeLeg> legs,
        IReadOnlyList<DateTimeOffset> nodeArrivals,
        double horizonSeconds,
        int maxSegments)
    {
        ArgumentNullException.ThrowIfNull(legs);
        ArgumentNullException.ThrowIfNull(nodeArrivals);

        if (legs.Count == 0 || nodeArrivals.Count != legs.Count + 1)
        {
            return [];
        }

        var horizon = TimeSpan.FromSeconds(Math.Max(0, horizonSeconds));
        var limit = Math.Max(1, maxSegments);
        var origin = nodeArrivals[0];
        var segments = new List<RouteSegmentRange>();
        var start = 0;

        for (var index = 1; index <= legs.Count; index++)
        {
            var lastNode = index == legs.Count;
            if (!lastNode)
            {
                // Резать можно только в безопасной точке: робот должен уметь там стоять.
                if (!SafeWaitPoint.IsSafe(legs[index - 1].ToNode.NodeType))
                {
                    continue;
                }

                if (nodeArrivals[index] - nodeArrivals[start] < horizon)
                {
                    continue;
                }
            }

            // Предохранитель: последний участок забирает остаток маршрута, а не отбрасывается.
            var end = lastNode || segments.Count + 1 >= limit ? legs.Count : index;
            segments.Add(new RouteSegmentRange(
                segments.Count + 1,
                start,
                end,
                (nodeArrivals[start] - origin).TotalSeconds,
                (nodeArrivals[end] - origin).TotalSeconds));

            start = end;
            if (end >= legs.Count)
            {
                break;
            }
        }

        return segments;
    }
}
