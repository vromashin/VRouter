using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Диспетчер трафика этапа 3: окна резервов ставятся через <see cref="IReservationEngine"/>,
/// <c>state</c> двигает резервы по последнему узлу, отказ возвращает владельца ресурса,
/// свип отдает движку момент времени.
/// </summary>
public sealed class TrafficCoordinatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TryReserveForOrder_ReservesHorizonWindowsThroughEngine()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var (coordinator, engine, _) = Create(map);

        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Equal("98001", request.RobotId);
        Assert.Equal("ORD_04331", request.OrderId);
        Assert.Equal(TrafficFixtures.MapVersionId, request.MapVersionId);
        Assert.NotEmpty(request.Windows);

        // Окно = горизонт от текущего момента (ReservationHorizonSeconds) плюс HeadwaySeconds с двух сторон.
        Assert.All(request.Windows, window =>
        {
            Assert.Equal(Start.AddSeconds(-2), window.StartTime);
            Assert.Equal(Start.AddSeconds(32), window.EndTime);
        });

        Assert.Equal(request.Windows.Count, engine.Rows.Count);
    }

    [Fact]
    public async Task TryReserveForOrder_OtherRobotHoldsCorridor_IsBlocked()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var (coordinator, engine, _) = Create(map);

        Assert.True((await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98001", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None)).Accepted);

        var blocked = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.False(blocked.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonBlocked, blocked.ReasonCode);
        Assert.Equal("98001", blocked.BlockedBySerial);
        Assert.False(string.IsNullOrWhiteSpace(blocked.BlockedResourceCode));
        Assert.Equal(2, engine.Requests.Count);
        Assert.False(engine.Accepted[1]);

        // Отказ атомарный: чужих окон второго робота в движке нет.
        Assert.DoesNotContain(engine.Rows, row => row.RobotId == "98002");
    }

    [Fact]
    public async Task OnState_MarksReservationsByLastNodeSequence()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var (coordinator, engine, _) = Create(map);

        var result = await coordinator.OnStateAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 6),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var occupied = Assert.Single(engine.Occupied);
        Assert.Equal("98001", occupied.RobotId);
        Assert.Equal(6, occupied.Sequence);
    }

    [Fact]
    public async Task Release_RemovesAllReservationsOfRobot()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var (coordinator, engine, _) = Create(map);

        await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        var released = await coordinator.ReleaseAsync("98001", CancellationToken.None);

        Assert.True(released > 0);
        Assert.Empty(engine.Rows);
        Assert.Equal("98001", Assert.Single(engine.Releases).RobotId);
    }

    [Fact]
    public async Task Sweep_PassesTimeToEngine()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var (coordinator, engine, _) = Create(map);

        await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        // Окно горизонта живет до Start + 32 с (30 с горизонта и запас 2 с), свип позже него.
        var swept = await coordinator.SweepAsync(Start.AddSeconds(33), CancellationToken.None);

        Assert.True(swept > 0);
        Assert.Equal(Start.AddSeconds(33), Assert.Single(engine.Sweeps));
        Assert.Empty(engine.Rows);
    }

    [Fact]
    public async Task OnState_WithoutResources_ReturnsNoResource()
    {
        var (coordinator, engine, _) = Create(map: null);

        var result = await coordinator.OnStateAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Empty(engine.Occupied);
        Assert.Empty(engine.Rows);
    }

    [Fact]
    public async Task TryReserveForOrder_WhenSegmentsDisabled_KeepsSingleWindowPerResource()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var cache = new SegmentTimelineCache();
        var (legacy, legacyEngine, _) = Create(map);
        await legacy.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        var resources = Assert.Single(legacyEngine.Requests).Windows
            .Select(window => window.ResourceId)
            .ToList();
        cache.Store(TimedEntry(resources));

        var (coordinator, engine, _) = Create(map, new SegmentOptions { Enabled = false }, cache);
        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);

        // Выключатель снят: расчет времени не используется, окно прежнее - одно на весь горизонт.
        Assert.All(request.Windows, window =>
        {
            Assert.Equal(Start.AddSeconds(-2), window.StartTime);
            Assert.Equal(Start.AddSeconds(32), window.EndTime);
        });
    }

    [Fact]
    public async Task TryReserveForOrder_WhenSegmentsEnabled_UsesTimedWindowsPerResource()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var cache = new SegmentTimelineCache();
        var (legacy, legacyEngine, _) = Create(map);
        await legacy.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        var resources = Assert.Single(legacyEngine.Requests).Windows
            .Select(window => window.ResourceId)
            .ToList();
        var entry = TimedEntry(resources);
        cache.Store(entry);

        var (coordinator, engine, _) = Create(map, new SegmentOptions { Enabled = true }, cache);
        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);

        // Выключатель включен: окна берутся по ресурсам из расчета, а не одним интервалом.
        Assert.Equal(resources.Count, request.Windows.Count);
        foreach (var timed in entry.Timeline.Entries)
        {
            var window = request.Windows.Single(item => item.ResourceId == timed.ResourceId);
            Assert.Equal(timed.WindowStart, window.StartTime);
            Assert.Equal(timed.WindowEnd, window.EndTime);
        }
    }

    private static (TrafficCoordinator Coordinator, FakeReservationEngine Engine, TestTimeProvider Time)
        Create(ITrafficResourceMap? map, SegmentOptions? segments = null, ISegmentTimelineCache? cache = null)
    {
        var options = new FixedOptions<RoutePlannerOptions>(TrafficFixtures.Options());
        var engine = new FakeReservationEngine();
        var time = new TestTimeProvider(Start);
        var coordinator = new TrafficCoordinator(
            new FakeTrafficResourceLookup(map),
            engine,
            new DirectionalQueue(options),
            options,
            new FixedOptions<ReservationOptions>(new ReservationOptions()),
            new FixedOptions<SegmentOptions>(segments ?? new SegmentOptions()),
            cache ?? new SegmentTimelineCache(),
            time,
            NullLogger<TrafficCoordinator>.Instance);

        return (coordinator, engine, time);
    }

    /// <summary>
    /// Расчет с временами по ресурсам: окна начинаются через 5 секунд после старта теста
    /// и идут по секунде на ресурс, чтобы отличаться от окна горизонта.
    /// </summary>
    private static SegmentTimelineEntry TimedEntry(IReadOnlyList<Guid> resources)
    {
        var start = Start.AddSeconds(5);
        var entries = resources
            .Select((resourceId, index) => new RouteResourceTime(
                resourceId,
                $"r{index}",
                IsNode: true,
                start.AddSeconds(index),
                start.AddSeconds(index + 1),
                start.AddSeconds(index),
                start.AddSeconds(index + 1),
                WaitPoint: null))
            .ToList();

        return new SegmentTimelineEntry(
            "98001",
            "ORD_04331",
            TrafficFixtures.MapVersionId,
            new RouteTimeline(entries, start, start.AddSeconds(resources.Count), resources.Count),
            Start);
    }

    private static FakeTrafficResourceMap Map(int nodeCount, int edgeCount)
    {
        var map = new FakeTrafficResourceMap();
        for (var index = 0; index < nodeCount; index++)
        {
            map.Node($"wa{index * 2}", Guid.NewGuid());
        }

        for (var index = 0; index < edgeCount; index++)
        {
            map.Edge($"801-e{index}", Guid.NewGuid(), fromNodeId: $"wa{index * 2}");
        }

        return map;
    }
}
