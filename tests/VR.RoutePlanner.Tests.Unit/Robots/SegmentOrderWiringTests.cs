using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Подключение планирования этапа 4, шаг 3 к выдаче заказа: при <c>Routing:Segments:Enabled</c>
/// окна резервов берутся по временам ресурсов маршрута, при <c>false</c> остается прежний
/// интервал на весь горизонт, а отказ планировщика не публикует заказ.
/// </summary>
public sealed class SegmentOrderWiringTests
{
    private const string Serial = "98001";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Node0Resource = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Node2Resource = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Node4Resource = Guid.Parse("30000000-0000-0000-0000-000000000003");

    private static readonly Guid Edge0Resource = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid Edge1Resource = Guid.Parse("40000000-0000-0000-0000-000000000002");

    [Fact]
    public async Task Enabled_ReservesPerResourceWindowsFromTimeline()
    {
        var fixture = Create(enabled: true, startNodeType: "WAYPOINT");

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa4",
            hasLoad: false,
            "wa4",
            "pick",
            CancellationToken.None);

        Assert.Equal("ORD_04331", order.OrderId);
        Assert.True(fixture.Cache.TryGet(Serial, out var cached));
        Assert.Equal("ORD_04331", cached.OrderId);

        var request = Assert.Single(fixture.Engine.Requests);
        var timed = cached.Timeline.Entries
            .Where(entry => entry.ResourceId != Guid.Empty)
            .ToList();

        Assert.True(request.Windows.Count >= 3);
        foreach (var entry in timed)
        {
            var window = request.Windows.FirstOrDefault(item => item.ResourceId == entry.ResourceId);
            if (window is null)
            {
                continue;
            }

            Assert.Equal(entry.WindowStart, window.StartTime);
            Assert.Equal(entry.WindowEnd, window.EndTime);
        }

        // Окна разные: они идут по времени прибытия на ресурс, а не от одного начала горизонта.
        Assert.True(request.Windows.Select(window => window.StartTime).Distinct().Count() > 1);
    }

    [Fact]
    public async Task Disabled_KeepsSingleHorizonWindowPerResource()
    {
        var fixture = Create(enabled: false, startNodeType: "WAYPOINT");

        await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa4",
            hasLoad: false,
            "wa4",
            "pick",
            CancellationToken.None);

        var request = Assert.Single(fixture.Engine.Requests);

        // Прежний путь: одно окно на весь горизонт от текущего момента плюс запас с двух сторон.
        Assert.NotEmpty(request.Windows);
        Assert.Single(request.Windows.Select(window => (window.StartTime, window.EndTime)).Distinct());
        Assert.All(request.Windows, window =>
        {
            Assert.Equal(Now.AddSeconds(-2), window.StartTime);
            Assert.Equal(Now.AddSeconds(32), window.EndTime);
        });
        Assert.False(fixture.Cache.TryGet(Serial, out _));
    }

    [Fact]
    public async Task Blocked_DoesNotPublishOrderAndKeepsReason()
    {
        var fixture = Create(enabled: true, startNodeType: "WORKING");

        // Чужой робот держит ресурс первого ребра, а ждать в рабочем узле нельзя: отказ.
        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD:2",
                TrafficFixtures.MapVersionId,
                [new ReservationWindow(Edge0Resource, Now, Now.AddSeconds(120))]),
            CancellationToken.None);

        var error = await Assert.ThrowsAsync<OrderRejectedException>(
            () => fixture.Service.CreateTaskOrderAsync(
                "801",
                Serial,
                "wa4",
                hasLoad: false,
                "wa4",
                "pick",
                CancellationToken.None));

        Assert.Equal(TrafficReservationResult.ReasonBlocked, error.Reason);
        Assert.Contains("98002", error.Message, StringComparison.Ordinal);

        // Заказ не сохранен, роботу ничего не отправлено, резерв на этот заказ не выдан.
        Assert.Empty(fixture.Orders.Orders);
        Assert.Empty(fixture.Publisher.Orders);
        Assert.DoesNotContain(
            fixture.Engine.Requests,
            request => string.Equals(request.RobotId, Serial, StringComparison.Ordinal));
    }

    private static Fixture Create(bool enabled, string startNodeType)
    {
        var nodes = new[]
        {
            Node("wa0", 0, 0, startNodeType),
            Node("wa2", 10, 0, "WAYPOINT"),
            Node("wa4", 20, 0, "WAYPOINT"),
        };

        var edges = new[]
        {
            Edge("801-e0", nodes[0], nodes[1]),
            Edge("801-e1", nodes[1], nodes[2]),
        };

        var graph = PlanningFixtures.Graph(nodes, edges);

        var map = new FakeTrafficResourceMap()
            .Node("wa0", Node0Resource)
            .Node("wa2", Node2Resource)
            .Node("wa4", Node4Resource)
            .Edge("801-e0", Edge0Resource, fromNodeId: "wa0")
            .Edge("801-e1", Edge1Resource, fromNodeId: "wa2");

        var options = PlanningFixtures.Options();
        options.DefaultAgvProfile = TrafficFixtures.Profile;
        options.ReservationHorizonSeconds = 30;
        options.ReleaseHorizonSeconds = 60;
        options.Segments = new SegmentOptions { Enabled = enabled };
        options.Order = new OrderOptions { ReleasedNodes = 10 };

        var planner = new TablePlanner();
        planner.Routes[(nodes[0].Id, nodes[2].Id)] = new PlannedRoute(
            [
                new RouteSegment("801-e0", RouteEdgeDirection.Forward, 10, 1, 2, 1, 1, false, Edge0Resource, true),
                new RouteSegment("801-e1", RouteEdgeDirection.Forward, 10, 1, 2, 1, 2, false, Edge1Resource, true),
            ],
            20,
            2,
            2,
            0,
            2,
            false,
            null);

        var engine = new FakeReservationEngine();
        var cache = new SegmentTimelineCache();
        var time = new TestTimeProvider(Now);
        var segmentOptions = new FixedOptions<SegmentOptions>(options.Segments);
        var routingOptions = new FixedOptions<RoutePlannerOptions>(options);

        var segments = new SegmentOrderPlanner(
            new SegmentRoutePlanner(
                new RouteTimelineCalculator(new EdgeCostCalculator(new CostOptions()), headwaySeconds: 2),
                new ResourceWindowPlanner(detourPenaltySeconds: 5),
                engine,
                segmentOptions),
            new FakeTrafficResourceLookup(map),
            cache,
            routingOptions);

        var traffic = new TrafficCoordinator(
            new FakeTrafficResourceLookup(map),
            engine,
            new DirectionalQueue(routingOptions),
            new TrafficWaitRegistry(),
            new TrafficMetrics(),
            routingOptions,
            new FixedOptions<ReservationOptions>(new ReservationOptions()),
            segmentOptions,
            cache,
            time,
            NullLogger<TrafficCoordinator>.Instance);

        var orders = new FakeOrderRepository();
        var states = new FakeStateReader();
        states.Snapshots[Serial] = OrderTestData.Snapshot(orderId: null);
        var publisher = new FakePublisher();

        var service = new RobotOrderService(
            planner,
            new FakeComposer(),
            new HeaderIds(),
            new FakeGraphRepository(graph),
            new FakeNumberSource(),
            publisher,
            orders,
            states,
            routingOptions,
            time,
            NullLogger<RobotOrderService>.Instance,
            traffic,
            simulatorReset: null,
            segments: segments);

        return new Fixture(service, orders, publisher, engine, cache);
    }

    private static WarehouseNode Node(string code, double x, double y, string nodeType) => new(
        Guid.NewGuid(),
        code,
        Guid.Empty,
        x,
        y,
        0,
        null,
        null,
        nodeType,
        null,
        null,
        true);

    private static WarehouseEdge Edge(string code, WarehouseNode from, WarehouseNode to) => new(
        Guid.NewGuid(),
        code,
        from.Id,
        to.Id,
        Guid.Empty,
        10,
        1.0,
        true,
        null,
        null,
        null,
        null,
        true,
        new[] { new MapPoint(from.X, from.Y, null), new MapPoint(to.X, to.Y, null) },
        null,
        true);

    /// <summary>Собранный стенд заказа: сервис, журналы и подставные хранилища.</summary>
    private sealed record Fixture(
        RobotOrderService Service,
        FakeOrderRepository Orders,
        FakePublisher Publisher,
        FakeReservationEngine Engine,
        SegmentTimelineCache Cache);
}
