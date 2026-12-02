using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Очередь направленного ресурса этапа 6: встречные направления, приоритет по формуле,
/// защита от голодания, снятие из очереди и отказ <c>direction-queue</c> из диспетчера трафика.
/// </summary>
public sealed class DirectionalQueueTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Resource = Guid.Parse("4b0c6f7e-6b7a-4a2e-9c1d-0f6a1b2c3d4e");

    private const short Along = ReservationDirections.AlongAxis;

    private const short Against = ReservationDirections.AgainstAxis;

    [Fact]
    public void OppositeDirections_SecondWaitsAndPassesAfterRelease()
    {
        var queue = CreateQueue();
        var first = queue.Acquire(Request("98001", Along), Start);

        Assert.True(first.Granted);
        Assert.True(queue.Confirm("98001", Resource, Start));

        var second = queue.Acquire(Request("98002", Against), Start.AddSeconds(1));

        Assert.False(second.Granted);
        Assert.Equal(DirectionalQueueReasons.DirectionQueue, second.Reason);
        Assert.Equal(1, second.Position);

        queue.Leave("98001");

        var passed = queue.Acquire(Request("98002", Against), Start.AddSeconds(2));

        Assert.True(passed.Granted);
        Assert.Equal(Against, passed.Direction);
    }

    [Fact]
    public void OppositeDirection_PassesAfterCurrentDirectionQueueIsEmpty()
    {
        var queue = CreateQueue();
        Assert.True(queue.Acquire(Request("98001", Along), Start).Granted);
        Assert.True(queue.Confirm("98001", Resource, Start));

        Assert.False(queue.Acquire(Request("98002", Against), Start.AddSeconds(1)).Granted);

        // Направление держится, пока в его очереди есть ожидающие: второй робот того же
        // направления стоит за первым и получает разрешение без переключения на встречное.
        Assert.False(queue.Acquire(Request("98003", Along), Start.AddSeconds(2)).Granted);

        queue.Leave("98001");

        var same = queue.Acquire(Request("98003", Along), Start.AddSeconds(3));
        Assert.True(same.Granted);
        Assert.Equal(Along, same.Direction);
    }

    [Fact]
    public void HigherPriority_GoesFirstWhenEnqueuedTogether()
    {
        var queue = CreateQueue();

        // Ресурс держит встречное направление: обе заявки ждут, порядок задает приоритет.
        Assert.True(queue.Acquire(Request("98000", Against), Start).Granted);
        Assert.True(queue.Confirm("98000", Resource, Start));

        var operatorRobot = queue.Acquire(Request("98001", Along, RobotTaskSource.Operator), Start.AddSeconds(1));
        var wmsRobot = queue.Acquire(Request("98002", Along, RobotTaskSource.Wms), Start.AddSeconds(1));

        Assert.False(operatorRobot.Granted);
        Assert.False(wmsRobot.Granted);
        Assert.Equal(1, operatorRobot.Position);
        Assert.Equal(2, wmsRobot.Position);

        queue.Leave("98000");

        var passed = queue.Acquire(Request("98001", Along, RobotTaskSource.Operator), Start.AddSeconds(2));

        Assert.True(passed.Granted);
        Assert.False(queue.Acquire(Request("98002", Along, RobotTaskSource.Wms), Start.AddSeconds(2)).Granted);
    }

    [Fact]
    public void LongWaiter_BeatsHigherPriorityNewcomer()
    {
        var queue = CreateQueue(maxWaitSeconds: 10);

        Assert.True(queue.Acquire(Request("98000", Against), Start).Granted);
        Assert.True(queue.Confirm("98000", Resource, Start));

        // Задача WMS с низкой базой ждет дольше порога голодания.
        Assert.False(queue.Acquire(Request("98001", Along, RobotTaskSource.Wms), Start).Granted);

        var newcomer = queue.Acquire(
            Request("98002", Along, RobotTaskSource.Operator),
            Start.AddSeconds(11));

        Assert.False(newcomer.Granted);
        Assert.Equal(2, newcomer.Position);

        queue.Leave("98000");

        var passed = queue.Acquire(
            Request("98001", Along, RobotTaskSource.Wms),
            Start.AddSeconds(11));

        Assert.True(passed.Granted);
    }

    [Fact]
    public void Leave_RemovesFromQueueAndReleasesGrantedDirection()
    {
        var queue = CreateQueue();
        Assert.True(queue.Acquire(Request("98001", Along), Start).Granted);
        Assert.True(queue.Confirm("98001", Resource, Start));
        Assert.False(queue.Acquire(Request("98002", Against), Start.AddSeconds(1)).Granted);

        Assert.Equal(1, queue.Leave("98002"));
        Assert.Empty(queue.Snapshot(Start.AddSeconds(2)).Resources.Single().Waiting);

        Assert.Equal(1, queue.Leave("98001"));
        Assert.True(queue.Acquire(Request("98002", Against), Start.AddSeconds(3)).Granted);
    }

    [Fact]
    public void Snapshot_ShowsWaitersWithPriorityAndPosition()
    {
        var queue = CreateQueue(maxWaitSeconds: 10);
        Assert.True(queue.Acquire(Request("98000", Against), Start).Granted);
        Assert.True(queue.Confirm("98000", Resource, Start));

        Assert.False(queue.Acquire(Request("98001", Along, RobotTaskSource.Wms), Start).Granted);

        var snapshot = queue.Snapshot(Start.AddSeconds(12));
        var resource = Assert.Single(snapshot.Resources);

        Assert.Equal(Against, resource.GrantedDirection);
        var entry = Assert.Single(resource.Waiting);
        Assert.Equal("98001", entry.RobotId);
        Assert.Equal(Along, entry.Direction);
        Assert.Equal(1, entry.Position);
        Assert.Equal(12, entry.WaitSeconds);
        Assert.True(entry.Priority > 0);
    }

    [Fact]
    public async Task Coordinator_DirectionalResourceWithoutPermission_ReturnsDirectionQueueWithPosition()
    {
        var map = DirectionalMap();
        var (coordinator, engine) = CreateCoordinator(map);

        var accepted = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98001", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.True(accepted.Accepted);
        Assert.Single(engine.Requests);

        var blocked = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.False(blocked.Accepted);
        Assert.Equal(TrafficReservationResult.ReasonDirectionQueue, blocked.ReasonCode);
        Assert.Equal(1, blocked.QueuePosition);
        Assert.False(string.IsNullOrWhiteSpace(blocked.BlockedResourceCode));

        // Отказ очереди не доходит до движка: резервов второго робота нет.
        Assert.Single(engine.Requests);
        Assert.DoesNotContain(engine.Rows, row => row.RobotId == "98002");
    }

    [Fact]
    public async Task Coordinator_ReleaseRemovesRobotFromDirectionQueue()
    {
        var map = DirectionalMap();
        var (coordinator, _) = CreateCoordinator(map);

        Assert.True((await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98001", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None)).Accepted);

        Assert.Equal(
            TrafficReservationResult.ReasonDirectionQueue,
            (await coordinator.TryReserveForOrderAsync(
                TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
                TrafficFixtures.Plan(6),
                CancellationToken.None)).ReasonCode);

        await coordinator.ReleaseAsync("98001", CancellationToken.None);

        var passed = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None);

        Assert.True(passed.Accepted);
    }

    private static DirectionalQueue CreateQueue(double maxWaitSeconds = 120)
    {
        var options = TrafficFixtures.Options();
        options.Traffic.MaxWaitSeconds = maxWaitSeconds;

        return new DirectionalQueue(new FixedOptions<RoutePlannerOptions>(options));
    }

    private static DirectionalQueueRequest Request(
        string robotId,
        short direction,
        RobotTaskSource source = RobotTaskSource.Operator) =>
        new(Resource, robotId, direction, source);

    /// <summary>
    /// Карта с направленными ребрами: ось ребра 90 градусов, перегон вперед, вид <c>DIRECTIONAL</c>.
    /// </summary>
    private static FakeTrafficResourceMap DirectionalMap()
    {
        var map = new FakeTrafficResourceMap();
        for (var index = 0; index < 6; index++)
        {
            map.Node($"wa{index * 2}", Guid.NewGuid());
        }

        for (var index = 0; index < 5; index++)
        {
            map.Edge(
                $"801-e{index}",
                Guid.NewGuid(),
                fromNodeId: $"wa{index * 2}",
                kind: TrafficResourceKind.DIRECTIONAL,
                axisDirection: 90);
        }

        return map;
    }

    private static (TrafficCoordinator Coordinator, FakeReservationEngine Engine) CreateCoordinator(
        ITrafficResourceMap map)
    {
        var options = new FixedOptions<RoutePlannerOptions>(TrafficFixtures.Options());
        var engine = new FakeReservationEngine();
        var coordinator = new TrafficCoordinator(
            new FakeTrafficResourceLookup(map),
            engine,
            new DirectionalQueue(options),
            options,
            new FixedOptions<ReservationOptions>(new ReservationOptions()),
            new FixedOptions<SegmentOptions>(new SegmentOptions()),
            new SegmentTimelineCache(),
            new TestTimeProvider(Start),
            NullLogger<TrafficCoordinator>.Instance);

        return (coordinator, engine);
    }
}
