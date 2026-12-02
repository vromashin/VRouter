using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Наполнение телеметрии из потока заказа: плановые и фактические показатели, участки,
/// альтернативы, снимок склада и поведение при выключенном или падающем писателе.
/// </summary>
public sealed class OrderTelemetryRecorderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private const string OrderId = "ORD_00042";

    private const string RobotId = "AGV-01";

    [Fact]
    public void ПлановыеПоказателиЗаказаИУчастковПопадаютВТелеметрию()
    {
        var sink = new CapturingSink();
        var recorder = Recorder(sink);

        recorder.RecordOrderPlanned(Plan(segments: 2, alternatives: []));

        var order = Assert.Single(sink.Orders);
        Assert.Equal(OrderId, order.OrderId);
        Assert.Equal(RobotId, order.RobotId);
        Assert.Equal(120, order.PlannedDistanceMeters);
        Assert.Equal(60, order.PlannedDurationSeconds);
        Assert.Equal(4, order.PlannedWaitingSeconds);
        Assert.Equal(17, order.CalculationTimeMs);
        Assert.Equal(Start, order.CreatedAt);
        Assert.Equal("Planned", order.Status);
        Assert.Null(order.ActualDurationSeconds);

        Assert.Equal(2, sink.Segments.Count);
        var first = sink.Segments[0];
        Assert.Equal(1, first.Sequence);
        Assert.Equal(Start, first.PlannedStart);
        Assert.Equal(Start.AddSeconds(30), first.PlannedEnd);
        Assert.Equal(6, first.ResourceCount);
        Assert.Equal("Planned", first.Status);
        Assert.Equal(0, first.WaitSeconds);
    }

    [Fact]
    public void ПриЗавершенииДописываютсяФактическиеПоказателиИСтатус()
    {
        var sink = new CapturingSink();
        var recorder = Recorder(sink);
        var planned = recorder.RecordOrderPlanned(Plan(segments: 2, alternatives: []));
        Assert.True(planned);

        var order = Order(RobotOrderStatuses.Executing, completedAt: null);

        // Робот ехал 10 секунд и проехал 5 метров, затем стоял 5 секунд без движения.
        recorder.ObserveOrderState(order, State(Start, driving: true, x: 0, y: 0));
        recorder.ObserveOrderState(order, State(Start.AddSeconds(10), driving: false, x: 3, y: 4));
        recorder.ObserveOrderState(order, State(Start.AddSeconds(15), driving: false, x: 3, y: 4));

        var finished = order with
        {
            Status = RobotOrderStatuses.Completed,
            CompletedAt = Start.AddSeconds(20),
            OrderUpdateId = 2,
        };

        Assert.True(recorder.RecordOrderFinished(finished));

        Assert.Equal(2, sink.Orders.Count);
        var last = sink.Orders[^1];
        Assert.Equal(sink.Orders[0].Id, last.Id);
        Assert.Equal(RobotOrderStatuses.Completed, last.Status);
        Assert.Equal(20d, last.ActualDurationSeconds!.Value, 3);
        Assert.Equal(5d, last.ActualWaitingSeconds!.Value, 3);
        Assert.Equal(5d, last.ActualDistanceMeters!.Value, 3);
        Assert.Equal(1, last.Stops!.Value);
        Assert.Equal(2, last.Replans);
        Assert.Equal(finished.CompletedAt, last.CompletedAt);

        // Участки обновляются тем же ключом: второго комплекта строк не появляется.
        Assert.Equal(4, sink.Segments.Count);
        Assert.All(sink.Segments.Skip(2), segment => Assert.Equal(RobotOrderStatuses.Completed, segment.Status));
        Assert.Equal(sink.Segments[0].Id, sink.Segments[2].Id);
    }

    [Fact]
    public void АльтернативыОграниченыПределомИВыбраннаяПомечена()
    {
        var sink = new CapturingSink();
        var recorder = Recorder(sink, limit: 3);

        var alternatives = Enumerable
            .Range(0, 5)
            .Select(index => new RouteVariantOption(
                DistanceMeters: 100 + index,
                DurationSeconds: 50 + index,
                WaitingSeconds: index,
                Score: 0,
                Chosen: index == 0,
                Reason: index == 0 ? "Planned" : "DETOUR_TOO_EXPENSIVE"))
            .ToList();

        recorder.RecordOrderPlanned(Plan(segments: 1, alternatives: alternatives));

        Assert.Equal(3, sink.Alternatives.Count);
        Assert.Equal(new[] { 1, 2, 3 }, sink.Alternatives.Select(record => (int)record.Rank).ToArray());
        Assert.True(sink.Alternatives[0].Chosen);
        Assert.All(sink.Alternatives.Skip(1), record => Assert.False(record.Chosen));
        Assert.Equal("DETOUR_TOO_EXPENSIVE", sink.Alternatives[1].Reason);
    }

    [Fact]
    public void СнимокСкладаПишетсяНаРасчетМаршрута()
    {
        var sink = new CapturingSink();
        var recorder = Recorder(sink);

        Assert.True(recorder.RecordSnapshot(new OrderTelemetrySnapshot(
            OrderId,
            RobotId,
            Start,
            ActiveRobots: 4,
            OccupiedResources: 0,
            ReservedResources: 0,
            QueuedTasks: 0,
            NarrowSections: 0,
            OppositeFlows: 0,
            TaskRate: 0)));

        var snapshot = Assert.Single(sink.Snapshots);
        Assert.Equal(OrderId, snapshot.OrderId);
        Assert.Equal(RobotId, snapshot.RobotId);
        Assert.Equal(Start, snapshot.TakenAt);
        Assert.Equal(4, snapshot.ActiveRobots);
        Assert.Equal(0, snapshot.OppositeFlows);
    }

    [Fact]
    public void ОшибкаПисателяНеПробрасываетсяВПотокЗаказа()
    {
        var sink = new CapturingSink { Threads = true };
        var recorder = Recorder(sink);

        var accepted = recorder.RecordOrderPlanned(Plan(segments: 1, alternatives: []));

        Assert.False(accepted);
        Assert.False(recorder.RecordSnapshot(new OrderTelemetrySnapshot(
            OrderId, RobotId, Start, 0, 0, 0, 0, 0, 0, 0)));
        Assert.False(recorder.RecordOrderFinished(Order(RobotOrderStatuses.Completed, Start)));
    }

    [Fact]
    public void ЗаглушкаВыключеннойТелеметрииОшибокНеДает()
    {
        var recorder = OrderTelemetryRecorder.Disabled;

        Assert.False(recorder.RecordOrderPlanned(Plan(segments: 1, alternatives: [])));
        Assert.False(recorder.RecordSnapshot(new OrderTelemetrySnapshot(
            OrderId, RobotId, Start, 0, 0, 0, 0, 0, 0, 0)));
        recorder.ObserveOrderState(Order(RobotOrderStatuses.Executing, completedAt: null), State(Start, true, 0, 0));
        Assert.False(recorder.RecordOrderFinished(Order(RobotOrderStatuses.Completed, Start)));
    }

    private static OrderTelemetryRecorder Recorder(CapturingSink sink, int limit = 3) =>
        new(
            sink,
            Options.Create(new TelemetryOptions { AlternativesLimit = limit }),
            TimeProvider.System);

    private static OrderTelemetryPlan Plan(int segments, IReadOnlyList<RouteVariantOption> alternatives) =>
        new(
            OrderId,
            TaskId: null,
            RobotId,
            MapVersionId: Guid.Parse("11111111-2222-3333-4444-555555555555"),
            StartNodeId: "wa152",
            TargetNodeId: "wa167",
            PlannedDistanceMeters: 120,
            PlannedDurationSeconds: 60,
            PlannedWaitingSeconds: 4,
            CalculationTimeMs: 17,
            CreatedAt: Start,
            Segments: Enumerable.Range(1, segments)
                .Select(sequence => new OrderTelemetrySegment(
                    sequence,
                    FirstNodeSequenceId: (sequence - 1) * 5,
                    LastNodeSequenceId: sequence * 5,
                    PlannedStart: Start.AddSeconds((sequence - 1) * 30),
                    PlannedEnd: Start.AddSeconds(sequence * 30),
                    ResourceCount: 6,
                    PlannedWaitingSeconds: 0))
                .ToList(),
            Alternatives: alternatives);

    private static RobotOrder Order(string status, DateTimeOffset? completedAt) =>
        new(
            OrderId,
            RobotId,
            OrderUpdateId: 1,
            status,
            PlanJson: "{}",
            ReleasedNodeCount: 10,
            TargetNodeId: "wa167",
            ApproachNodeId: null,
            CreatedAt: Start,
            SentAt: Start,
            AcceptedAt: Start.AddSeconds(1),
            CompletedAt: completedAt,
            FailureReason: null,
            Nodes: []);

    private static RobotSnapshot State(DateTimeOffset at, bool driving, double x, double y) =>
        new(
            RobotId,
            ConnectionState: "ONLINE",
            driving,
            OrderId,
            OrderUpdateId: 1,
            PositionX: x,
            PositionY: y,
            Theta: 0,
            MapId: "801",
            BatteryCharge: 80,
            Errors: [],
            NodeStates: [],
            ReceivedAt: at,
            Version: "2.0.0");

    /// <summary>Писатель в памяти: складывает записи по видам и умеет падать по требованию.</summary>
    private sealed class CapturingSink : ITelemetrySink
    {
        public List<TelemetryOrderRecord> Orders { get; } = [];

        public List<TelemetrySegmentRecord> Segments { get; } = [];

        public List<TelemetryAlternativeRecord> Alternatives { get; } = [];

        public List<TelemetrySnapshotRecord> Snapshots { get; } = [];

        public List<TelemetryScenarioRecord> Scenarios { get; } = [];

        public bool Threads { get; init; }

        public bool EnqueueOrder(TelemetryOrderRecord record)
        {
            Fail();
            Orders.Add(record);
            return true;
        }

        public bool EnqueueSegment(TelemetrySegmentRecord record)
        {
            Fail();
            Segments.Add(record);
            return true;
        }

        public bool EnqueueAlternative(TelemetryAlternativeRecord record)
        {
            Fail();
            Alternatives.Add(record);
            return true;
        }

        public bool EnqueueSnapshot(TelemetrySnapshotRecord record)
        {
            Fail();
            Snapshots.Add(record);
            return true;
        }

        public bool EnqueueScenario(TelemetryScenarioRecord record)
        {
            Fail();
            Scenarios.Add(record);
            return true;
        }

        private void Fail()
        {
            if (Threads)
            {
                throw new InvalidOperationException("vrp_telemetry недоступна");
            }
        }
    }
}
