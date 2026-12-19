using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Evacuation;

/// <summary>
/// Оркестрация эвакуации: цикл, выдача заказа, лимиты 3 попытки за 10 минут, пауза 30 секунд,
/// запрет повторной цели, эскалация, инструкции оператора и стоянка цели после прибытия.
/// </summary>
public sealed class EvacuationServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Tick_CycleFreeRobots_CreatesOneOrderAndClearsEdgesOfRobot()
    {
        using var fixture = Fixture.Create();
        fixture.ObserveCycle();

        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(1, result.CyclesFound);
        Assert.Equal(1, result.OrdersCreated);
        var request = Assert.Single(fixture.Gateway.Requests);
        Assert.Equal("A", request.RobotId);
        Assert.Equal("P1", request.TargetNodeId);
        Assert.StartsWith("EVAC_", request.OrderId, StringComparison.Ordinal);

        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Ordered, incident.Status);
        Assert.Equal("P1", incident.TargetNodeId);
        Assert.Equal(request.OrderId, incident.OrderId);
        Assert.Equal(1, incident.Attempts);
        Assert.Equal(1, fixture.Observer.Count);
        Assert.NotNull(incident.Participants);
        Assert.Contains("A", incident.Participants!, StringComparison.Ordinal);

        // Повторный тик без новых ребер цикла не создает второй заказ.
        var next = await fixture.Service.TickAsync(CancellationToken.None);
        Assert.Equal(0, next.CyclesFound);
        Assert.Single(fixture.Gateway.Requests);
    }

    [Fact]
    public async Task Tick_Failures_PauseThirtySecondsAndBanTarget()
    {
        using var fixture = Fixture.Create();
        fixture.Gateway.Result = EvacuationOrderOutcome.Failed(EvacuationReasonCodes.ReservationBlocked, "занят");
        fixture.ObserveCycle();

        await fixture.Service.TickAsync(CancellationToken.None);
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(1, incident.Attempts);
        Assert.Equal(EvacuationIncidentStatuses.Open, incident.Status);
        Assert.Equal(EvacuationReasonCodes.ReservationBlocked, incident.Reason);
        Assert.Equal(Start.AddSeconds(30), incident.PauseUntil);
        Assert.Contains("P1", incident.ForbiddenTargetSet());
        Assert.Equal("P1", fixture.Gateway.Requests[0].TargetNodeId);

        fixture.ObserveCycle();
        fixture.At(10);
        var paused = await fixture.Service.TickAsync(CancellationToken.None);
        Assert.Equal(1, paused.Paused);
        Assert.Single(fixture.Gateway.Requests);

        fixture.ObserveCycle();
        fixture.At(31);
        await fixture.Service.TickAsync(CancellationToken.None);
        Assert.Equal(2, fixture.Gateway.Requests.Count);
        Assert.Equal("P2", fixture.Gateway.Requests[1].TargetNodeId);
    }

    [Fact]
    public async Task Tick_CorridorQueue_PausesWithoutAttemptSpendOrEscalation()
    {
        using var fixture = Fixture.Create();
        fixture.Gateway.Result = EvacuationOrderOutcome.Failed(
            EvacuationReasonCodes.CorridorQueue,
            "corridor-queue: ресурс CORRIDOR:wa140, позиция 2");

        for (var tick = 0; tick < 4; tick++)
        {
            fixture.At(31 * tick);
            fixture.ObserveCycle();
            var result = await fixture.Service.TickAsync(CancellationToken.None);

            Assert.Equal(1, result.Paused);
            Assert.Equal(0, result.Escalated);
            Assert.Equal(0, result.OrdersCreated);
        }

        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Open, incident.Status);
        Assert.Equal(EvacuationReasonCodes.CorridorQueue, incident.Reason);
        Assert.Equal(0, incident.Attempts);
        Assert.Equal(Start.AddSeconds(31 * 3).AddSeconds(30), incident.PauseUntil);
        Assert.DoesNotContain("P1", incident.ForbiddenTargetSet());
        Assert.Equal(4, fixture.Gateway.Requests.Count);
    }

    [Fact]
    public async Task Tick_ThreeAttempts_EscalatesWithoutFourthCall()
    {
        using var fixture = Fixture.Create();
        fixture.Gateway.Result = EvacuationOrderOutcome.Failed(EvacuationReasonCodes.ReservationBlocked, "занят");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            fixture.At(31 * (attempt - 1));
            fixture.ObserveCycle();
            await fixture.Service.TickAsync(CancellationToken.None);
        }

        Assert.Equal(3, fixture.Gateway.Requests.Count);

        fixture.At(31 * 3);
        fixture.ObserveCycle();
        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(1, result.Escalated);
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Escalated, incident.Status);
        Assert.Equal(EvacuationReasonCodes.AttemptsExhausted, incident.Reason);
        Assert.Equal(3, fixture.Gateway.Requests.Count);
    }

    [Fact]
    public async Task Tick_WindowElapsed_ResetsAttempts()
    {
        using var fixture = Fixture.Create();
        fixture.Gateway.Result = EvacuationOrderOutcome.Failed(EvacuationReasonCodes.ReservationBlocked, "занят");

        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        fixture.At(31);
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        Assert.Equal(2, Assert.Single(fixture.Store.Incidents.Values).Attempts);

        fixture.At(640);
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);

        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(1, incident.Attempts);
        Assert.Equal(EvacuationIncidentStatuses.Open, incident.Status);
        Assert.Equal(3, fixture.Gateway.Requests.Count);
    }

    [Fact]
    public async Task Arrival_AtTarget_ConfirmsStateAndHoldsParking()
    {
        using var fixture = Fixture.Create();
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Ordered, incident.Status);

        fixture.At(20);
        fixture.States.Snapshots["A"] = Snapshot("A", "A0", 5.2, 0.1, orderId: incident.OrderId, receivedAt: fixture.Time.Now);
        fixture.ObserveCycle();
        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(1, result.Arrived);
        Assert.Equal("P1", fixture.Traffic.Holds["A"]);
        Assert.Equal(EvacuationIncidentStatuses.Arrived, incident.Status);
        Assert.Equal(fixture.Time.Now, incident.ArrivedAt);
        Assert.Equal(EvacuationReasonCodes.Arrived, incident.Reason);
    }

    [Fact]
    public async Task Arrival_HoldRefused_KeepsOrderedWithPause()
    {
        using var fixture = Fixture.Create();
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        var incident = Assert.Single(fixture.Store.Incidents.Values);

        fixture.At(20);
        fixture.States.Snapshots["A"] = Snapshot("A", "P1", 5, 0, orderId: incident.OrderId, receivedAt: fixture.Time.Now);
        fixture.Traffic.HoldResult = false;

        await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(EvacuationIncidentStatuses.Ordered, incident.Status);
        Assert.Equal(EvacuationReasonCodes.ReservationBlocked, incident.Reason);
        Assert.Equal(fixture.Time.Now.AddSeconds(30), incident.PauseUntil);
        Assert.Equal(1, fixture.Traffic.HoldCalls);
    }

    [Fact]
    public async Task Arrival_Timeout_KeepsReservationsPausesAndBansTarget()
    {
        using var fixture = Fixture.Create();
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        var incident = Assert.Single(fixture.Store.Incidents.Values);

        fixture.At(301);
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(EvacuationIncidentStatuses.Open, incident.Status);
        Assert.Equal(EvacuationReasonCodes.OrderNotAccepted, incident.Reason);
        Assert.DoesNotContain("A", fixture.Traffic.Releases);
        Assert.Contains("P1", incident.ForbiddenTargetSet());
        Assert.Equal(1, incident.Attempts);
    }

    [Fact]
    public async Task OperatorResolution_ResumeClearsPauseAndAttempts_ResolveCloses()
    {
        using var fixture = Fixture.Create();
        fixture.Gateway.Result = EvacuationOrderOutcome.Failed(EvacuationReasonCodes.ReservationBlocked, "занят");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            fixture.At(31 * attempt);
            fixture.ObserveCycle();
            await fixture.Service.TickAsync(CancellationToken.None);
        }

        fixture.At(100);
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Escalated, incident.Status);

        fixture.At(110);
        Assert.True(await fixture.Service.ApplyOperatorResolutionAsync(incident.IncidentKey, "RESUME", CancellationToken.None));
        Assert.Equal(EvacuationIncidentStatuses.Open, incident.Status);
        Assert.Equal(0, incident.Attempts);
        Assert.Null(incident.PauseUntil);

        fixture.Gateway.Result = EvacuationOrderOutcome.Ok();
        fixture.At(120);
        fixture.ObserveCycle();
        await fixture.Service.TickAsync(CancellationToken.None);
        Assert.Equal(4, fixture.Gateway.Requests.Count);

        var ordered = Assert.Single(fixture.Store.Incidents.Values);
        Assert.True(await fixture.Service.ApplyOperatorResolutionAsync(ordered.IncidentKey, "RESOLVE", CancellationToken.None));
        Assert.Equal(EvacuationIncidentStatuses.Resolved, ordered.Status);
    }

    [Fact]
    public async Task Tick_NoTarget_DiagnosticReasonConsumesAttemptAndPauses()
    {
        using var fixture = Fixture.Create();
        fixture.Probe.Result = EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.NoRoute, "нет пути");
        fixture.ObserveCycle();

        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(0, result.OrdersCreated);
        var incidents = fixture.Store.Incidents.Values.ToList();
        Assert.NotEmpty(incidents);
        foreach (var incident in incidents)
        {
            Assert.Equal(EvacuationReasonCodes.NoRoute, incident.Reason);
            Assert.Equal(1, incident.Attempts);
            Assert.Equal(Start.AddSeconds(30), incident.PauseUntil);
            Assert.Contains("P1", incident.ForbiddenTargetSet());
            Assert.Contains("P2", incident.ForbiddenTargetSet());
        }

        Assert.Empty(fixture.Gateway.Requests);
    }

    [Fact]
    public async Task Tick_FailurePending_OrdersEvacuationBeforeQuarantine_ConfirmsQuarantineOnArrival()
    {
        using var fixture = Fixture.Create();
        fixture.Quarantine.MarkPendingEvacuation("A", "A0", fixture.Time.Now, TimeSpan.FromMinutes(5));
        fixture.Observer.RecordFailure("A", "801", "A0", RobotOrderService.ReasonProgressTimeout, true, fixture.Time.Now);

        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(1, result.OrdersCreated);
        var request = Assert.Single(fixture.Gateway.Requests);
        Assert.Equal("A", request.RobotId);
        Assert.Equal("P1", request.TargetNodeId);
        Assert.StartsWith("EVAC_", request.OrderId, StringComparison.Ordinal);
        Assert.True(fixture.Quarantine.IsPendingEvacuation("A", fixture.Time.Now));
        Assert.False(fixture.Quarantine.IsHardQuarantined("A", fixture.Time.Now));
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.True(incident.IsFailureOrigin);
        Assert.Equal(EvacuationIncidentStatuses.Ordered, incident.Status);

        fixture.At(20);
        fixture.States.Snapshots["A"] = Snapshot("A", "P1", 5, 0, orderId: incident.OrderId, receivedAt: fixture.Time.Now);
        var arrived = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(1, arrived.Arrived);
        Assert.True(fixture.Quarantine.IsHardQuarantined("A", fixture.Time.Now));
        Assert.False(fixture.Quarantine.IsPendingEvacuation("A", fixture.Time.Now));
        Assert.Equal(EvacuationIncidentStatuses.Arrived, incident.Status);
    }

    [Fact]
    public async Task Tick_FailureUnsafe_EscalatesWithoutOrderAndKeepsHardQuarantine()
    {
        using var fixture = Fixture.Create();
        fixture.Quarantine.Mark("A", "A0", fixture.Time.Now, TimeSpan.FromMinutes(5));
        fixture.Observer.RecordFailure("A", "801", "A0", RobotOrderService.ReasonTrafficWaitTimeout, false, fixture.Time.Now);

        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(0, result.OrdersCreated);
        Assert.Equal(1, result.Escalated);
        Assert.Empty(fixture.Gateway.Requests);
        Assert.True(fixture.Quarantine.IsHardQuarantined("A", fixture.Time.Now));
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Escalated, incident.Status);
        Assert.True(incident.IsFailureOrigin);
    }

    [Fact]
    public async Task Tick_FailureLoadUnknown_DoesNotMoveRobot_EscalatesAndKeepsQuarantine()
    {
        using var fixture = Fixture.Create();
        fixture.Loads.Throw = true;
        fixture.Quarantine.MarkPendingEvacuation("A", "A0", fixture.Time.Now, TimeSpan.FromMinutes(5));
        fixture.Observer.RecordFailure("A", "801", "A0", RobotOrderService.ReasonProgressTimeout, true, fixture.Time.Now);

        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.Gateway.Requests);
        Assert.Equal(1, result.Escalated);
        Assert.True(fixture.Quarantine.IsHardQuarantined("A", fixture.Time.Now));
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationReasonCodes.LoadUnknown, incident.Reason);
    }

    [Fact]
    public async Task Tick_FailurePublishFailed_EscalatesAndConfirmsQuarantine()
    {
        using var fixture = Fixture.Create();
        fixture.Gateway.Result = EvacuationOrderOutcome.Failed(EvacuationReasonCodes.OrderRejected, "нет");
        fixture.Quarantine.MarkPendingEvacuation("A", "A0", fixture.Time.Now, TimeSpan.FromMinutes(5));
        fixture.Observer.RecordFailure("A", "801", "A0", RobotOrderService.ReasonProgressTimeout, true, fixture.Time.Now);

        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(1, result.Escalated);
        Assert.True(fixture.Quarantine.IsHardQuarantined("A", fixture.Time.Now));
        Assert.Equal(0, fixture.Observer.FailureCount);
        var incident = Assert.Single(fixture.Store.Incidents.Values);
        Assert.Equal(EvacuationIncidentStatuses.Escalated, incident.Status);
    }

    [Fact]
    public async Task Tick_FailureArrivalTimeout_EscalatesKeepsQuarantineAndDoesNotReleaseReservations()
    {
        using var fixture = Fixture.Create();
        fixture.Quarantine.MarkPendingEvacuation("A", "A0", fixture.Time.Now, TimeSpan.FromMinutes(5));
        fixture.Observer.RecordFailure("A", "801", "A0", RobotOrderService.ReasonProgressTimeout, true, fixture.Time.Now);
        await fixture.Service.TickAsync(CancellationToken.None);
        var incident = Assert.Single(fixture.Store.Incidents.Values);

        fixture.At(301);
        var result = await fixture.Service.TickAsync(CancellationToken.None);

        Assert.Equal(EvacuationIncidentStatuses.Escalated, incident.Status);
        Assert.Equal(EvacuationReasonCodes.OperatorRequired, incident.Reason);
        Assert.True(fixture.Quarantine.IsHardQuarantined("A", fixture.Time.Now));
        Assert.DoesNotContain("A", fixture.Traffic.Releases);
    }

    private static RobotSnapshot Snapshot(
        string serial,
        string nodeId,
        double x,
        double y,
        string? orderId = null,
        DateTimeOffset? receivedAt = null) => new(
        serial,
        "ONLINE",
        false,
        orderId,
        1,
        x,
        y,
        0,
        "801",
        80,
        [],
        [],
        receivedAt ?? Start,
        "2.1.0",
        nodeId);

    private sealed class Fixture : IDisposable
    {
        private Fixture()
        {
            Time = new TestTimeProvider(Start);
            Store = new FakeIncidentStore();
            Observer = new EvacuationCycleObserver();
            States = new FakeStateReader();
            States.Snapshots["A"] = Snapshot("A", "A0", 0, 0);
            States.Snapshots["B"] = Snapshot("B", "B0", 100, 0, receivedAt: Start.AddHours(-1));
            Orders = new FakeOrderRepository();
            Graphs = new FakeGraphs(Graph());
            Loads = new FakeLoads();
            Probe = new FakeProbe();
            Gateway = new FakeGateway();
            Traffic = new FakeTraffic();
            Quarantine = new RobotQuarantine();
            Lock = new RobotOperationLock();
            Service = new EvacuationService(
                Store,
                Observer,
                States,
                Orders,
                Graphs,
                Loads,
                Probe,
                Gateway,
                Traffic,
                Lock,
                Quarantine,
                new EvacuationMetrics(),
                Time,
                NullLogger<EvacuationService>.Instance);
        }

        public TestTimeProvider Time { get; }
        public FakeIncidentStore Store { get; }
        public EvacuationCycleObserver Observer { get; }
        public FakeStateReader States { get; }
        public FakeOrderRepository Orders { get; }
        public FakeGraphs Graphs { get; }
        public FakeLoads Loads { get; }
        public FakeProbe Probe { get; }
        public FakeGateway Gateway { get; }
        public FakeTraffic Traffic { get; }
        public RobotQuarantine Quarantine { get; }
        public RobotOperationLock Lock { get; }
        public EvacuationService Service { get; }

        public static Fixture Create() => new();

        public void At(double seconds)
        {
            Time.Now = Start.AddSeconds(seconds);
            if (States.Snapshots.TryGetValue("A", out var current))
            {
                States.Snapshots["A"] = current with { ReceivedAt = Time.Now };
            }
        }

        public void ObserveCycle()
        {
            var now = Time.GetUtcNow();
            Observer.RecordBlocked("A", "B", "801-node", "A0", now);
            Observer.RecordBlocked("B", "A", "801-node", "B0", now);
            Observer.Expire(now, TimeSpan.FromSeconds(120));
        }

        public void Dispose()
        {
        }

        private static WarehouseGraph Graph()
        {
            var mapKey = Guid.NewGuid();
            var nodes = new Dictionary<Guid, WarehouseNode>();
            void Add(string code, string type, double x, double y)
            {
                var id = Guid.NewGuid();
                nodes[id] = new WarehouseNode(id, code, mapKey, x, y, 0, null, null, type, null, null, true);
            }

            Add("A0", "WORKING", 0, 0);
            Add("B0", "WORKING", 100, 0);
            Add("P1", "PARKING", 5, 0);
            Add("P2", "PARKING", 50, 0);
            Add("P3", "PARKING", 110, 0);
            return new WarehouseGraph
            {
                MapKey = mapKey,
                MapId = "801",
                MapVersion = "1",
                GraphVersion = "1",
                Nodes = nodes,
            };
        }
    }

    private sealed class FakeIncidentStore : IEvacuationIncidentStore
    {
        public Dictionary<string, EvacuationIncident> Incidents { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<EvacuationIncident>> LoadActiveAsync(string mapId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EvacuationIncident>>(
                Incidents.Values.Where(item => item.MapId == mapId && !item.IsTerminal).ToList());

        public Task<IReadOnlyList<EvacuationIncident>> LoadAwaitingArrivalAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EvacuationIncident>>(
                Incidents.Values.Where(item => item.Status == EvacuationIncidentStatuses.Ordered).ToList());

        public Task<EvacuationIncident?> FindAsync(string incidentKey, CancellationToken ct) =>
            Task.FromResult(Incidents.GetValueOrDefault(incidentKey));

        public Task SaveAsync(EvacuationIncident incident, CancellationToken ct)
        {
            Incidents[incident.IncidentKey] = incident;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeGraphs(WarehouseGraph graph) : IWarehouseGraphRepository
    {
        public Task<WarehouseGraph> LoadAsync(string mapId, CancellationToken ct) => Task.FromResult(graph);

        public Task<string> GetGraphVersionAsync(string mapId, CancellationToken ct) => Task.FromResult(graph.GraphVersion);

        public Task InvalidateAsync(string mapId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeLoads : IEvacuationLoadReader
    {
        public HashSet<string> Loaded { get; } = new(StringComparer.Ordinal);

        public bool Throw { get; set; }

        public Task<IReadOnlySet<string>> GetLoadedRobotsAsync(DateTimeOffset now, CancellationToken ct) =>
            Throw
                ? throw new InvalidOperationException("legacy unavailable")
                : Task.FromResult<IReadOnlySet<string>>(Loaded);
    }

    private sealed class FakeProbe : IEvacuationRouteProbe
    {
        public EvacuationRouteProbeResult Result { get; set; } = EvacuationRouteProbeResult.Ok();

        public Task<EvacuationRouteProbeResult> ProbeAsync(EvacuationRouteProbeRequest request, CancellationToken ct) =>
            Task.FromResult(Result);
    }

    private sealed class FakeGateway : IEvacuationOrderGateway
    {
        public EvacuationOrderOutcome Result { get; set; } = EvacuationOrderOutcome.Ok();

        public List<EvacuationOrderRequest> Requests { get; } = [];

        public Task<EvacuationOrderOutcome> CreateAsync(EvacuationOrderRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeTraffic : ITrafficCoordinator
    {
        public bool HoldResult { get; set; } = true;

        public int HoldCalls { get; private set; }

        public Dictionary<string, string> Holds { get; } = new(StringComparer.Ordinal);

        public List<string> Releases { get; } = [];

        public Task<bool> HoldAsync(string serialNumber, string mapId, string nodeId, CancellationToken ct)
        {
            HoldCalls++;
            if (HoldResult)
            {
                Holds[serialNumber] = nodeId;
            }

            return Task.FromResult(HoldResult);
        }

        public Task<TrafficReservationResult> TryReserveForOrderAsync(
            RobotSnapshot snapshot,
            string? planJson,
            CancellationToken ct,
            RouteTimeline? timeline = null,
            TrafficTaskPriority? priority = null,
            string? fullPlanJson = null) => Task.FromResult(TrafficReservationResult.Accept());

        public Task<TrafficReservationResult> OnStateAsync(RobotSnapshot snapshot, string? planJson, CancellationToken ct) =>
            Task.FromResult(TrafficReservationResult.Accept());

        public Task<int> ReleaseAsync(string agvSerialNumber, CancellationToken ct)
        {
            Releases.Add(agvSerialNumber);
            return Task.FromResult(1);
        }

        public Task<int> SweepAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);
    }
}
