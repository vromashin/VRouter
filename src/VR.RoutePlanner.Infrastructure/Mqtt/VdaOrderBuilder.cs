using System.Text.Json.Nodes;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Infrastructure.Graph;

namespace VR.RoutePlanner.Infrastructure.Mqtt;

/// <summary>
/// Сборка тела VDA-заказа: узлы и ребра сообщения по правилам старого AGVControl.
///
/// Нумерация сквозная по полному маршруту от базы <c>SequenceIdBase</c>: узел
/// <c>база + 2i</c>, ребро <c>база + 2i + 1</c>, ребро всегда равно узлу плюс один. Кусок
/// сообщения меняет только состав узлов и ребер, но не их номера, поэтому обновление
/// продолжает нумерацию исходного плана, а новое плечо заказа продолжает нумерацию прошлого.
///
/// Исключение — префикс плана (робот стоит не в первом узле маршрута): перед маршрутом
/// появляются узел <c>sequenceId = база</c> и ребро с <c>sequenceId = база + 1</c>, остальные
/// номера сдвигаются на два. Префикс бывает двух видов: поза робота перед первым узлом
/// (виртуальный узел) и тройка узла-якоря — узел карты без курса, ребро
/// <c>VIRTUAL_START_&lt;nodeId&gt;</c> (<c>start = end</c>) и дубль узла с курсом к паллете
/// и действием вил (эталон <c>ref-rev-leg2-pick-drop</c>).
/// </summary>
public static class VdaOrderBuilder
{
    /// <summary>Версия протокола VDA 5050 в сообщениях.</summary>
    public const string ProtocolVersion = "2.1.0";

    /// <summary>Допуск по XY у первого узла первого сообщения, метры.</summary>
    public const double FirstNodeDeviationXy = 0.3;

    /// <summary>Допуск по курсу у первого узла первого сообщения, радианы.</summary>
    public const double FirstNodeDeviationTheta = 3.14;

    /// <summary>Допуск по XY у остальных узлов, метры.</summary>
    public const double NodeDeviationXy = 0.1;
    public const double WorkingNodeActionDeviationXy = 0.02;
    public const double WorkingNodeActionDeviationTheta = 0.05;

    /// <summary>Допуск по курсу у остальных узлов, радианы.</summary>
    public const double NodeDeviationTheta = 0.1;

    /// <summary>Допуск «робот стоит в первом узле маршрута», метры.</summary>
    public const double VirtualStartDeviationXy = 0.1;

    private const string OrientationTypeTangential = "TANGENTIAL";

    /// <summary>Блокирующий тип действия целевого узла по умолчанию, как у действий вил.</summary>
    private const string DefaultActionBlockingType = "SOFT";

    private const string VirtualEdgePrefix = "VIRTUAL_START_";

    /// <summary>Префикс идентификатора виртуального старта восстановления застрявшего робота.</summary>
    public const string VirtualStartRecoveryPrefix = "VIRTUAL_START_RECOVER_";

    /// <summary>Допуск по XY у виртуального узла восстановления, метры.</summary>
    public const double VirtualStartRecoveryDeviationXy = 0.05;

    /// <summary>Допуск по курсу у виртуального узла восстановления, радианы.</summary>
    public const double VirtualStartRecoveryDeviationTheta = 0.05;

    /// <summary>
    /// Шаг дискретизации при разборе траектории карты. Для заказа используется сама кривая,
    /// полилиния здесь не нужна, шаг влияет только на внутреннюю проверку разбора.
    /// </summary>
    private const double SampleStep = 0.05;

    /// <summary>
    /// Собирает заказ.
    /// </summary>
    /// <param name="request">Запрос сборки.</param>
    /// <returns>JSON заказа.</returns>
    /// <exception cref="InvalidOperationException">Маршрут разрывается или ссылается на неизвестное ребро.</exception>
    public static JsonObject Build(VdaOrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var plan = ExpandPlan(request);
        var start = Math.Clamp(request.SliceStartIndex, 0, plan.Nodes.Count - 1);
        var count = request.SliceNodeCount <= 0
            ? plan.Nodes.Count - start
            : Math.Min(request.SliceNodeCount, plan.Nodes.Count - start);

        // Чанк не должен разрывать тройку «узел-якорь — виртуальное ребро — дубль»: без всех
        // трех узлов робот не свяжет действие с продолжением заказа, поэтому минимум три узла
        // (четыре, если перед тройкой стоит виртуальный узел восстановления).
        if (plan.AnchorStart && start == 0)
        {
            var minCount = plan.VirtualStart ? 4 : 3;
            if (count < minCount)
            {
                count = Math.Min(minCount, plan.Nodes.Count - start);
            }
        }

        var last = start + count - 1;

        var nodes = new JsonArray();
        for (var index = start; index <= last; index++)
        {
            nodes.Add(BuildNode(request, plan, index, index == start));
        }

        var edges = new JsonArray();
        for (var index = start; index < last; index++)
        {
            edges.Add(BuildEdge(request, plan, index, index == start));
        }

        return new JsonObject
        {
            ["headerId"] = request.HeaderId,
            ["timestamp"] = request.Timestamp.UtcDateTime.ToString(
                "yyyy-MM-ddTHH:mm:ss.fffZ",
                System.Globalization.CultureInfo.InvariantCulture),
            ["version"] = ProtocolVersion,
            ["manufacturer"] = request.Manufacturer,
            ["serialNumber"] = request.SerialNumber,
            ["orderId"] = request.OrderId,
            ["orderUpdateId"] = request.OrderUpdateId,
            ["nodes"] = nodes,
            ["edges"] = edges,
        };
    }

    /// <summary>
    /// Сериализует заказ в тело сообщения.
    /// </summary>
    /// <param name="order">Заказ.</param>
    /// <returns>JSON без отступов.</returns>
    public static string Serialize(JsonObject order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return order.ToJsonString();
    }

    /// <summary>
    /// Строит траекторию ребра так же, как AGVControl: в заказ уходит кривая из карты
    /// (degree, knotVector, controlPoints с весами). Спрямлять ребро до двух точек нельзя:
    /// на дуге робот упирается и не начинает перегон. Проверено на стенде: ребро
    /// <c>801-wa148-wa104</c> в карте имеет <c>degree 3</c> и четыре контрольные точки,
    /// с прямой хордой робот вставал на этом ребре в двух прогонах подряд.
    /// </summary>
    /// <param name="edge">Ребро карты с исходным JSON траектории.</param>
    /// <param name="direction">Направление прохождения ребра.</param>
    /// <param name="startX">Координата X начала движения.</param>
    /// <param name="startY">Координата Y начала движения.</param>
    /// <param name="endX">Координата X конца движения.</param>
    /// <param name="endY">Координата Y конца движения.</param>
    /// <returns>Объект <c>trajectory</c>.</returns>
    public static JsonObject BuildTrajectory(
        WarehouseEdge edge,
        RouteEdgeDirection direction,
        double startX,
        double startY,
        double endX,
        double endY)
    {
        var curve = TrajectoryParser.Parse(edge.TrajectoryRaw, SampleStep, null, edge.EdgeId).Curve;
        if (curve is null)
        {
            // У ребра нет траектории в карте: остается прямая по крайним точкам.
            return StraightTrajectory(edge.TrajectoryPoints, direction);
        }

        var controlPoints = curve.ControlPoints.ToList();
        if (edge.Bidirectional && ShouldReverseControlPoints(controlPoints, startX, startY, endX, endY))
        {
            controlPoints.Reverse();
        }

        var points = new JsonArray();
        foreach (var point in controlPoints)
        {
            points.Add(new JsonObject
            {
                ["x"] = point.X,
                ["y"] = point.Y,
                ["weight"] = point.Weight,
            });
        }

        var knotVector = new JsonArray();
        foreach (var knot in curve.KnotVector)
        {
            knotVector.Add(knot);
        }

        return new JsonObject
        {
            ["degree"] = curve.Degree,
            ["knotVector"] = knotVector,
            ["controlPoints"] = points,
        };
    }

    /// <summary>
    /// Нужно ли развернуть контрольные точки: сравнивается направление траектории
    /// (от первой точки к последней) с направлением движения по узлам, как в AGVControl.
    /// </summary>
    /// <param name="controlPoints">Контрольные точки ребра в направлении карты.</param>
    /// <param name="startX">Координата X начала движения.</param>
    /// <param name="startY">Координата Y начала движения.</param>
    /// <param name="endX">Координата X конца движения.</param>
    /// <param name="endY">Координата Y конца движения.</param>
    /// <returns><c>true</c>, если точки идут против движения.</returns>
    private static bool ShouldReverseControlPoints(
        IReadOnlyList<ControlPoint> controlPoints,
        double startX,
        double startY,
        double endX,
        double endY)
    {
        if (controlPoints.Count < 2)
        {
            return false;
        }

        var first = controlPoints[0];
        var last = controlPoints[^1];
        var trajectoryDx = last.X - first.X;
        var trajectoryDy = last.Y - first.Y;
        var movementDx = endX - startX;
        var movementDy = endY - startY;
        return (trajectoryDx * movementDx) + (trajectoryDy * movementDy) < 0;
    }

    /// <summary>
    /// Прямая по крайним точкам ребра: резерв, когда в карте у ребра нет траектории.
    /// </summary>
    /// <param name="points">Точки ребра в его собственном направлении.</param>
    /// <param name="direction">Направление прохождения.</param>
    /// <returns>Объект <c>trajectory</c>.</returns>
    private static JsonObject StraightTrajectory(IReadOnlyList<MapPoint> points, RouteEdgeDirection direction)
    {
        var ordered = direction == RouteEdgeDirection.Forward ? points : points.Reverse().ToList();

        var controlPoints = new JsonArray();
        if (ordered.Count > 0)
        {
            var first = ordered[0];
            var lastPoint = ordered[^1];
            controlPoints.Add(new JsonObject { ["x"] = first.X, ["y"] = first.Y, ["weight"] = 1 });
            if (ordered.Count > 1)
            {
                controlPoints.Add(new JsonObject { ["x"] = lastPoint.X, ["y"] = lastPoint.Y, ["weight"] = 1 });
            }
        }

        return new JsonObject
        {
            ["degree"] = 1,
            ["knotVector"] = new JsonArray { 0, 0, 1, 1 },
            ["controlPoints"] = controlPoints,
        };
    }

    /// <summary>
    /// Разворачивает заказ в узлы и ребра полного плана, проверяя связность.
    /// </summary>
    private static PlanChain ExpandPlan(VdaOrderRequest request)
    {
        var route = RouteChain(request);

        // Сообщение плеча начинается на узле-якоре: тройка «узел — виртуальное ребро — дубль»
        // перед маршрутом. Маршрут может быть пустым: робот уже стоит в узле-якоре.
        PlanChain plan;
        if (request.AnchorNode is { } anchor)
        {
            plan = AnchorPlan(anchor, route);
        }
        else
        {
            if (route.Nodes.Count == 0)
            {
                throw new InvalidOperationException("Маршрут пуст: собирать заказ не из чего.");
            }

            plan = route;
        }

        if (request.VirtualStartRecovery)
        {
            if (request.RobotX is not { } robotX
                || request.RobotY is not { } robotY
                || !double.IsFinite(robotX)
                || !double.IsFinite(robotY))
            {
                throw new InvalidOperationException(
                    "Виртуальный старт восстановления требует конечных координат робота.");
            }

            return PrependVirtualStart(plan, recovery: true);
        }

        return request.AnchorNode is null && NeedsVirtualStart(request, route)
            ? PrependVirtualStart(route)
            : plan;
    }

    /// <summary>
    /// Узлы и ребра маршрута без префикса плана.
    /// </summary>
    private static PlanChain RouteChain(VdaOrderRequest request)
    {
        var lookup = EdgeLookup(request.Graph);
        var nodes = new List<WarehouseNode>();
        var edges = new List<PlanEdge>();

        foreach (var segment in request.Route.Segments)
        {
            if (!lookup.TryGetValue(segment.EdgeCode, out var edge))
            {
                throw new InvalidOperationException($"Ребро {segment.EdgeCode} отсутствует в графе.");
            }

            if (!request.Graph.Nodes.TryGetValue(edge.FromNodeId, out var from)
                || !request.Graph.Nodes.TryGetValue(edge.ToNodeId, out var to))
            {
                throw new InvalidOperationException($"Ребро {segment.EdgeCode} ссылается на узлы вне графа.");
            }

            if (segment.Direction == RouteEdgeDirection.Backward)
            {
                (from, to) = (to, from);
            }

            if (nodes.Count == 0)
            {
                nodes.Add(from);
            }
            else if (nodes[^1].Id != from.Id)
            {
                throw new InvalidOperationException(
                    $"Маршрут разрывается: ребро {segment.EdgeCode} начинается не в узле {nodes[^1].NodeId}.");
            }

            nodes.Add(to);
            edges.Add(new PlanEdge(edge, segment.Direction));
        }

        return new PlanChain(nodes, edges, VirtualStart: false);
    }

    /// <summary>
    /// Нужен ли виртуальный старт: обновление заказа начинается не в том узле, где стоит робот.
    ///
    /// Как в AGVControl (<c>MakeNodesAndEdgesForOrderAsync</c>, <c>addVirualEdge</c>): виртуальное
    /// ребро добавляется только к обновлению (<c>orderUpdateId &gt; 0</c>) и только в начало
    /// сообщения. В первом сообщении заказа позу робота получает сам первый узел (допуски 0.3/3.14),
    /// поэтому виртуальное ребро там не нужно и нумерация плана не сдвигается.
    /// </summary>
    private static bool NeedsVirtualStart(VdaOrderRequest request, PlanChain plan)
    {
        // Первое сообщение плеча само начинается с позы робота: виртуальное ребро не нужно.
        if (request.OrderUpdateId <= 0 || request.SliceStartIndex > 0 || request.FirstNodeIsPose)
        {
            return false;
        }

        if (request.RobotX is not { } robotX || request.RobotY is not { } robotY)
        {
            return false;
        }

        var first = plan.Nodes[0];
        var distance = Math.Sqrt(Math.Pow(first.X - robotX, 2) + Math.Pow(first.Y - robotY, 2));
        return distance > VirtualStartDeviationXy;
    }

    /// <summary>
    /// Ставит перед планом виртуальный узел с текущей позой робота и виртуальное ребро
    /// <c>VIRTUAL_START_&lt;nodeId&gt;</c> к первому узлу маршрута. Номера сдвигаются на два:
    /// виртуальный узел получает <c>sequenceId = база</c>, виртуальное ребро — <c>база + 1</c>,
    /// первый узел маршрута становится <c>база + 2</c>.
    /// </summary>
    private static PlanChain PrependVirtualStart(PlanChain plan, bool recovery = false)
    {
        var nodes = new List<WarehouseNode>(plan.Nodes.Count + 1) { plan.Nodes[0] };
        nodes.AddRange(plan.Nodes);

        var edges = new List<PlanEdge>(plan.Edges.Count + 1) { new(null, RouteEdgeDirection.Forward) };
        edges.AddRange(plan.Edges);

        return new PlanChain(
            nodes,
            edges,
            VirtualStart: true,
            AnchorStart: plan.AnchorStart,
            RecoveryStart: recovery);
    }

    /// <summary>
    /// План сообщения, которое начинается на узле-якоре, как в эталоне AGVControl
    /// (<c>ref-rev-leg2-pick-drop</c>): узел-якорь с координатами карты и без курса, ребро
    /// <c>VIRTUAL_START_&lt;nodeId&gt;</c> от узла к нему же (робот проходит отрезок сам,
    /// поворот запрещен), дубль узла с курсом к паллете и действием вил, затем маршрут.
    /// Пустой маршрут дает сообщение из одной тройки: робот уже стоит в узле-якоре.
    /// </summary>
    private static PlanChain AnchorPlan(WarehouseNode anchor, PlanChain route)
    {
        if (route.Nodes.Count > 0 && route.Nodes[0].Id != anchor.Id)
        {
            throw new InvalidOperationException(
                $"Маршрут начинается не в узле-якоре {anchor.NodeId}, а в {route.Nodes[0].NodeId}.");
        }

        var nodes = new List<WarehouseNode>(route.Nodes.Count + 2) { anchor };
        if (route.Nodes.Count == 0)
        {
            // Стоянка в узле-якоре: дубль без маршрута, между ними виртуальное ребро.
            nodes.Add(anchor);
        }
        else
        {
            nodes.AddRange(route.Nodes);
        }

        var edges = new List<PlanEdge>(route.Edges.Count + 1) { new(null, RouteEdgeDirection.Forward) };
        edges.AddRange(route.Edges);

        return new PlanChain(nodes, edges, VirtualStart: false, AnchorStart: true);
    }

    private static JsonObject BuildNode(VdaOrderRequest request, PlanChain plan, int index, bool first)
    {
        if (plan.VirtualStart && index == 0)
        {
            return BuildVirtualStartNode(request, plan);
        }

        var node = plan.Nodes[index];
        var isWorking = WorkingNodeGeometry.IsWorking(node);
        WorkingNodeStop stop = default;
        if (isWorking)
        {
            stop = ResolveStop(request, plan, index);
        }

        // Узел-якорь: первый узел сообщения плеча. Координаты карты, курса нет, допуски 0.3/3.14,
        // действий нет — за ним идет виртуальное ребро и дубль узла с действием. При виртуальном
        // старте восстановления перед тройкой стоит виртуальный узел, индексы сдвинуты на один.
        var anchorOffset = plan.VirtualStart ? 1 : 0;
        var isAnchorPose = plan.AnchorStart && index == anchorOffset;

        // Дубль узла-якоря: здесь и только здесь выполняется действие вил начала плеча.
        var isAnchorAction = plan.AnchorStart && index == anchorOffset + 1;

        // Цель заказа — последний узел плана.
        var isTarget = index == plan.Nodes.Count - 1;

        // Узел подхода: маршрут закончился до целевого рабочего узла, действие ставится здесь.
        var isApproachFallback = request.ApproachTarget is not null
            && isTarget
            && !isWorking;

        var position = new JsonObject
        {
            ["x"] = isWorking ? stop.StopX : node.X,
            ["y"] = isWorking ? stop.StopY : node.Y,
        };

        // Действие вил ставится ровно один раз за задачу: на дубле узла-якоря либо в последнем
        // узле плана. Узел отправления без действия робот только покидает.
        var anchorAction = isAnchorAction ? request.AnchorActionType : null;
        var targetAction = (isWorking && isTarget) || isApproachFallback ? request.TargetActionType : null;
        var actionType = string.IsNullOrWhiteSpace(anchorAction) ? targetAction : anchorAction;

        // Курс к паллете ставится по тому же признаку, что и действие (Д-1): узел без действия
        // остается точкой проезда, доворачивать вилы некуда.
        var hasAction = !string.IsNullOrWhiteSpace(actionType)
            || (isTarget && !string.IsNullOrWhiteSpace(request.TerminalActionType));

        double? theta = null;
        var containerX = node.X;
        var containerY = node.Y;
        double? containerTheta = null;

        if (isWorking)
        {
            containerTheta = stop.Theta;

            // Дубль узла-якоря и целевой рабочий узел: робот должен довернуться к стеллажу,
            // поэтому курс задается всегда, когда в узле есть действие вил (иначе вилы
            // выезжают под случайным углом). У узла-якоря курса нет даже при действии.
            if (isAnchorAction || (isTarget && hasAction))
            {
                theta = stop.Theta;
            }
        }

        if (isApproachFallback)
        {
            var target = request.ApproachTarget!;
            var course = WorkingNodeGeometry.Course(node.X, node.Y, target.X, target.Y);
            containerX = target.X;
            containerY = target.Y;
            containerTheta = course;
            theta = WorkingNodeGeometry.HasTheta(target) ? course : null;
        }

        if (isAnchorPose)
        {
            theta = null;
        }

        // Первый узел первого сообщения задачи: поза робота, широкие допуски, курс фактической
        // позы, если он известен. У узла-якоря позы нет: координаты берутся из карты, курса нет.
        if (first && request.SliceStartIndex == 0)
        {
            if (request.FirstNodeIsPose)
            {
                position["x"] = request.RobotX ?? node.X;
                position["y"] = request.RobotY ?? node.Y;
                if (request.FirstNodeTheta && request.RobotTheta is { } robotTheta && !isAnchorPose)
                {
                    position["theta"] = robotTheta;
                }
            }
            else if (theta is not null)
            {
                position["theta"] = theta.Value;
            }

            position["allowedDeviationXY"] = FirstNodeDeviationXy;
            position["allowedDeviationTheta"] = FirstNodeDeviationTheta;
        }
        else
        {
            if (theta is not null)
            {
                position["theta"] = theta.Value;
            }

            // У рабочего узла с действием вил точность остановки критична: запас до паллеты
            // мал, и робот, остановившийся на границе общего допуска 0.1 м, после
            // простого подъезда и выдвижения вил недоезжает до захвата паллеты.
            var tightStop = isWorking && ((isTarget && hasAction) || isAnchorAction);
            position["allowedDeviationXY"] = tightStop
                ? WorkingNodeActionDeviationXy
                : Math.Max(node.AllowedDeviationXY ?? 0, NodeDeviationXy);
            position["allowedDeviationTheta"] = tightStop
                ? WorkingNodeActionDeviationTheta
                : Math.Max(node.AllowedDeviationTheta ?? 0, NodeDeviationTheta);
        }

        position["mapId"] = request.MapId;

        var actions = new JsonArray();
        if (!string.IsNullOrWhiteSpace(actionType))
        {
            actions.Add(BuildAction(actionType!, containerX, containerY, containerTheta ?? 0));
        }

        // Завершающее действие ставится только в последнем узле всего плана.
        if (isTarget && !string.IsNullOrWhiteSpace(request.TerminalActionType))
        {
            actions.Add(BuildAction(
                request.TerminalActionType!,
                containerX,
                containerY,
                containerTheta ?? 0));
        }

        // Действие целевого узла без вилочных параметров: startCharging у узла CHARGING (Д-4).
        // Ставится рядом с TerminalActionType и не меняет поведение вил и курсов.
        if (isTarget && !string.IsNullOrWhiteSpace(request.TargetNodeActionType))
        {
            actions.Add(BuildTargetNodeAction(request));
        }

        return new JsonObject
        {
            ["nodeId"] = node.NodeId,
            ["sequenceId"] = request.SequenceIdBase + (index * 2),
            ["released"] = true,
            ["nodePosition"] = position,
            ["nodeDescription"] = "{}",
            ["actions"] = actions,
        };
    }

    private static JsonObject BuildEdge(VdaOrderRequest request, PlanChain plan, int index, bool first)
    {
        var link = plan.Edges[index];
        var from = plan.Nodes[index];
        var to = plan.Nodes[index + 1];

        if (link.Edge is null)
        {
            return BuildVirtualStartEdge(request, plan, index);
        }

        var edge = link.Edge;

        // Как в AGVControl: курс задается только у первого ребра сообщения, у остальных
        // orientation = 0 независимо от направления. Скорости ребра (maxSpeed,
        // maxRotationSpeed) эталон не отдает ни в одном снимке, поэтому их в теле нет.
        //
        // Узел-якорь: ребро 0 — виртуальное, первое ребро маршрута (1) начинается на дубле узла,
        // где робот стоит вилами к паллете, поэтому курс считается по дублю (эталон:
        // 801-wo-1-6-wa178 и 801-wo-2-7-wa62 дают PI).
        var anchorEdgeIndex = plan.VirtualStart ? 1 : 0;
        var firstMovement = plan.AnchorStart ? index == anchorEdgeIndex + 1 : first;
        var orientation = firstMovement ? FirstEdgeOrientation(request, plan, index, link) : 0;

        // Концы кривой берутся из узлов сообщения, а не из узлов карты: у рабочего узла робот
        // останавливается на точке перед стеллажом, и кривая, начинающаяся в узле карты,
        // тянет его назад (на стенде робот колебался у слота wo-3-1 на 1.475 м).
        // Направление проезда по-прежнему считается по координатам карты.
        var trajectory = AlignTrajectoryEnds(
            BuildTrajectory(edge, link.Direction, from.X, from.Y, to.X, to.Y),
            PlanNodePosition(request, plan, index, first),
            PlanNodePosition(request, plan, index + 1, first: false),
            from,
            to);

        return new JsonObject
        {
            ["edgeId"] = edge.EdgeId,
            ["sequenceId"] = request.SequenceIdBase + (index * 2) + 1,
            ["startNodeId"] = from.NodeId,
            ["endNodeId"] = to.NodeId,
            ["orientation"] = orientation,
            ["orientationType"] = string.IsNullOrWhiteSpace(edge.OrientationType)
                ? OrientationTypeTangential
                : edge.OrientationType,
            ["released"] = true,
            ["trajectory"] = trajectory,
            ["actions"] = new JsonArray(),
        };
    }

    /// <summary>
    /// Координаты узла плана в сообщении теми же правилами, что и в <see cref="BuildNode"/>:
    /// точка остановки у рабочего узла, поза робота в первом узле первого сообщения, иначе
    /// координаты карты. Нужны, чтобы концы кривой ребра совпадали с узлами заказа.
    /// </summary>
    /// <param name="request">Запрос сборки.</param>
    /// <param name="plan">Полный план сообщения.</param>
    /// <param name="index">Индекс узла в плане.</param>
    /// <param name="first">Узел является первым узлом сообщения.</param>
    /// <returns>Координаты узла в заказе.</returns>
    private static (double X, double Y) PlanNodePosition(
        VdaOrderRequest request,
        PlanChain plan,
        int index,
        bool first)
    {
        var node = plan.Nodes[index];
        if (first && request.SliceStartIndex == 0 && request.FirstNodeIsPose)
        {
            return (request.RobotX ?? node.X, request.RobotY ?? node.Y);
        }

        if (!WorkingNodeGeometry.IsWorking(node))
        {
            return (node.X, node.Y);
        }

        var stop = ResolveStop(request, plan, index);
        return (stop.StopX, stop.StopY);
    }

    /// <summary>
    /// Согласует концевые контрольные точки траектории с координатами узлов сообщения.
    ///
    /// Двигаются только первая и последняя точки: они задают концы кривой, форма и степень
    /// не меняются. Узел без смещения (точка остановки совпала с узлом карты) оставляет
    /// траекторию как в карте, поэтому обычные узлы собираются как раньше.
    /// </summary>
    /// <param name="trajectory">Траектория ребра в направлении проезда.</param>
    /// <param name="start">Координаты начального узла в заказе.</param>
    /// <param name="end">Координаты конечного узла в заказе.</param>
    /// <param name="from">Начальный узел карты.</param>
    /// <param name="to">Конечный узел карты.</param>
    /// <returns>Та же траектория с согласованными концами.</returns>
    private static JsonObject AlignTrajectoryEnds(
        JsonObject trajectory,
        (double X, double Y) start,
        (double X, double Y) end,
        WarehouseNode from,
        WarehouseNode to)
    {
        if (trajectory["controlPoints"] is not JsonArray points || points.Count == 0)
        {
            return trajectory;
        }

        if (IsShifted(from, start))
        {
            SetControlPoint(points[0], start);
        }

        if (points.Count > 1 && IsShifted(to, end))
        {
            SetControlPoint(points[^1], end);
        }

        return trajectory;
    }

    /// <summary>Узел заказа смещен относительно узла карты.</summary>
    private static bool IsShifted(WarehouseNode node, (double X, double Y) position) =>
        Math.Abs(position.X - node.X) > 1e-9 || Math.Abs(position.Y - node.Y) > 1e-9;

    private static void SetControlPoint(JsonNode? point, (double X, double Y) position)
    {
        if (point is not JsonObject body)
        {
            return;
        }

        body["x"] = position.X;
        body["y"] = position.Y;
    }

    /// <summary>
    /// <c>orientation</c> первого ребра сообщения: <c>PI</c>, если робот начинает движение
    /// задним ходом, то есть направление на следующий узел противоположно курсу робота
    /// в стартовом узле. Курс в рабочем узле равен курсу к паллете (робот стоит вилами
    /// к стеллажу), в остальных узлах это фактический курс робота.
    /// Эталон: <c>801-wo-2-7-wa62</c> и <c>801-wo-1-6-wa178</c> дают <c>PI</c>.
    /// </summary>
    private static double FirstEdgeOrientation(VdaOrderRequest request, PlanChain plan, int index, PlanEdge link)
    {
        var from = plan.Nodes[index];
        var to = plan.Nodes[index + 1];

        double? heading = null;
        var fromX = from.X;
        var fromY = from.Y;
        if (WorkingNodeGeometry.IsWorking(from))
        {
            var stop = ResolveStop(request, plan, index);
            heading = stop.Theta;
            fromX = stop.StopX;
            fromY = stop.StopY;
        }
        else if (index == 0 && !plan.VirtualStart)
        {
            // Поза робота относится только к началу плана: в куске с середины маршрута
            // робот стоит не в стартовом узле сообщения.
            heading = request.RobotTheta;
        }

        if (heading is not { } robotHeading)
        {
            // Курс робота неизвестен: прежнее правило, задний ход при проезде против хранения ребра.
            return link.Direction == RouteEdgeDirection.Backward ? Math.PI : 0;
        }

        var course = WorkingNodeGeometry.Course(fromX, fromY, to.X, to.Y);
        var difference = Math.Abs(Math.Atan2(Math.Sin(course - robotHeading), Math.Cos(course - robotHeading)));
        return difference > Math.PI / 2 ? Math.PI : 0;
    }

    /// <summary>
    /// Точка остановки и курс к паллете у рабочего узла плана. У дубля узла-якоря подход
    /// считается как у первого узла маршрута: робот подъезжает к нему из предыдущего плеча,
    /// поэтому предыдущий узел плана — он сам, и опорой служит единственный входящий узел карты
    /// (эталон: курс <c>wo-1-6</c> — 0, <c>wo-2-7</c> — <c>PI</c>).
    /// </summary>
    private static WorkingNodeStop ResolveStop(VdaOrderRequest request, PlanChain plan, int index)
    {
        var node = plan.Nodes[index];
        var anchorOffset = plan.VirtualStart ? 1 : 0;
        return WorkingNodeStopResolver.Resolve(
            request.Graph,
            plan.Nodes,
            plan.AnchorStart && index <= anchorOffset + 1 ? anchorOffset : index,
            request.RobotX ?? node.X,
            request.RobotY ?? node.Y);
    }

    /// <summary>
    /// Виртуальный узел старта: текущая поза робота перед первым узлом маршрута.
    /// </summary>
    private static JsonObject BuildVirtualStartNode(VdaOrderRequest request, PlanChain plan)
    {
        var target = plan.Nodes[1];
        var robotX = request.RobotX ?? target.X;
        var robotY = request.RobotY ?? target.Y;
        var course = Math.Atan2(target.Y - robotY, target.X - robotX);
        var position = new JsonObject
        {
            ["x"] = robotX,
            ["y"] = robotY,
            ["theta"] = request.RobotTheta ?? course,
            ["allowedDeviationXY"] = plan.RecoveryStart
                ? VirtualStartRecoveryDeviationXy
                : Math.Max(target.AllowedDeviationXY ?? 0, NodeDeviationXy),
            ["allowedDeviationTheta"] = plan.RecoveryStart
                ? VirtualStartRecoveryDeviationTheta
                : Math.Max(target.AllowedDeviationTheta ?? 0, NodeDeviationTheta),
            ["mapId"] = request.MapId,
        };

        return new JsonObject
        {
            ["nodeId"] = VirtualStartId(target, plan.RecoveryStart),
            ["sequenceId"] = request.SequenceIdBase,
            ["released"] = true,
            ["nodePosition"] = position,
            ["nodeDescription"] = "{}",
            ["actions"] = new JsonArray(),
        };
    }

    /// <summary>
    /// Виртуальное стартовое ребро от позы робота к первому узлу маршрута.
    /// Как <c>CreateVirtualEdge</c> в AGVControl: курса нет, поворот запрещен,
    /// скорость и траектория не задаются — робот проходит этот отрезок сам.
    /// </summary>
    private static JsonObject BuildVirtualStartEdge(VdaOrderRequest request, PlanChain plan, int index)
    {
        var target = plan.Nodes[index + 1];

        // Тройка узла-якоря: ребро идет от узла к нему же (эталон: start = end = wo-1-6).
        // Виртуальный старт позы: от виртуального узла к первому узлу маршрута.
        var isVirtualStartEdge = plan.VirtualStart && index == 0;
        var recovery = isVirtualStartEdge && plan.RecoveryStart;
        var edgeId = VirtualStartId(target, recovery);
        var startNodeId = isVirtualStartEdge ? edgeId : plan.Nodes[index].NodeId;

        return new JsonObject
        {
            ["edgeId"] = edgeId,
            ["sequenceId"] = request.SequenceIdBase + (index * 2) + 1,
            ["startNodeId"] = startNodeId,
            ["endNodeId"] = target.NodeId,
            ["orientation"] = null,
            ["orientationType"] = null,
            ["rotationAllowed"] = recovery,
            ["released"] = true,
            ["actions"] = new JsonArray(),
        };
    }

    private static string VirtualStartId(WarehouseNode node, bool recovery = false) =>
        (recovery ? VirtualStartRecoveryPrefix : VirtualEdgePrefix) + node.NodeId;

    private static JsonObject BuildAction(
        string actionType,
        double containerX,
        double containerY,
        double containerTheta)
    {
        var parameters = new JsonArray
        {
            new JsonObject { ["key"] = "containerTypeId", ["value"] = 2 },
            new JsonObject { ["key"] = "containerX", ["value"] = containerX },
            new JsonObject { ["key"] = "containerY", ["value"] = containerY },
            new JsonObject { ["key"] = "containerTheta", ["value"] = containerTheta },
            new JsonObject { ["key"] = "onlyFork", ["value"] = true },
            new JsonObject { ["key"] = "autoReturnNode", ["value"] = true },
            new JsonObject { ["key"] = "noScan", ["value"] = false },
            new JsonObject { ["key"] = "adjustWithoutOA", ["value"] = true },
        };

        return new JsonObject
        {
            ["actionId"] = Guid.NewGuid().ToString(),
            ["actionType"] = actionType,
            ["actionDescription"] = actionType,
            ["blockingType"] = "SOFT",
            ["actionParameters"] = parameters,
        };
    }

    /// <summary>
    /// Действие целевого узла без вилочных параметров: только ключи из
    /// <see cref="VdaOrderRequest.TargetNodeActionParameters"/> (устройство зарядки и точка стыковки).
    /// Вилочные ключи в такое действие не попадают: у <c>CHARGING</c> вил нет.
    /// </summary>
    private static JsonObject BuildTargetNodeAction(VdaOrderRequest request)
    {
        var parameters = new JsonArray();
        if (request.TargetNodeActionParameters is not null)
        {
            foreach (var pair in request.TargetNodeActionParameters)
            {
                parameters.Add(new JsonObject
                {
                    ["key"] = pair.Key,
                    ["value"] = pair.Value is null ? null : JsonValue.Create(pair.Value),
                });
            }
        }

        var actionType = request.TargetNodeActionType!;
        return new JsonObject
        {
            ["actionId"] = Guid.NewGuid().ToString(),
            ["actionType"] = actionType,
            ["actionDescription"] = actionType,
            ["blockingType"] = string.IsNullOrWhiteSpace(request.TargetNodeActionBlockingType)
                ? DefaultActionBlockingType
                : request.TargetNodeActionBlockingType,
            ["actionParameters"] = parameters,
        };
    }

    private static Dictionary<string, WarehouseEdge> EdgeLookup(WarehouseGraph graph)
    {
        var result = new Dictionary<string, WarehouseEdge>(StringComparer.Ordinal);
        foreach (var edge in graph.Edges.Values.SelectMany(list => list))
        {
            result.TryAdd(edge.EdgeId, edge);
        }

        return result;
    }

    /// <summary>Ребро плана: ребро графа и направление проезда; <c>Edge = null</c> — виртуальный старт.</summary>
    private sealed record PlanEdge(WarehouseEdge? Edge, RouteEdgeDirection Direction);

    /// <summary>
    /// Полный план сообщения: узлы, ребра и направление проезда каждого ребра.
    ///
    /// <c>VirtualStart = true</c> — план начинается виртуальным узлом робота
    /// (<c>Nodes[0]</c> — заглушка, виртуальный узел собирается из <c>Nodes[1]</c>),
    /// а <c>Edges[0]</c> — виртуальное стартовое ребро без ребра графа.
    ///
    /// <c>AnchorStart = true</c> — план начинается тройкой узла-якоря: <c>Nodes[0]</c> — узел
    /// карты без курса, <c>Edges[0]</c> — виртуальное ребро <c>start = end</c>, <c>Nodes[1]</c> —
    /// дубль узла с курсом к паллете и действием вил, дальше маршрут. Пустой маршрут дает
    /// ровно два узла и одно ребро.
    /// </summary>
    private sealed record PlanChain(
        List<WarehouseNode> Nodes,
        List<PlanEdge> Edges,
        bool VirtualStart,
        bool AnchorStart = false,
        bool RecoveryStart = false);
}
