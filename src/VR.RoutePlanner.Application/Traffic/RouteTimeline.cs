using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Planning;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Узел маршрута для расчета времени: код VDA, ресурс и тип узла.
/// </summary>
/// <param name="NodeCode">Код узла VDA, например <c>wa152</c>.</param>
/// <param name="ResourceId">Ресурс узла <c>vrt_TrafficResource.Id</c>; <see cref="Guid.Empty"/>, если узла нет в трафике.</param>
/// <param name="NodeType">Тип узла: <c>WAYPOINT</c>, <c>WORKING</c>, <c>CHARGING</c>, <c>PARKING</c>.</param>
public sealed record RouteTimeNode(string NodeCode, Guid ResourceId, string NodeType);

/// <summary>
/// Ребро маршрута для расчета времени: геометрия, запас, поворот в начальном узле и ожидание в нем.
/// </summary>
/// <param name="EdgeCode">Код ребра VDA, например <c>801-wa152-wa167</c>.</param>
/// <param name="EdgeResourceId">Ресурс ребра <c>vrt_TrafficResource.Id</c>; <see cref="Guid.Empty"/>, если ребра нет в трафике.</param>
/// <param name="FromNode">Узел начала ребра.</param>
/// <param name="ToNode">Узел конца ребра.</param>
/// <param name="LengthMeters">Длина ребра по геометрии траектории, метры.</param>
/// <param name="ClearanceMeters">Запас по ширине: ширина коридора минус ширина профиля, метры.</param>
/// <param name="TurnDegrees">Угол поворота на входе в ребро, градусы; 0 — движение прямо.</param>
/// <param name="WaitSeconds">Ожидание в узле начала ребра, секунды; разрешено только в безопасной точке.</param>
public sealed record RouteTimeLeg(
    string EdgeCode,
    Guid EdgeResourceId,
    RouteTimeNode FromNode,
    RouteTimeNode ToNode,
    double LengthMeters,
    double ClearanceMeters,
    double TurnDegrees,
    double WaitSeconds);

/// <summary>
/// Метаданные физического прохождения ребра: ресурс, код ребра, направление движения,
/// длина, порядок в маршруте и исходное окно до объединения с другими прохождениями.
/// </summary>
/// <param name="ResourceId">Ресурс ребра <c>vrt_TrafficResource.Id</c>; <see cref="Guid.Empty"/>, если ребра нет в трафике.</param>
/// <param name="EdgeCode">Код ребра VDA, например <c>801-wa152-wa167</c>.</param>
/// <param name="FromNodeCode">Код начального узла в направлении движения.</param>
/// <param name="ToNodeCode">Код конечного узла в направлении движения.</param>
/// <param name="LengthMeters">Длина ребра по геометрии траектории, метры.</param>
/// <param name="Index">Порядковый индекс ребра в последовательности <see cref="RouteTimeLeg"/>.</param>
/// <param name="WindowStart">Начало окна этого прохождения до объединения.</param>
/// <param name="WindowEnd">Конец окна этого прохождения до объединения.</param>
public sealed record RouteEdgePassage(
    Guid ResourceId,
    string EdgeCode,
    string FromNodeCode,
    string ToNodeCode,
    double LengthMeters,
    int Index,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd);

/// <summary>
/// Время ресурса маршрута: прибытие, убытие и окно резерва <c>[прибытие - запас, убытие + запас]</c>.
/// </summary>
/// <param name="ResourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
/// <param name="ResourceCode">Код ресурса: код узла либо ребра.</param>
/// <param name="IsNode">Ресурс это узел, а не ребро.</param>
/// <param name="Arrival">Время прибытия на ресурс.</param>
/// <param name="Departure">Время убытия с ресурса.</param>
/// <param name="WindowStart">Начало окна: прибытие минус запас <c>HeadwaySeconds</c>.</param>
/// <param name="WindowEnd">Конец окна: убытие плюс запас <c>HeadwaySeconds</c>.</param>
/// <param name="WaitPoint">
/// Безопасная точка ожидания перед ресурсом (<see cref="SafeWaitPoint"/>); <c>null</c>, если ждать негде.
/// </param>
public sealed record RouteResourceTime(
    Guid ResourceId,
    string ResourceCode,
    bool IsNode,
    DateTimeOffset Arrival,
    DateTimeOffset Departure,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    RouteTimeNode? WaitPoint)
{
    /// <summary>
    /// Метаданные физических прохождений ребра, объединенных в этот ресурс; у узла пусто.
    /// </summary>
    public IReadOnlyList<RouteEdgePassage> EdgePassages { get; init; } = [];

    /// <summary>Пересекается ли окно ресурса с чужим интервалом.</summary>
    /// <param name="otherStart">Начало чужого интервала.</param>
    /// <param name="otherEnd">Конец чужого интервала.</param>
    /// <returns><c>true</c>, если интервалы перекрываются.</returns>
    public bool Overlaps(DateTimeOffset otherStart, DateTimeOffset otherEnd) =>
        WindowStart < otherEnd && otherStart < WindowEnd;

    /// <summary>Длительность окна резерва.</summary>
    public TimeSpan WindowLength => WindowEnd - WindowStart;
}

/// <summary>
/// Маршрут со временем по каждому ресурсу: узлы и ребра по порядку движения.
/// </summary>
/// <param name="Entries">Ресурсы маршрута по возрастанию времени прибытия.</param>
/// <param name="Start">Начало движения: прибытие в первый узел.</param>
/// <param name="Finish">Прибытие в последний узел маршрута.</param>
/// <param name="TotalSeconds">Время прохождения маршрута с поворотами и ожиданием, секунды.</param>
public sealed record RouteTimeline(
    IReadOnlyList<RouteResourceTime> Entries,
    DateTimeOffset Start,
    DateTimeOffset Finish,
    double TotalSeconds)
{
    /// <summary>
    /// Все физические прохождения ребер полного маршрута по порядку <see cref="RouteEdgePassage.Index"/>.
    /// </summary>
    public IReadOnlyList<RouteEdgePassage> EdgePassages { get; init; } = [];

    /// <summary>Время ресурса по идентификатору.</summary>
    /// <param name="resourceId">Ресурс <c>vrt_TrafficResource.Id</c>.</param>
    /// <returns>Время ресурса либо <c>null</c>, если ресурса нет на маршруте.</returns>
    public RouteResourceTime? Find(Guid resourceId)
    {
        foreach (var entry in Entries)
        {
            if (entry.ResourceId == resourceId)
            {
                return entry;
            }
        }

        return null;
    }
}

/// <summary>
/// Расчет времени прибытия и убытия по маршруту: скорость по профилю и запасу, повороты и ожидание.
/// Работает рядом с текущим планером и не меняет ни его выдачу, ни резервы.
/// </summary>
public sealed class RouteTimelineCalculator
{
    private readonly EdgeCostCalculator _costs;
    private readonly double _headwaySeconds;

    /// <param name="costs">Функция стоимости: скорость по запасу и штраф за поворот.</param>
    /// <param name="reservation">Параметры <c>Routing:Reservation</c>: запас окна <c>HeadwaySeconds</c>.</param>
    public RouteTimelineCalculator(EdgeCostCalculator costs, ReservationOptions reservation)
        : this(costs, (reservation ?? throw new ArgumentNullException(nameof(reservation))).HeadwaySeconds)
    {
    }

    /// <param name="costs">Функция стоимости: скорость по запасу и штраф за поворот.</param>
    /// <param name="headwaySeconds">Запас окна резерва до прибытия и после убытия, секунды.</param>
    public RouteTimelineCalculator(EdgeCostCalculator costs, double headwaySeconds)
    {
        ArgumentNullException.ThrowIfNull(costs);

        if (headwaySeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(headwaySeconds), headwaySeconds, "Запас окна не может быть отрицательным.");
        }

        _costs = costs;
        _headwaySeconds = headwaySeconds;
    }

    /// <summary>
    /// Считает время по каждому узлу и ребру маршрута.
    /// </summary>
    /// <param name="legs">Ребра маршрута по порядку движения.</param>
    /// <param name="start">Время прибытия в первый узел маршрута; все времена в UTC.</param>
    /// <param name="hasLoad">Робот с грузом: скорость умножается на <c>LoadSpeedFactor</c>.</param>
    /// <returns>Маршрут со временем ресурсов и окнами резерва.</returns>
    public RouteTimeline Calculate(IReadOnlyList<RouteTimeLeg> legs, DateTimeOffset start, bool hasLoad)
    {
        ArgumentNullException.ThrowIfNull(legs);

        var headway = TimeSpan.FromSeconds(_headwaySeconds);
        var builder = new EntryBuilder(headway);
        var passages = new List<RouteEdgePassage>(legs.Count);
        var cursor = start;

        for (var index = 0; index < legs.Count; index++)
        {
            var leg = legs[index];
            var nodeArrival = cursor;

            // Ожидание разрешено только в безопасной точке, поэтому точка ожидания есть
            // только у узла-вэйпоинта: она же точка ожидания для ребра, которое из него выходит.
            var waitPoint = SafeWaitPoint.IsSafe(leg.FromNode.NodeType) ? leg.FromNode : null;
            var wait = waitPoint is null
                ? TimeSpan.Zero
                : TimeSpan.FromSeconds(Math.Max(0, leg.WaitSeconds));
            var nodeDeparture = nodeArrival + wait;

            builder.AddNode(leg.FromNode, nodeArrival, nodeDeparture, waitPoint);

            var travel = Travel(leg, hasLoad);
            cursor = nodeDeparture + travel;

            var windowStart = nodeDeparture - headway;
            var windowEnd = cursor + headway;
            var passage = new RouteEdgePassage(
                leg.EdgeResourceId,
                leg.EdgeCode,
                leg.FromNode.NodeCode,
                leg.ToNode.NodeCode,
                leg.LengthMeters,
                index,
                windowStart,
                windowEnd);
            passages.Add(passage);

            builder.Add(new RouteResourceTime(
                leg.EdgeResourceId,
                leg.EdgeCode,
                IsNode: false,
                nodeDeparture,
                cursor,
                windowStart,
                windowEnd,
                waitPoint)
            {
                EdgePassages = [passage],
            });
        }

        if (legs.Count > 0)
        {
            var last = legs[^1].ToNode;
            builder.AddNode(last, cursor, cursor, SafeWaitPoint.IsSafe(last.NodeType) ? last : null);
        }

        return new RouteTimeline(builder.Build(), start, cursor, (cursor - start).TotalSeconds)
        {
            EdgePassages = passages,
        };
    }

    /// <summary>
    /// Время прибытия в каждый узел маршрута: первый узел и далее по одному на ребро.
    /// Нужно нарезке маршрута на участки: границы участков считаются по времени узлов.
    /// </summary>
    /// <param name="legs">Ребра маршрута по порядку движения.</param>
    /// <param name="start">Время прибытия в первый узел маршрута; все времена в UTC.</param>
    /// <param name="hasLoad">Робот с грузом: скорость умножается на <c>LoadSpeedFactor</c>.</param>
    /// <returns>Времена узлов: длина списка равна числу ребер плюс один.</returns>
    public IReadOnlyList<DateTimeOffset> NodeArrivals(
        IReadOnlyList<RouteTimeLeg> legs,
        DateTimeOffset start,
        bool hasLoad)
    {
        ArgumentNullException.ThrowIfNull(legs);

        var arrivals = new List<DateTimeOffset>(legs.Count + 1);
        var cursor = start;

        foreach (var leg in legs)
        {
            arrivals.Add(cursor);
            var wait = SafeWaitPoint.IsSafe(leg.FromNode.NodeType)
                ? TimeSpan.FromSeconds(Math.Max(0, leg.WaitSeconds))
                : TimeSpan.Zero;
            cursor += wait + Travel(leg, hasLoad);
        }

        if (legs.Count > 0)
        {
            arrivals.Add(cursor);
        }

        return arrivals;
    }

    /// <summary>Время проезда ребра: длина / скорость по запасу и грузу, плюс штраф за поворот.</summary>
    private TimeSpan Travel(RouteTimeLeg leg, bool hasLoad)
    {
        // Запас передается как «ширина без профиля»: EdgeCostCalculator сам берет не ниже
        // ClearanceFloorMeters, поэтому полосы скорости считаются ровно как в этапе 2.
        var breakdown = _costs.Calculate(leg.LengthMeters, leg.ClearanceMeters, profileWidthMeters: 0, hasLoad);
        return TimeSpan.FromSeconds(breakdown.TravelSeconds + _costs.TurnCost(leg.TurnDegrees));
    }

    /// <summary>Сбор ресурсов маршрута: узел на стыке ребер попадает в выдачу один раз.</summary>
    private sealed class EntryBuilder
    {
        private readonly TimeSpan _headway;
        private readonly List<RouteResourceTime> _entries = [];
        private readonly Dictionary<Guid, int> _index = [];

        public EntryBuilder(TimeSpan headway) => _headway = headway;

        public void AddNode(RouteTimeNode node, DateTimeOffset arrival, DateTimeOffset departure, RouteTimeNode? waitPoint) =>
            Add(new RouteResourceTime(
                node.ResourceId,
                node.NodeCode,
                IsNode: true,
                arrival,
                departure,
                arrival - _headway,
                departure + _headway,
                waitPoint));

        public void Add(RouteResourceTime entry)
        {
            if (entry.ResourceId == Guid.Empty)
            {
                // Узла или ребра нет в vrt_TrafficResource: резервировать нечего, время не нужно.
                return;
            }

            if (_index.TryGetValue(entry.ResourceId, out var position))
            {
                var existing = _entries[position];
                var arrival = existing.Arrival < entry.Arrival ? existing.Arrival : entry.Arrival;
                var departure = existing.Departure > entry.Departure ? existing.Departure : entry.Departure;
                _entries[position] = existing with
                {
                    Arrival = arrival,
                    Departure = departure,
                    WindowStart = arrival - _headway,
                    WindowEnd = departure + _headway,
                    WaitPoint = existing.WaitPoint ?? entry.WaitPoint,
                    EdgePassages = [.. existing.EdgePassages, .. entry.EdgePassages],
                };
                return;
            }

            _index[entry.ResourceId] = _entries.Count;
            _entries.Add(entry);
        }

        public IReadOnlyList<RouteResourceTime> Build() =>
            _entries
                .OrderBy(entry => entry.WindowStart)
                .ThenBy(entry => entry.IsNode)
                .ThenBy(entry => entry.ResourceCode, StringComparer.Ordinal)
                .ToList();
    }
}
