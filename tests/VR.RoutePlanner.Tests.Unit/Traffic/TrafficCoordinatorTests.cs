using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Traffic;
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
    public async Task TryReserveForOrder_RefusalIsRecordedAsTrafficWait()
    {
        var map = Map(nodeCount: 6, edgeCount: 5);
        var waits = new TrafficWaitRegistry();
        var (coordinator, engine, _) = Create(map, waits: waits);

        Assert.True((await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98001", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None)).Accepted);

        await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        // Отказ это ожидание: детектор блокировок должен видеть, что 98002 ждет 98001.
        var wait = Assert.Single(waits.Snapshot(Start, TimeSpan.FromMinutes(1)));
        Assert.Equal("98002", wait.RobotId);
        Assert.Equal("98001", wait.OwnerRobotId);

        // Освобождение ресурса закрывает ожидание: держатель ушел.
        await engine.ReleaseAsync("98001", VR.RoutePlanner.Application.Traffic.ReservationReleaseReason.Completed, CancellationToken.None);
        Assert.True((await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None)).Accepted);

        // Запись ожидания живет, пока робот не сдвинулся, но граф блокировки строится
        // по текущим резервам: освобожденный ресурс цикла не дает.
        var active = await engine.GetAllActiveAsync(CancellationToken.None);
        var alive = waits.Snapshot(Start, TimeSpan.FromMinutes(1));
        Assert.Empty(TrafficDeadlockDetector.Find(alive, active));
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

    [Fact]
    public async Task TryReserveForOrder_TimedWindows_CarryKindAndDirection()
    {
        var edgeId = Guid.NewGuid();
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", edgeId, kind: TrafficResourceKind.DIRECTIONAL, direction: RouteEdgeDirection.Forward, axisDirection: 90.0, fromNodeId: "wa0")
            .Edge("801-e1", Guid.NewGuid(), kind: TrafficResourceKind.DIRECTIONAL, direction: RouteEdgeDirection.Forward, axisDirection: 90.0, fromNodeId: "wa2");

        var cache = new SegmentTimelineCache();
        var (legacy, legacyEngine, _) = Create(map);
        await legacy.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(3),
            CancellationToken.None);

        var resources = Assert.Single(legacyEngine.Requests).Windows
            .Select(window => window.ResourceId)
            .ToList();
        cache.Store(TimedEntry(resources));

        var (coordinator, engine, _) = Create(map, new SegmentOptions { Enabled = true }, cache);
        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(3),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);

        // Окна по расчету времени тоже несут вид и направление: без этого резерв уходил
        // эксклюзивным без направления, и встречное движение не блокировалось.
        var edgeWindow = request.Windows.First(window => window.ResourceId == edgeId);
        Assert.Equal(TrafficResourceKind.DIRECTIONAL, edgeWindow.Kind);
        Assert.NotNull(edgeWindow.Direction);
    }

    [Fact]
    public async Task TryReserveForOrder_DirectionalEdge_WindowsCarryKindAndDirection()
    {
        var edgeId = Guid.NewGuid();
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", edgeId, kind: TrafficResourceKind.DIRECTIONAL, direction: RouteEdgeDirection.Forward, axisDirection: 90.0, fromNodeId: "wa0")
            .Edge("801-e1", Guid.NewGuid(), kind: TrafficResourceKind.DIRECTIONAL, direction: RouteEdgeDirection.Forward, axisDirection: 90.0, fromNodeId: "wa2");

        var (coordinator, engine, _) = Create(map);

        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(3),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.NotEmpty(request.Windows);

        // Окна горизонта несут Kind и Direction из ресурса.
        var edgeWindow = request.Windows.FirstOrDefault(window => window.ResourceId == edgeId);
        Assert.NotNull(edgeWindow);
        Assert.Equal(TrafficResourceKind.DIRECTIONAL, edgeWindow.Kind);
        Assert.Equal(1, edgeWindow.Capacity);
        Assert.Equal(ReservationDirections.AlongAxis, edgeWindow.Direction);
    }

    [Fact]
    public async Task TryReserveForOrder_ParallelEdge_WindowsCarryKindAndCapacity()
    {
        var edgeId = Guid.NewGuid();
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", edgeId, kind: TrafficResourceKind.PARALLEL, capacity: 3, direction: RouteEdgeDirection.Forward, axisDirection: 180.0, fromNodeId: "wa0")
            .Edge("801-e1", Guid.NewGuid(), fromNodeId: "wa2");

        var (coordinator, engine, _) = Create(map);

        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            TrafficFixtures.Plan(3),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);

        var edgeWindow = request.Windows.FirstOrDefault(window => window.ResourceId == edgeId);
        Assert.NotNull(edgeWindow);
        Assert.Equal(TrafficResourceKind.PARALLEL, edgeWindow.Kind);
        Assert.Equal(3, edgeWindow.Capacity);
        // Параллельный ресурс несет направление, чтобы запретить встречное движение.
        Assert.Equal(ReservationDirections.AlongAxis, edgeWindow.Direction);
    }

    [Fact]
    public async Task Buffer_LongEdge_AddsNothingBeyondHorizon()
    {
        var map = BufferMap(2);
        var passages = BufferPassages(5.0, 5.0);
        var timeline = BufferTimeline(passages);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(0));
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(1));
    }

    [Fact]
    public async Task Buffer_ShortEdge_AddsNextEdgeUntilSafetyField()
    {
        var map = BufferMap(2);
        var timeline = BufferTimeline(BufferPassages(1.0, 1.0));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        var buffered = Assert.Single(request.Windows, window => window.ResourceId == EdgeResource(1));
        var passage = Assert.Single(timeline.EdgePassages, item => item.Index == 1);
        Assert.Equal(passage.WindowStart, buffered.StartTime);
        Assert.Equal(passage.WindowEnd, buffered.EndTime);
    }

    [Fact]
    public async Task Buffer_EdgeExactlySafetyField_DoesNotAddNext()
    {
        var map = BufferMap(2);
        var timeline = BufferTimeline(BufferPassages(1.8, 0.5));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(0));
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(1));
    }

    [Fact]
    public async Task Buffer_EdgeOnePointFour_AddsSmallNextToReachSafetyField()
    {
        var map = BufferMap(2);
        var timeline = BufferTimeline(BufferPassages(1.4, 0.4));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(0));
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(1));
    }

    [Fact]
    public async Task Buffer_MaxBufferedEdges_LimitsAddedEdgesAndLogsWarning()
    {
        var map = BufferMap(5);
        var timeline = BufferTimeline(BufferPassages(0.1, 0.1, 0.1, 0.1, 0.1));
        var logger = new FakeLogger<TrafficCoordinator>();
        var (coordinator, engine, _) = Create(
            map,
            options: BufferOptions(releaseHorizonNodes: 1, maxBufferedEdges: 2),
            logger: logger);

        var result = await ReserveBufferAsync(coordinator, BufferPlan(5), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(0));
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(1));
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(2));
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(3));
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(4));
        Assert.Contains(logger.Logs, entry => entry.Message.Contains("MaxBufferedEdges", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Buffer_RouteEnd_LimitsAndLogsWarning()
    {
        var map = BufferMap(2);
        var timeline = BufferTimeline(BufferPassages(1.0, 0.5));
        var logger = new FakeLogger<TrafficCoordinator>();
        var (coordinator, engine, _) = Create(
            map,
            options: BufferOptions(releaseHorizonNodes: 1),
            logger: logger);

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(1));
        Assert.Contains(logger.Logs, entry => entry.Message.Contains("конец маршрута", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Buffer_EdgeBeyondHorizon_DoesNotBecomeNewBase()
    {
        var map = BufferMap(4);
        var timeline = BufferTimeline(BufferPassages(0.5, 0.5, 0.5, 0.5));
        var (coordinator, engine, _) = Create(
            map,
            options: BufferOptions(releaseHorizonNodes: 1, maxBufferedEdges: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(4), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(0));
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(1));
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(2));
    }

    [Fact]
    public async Task Buffer_AdjacentWindowsOfSameResource_MergeIntoEnvelope()
    {
        var map = BufferMap(2);
        var passages = BufferPassages(1.0, 10.0);
        passages[0] = passages[0] with { WindowStart = Start.AddSeconds(10), WindowEnd = Start.AddSeconds(20) };
        var own = new Dictionary<Guid, (DateTimeOffset Start, DateTimeOffset End)>
        {
            [EdgeResource(0)] = (Start.AddSeconds(10), Start.AddSeconds(20)),
            [EdgeResource(1)] = (Start.AddSeconds(20), Start.AddSeconds(30)),
        };
        var timeline = BufferTimeline(passages, own);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 2));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var window = Assert.Single(Assert.Single(engine.Requests).Windows, item => item.ResourceId == EdgeResource(1));
        Assert.Equal(passages[1].WindowStart, window.StartTime);
        Assert.Equal(Start.AddSeconds(30), window.EndTime);
    }

    [Fact]
    public async Task Buffer_SeveralBases_KeepSingleEnvelopePerResource()
    {
        var map = BufferMap(3);
        var passages = BufferPassages(0.5, 0.5, 5.0);
        var own = new Dictionary<Guid, (DateTimeOffset Start, DateTimeOffset End)>
        {
            [EdgeResource(0)] = (Start.AddSeconds(1), Start.AddSeconds(2)),
            [EdgeResource(1)] = (Start.AddSeconds(3), Start.AddSeconds(4)),
            [EdgeResource(2)] = (Start.AddSeconds(30), Start.AddSeconds(40)),
        };
        var timeline = BufferTimeline(passages, own);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 3));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(3), timeline);

        Assert.True(result.Accepted);
        var windows = Assert.Single(engine.Requests).Windows;
        Assert.Equal(3, windows.Select(window => window.ResourceId).Distinct().Count());
        Assert.Equal(3, windows.Count);
        var edge2 = Assert.Single(windows, window => window.ResourceId == EdgeResource(2));
        Assert.Equal(passages[2].WindowStart, edge2.StartTime);
        Assert.Equal(Start.AddSeconds(40), edge2.EndTime);
    }

    [Fact]
    public async Task Buffer_AllHorizonWindowsExpired_FallsBackToHorizonWithoutBuffer()
    {
        var map = BufferMap(2);
        var expired = (Start.AddSeconds(-20), Start.AddSeconds(-10));
        var passages = BufferPassages(5.0, 5.0);
        passages[0] = passages[0] with { WindowStart = expired.Item1, WindowEnd = expired.Item2 };
        var own = new Dictionary<Guid, (DateTimeOffset Start, DateTimeOffset End)>
        {
            [EdgeResource(0)] = expired,
        };
        var timeline = BufferTimeline(passages, own);
        var logger = new FakeLogger<TrafficCoordinator>();
        var (coordinator, engine, _) = Create(
            map,
            options: BufferOptions(releaseHorizonNodes: 1),
            logger: logger);

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(1));
        var window = Assert.Single(request.Windows, item => item.ResourceId == EdgeResource(0));
        Assert.Equal(Start.AddSeconds(-2), window.StartTime);
        Assert.Equal(Start.AddSeconds(32), window.EndTime);
        Assert.All(request.Windows, item =>
        {
            Assert.Equal(Start.AddSeconds(-2), item.StartTime);
            Assert.Equal(Start.AddSeconds(32), item.EndTime);
        });
        Assert.Contains(logger.Logs, entry => entry.Message.Contains("окна расчета истекли", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Buffer_WindowsAreSortedByResourceId()
    {
        var firstResource = Guid.Parse("50000000-0000-0000-0000-000000000002");
        var secondResource = Guid.Parse("50000000-0000-0000-0000-000000000001");
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", firstResource, fromNodeId: "wa0")
            .Edge("801-e1", secondResource, fromNodeId: "wa2");
        var timeline = new RouteTimeline(
            [
                new RouteResourceTime(firstResource, "C-801-e0", false, Start, Start, Start.AddSeconds(1), Start.AddSeconds(2), null),
                new RouteResourceTime(secondResource, "C-801-e1", false, Start, Start, Start.AddSeconds(3), Start.AddSeconds(4), null),
            ],
            Start,
            Start.AddSeconds(5),
            5)
        {
            EdgePassages =
            [
                new RouteEdgePassage(firstResource, "801-e0", "wa0", "wa2", 5, 0, Start.AddSeconds(1), Start.AddSeconds(2)),
                new RouteEdgePassage(secondResource, "801-e1", "wa2", "wa4", 5, 1, Start.AddSeconds(3), Start.AddSeconds(4)),
            ],
        };
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 2));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var ids = Assert.Single(engine.Requests).Windows.Select(window => window.ResourceId).ToList();
        Assert.Equal(ids.OrderBy(id => id).ToList(), ids);
        Assert.Equal([secondResource, firstResource], ids);
    }

    [Fact]
    public async Task Buffer_BeyondHorizon_UsesMapKindCapacityAndDirection()
    {
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", EdgeResource(0), fromNodeId: "wa0")
            .Edge(
                "801-e1",
                EdgeResource(1),
                type: TrafficResourceType.CONFLICT_ZONE,
                direction: RouteEdgeDirection.Forward,
                fromNodeId: "wa2",
                capacity: 3,
                kind: TrafficResourceKind.PARALLEL);
        var timeline = BufferTimeline(BufferPassages(1.0, 5.0));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var window = Assert.Single(Assert.Single(engine.Requests).Windows, item => item.ResourceId == EdgeResource(1));
        Assert.Equal(TrafficResourceKind.PARALLEL, window.Kind);
        Assert.Equal(3, window.Capacity);
        Assert.Equal(ReservationDirections.AlongAxis, window.Direction);
    }

    [Fact]
    public async Task Buffer_BackwardEdge_ResolvesBackwardResourceAndDirection()
    {
        var forwardResource = Guid.NewGuid();
        var backwardResource = Guid.NewGuid();
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa1", Guid.NewGuid())
            .Edge("801-e0", EdgeResource(0), fromNodeId: "wa0")
            .Edge(
                "801-e1",
                forwardResource,
                direction: RouteEdgeDirection.Forward,
                fromNodeId: "wa0",
                capacity: 2,
                kind: TrafficResourceKind.PARALLEL)
            .Edge(
                "801-e1",
                backwardResource,
                type: TrafficResourceType.CONFLICT_ZONE,
                direction: RouteEdgeDirection.Backward,
                fromNodeId: "wa1",
                capacity: 3,
                kind: TrafficResourceKind.PARALLEL);
        var passages = new List<RouteEdgePassage>
        {
            BufferPassage(0, EdgeResource(0), "801-e0", "wa0", "wa1", 1.0),
            BufferPassage(1, backwardResource, "801-e1", "wa1", "wa0", 5.0),
        };
        var plan = BufferPlanEdges(("801-e0", "wa0", "wa1"), ("801-e1", "wa1", "wa0"));
        var timeline = BufferTimeline(passages);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, plan, timeline);

        Assert.True(result.Accepted);
        var windows = Assert.Single(engine.Requests).Windows;
        var window = Assert.Single(windows, item => item.ResourceId == backwardResource);
        Assert.Equal(TrafficResourceKind.PARALLEL, window.Kind);
        Assert.Equal(3, window.Capacity);
        Assert.Equal(ReservationDirections.AgainstAxis, window.Direction);
        Assert.DoesNotContain(windows, item => item.ResourceId == forwardResource);
    }

    [Fact]
    public async Task Buffer_UnresolvedMapResource_IsRefusedBeforeEngine()
    {
        var map = BufferMap(1);
        var timeline = BufferTimeline(BufferPassages(1.0, 5.0));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("801-e1", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_IndependentResource_IsRefusedBeforeEngine()
    {
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", EdgeResource(0), fromNodeId: "wa0")
            .Edge("801-e1", EdgeResource(1), type: TrafficResourceType.INDEPENDENT, fromNodeId: "wa2");
        var timeline = BufferTimeline(BufferPassages(1.0, 5.0));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("C-801-e1", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_IncompatibleDirectionForSameResource_IsRefused()
    {
        var shared = Guid.NewGuid();
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge(
                "801-e0",
                shared,
                direction: RouteEdgeDirection.Forward,
                fromNodeId: "wa0",
                capacity: 2,
                kind: TrafficResourceKind.PARALLEL)
            .Edge(
                "801-e1",
                shared,
                direction: RouteEdgeDirection.Backward,
                fromNodeId: "wa2",
                capacity: 2,
                kind: TrafficResourceKind.PARALLEL);
        var timeline = BufferTimeline(
            [
                BufferPassage(0, shared, "801-e0", "wa0", "wa2", 0.5),
                BufferPassage(1, shared, "801-e1", "wa2", "wa4", 5.0),
            ]);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("C-801-e1", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_InvalidLength_IsRefused()
    {
        var map = BufferMap(2);
        var passages = BufferPassages(double.NaN, 5.0);
        var timeline = BufferTimeline(passages);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("801-e0", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_PlanEndpointsMismatch_IsRefused()
    {
        var map = BufferMap(2);
        var timeline = BufferTimeline(BufferPassages(5.0, 5.0));
        var plan = BufferPlanEdges(("801-e0", "wa0", "wa9"), ("801-e1", "wa2", "wa4"));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, plan, timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("801-e0", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_PlanCountMismatch_IsRefused()
    {
        var map = BufferMap(3);
        var timeline = BufferTimeline(BufferPassages(5.0, 5.0));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await ReserveBufferAsync(coordinator, BufferPlan(3), timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("801-e0", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_RouteBreakInPlan_IsRefused()
    {
        var map = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa1", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa3", Guid.NewGuid())
            .Edge("801-a", EdgeResource(0), fromNodeId: "wa0")
            .Edge("801-b", EdgeResource(1), fromNodeId: "wa2");
        var passages = new List<RouteEdgePassage>
        {
            BufferPassage(0, EdgeResource(0), "801-a", "wa0", "wa1", 5.0),
            BufferPassage(1, EdgeResource(1), "801-b", "wa2", "wa3", 5.0),
        };
        var plan = BufferPlanEdges(("801-a", "wa0", "wa1"), ("801-b", "wa2", "wa3"));
        var timeline = BufferTimeline(passages);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 2));

        var result = await ReserveBufferAsync(coordinator, plan, timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonNoResource, result.ReasonCode);
        Assert.Equal("801-b", result.BlockedResourceCode);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task Buffer_VirtualStartEdge_IsIgnoredInPlanMatching()
    {
        var map = BufferMap(1);
        var passage = BufferPassage(0, EdgeResource(0), "801-e0", "wa0", "wa2", 5.0);
        var timeline = BufferTimeline([passage]);
        var plan = BufferPlanEdges(
            ("VIRTUAL_START_98001", "wa_start", "wa0"),
            ("801-e0", "wa0", "wa2"));
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 2));

        var result = await ReserveBufferAsync(coordinator, plan, timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.Contains(request.Windows, window => window.ResourceId == EdgeResource(0));
    }

    [Fact]
    public async Task Buffer_EngineBlockedOnBufferResource_ReportsResourceCodeNotGuid()
    {
        var map = BufferMap(2);
        var passages = BufferPassages(1.0, 5.0);
        var timeline = BufferTimeline(passages);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));
        await engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD_00002",
                TrafficFixtures.MapVersionId,
                [new ReservationWindow(EdgeResource(1), Start.AddSeconds(-1), Start.AddSeconds(60))]),
            CancellationToken.None);

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.False(result.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonBlocked, result.ReasonCode);
        Assert.Equal("98002", result.BlockedBySerial);
        Assert.Equal("C-801-e1", result.BlockedResourceCode);
    }

    [Fact]
    public async Task Buffer_TwoRobotsOnSharedChain_BufferBlocksFollower()
    {
        var map = BufferMap(2);
        var passages = BufferPassages(0.5, 1.5);
        passages[1] = passages[1] with { WindowStart = passages[0].WindowStart, WindowEnd = passages[0].WindowEnd };
        var timeline = BufferTimeline(passages);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var leader = await ReserveBufferAsync(
            coordinator,
            BufferPlan(2),
            timeline,
            TrafficFixtures.Snapshot(serialNumber: "98001", lastNodeSequenceId: 0));
        var follower = await ReserveBufferAsync(
            coordinator,
            BufferPlan(2),
            timeline,
            TrafficFixtures.Snapshot(serialNumber: "98002", lastNodeSequenceId: 2));

        Assert.True(leader.Accepted);
        Assert.False(follower.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonBlocked, follower.ReasonCode);
        Assert.Equal("98001", follower.BlockedBySerial);
        Assert.Equal("C-801-e1", follower.BlockedResourceCode);
    }

    [Fact]
    public async Task Buffer_DisabledSegments_DoesNotGetBuffer()
    {
        var map = BufferMap(2);
        var timeline = BufferTimeline(BufferPassages(0.5, 5.0));
        var options = BufferOptions(releaseHorizonNodes: 1);
        var (coordinator, engine, _) = Create(
            map,
            options: options,
            segments: new SegmentOptions { Enabled = false });

        var result = await ReserveBufferAsync(coordinator, BufferPlan(2), timeline);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(1));
        var edge = Assert.Single(request.Windows, window => window.ResourceId == EdgeResource(0));
        Assert.Equal(Start.AddSeconds(-2), edge.StartTime);
        Assert.Equal(Start.AddSeconds(32), edge.EndTime);
    }

    [Fact]
    public async Task Buffer_NoTimeline_UsesFallbackWithoutBuffer()
    {
        var map = BufferMap(2);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var result = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            BufferPlan(2),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var request = Assert.Single(engine.Requests);
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == EdgeResource(1));
    }

    [Fact]
    public async Task HOLD_DoesNotCreateBufferWindows()
    {
        var map = BufferMap(2);
        var (coordinator, engine, _) = Create(map, options: BufferOptions(releaseHorizonNodes: 1));

        var held = await coordinator.HoldAsync("98001", "801", "wa0", CancellationToken.None);

        Assert.True(held);
        var window = Assert.Single(Assert.Single(engine.Requests).Windows);
        Assert.Equal(map.FindNode("wa0")!.ResourceId, window.ResourceId);
        Assert.Equal(Start.AddHours(1), window.EndTime);
        Assert.Single(engine.Requests[0].Windows);
    }

    [Fact]
    public async Task Buffer_DirectionQueueRefusal_ReportsBufferResourceCode()
    {
        var options = BufferOptions(releaseHorizonNodes: 1);
        var routingOptions = new FixedOptions<RoutePlannerOptions>(options);
        var queue = new DirectionalQueue(routingOptions);
        var leaderMap = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", EdgeResource(0), fromNodeId: "wa0")
            .Edge(
                "801-e1",
                EdgeResource(1),
                direction: RouteEdgeDirection.Forward,
                fromNodeId: "wa2",
                kind: TrafficResourceKind.DIRECTIONAL);
        var followerMap = new FakeTrafficResourceMap()
            .Node("wa0", Guid.NewGuid())
            .Node("wa2", Guid.NewGuid())
            .Node("wa4", Guid.NewGuid())
            .Edge("801-e0", EdgeResource(0), fromNodeId: "wa0")
            .Edge(
                "801-e1",
                EdgeResource(1),
                direction: RouteEdgeDirection.Backward,
                fromNodeId: "wa2",
                kind: TrafficResourceKind.DIRECTIONAL);
        var timeline = BufferTimeline(BufferPassages(0.5, 5.0));
        var (leader, leaderEngine, _) = Create(
            leaderMap,
            options: options,
            queue: queue);
        var (follower, followerEngine, _) = Create(
            followerMap,
            options: options,
            queue: queue);

        var first = await ReserveBufferAsync(
            leader,
            BufferPlan(2),
            timeline,
            TrafficFixtures.Snapshot(serialNumber: "98001", lastNodeSequenceId: 0));
        var second = await ReserveBufferAsync(
            follower,
            BufferPlan(2),
            timeline,
            TrafficFixtures.Snapshot(serialNumber: "98002", lastNodeSequenceId: 0));

        Assert.True(first.Accepted);
        Assert.Single(leaderEngine.Requests);
        Assert.False(second.Accepted);
        Assert.Equal(DirectionalQueueReasons.DirectionQueue, second.ReasonCode);
        Assert.Equal("C-801-e1", second.BlockedResourceCode);
        Assert.Empty(followerEngine.Requests);
    }

    [Fact]
    public async Task CorridorQueueRefusal_ReturnsReasonCorridorQueueWithoutEngineRequest()
    {
        var map = BufferMap(5);
        var catalog = new NarrowCorridorCatalog();
        var corridor = Guid.NewGuid();
        catalog.Register(
            TrafficFixtures.MapVersionId,
            TrafficFixtures.Profile,
            "CORRIDOR:wa0",
            corridor,
            [EdgeResource(0), EdgeResource(1), NodeResource(0), NodeResource(1)]);
        var (coordinator, engine, _) = Create(map, corridors: catalog);

        var first = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98001", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);
        Assert.True(first.Accepted);
        Assert.Single(engine.Requests);

        var second = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.False(second.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonCorridorQueue, second.ReasonCode);
        Assert.Equal(corridor, second.BlockedResourceId);
        Assert.Equal("CORRIDOR:wa0", second.BlockedResourceCode);
        Assert.Equal(1, second.QueuePosition);
        Assert.Single(engine.Requests);
    }

    private static Guid EdgeResource(int index) =>
        Guid.Parse($"40000000-0000-0000-0000-{(index + 1):D12}");

    private static Guid NodeResource(int index) =>
        Guid.Parse($"30000000-0000-0000-0000-{(index + 1):D12}");

    private static FakeTrafficResourceMap BufferMap(int edgeCount)
    {
        var map = new FakeTrafficResourceMap();
        for (var index = 0; index <= edgeCount; index++)
        {
            map.Node($"wa{index * 2}", NodeResource(index));
        }

        for (var index = 0; index < edgeCount; index++)
        {
            map.Edge($"801-e{index}", EdgeResource(index), fromNodeId: $"wa{index * 2}");
        }

        return map;
    }

    private static RoutePlannerOptions BufferOptions(
        int releaseHorizonNodes = 15,
        double safetyFieldMeters = 1.8,
        int maxBufferedEdges = 3)
    {
        var options = TrafficFixtures.Options(releaseHorizonNodes: releaseHorizonNodes);
        options.Traffic.SafetyFieldMeters = safetyFieldMeters;
        options.Traffic.MaxBufferedEdges = maxBufferedEdges;
        return options;
    }

    private static RouteEdgePassage BufferPassage(
        int index,
        Guid resourceId,
        string edgeCode,
        string fromNodeCode,
        string toNodeCode,
        double lengthMeters)
    {
        var start = Start.AddSeconds(10 + (index * 10));
        return new RouteEdgePassage(
            resourceId,
            edgeCode,
            fromNodeCode,
            toNodeCode,
            lengthMeters,
            index,
            start,
            start.AddSeconds(5));
    }

    private static List<RouteEdgePassage> BufferPassages(params double[] lengths) =>
        lengths
            .Select((length, index) => BufferPassage(
                index,
                EdgeResource(index),
                $"801-e{index}",
                $"wa{index * 2}",
                $"wa{(index + 1) * 2}",
                length))
            .ToList();

    private static RouteTimeline BufferTimeline(
        IReadOnlyList<RouteEdgePassage> passages,
        IReadOnlyDictionary<Guid, (DateTimeOffset Start, DateTimeOffset End)>? ownWindows = null)
    {
        var entries = passages
            .GroupBy(passage => passage.ResourceId)
            .Select(group =>
            {
                var start = group.Min(passage => passage.WindowStart);
                var end = group.Max(passage => passage.WindowEnd);
                if (ownWindows is not null && ownWindows.TryGetValue(group.Key, out var own))
                {
                    start = own.Start;
                    end = own.End;
                }

                return new RouteResourceTime(
                    group.Key,
                    group.First().EdgeCode,
                    IsNode: false,
                    start,
                    end,
                    start,
                    end,
                    WaitPoint: null)
                {
                    EdgePassages = group.ToList(),
                };
            })
            .ToList();
        var finish = entries.Count == 0 ? Start : entries.Max(entry => entry.WindowEnd);

        return new RouteTimeline(entries, Start, finish, (finish - Start).TotalSeconds)
        {
            EdgePassages = passages.ToList(),
        };
    }

    private static string BufferPlan(int edgeCount) =>
        BufferPlanEdges(Enumerable.Range(0, edgeCount)
            .Select(index => ($"801-e{index}", $"wa{index * 2}", $"wa{(index + 1) * 2}"))
            .ToArray());

    private static string BufferPlanEdges(params (string EdgeCode, string From, string To)[] edges)
    {
        var nodes = new List<object> { new { nodeId = edges.Length > 0 ? edges[0].From : "wa0", sequenceId = 0, released = true } };
        var planEdges = new List<object>();
        for (var index = 0; index < edges.Length; index++)
        {
            var edge = edges[index];
            planEdges.Add(new
            {
                edgeId = edge.EdgeCode,
                sequenceId = (index * 2) + 1,
                startNodeId = edge.From,
                endNodeId = edge.To,
                released = true,
            });
            nodes.Add(new { nodeId = edge.To, sequenceId = (index + 1) * 2, released = true });
        }

        return JsonSerializer.Serialize(new
        {
            headerId = 1,
            version = "2.1.0",
            serialNumber = "98001",
            orderId = "ORD_04331",
            orderUpdateId = 0,
            nodes,
            edges = planEdges,
        });
    }

    private static Task<TrafficReservationResult> ReserveBufferAsync(
        TrafficCoordinator coordinator,
        string planJson,
        RouteTimeline timeline,
        RobotSnapshot? snapshot = null) =>
        coordinator.TryReserveForOrderAsync(
            snapshot ?? TrafficFixtures.Snapshot(lastNodeSequenceId: 0),
            planJson,
            CancellationToken.None,
            timeline: timeline);

    private static (TrafficCoordinator Coordinator, FakeReservationEngine Engine, TestTimeProvider Time)
        Create(
            ITrafficResourceMap? map,
            SegmentOptions? segments = null,
            ISegmentTimelineCache? cache = null,
            ILogger<TrafficCoordinator>? logger = null,
            TrafficWaitRegistry? waits = null,
            RoutePlannerOptions? options = null,
            DirectionalQueue? queue = null,
            INarrowCorridorCatalog? corridors = null)
    {
        var routingOptions = new FixedOptions<RoutePlannerOptions>(options ?? TrafficFixtures.Options());
        var engine = new FakeReservationEngine();
        var time = new TestTimeProvider(Start);
        var coordinator = new TrafficCoordinator(
            new FakeTrafficResourceLookup(map),
            engine,
            queue ?? new DirectionalQueue(routingOptions),
            waits ?? new TrafficWaitRegistry(),
            new TrafficMetrics(),
            routingOptions,
            new FixedOptions<ReservationOptions>(new ReservationOptions()),
            new FixedOptions<SegmentOptions>(segments ?? new SegmentOptions()),
            cache ?? new SegmentTimelineCache(),
            time,
            logger ?? NullLogger<TrafficCoordinator>.Instance,
            corridors: corridors);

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

internal sealed class FakeLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Logs { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Logs.Add((logLevel, formatter(state, exception)));
    }
}
