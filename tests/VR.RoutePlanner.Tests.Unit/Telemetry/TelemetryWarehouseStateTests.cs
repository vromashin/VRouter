using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Telemetry;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Счетчики склада для снимка телеметрии: активные роботы, занятые и зарезервированные ресурсы
/// карты и глубина очереди задач на подставных источниках.
/// </summary>
public sealed class TelemetryWarehouseStateTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid MapVersionId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static readonly Guid ResourceA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static readonly Guid ResourceB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    [Fact]
    public async Task СчетчикиБерутсяИзРоботовРезервовИОчереди()
    {
        var queue = new RobotTaskQueue(Options.Create(new TaskQueueOptions()), TimeProvider.System);
        queue.Enqueue(new RobotTaskQueueItem("task-1", RobotTaskSource.Wms, RobotTaskKind.MoveToNode, 0, Start));
        queue.Enqueue(new RobotTaskQueueItem("task-2", RobotTaskSource.Wms, RobotTaskKind.MoveToNode, 0, Start));

        var state = new TelemetryWarehouseState(
            new FakeRobots(3),
            new FakeReservations(
            [
                new ActiveReservation(ResourceA, "AGV-01", ReservationStatus.Occupied, Start, Start.AddSeconds(30)),
                // Второй резерв того же ресурса не удваивает показатель.
                new ActiveReservation(ResourceA, "AGV-02", ReservationStatus.Occupied, Start.AddSeconds(40), Start.AddSeconds(70)),
                new ActiveReservation(ResourceB, "AGV-03", ReservationStatus.Reserved, Start, Start.AddSeconds(30)),
            ]),
            queue);

        var counts = await state.GetAsync(
            new TelemetryWarehouseQuery(MapVersionId, [ResourceA, ResourceB], Start, Start.AddMinutes(1)),
            CancellationToken.None);

        Assert.Equal(3, counts.ActiveRobots);
        Assert.Equal(1, counts.OccupiedResources);
        Assert.Equal(1, counts.ReservedResources);
        Assert.Equal(2, counts.QueuedTasks);
    }

    [Fact]
    public async Task БезИсточниковСчетчикиНулевые()
    {
        var state = new TelemetryWarehouseState();

        var counts = await state.GetAsync(
            new TelemetryWarehouseQuery(MapVersionId, [], Start, Start.AddMinutes(1)),
            CancellationToken.None);

        Assert.Equal(TelemetryWarehouseCounts.Empty, counts);
    }

    [Fact]
    public async Task ПустойНаборРесурсовНеЧитаетРезервы()
    {
        var reservations = new FakeReservations([]);

        var state = new TelemetryWarehouseState(new FakeRobots(2), reservations, queue: null);

        var counts = await state.GetAsync(
            new TelemetryWarehouseQuery(MapVersionId, [], Start, Start.AddMinutes(1)),
            CancellationToken.None);

        Assert.Equal(2, counts.ActiveRobots);
        Assert.Equal(0, counts.OccupiedResources);
        Assert.Equal(0, counts.ReservedResources);
        Assert.Equal(0, counts.QueuedTasks);
        Assert.Equal(0, reservations.Calls);
    }

    /// <summary>Состояния роботов: отдает заданное число снимков.</summary>
    private sealed class FakeRobots : IRobotStateReader
    {
        private readonly IReadOnlyCollection<RobotSnapshot> _states;

        public FakeRobots(int count)
        {
            _states = Enumerable
                .Range(1, count)
                .Select(index => new RobotSnapshot(
                    $"AGV-0{index}",
                    ConnectionState: "ONLINE",
                    Driving: false,
                    OrderId: null,
                    OrderUpdateId: 0,
                    PositionX: 0,
                    PositionY: 0,
                    Theta: 0,
                    MapId: "801",
                    BatteryCharge: 80,
                    Errors: [],
                    NodeStates: [],
                    ReceivedAt: Start,
                    Version: "2.0.0"))
                .ToList();
        }

        public Task<RobotSnapshot?> GetLastKnownAsync(string serialNumber, CancellationToken ct) =>
            GetLatestAsync(serialNumber, ct);

        public Task<RobotSnapshot?> GetLatestAsync(string serialNumber, CancellationToken ct) =>
            Task.FromResult<RobotSnapshot?>(_states.FirstOrDefault(state => state.SerialNumber == serialNumber));

        public Task<IReadOnlyCollection<RobotSnapshot>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult(_states);

        public Task<IReadOnlyDictionary<string, DateTimeOffset>> GetLastSeenAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset>>(_states
                .ToDictionary(state => state.SerialNumber, state => state.ReceivedAt, StringComparer.Ordinal));
    }

    /// <summary>Резервы: отдает заданный список и считает обращения.</summary>
    private sealed class FakeReservations : IReservationEngine
    {
        private readonly IReadOnlyList<ActiveReservation> _active;

        public FakeReservations(IReadOnlyList<ActiveReservation> active)
        {
            _active = active;
        }

        public int Calls { get; private set; }

        public Task<IReadOnlyList<ActiveReservation>> GetActiveAsync(
            ActiveReservationQuery query,
            CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(_active);
        }

        public Task<IReadOnlyList<ActiveReservation>> GetAllActiveAsync(CancellationToken ct) =>
            Task.FromResult(_active);

        public Task<ReservationResult> TryReserveAsync(ReservationRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetActiveRobotIdsAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> MarkOccupiedAsync(string robotId, int lastNodeSequenceId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> ReleaseAsync(string robotId, ReservationReleaseReason reason, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> RefreshHoldsAsync(DateTimeOffset now, CancellationToken ct) =>

            Task.FromResult(0);


        public Task<int> SweepExpiredAsync(DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
