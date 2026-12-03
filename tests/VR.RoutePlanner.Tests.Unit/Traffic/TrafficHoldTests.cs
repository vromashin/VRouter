using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Стоянка робота без заказа: узел, на котором робот стоит, закрепляется за ним, и другой
/// робот не может получить резерв на тот же ресурс.
/// </summary>
public sealed class TrafficHoldTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);
    private static readonly Guid NodeResource = Guid.NewGuid();

    [Fact]
    public async Task HoldAsync_NodeResource_ReservesItForRobot()
    {
        var (coordinator, engine) = Create();

        var held = await coordinator.HoldAsync("98002", "801", "wa64", CancellationToken.None);

        Assert.True(held);
        var row = Assert.Single(engine.Rows);
        Assert.Equal("98002", row.RobotId);
        Assert.Equal(TrafficHold.OrderId("98002"), row.OrderId);
    }

    [Fact]
    public async Task HoldAsync_ThenOtherRobotReserve_SameNode_IsRefused()
    {
        var (coordinator, engine) = Create();
        await coordinator.HoldAsync("98002", "801", "wa64", CancellationToken.None);

        // У стоящего робота заказа нет, но узел за ним: второй робот не должен его занять.
        var result = await engine.TryReserveAsync(
            new ReservationRequest(
                "98003",
                "ORD_1",
                TrafficFixtures.MapVersionId,
                [new ReservationWindow(NodeResource, Start, Start.AddMinutes(1))]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal("98002", result.BlockedRobotId);
    }

    [Fact]
    public async Task HoldAsync_UnknownNode_ReturnsFalse()
    {
        var (coordinator, _) = Create();

        var held = await coordinator.HoldAsync("98002", "801", "нет-такого", CancellationToken.None);

        Assert.False(held);
    }

    private static (TrafficCoordinator Coordinator, FakeReservationEngine Engine) Create()
    {
        var options = new FixedOptions<RoutePlannerOptions>(TrafficFixtures.Options());
        var engine = new FakeReservationEngine();
        var time = new TestTimeProvider(Start);
        var map = new FakeTrafficResourceMap().Node("wa64", NodeResource);

        var coordinator = new TrafficCoordinator(
            new FakeTrafficResourceLookup(map),
            engine,
            new DirectionalQueue(options),
            new TrafficWaitRegistry(),
            new TrafficMetrics(),
            options,
            new FixedOptions<ReservationOptions>(new ReservationOptions()),
            new FixedOptions<SegmentOptions>(new SegmentOptions()),
            new SegmentTimelineCache(),
            time,
            NullLogger<TrafficCoordinator>.Instance);

        return (coordinator, engine);
    }
}
