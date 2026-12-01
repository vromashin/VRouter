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

    private static SegmentRoutePlanner CreatePlanner(FakeReservationEngine engine) =>
        new(
            new RouteTimelineCalculator(new EdgeCostCalculator(new CostOptions()), headwaySeconds: 2),
            new ResourceWindowPlanner(detourPenaltySeconds: 5),
            engine,
            new FixedOptions<SegmentOptions>(new SegmentOptions { DetourPenaltySeconds = 5 }));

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
