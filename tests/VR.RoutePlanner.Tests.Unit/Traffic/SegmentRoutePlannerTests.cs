using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Планирование с безопасными интервалами этапа 4: окно ресурса сверяется с активным резервом,
/// при конфликте выбирается ожидание в безопасной точке либо обход по порогу
/// <c>Routing:Segments:DetourPenaltySeconds</c>, а без обоих вариантов возвращается отказ.
/// </summary>
public sealed class SegmentRoutePlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid MapVersionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WaitNodeResource = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid EdgeResource = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TargetNodeResource = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid DetourNodeResource = Guid.Parse("55555555-5555-5555-5555-555555555555");

    [Fact]
    public async Task PlanAsync_ResourceHeldByOtherRobot_WaitsInSafePoint()
    {
        var engine = await EngineWithEdgeHoldAsync();
        var detour = new FakeDetourSource(Extra(seconds: 500));

        var plan = await CreatePlanner(engine).PlanAsync(
            Request(fromNodeType: SafeWaitPoint.WaypointNodeType),
            detour,
            CancellationToken.None);

        // Обход дороже ожидания с учетом порога: выбирается сдвиг в точке ожидания.
        // Обход при этом запрашивается, иначе стоимость обхода неизвестна.
        Assert.Equal(SegmentRouteOutcome.Wait, plan.Outcome);
        Assert.False(plan.IsBlocked);
        Assert.True(plan.Waits["a"] > 0);
        var requested = Assert.Single(detour.Requests);
        Assert.Contains(EdgeResource, requested.BannedResourceIds);
    }

    [Fact]
    public async Task PlanAsync_DetourCheaperThanWait_TakesDetour()
    {
        var engine = await EngineWithEdgeHoldAsync();
        var detour = new FakeDetourSource(Extra(seconds: 1));

        var plan = await CreatePlanner(engine).PlanAsync(
            Request(fromNodeType: SafeWaitPoint.WaypointNodeType),
            detour,
            CancellationToken.None);

        Assert.Equal(SegmentRouteOutcome.Detour, plan.Outcome);
        Assert.Empty(plan.Waits);

        var requested = Assert.Single(detour.Requests);
        Assert.Contains(EdgeResource, requested.BannedResourceIds);
        Assert.Contains(
            plan.Timeline.Entries,
            entry => entry.ResourceId == DetourNodeResource);
    }

    [Fact]
    public async Task PlanAsync_NoWaitPointAndNoDetour_IsBlockedWithOwner()
    {
        var engine = await EngineWithEdgeHoldAsync();

        var plan = await CreatePlanner(engine).PlanAsync(
            Request(fromNodeType: SafeWaitPoint.WorkingNodeType),
            detour: null,
            CancellationToken.None);

        Assert.True(plan.IsBlocked);
        Assert.Equal(SegmentRouteOutcome.Blocked, plan.Outcome);
        Assert.Equal(EdgeResource, plan.BlockedResourceId);
        Assert.Equal("801-a-b", plan.BlockedResourceCode);
        Assert.Equal("98002", plan.BlockedByRobotId);
    }

    [Fact]
    public async Task PlanAsync_OwnReservation_DoesNotBlock()
    {
        var engine = new FakeReservationEngine();
        await engine.TryReserveAsync(
            new ReservationRequest(
                "98001",
                "ORD:1",
                MapVersionId,
                [new ReservationWindow(EdgeResource, Start, Start.AddSeconds(120))]),
            CancellationToken.None);

        var plan = await CreatePlanner(engine).PlanAsync(
            Request(fromNodeType: SafeWaitPoint.WaypointNodeType),
            detour: null,
            CancellationToken.None);

        Assert.Equal(SegmentRouteOutcome.Planned, plan.Outcome);
        Assert.Empty(plan.Waits);
    }

    [Fact]
    public async Task PlanAsync_RouteThroughNarrowCorridor_SplitsAtEntryAndExitBoundaries()
    {
        var route = CorridorRoute();
        var catalog = CorridorCatalog();

        var plan = await CreatePlanner(new FakeReservationEngine(), catalog).PlanAsync(
            new SegmentRoutePlanningRequest(
                "98001",
                MapVersionId,
                Start,
                HasLoad: false,
                route.Legs),
            detour: null,
            CancellationToken.None);

        Assert.Equal(SegmentRouteOutcome.Planned, plan.Outcome);
        var segments = Assert.IsAssignableFrom<IReadOnlyList<RouteSegmentRange>>(plan.Segments);
        Assert.Equal(3, segments.Count);

        // Вход в коридор — граница in1 (индекс 1), выход — граница out2 (индекс 3).
        Assert.Equal(0, segments[0].FirstNodeIndex);
        Assert.Equal(1, segments[0].LastNodeIndex);
        Assert.Equal(1, segments[1].FirstNodeIndex);
        Assert.Equal(3, segments[1].LastNodeIndex);
        Assert.Equal(3, segments[2].FirstNodeIndex);
        Assert.Equal(4, segments[2].LastNodeIndex);

        // Внутренний узел mid (индекс 2) границей участка не становится.
        Assert.DoesNotContain(segments, segment => segment.LastNodeIndex == 2);
    }

    [Fact]
    public async Task PlanAsync_WaitPointInsideCorridor_UsesSafePointOutsideGroup()
    {
        var route = CorridorRoute();
        var catalog = CorridorCatalog();
        var engine = new FakeReservationEngine();
        // Занят ресурс последнего ребра коридора: точка ожидания по умолчанию — mid внутри группы.
        await engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD:9",
                MapVersionId,
                [new ReservationWindow(route.CorridorEdge2, Start, Start.AddSeconds(120))]),
            CancellationToken.None);

        var plan = await CreatePlanner(engine, catalog).PlanAsync(
            new SegmentRoutePlanningRequest(
                "98001",
                MapVersionId,
                Start,
                HasLoad: false,
                route.Legs),
            detour: null,
            CancellationToken.None);

        Assert.Equal(SegmentRouteOutcome.Wait, plan.Outcome);
        Assert.True(plan.Waits.ContainsKey("out1"));
        Assert.DoesNotContain("mid", plan.Waits.Keys);
        Assert.DoesNotContain("in1", plan.Waits.Keys);
    }

    [Fact]
    public async Task PlanAsync_RouteStartingAndEndingInsideCorridor_DoesNotCutInsideGroup()
    {
        var catalog = new NarrowCorridorCatalog();
        var mid = new RouteTimeNode("mid", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var out2 = new RouteTimeNode("out2", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var out3 = new RouteTimeNode("out3", Guid.NewGuid(), SafeWaitPoint.WorkingNodeType);
        catalog.Register(
            MapVersionId,
            "default",
            "CORRIDOR:out2",
            Guid.NewGuid(),
            [RouteEdge2],
            ["mid", "out2"],
            ["out2"]);

        // Старт внутри группы: первый участок ведет к границе выхода, границы на старте нет.
        var fromInside = await CreatePlanner(new FakeReservationEngine(), catalog).PlanAsync(
            new SegmentRoutePlanningRequest(
                "98001",
                MapVersionId,
                Start,
                HasLoad: false,
                [
                    Leg("801-mid-out2", RouteEdge2, mid, out2),
                    Leg("801-out2-out3", RouteEdge3, out2, out3),
                ]),
            detour: null,
            CancellationToken.None);

        var insideSegments = Assert.IsAssignableFrom<IReadOnlyList<RouteSegmentRange>>(fromInside.Segments);
        Assert.Equal(2, insideSegments.Count);
        Assert.Equal(0, insideSegments[0].FirstNodeIndex);
        Assert.Equal(1, insideSegments[0].LastNodeIndex);
        Assert.Equal(1, insideSegments[1].FirstNodeIndex);
        Assert.Equal(2, insideSegments[1].LastNodeIndex);

        // Цель внутри группы: участок заканчивается на входной границе in1, а не на mid.
        var in1 = new RouteTimeNode("in1", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var out1 = new RouteTimeNode("out1", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var goalCatalog = new NarrowCorridorCatalog();
        goalCatalog.Register(
            MapVersionId,
            "default",
            "CORRIDOR:in1",
            Guid.NewGuid(),
            [RouteEdge1],
            ["in1", "mid"],
            ["in1"]);
        var toInside = await CreatePlanner(new FakeReservationEngine(), goalCatalog).PlanAsync(
            new SegmentRoutePlanningRequest(
                "98001",
                MapVersionId,
                Start,
                HasLoad: false,
                [
                    Leg("801-out1-in1", RouteEdge0, out1, in1),
                    Leg("801-in1-mid", RouteEdge1, in1, mid),
                ]),
            detour: null,
            CancellationToken.None);

        var toInsideSegments = Assert.IsAssignableFrom<IReadOnlyList<RouteSegmentRange>>(toInside.Segments);
        Assert.Equal(2, toInsideSegments.Count);
        Assert.Equal(0, toInsideSegments[0].FirstNodeIndex);
        Assert.Equal(1, toInsideSegments[0].LastNodeIndex);
        Assert.Equal(1, toInsideSegments[1].FirstNodeIndex);
        Assert.Equal(2, toInsideSegments[1].LastNodeIndex);
    }

    private static readonly Guid RouteEdge0 = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid RouteEdge1 = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid RouteEdge2 = Guid.Parse("a0000000-0000-0000-0000-000000000003");
    private static readonly Guid RouteEdge3 = Guid.Parse("a0000000-0000-0000-0000-000000000004");

    private sealed record CorridorRouteData(
        IReadOnlyList<RouteTimeLeg> Legs,
        Guid CorridorEdge2);

    private static CorridorRouteData CorridorRoute()
    {
        var out1 = new RouteTimeNode("out1", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var in1 = new RouteTimeNode("in1", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var mid = new RouteTimeNode("mid", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var out2 = new RouteTimeNode("out2", Guid.NewGuid(), SafeWaitPoint.WaypointNodeType);
        var out3 = new RouteTimeNode("out3", Guid.NewGuid(), SafeWaitPoint.WorkingNodeType);
        var legs = new List<RouteTimeLeg>
        {
            Leg("801-out1-in1", RouteEdge0, out1, in1),
            Leg("801-in1-mid", RouteEdge1, in1, mid),
            Leg("801-mid-out2", RouteEdge2, mid, out2),
            Leg("801-out2-out3", RouteEdge3, out2, out3),
        };
        return new CorridorRouteData(legs, RouteEdge2);
    }

    private static NarrowCorridorCatalog CorridorCatalog()
    {
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(
            MapVersionId,
            "default",
            "CORRIDOR:in1",
            Guid.NewGuid(),
            [RouteEdge1, RouteEdge2],
            ["in1", "mid", "out2"],
            ["in1", "out2"]);
        return catalog;
    }

    private static SegmentRoutePlanner CreatePlanner(
        FakeReservationEngine engine,
        INarrowCorridorCatalog? corridors = null) =>
        new(
            new RouteTimelineCalculator(new EdgeCostCalculator(new CostOptions()), headwaySeconds: 2),
            new ResourceWindowPlanner(detourPenaltySeconds: 5),
            engine,
            new FixedOptions<SegmentOptions>(new SegmentOptions { DetourPenaltySeconds = 5 }),
            corridors);

    private static async Task<FakeReservationEngine> EngineWithEdgeHoldAsync()
    {
        var engine = new FakeReservationEngine();
        await engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD:2",
                MapVersionId,
                [new ReservationWindow(EdgeResource, Start, Start.AddSeconds(120))]),
            CancellationToken.None);

        return engine;
    }

    private static RouteDetourResult Extra(double seconds) =>
        new(
            [
                Leg(
                    "801-a-c-b",
                    Guid.Parse("66666666-6666-6666-6666-666666666666"),
                    new RouteTimeNode("a", WaitNodeResource, SafeWaitPoint.WaypointNodeType),
                    new RouteTimeNode("c", DetourNodeResource, SafeWaitPoint.WaypointNodeType)),
            ],
            seconds,
            [EdgeResource]);

    private static SegmentRoutePlanningRequest Request(string fromNodeType) =>
        new(
            "98001",
            MapVersionId,
            Start,
            HasLoad: false,
            [
                Leg(
                    "801-a-b",
                    EdgeResource,
                    new RouteTimeNode("a", WaitNodeResource, fromNodeType),
                    new RouteTimeNode("b", TargetNodeResource, SafeWaitPoint.WorkingNodeType)),
            ]);

    private static RouteTimeLeg Leg(
        string edgeCode,
        Guid edgeResourceId,
        RouteTimeNode from,
        RouteTimeNode to) =>
        new(
            edgeCode,
            edgeResourceId,
            from,
            to,
            LengthMeters: 10,
            ClearanceMeters: 2,
            TurnDegrees: 0,
            WaitSeconds: 0);

    /// <summary>Источник обхода в памяти: возвращает заранее заданный вариант либо отказ.</summary>
    private sealed class FakeDetourSource(RouteDetourResult? result) : IRouteDetourSource
    {
        public List<RouteDetourRequest> Requests { get; } = [];

        public Task<RouteDetourResult?> DetourAsync(RouteDetourRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(result);
        }
    }
}
