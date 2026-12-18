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
    public void RepeatedAcquireWhileWaiting_PreservesStarvationAndPassesOppositeAfterRelease()
    {
        var queue = CreateQueue(maxWaitSeconds: 10);
        Assert.True(queue.Acquire(Request("98001", Along), Start).Granted);
        Assert.True(queue.Confirm("98001", Resource, Start));

        Assert.False(queue.Acquire(Request("98002", Along), Start.AddSeconds(1)).Granted);
        Assert.False(queue.Acquire(Request("98003", Against), Start.AddSeconds(2)).Granted);

        // Повтор ожидающего не сбрасывает время постановки и не лишает голодания.
        Assert.False(queue.Acquire(Request("98003", Against), Start.AddSeconds(7)).Granted);
        Assert.Equal(1, queue.ReleaseHolders("98001"));

        var passed = queue.Acquire(Request("98003", Against), Start.AddSeconds(12));
        Assert.True(passed.Granted);
        Assert.Equal(Against, passed.Direction);
    }

    [Fact]
    public void ReleaseHolders_KeepsWaitingEntryWithOriginalEnqueueTime()
    {
        var queue = CreateQueue();
        Assert.True(queue.Acquire(Request("98001", Along), Start).Granted);
        Assert.True(queue.Confirm("98001", Resource, Start));
        Assert.False(queue.Acquire(Request("98002", Against), Start.AddSeconds(1)).Granted);

        Assert.Equal(1, queue.ReleaseHolders("98001"));
        var snapshot = queue.Snapshot(Start.AddSeconds(3));
        var resource = Assert.Single(snapshot.Resources);
        Assert.Empty(resource.Holders ?? []);
        var waiter = Assert.Single(resource.Waiting);
        Assert.Equal("98002", waiter.RobotId);
        Assert.Equal(Start.AddSeconds(1), waiter.EnqueuedAt);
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

    [Fact]
    public void BusinessPriority_HigherTaskPassesFirst()
    {
        var queue = CreateQueue();

        // Ресурс держит встречное направление: обе задачи WMS ждут, порядок задает P_business.
        Assert.True(queue.Acquire(Request("98000", Against), Start).Granted);
        Assert.True(queue.Confirm("98000", Resource, Start));

        var lowRequest = Request("98001", Along, RobotTaskSource.Wms, businessPriority: -10);
        var highRequest = Request("98002", Along, RobotTaskSource.Wms, businessPriority: -80);

        Assert.False(queue.Acquire(lowRequest, Start).Granted);
        var high = queue.Acquire(highRequest, Start);

        Assert.False(high.Granted);
        Assert.Equal(1, high.Position);

        // Повторный запрос показывает место с учетом обеих задач: низкий приоритет позади.
        Assert.Equal(2, queue.Acquire(lowRequest, Start).Position);

        queue.Leave("98000");

        Assert.False(queue.Acquire(lowRequest, Start.AddSeconds(1)).Granted);
        Assert.True(queue.Acquire(highRequest, Start.AddSeconds(1)).Granted);
    }

    [Fact]
    public void HighestPriorityFlag_PassesAheadOfHigherBusinessPriority()
    {
        var queue = CreateQueue();

        Assert.True(queue.Acquire(Request("98000", Against), Start).Granted);
        Assert.True(queue.Confirm("98000", Resource, Start));

        // isHighestPriority выводит задачу на верх шкалы P_business: она идет раньше задачи
        // с более высоким числовым приоритетом, но без признака высшего.
        var flaggedRequest = Request("98001", Along, RobotTaskSource.Wms, businessPriority: -10, isHighestPriority: true);
        var plainRequest = Request("98002", Along, RobotTaskSource.Wms, businessPriority: -90);

        Assert.False(queue.Acquire(plainRequest, Start).Granted);
        var flagged = queue.Acquire(flaggedRequest, Start);

        Assert.Equal(1, flagged.Position);

        // Переспрос обеих задач при равных условиях: без признака высшего запрос позади.
        Assert.Equal(2, queue.Acquire(plainRequest, Start).Position);

        queue.Leave("98000");

        Assert.False(queue.Acquire(plainRequest, Start.AddSeconds(1)).Granted);
        Assert.True(queue.Acquire(flaggedRequest, Start.AddSeconds(1)).Granted);
    }

    [Fact]
    public void AgedWmsTask_BeatsOperatorRequestThatCameLater()
    {
        var queue = CreateQueue();

        Assert.True(queue.Acquire(Request("98000", Against), Start).Granted);
        Assert.True(queue.Confirm("98000", Resource, Start));

        // Задача WMS с приоритетом 9 ждала с момента создания: возраст дает P_deadline,
        // поэтому операторский запрос, пришедший позже, встает за ней.
        var wmsRequest = Request(
            "98001",
            Along,
            RobotTaskSource.Wms,
            businessPriority: 9,
            taskCreatedAt: Start.AddSeconds(-120));
        var opRequest = Request("98002", Along, RobotTaskSource.Operator);

        Assert.False(queue.Acquire(wmsRequest, Start).Granted);

        var op = queue.Acquire(opRequest, Start.AddSeconds(5));

        Assert.Equal(2, op.Position);
        Assert.Equal(1, queue.Acquire(wmsRequest, Start.AddSeconds(5)).Position);

        queue.Leave("98000");

        Assert.False(queue.Acquire(opRequest, Start.AddSeconds(6)).Granted);
        Assert.True(queue.Acquire(wmsRequest, Start.AddSeconds(6)).Granted);
    }

    [Fact]
    public async Task Coordinator_TakesSourceAndPriorityFromCallerNotOrderPrefix()
    {
        var map = DirectionalMap();
        var time = new TestTimeProvider(Start);
        var (coordinator, _) = CreateCoordinator(map, time);

        Assert.True((await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98001", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None)).Accepted);

        // У заказа робота префикса TSK: нет, но вызывающий передал приоритет задачи WMS явно:
        // база WMS (0) берется из приоритета, а не угадывается по идентификатору заказа.
        var wms = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98002", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None,
            null,
            TrafficTaskPriority.Wms(9, isHighestPriority: false, Start.AddSeconds(-120), "wms:T-1"));

        time.Now = Start.AddSeconds(5);

        var op = await coordinator.TryReserveForOrderAsync(
            TrafficFixtures.Snapshot("98003", lastNodeSequenceId: 0),
            TrafficFixtures.Plan(6),
            CancellationToken.None,
            null,
            TrafficTaskPriority.Operator());

        Assert.Equal(TrafficReservationResult.ReasonDirectionQueue, wms.ReasonCode);
        Assert.Equal(TrafficReservationResult.ReasonDirectionQueue, op.ReasonCode);

        // Задача WMS ждет с момента создания: ее место впереди операторского запроса.
        Assert.Equal(1, wms.QueuePosition);
        Assert.Equal(2, op.QueuePosition);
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
        RobotTaskSource source = RobotTaskSource.Operator,
        int businessPriority = 0,
        bool isHighestPriority = false,
        DateTimeOffset? taskCreatedAt = null,
        string? taskKey = null) =>
        new(
            Resource,
            robotId,
            direction,
            source,
            businessPriority,
            isHighestPriority,
            taskCreatedAt,
            taskKey);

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
        ITrafficResourceMap map,
        TimeProvider? time = null)
    {
        var options = new FixedOptions<RoutePlannerOptions>(TrafficFixtures.Options());
        var engine = new FakeReservationEngine();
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
            time ?? new TestTimeProvider(Start),
            NullLogger<TrafficCoordinator>.Instance);

        return (coordinator, engine);
    }
}
