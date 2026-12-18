using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Evacuation;

/// <summary>
/// Граф ожиданий этапа 6: типизированные узлы очереди направления и держателей,
/// null-владелец, допуск с fail closed, ожидание эвакуации до карантина и его подтверждение.
/// </summary>
public sealed class EvacuationStage6Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static readonly Guid Resource = Guid.Parse("4b0c6f7e-6b7a-4a2e-9c1d-0f6a1b2c3d4e");

    private const short Along = ReservationDirections.AlongAxis;

    [Fact]
    public void QueueSnapshot_HoldersAndWaiting_GrantedDirectionIsNotOwner()
    {
        var queue = CreateQueue();
        Assert.True(queue.Acquire(new DirectionalQueueRequest(Resource, "98002", Along), Now).Granted);
        Assert.True(queue.Confirm("98002", Resource, Now));

        var waiting = queue.Acquire(
            new DirectionalQueueRequest(Resource, "98001", ReservationDirections.AgainstAxis, TaskKey: "TSK:98001"),
            Now.AddSeconds(1));
        Assert.False(waiting.Granted);

        var snapshot = Assert.Single(queue.Snapshot(Now.AddSeconds(2)).Resources);
        var holder = Assert.Single(snapshot.Holders!);
        Assert.Equal("98002", holder.RobotId);
        Assert.Equal(Along, holder.Direction);
        var entry = Assert.Single(snapshot.Waiting);
        Assert.Equal("98001", entry.RobotId);
        Assert.Equal("TSK:98001", entry.TaskKey);
        Assert.Equal(Now.AddSeconds(1), entry.EnqueuedAt);

        // Снятие держателя сохраняет ожидание и не делает GrantedDirection владельцем.
        Assert.Equal(1, queue.ReleaseHolders("98002"));
        var afterRelease = Assert.Single(queue.Snapshot(Now.AddSeconds(3)).Resources);
        Assert.Empty(afterRelease.Holders!);
        Assert.NotNull(afterRelease.GrantedDirection);
        Assert.Equal("98001", Assert.Single(afterRelease.Waiting).RobotId);

        // Повторный запрос ожидающего не дублирует запись.
        queue.Acquire(
            new DirectionalQueueRequest(Resource, "98001", ReservationDirections.AgainstAxis, TaskKey: "TSK:98001"),
            Now.AddSeconds(4));
        Assert.Single(Assert.Single(queue.Snapshot(Now.AddSeconds(4)).Resources).Waiting);

        // Leave окончательно снимает ожидание: ресурс без держателей и ожидающих не попадает в снимок.
        queue.Leave("98001");
        Assert.Empty(queue.Snapshot(Now.AddSeconds(5)).Resources);
    }

    [Fact]
    public void Detector_QueueWaitWithoutNamedOwner_ClosesCycleThroughHolders()
    {
        var observer = new EvacuationCycleObserver();
        var other = Guid.NewGuid();
        observer.RecordDirectionWait("98001", Resource, "C1-7", Along, 1, "TSK:98001", "ORD_1", "wa148", Now);
        observer.RecordHolder("98002", Resource, "C1-7", EvacuationEdgeKind.DirectionalQueue, Now);
        observer.RecordDirectionWait("98002", other, "C1-8", Along, 1, "TSK:98002-x", "ORD_2", "wa149", Now);
        observer.RecordHolder("98001", other, "C1-8", EvacuationEdgeKind.DirectionalQueue, Now);

        var edges = observer.Snapshot(Now, TimeSpan.FromMinutes(2));
        Assert.Equal(4, edges.Count);
        var cycle = Assert.Single(EvacuationCycleDetector.FindCycles(edges));
        Assert.Equal(new[] { "98001", "98002" }, cycle.Robots);
        Assert.Contains(cycle.Edges, edge => edge.Kind == EvacuationEdgeKind.DirectionalQueue
            && edge.ResourceCode == "C1-7"
            && edge.ToNodeKey == EvacuationEdge.QueueNode(Resource));
    }

    [Fact]
    public void Detector_WaitWithoutCycle_NoSccButBlockingEdgePreserved()
    {
        var observer = new EvacuationCycleObserver();
        observer.RecordDirectionWait("98001", Resource, "C1-7", Along, 1, "TSK:1", "ORD_1", "wa148", Now);
        observer.RecordHolder("98002", Resource, "C1-7", EvacuationEdgeKind.DirectionalQueue, Now);

        var edges = observer.Snapshot(Now, TimeSpan.FromMinutes(2));
        Assert.Equal(2, edges.Count);
        // Цепи нет, но ожидание и держатель остаются в графе: отсутствие SCC не отменяет блокировку.
        Assert.Empty(EvacuationCycleDetector.FindCycles(edges));
    }

    [Fact]
    public void Observer_NullOwner_CreatesTypedNodeEdgeNotRobotToRobot()
    {
        var observer = new EvacuationCycleObserver();
        Assert.True(observer.RecordBlockedUnknownOwner(
            "98001",
            EvacuationEdgeKind.DirectionalQueue,
            "C1-7",
            Resource,
            Along,
            "TSK:98001",
            "ORD_1",
            "wa148",
            Now));

        var edge = Assert.Single(observer.Snapshot(Now, TimeSpan.FromMinutes(2)));
        Assert.Equal(string.Empty, edge.ToRobotId);
        Assert.Equal(EvacuationEdge.QueueNode(Resource), edge.ToNodeKey);
        Assert.Equal("C1-7", edge.ResourceCode);
        Assert.Equal(Along, edge.Direction);
        Assert.Equal("TSK:98001", edge.TaskKey);
        Assert.Empty(EvacuationCycleDetector.FindCycles([edge]));
    }

    [Fact]
    public void Detector_StaleEdgesDroppedNullableOwnerNotCycle()
    {
        var edges = new[]
        {
            new EvacuationEdge("A", "B", "r", null, Now.AddSeconds(-200)),
            new EvacuationEdge("A", "B", "r", null, Now),
        };

        Assert.Single(EvacuationCycleDetector.LiveEdges(edges, Now, TimeSpan.FromSeconds(120)));
        Assert.Empty(EvacuationCycleDetector.FindCycles(edges));
    }

    [Fact]
    public void Reconcile_StaleHolderRemoved_WaitEdgeKept()
    {
        var observer = new EvacuationCycleObserver();
        observer.RecordDirectionWait("98001", Resource, "C1-7", Along, 1, "TSK:1", "ORD_1", "wa148", Now);
        observer.RecordHolder("98002", Resource, "C1-7", EvacuationEdgeKind.DirectionalQueue, Now);

        observer.Reconcile([], [], [], Now.AddSeconds(1));
        var edges = observer.Snapshot(Now.AddSeconds(1), TimeSpan.FromMinutes(2));
        var edge = Assert.Single(edges);
        Assert.Equal("98001", edge.FromRobotId);
        Assert.Equal(EvacuationEdgeKind.DirectionalQueue, edge.Kind);

        var reservations = new[]
        {
            new ActiveReservation(
                Resource,
                "98002",
                ReservationStatus.Occupied,
                Now,
                Now.AddMinutes(1),
                TrafficResourceKind.DIRECTIONAL,
                Along,
                "ORD_2"),
        };
        observer.RecordHolder("98002", Resource, "C1-7", EvacuationEdgeKind.DirectionalQueue, Now.AddSeconds(2));
        observer.Reconcile([], [], reservations, Now.AddSeconds(2));
        Assert.Equal(2, observer.Snapshot(Now.AddSeconds(2), TimeSpan.FromMinutes(2)).Count);
    }

    [Fact]
    public void Admission_FailClosed_LoadUnknownSafetyViolationPositionAndPendingTask()
    {
        var snapshot = Snapshot();
        Assert.False(EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15), loadKnown: false).Admitted);
        Assert.False(EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15), safetyViolation: true).Admitted);
        Assert.False(EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15), hasPendingTask: true).Admitted);
        Assert.False(EvacuationAdmission.Evaluate(snapshot with { LastNodeId = null }, false, false, false, Now, TimeSpan.FromSeconds(15)).Admitted);
        Assert.False(EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15), hasKnownPosition: false).Admitted);
        Assert.Equal(EvacuationReasonCodes.LoadUnknown, EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15), loadKnown: false).Reason);
    }

    [Fact]
    public void Admission_OldSnapshotOrderId_IgnoredOnlyForFailureEvacuation()
    {
        var snapshot = Snapshot(orderId: "ORD_OLD");
        Assert.False(EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15)).Admitted);
        Assert.True(EvacuationAdmission.Evaluate(snapshot, false, false, false, Now, TimeSpan.FromSeconds(15), ignoreSnapshotOrderId: true).Admitted);
        Assert.False(EvacuationAdmission.Evaluate(snapshot, hasActiveOrder: true, false, false, Now, TimeSpan.FromSeconds(15), ignoreSnapshotOrderId: true).Admitted);
    }

    [Fact]
    public void Quarantine_PendingEvacuation_HoldsBusiness_ConfirmsOnlyAfterArrival()
    {
        var quarantine = new RobotQuarantine();
        quarantine.MarkPendingEvacuation("98003", "wo-3-19", Now, TimeSpan.FromMinutes(5));

        Assert.True(quarantine.IsQuarantined("98003", Now));
        Assert.True(quarantine.IsPendingEvacuation("98003", Now));
        Assert.False(quarantine.IsHardQuarantined("98003", Now));
        Assert.False(quarantine.ClearIfMoved("98003", "P1"));

        Assert.True(quarantine.ConfirmPending("98003", "P1", Now.AddSeconds(60), TimeSpan.FromMinutes(5)));
        Assert.True(quarantine.IsHardQuarantined("98003", Now.AddSeconds(60)));
        Assert.False(quarantine.IsPendingEvacuation("98003", Now.AddSeconds(60)));
        Assert.False(quarantine.ClearIfMoved("98003", "P1"));
        Assert.True(quarantine.ClearIfMoved("98003", "P2"));
    }

    [Fact]
    public void Quarantine_PendingUncertainty_PromotesToHard()
    {
        var quarantine = new RobotQuarantine();
        quarantine.MarkPendingEvacuation("98003", "wo-3-19", Now, TimeSpan.FromMinutes(5));

        Assert.True(quarantine.PromotePendingToHard("98003", Now.AddSeconds(10), TimeSpan.FromMinutes(5)));
        Assert.True(quarantine.IsHardQuarantined("98003", Now.AddSeconds(10)));
        Assert.False(quarantine.PromotePendingToHard("98003", Now.AddSeconds(11), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task CheckTimeouts_ProgressTimeout_SafeRobotGoesToPendingEvacuation()
    {
        var observer = new EvacuationCycleObserver();
        var loads = new StubLoads();
        var (service, orders, time, states, _) = RobotOrderServiceTests.CreateWithTraffic(
            loads: loads,
            evacuationObserver: observer);
        var order = OrderTestData.Order(status: RobotOrderStatuses.Executing);
        orders.Orders[order.OrderId] = order;

        var start = OrderTestData.Snapshot(order.OrderId, driving: true, lastNodeId: "wa2", receivedAt: time.Now);
        states.Snapshots[OrderTestData.Serial] = start;
        await service.ApplyStateAsync(start, CancellationToken.None);

        time.Now = time.Now.AddSeconds(120);
        // Снимок уже не в движении и без ошибок: робота можно вести на стоянку.
        var stopped = start with { Driving = false, ReceivedAt = time.Now };
        states.Snapshots[OrderTestData.Serial] = stopped;

        var failed = await service.CheckTimeoutsAsync(CancellationToken.None);

        Assert.Equal(1, failed);
        Assert.True(service.Quarantine.IsPendingEvacuation(OrderTestData.Serial, time.Now));
        Assert.False(service.Quarantine.IsHardQuarantined(OrderTestData.Serial, time.Now));
        var failure = Assert.Single(observer.SnapshotFailures(time.Now, TimeSpan.FromMinutes(2)));
        Assert.True(failure.Safe);
    }

    [Fact]
    public async Task CheckTimeouts_ProgressTimeout_LoadedRobot_StaysHardQuarantineWithoutEvacuation()
    {
        var observer = new EvacuationCycleObserver();
        var loads = new StubLoads(OrderTestData.Serial);
        var (service, orders, time, states, _) = RobotOrderServiceTests.CreateWithTraffic(
            loads: loads,
            evacuationObserver: observer);
        var order = OrderTestData.Order(status: RobotOrderStatuses.Executing);
        orders.Orders[order.OrderId] = order;

        var start = OrderTestData.Snapshot(order.OrderId, driving: true, lastNodeId: "wa2", receivedAt: time.Now);
        states.Snapshots[OrderTestData.Serial] = start;
        await service.ApplyStateAsync(start, CancellationToken.None);

        time.Now = time.Now.AddSeconds(120);
        states.Snapshots[OrderTestData.Serial] = start with { Driving = false, ReceivedAt = time.Now };

        await service.CheckTimeoutsAsync(CancellationToken.None);

        Assert.True(service.Quarantine.IsHardQuarantined(OrderTestData.Serial, time.Now));
        Assert.False(service.Quarantine.IsPendingEvacuation(OrderTestData.Serial, time.Now));
        var failure = Assert.Single(observer.SnapshotFailures(time.Now, TimeSpan.FromMinutes(2)));
        Assert.False(failure.Safe);
    }

    private static DirectionalQueue CreateQueue()
    {
        var options = new RoutePlannerOptions();
        return new DirectionalQueue(new FixedOptions<RoutePlannerOptions>(options));
    }

    private static RobotSnapshot Snapshot(string? orderId = null) => new(
        "98003",
        "ONLINE",
        false,
        orderId,
        1,
        0,
        0,
        0,
        "801",
        80,
        [],
        [],
        Now,
        "2.1.0",
        "wo-3-19");

    private sealed class StubLoads(params string[] loaded) : IEvacuationLoadReader
    {
        public Task<IReadOnlySet<string>> GetLoadedRobotsAsync(DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(loaded, StringComparer.Ordinal));
    }
}
