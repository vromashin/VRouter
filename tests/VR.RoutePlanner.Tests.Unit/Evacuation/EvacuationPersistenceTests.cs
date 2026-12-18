using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Traffic;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Evacuation;

/// <summary>
/// SQLite-тесты устойчивости: инцидент переживает пересоздание контекста и хранилища
/// (рестарт), заказ-эвакуация атомарно заменяет HOLD и свои резервы, при конфликте
/// транзакция откатывается и HOLD остается, история пишется в той же транзакции.
/// </summary>
public sealed class EvacuationPersistenceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private const string Robot = "98001";
    private const string OtherRobot = "98002";

    [Fact]
    public async Task IncidentStore_SaveAndReloadThroughNewContext_SurvivesRestart()
    {
        using var fixture = new Fixture();
        var incident = Incident("key-1");
        incident.Attempts = 2;
        incident.Status = EvacuationIncidentStatuses.Ordered;
        incident.OrderedAt = Start.AddSeconds(5);
        incident.TargetNodeId = "P1";
        incident.OperatorResolution = null;
        incident.ForbiddenTargets = "P0";
        await fixture.Store.SaveAsync(incident, CancellationToken.None);

        var restarted = new EvacuationIncidentStore(fixture.Factory);
        var loaded = await restarted.FindAsync("key-1", CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(EvacuationIncidentStatuses.Ordered, loaded!.Status);
        Assert.Equal(2, loaded.Attempts);
        Assert.Equal("P1", loaded.TargetNodeId);
        Assert.Equal("P0", loaded.ForbiddenTargets);
        Assert.Equal(Start.AddSeconds(5), loaded.OrderedAt);

        var awaiting = await restarted.LoadAwaitingArrivalAsync(CancellationToken.None);
        Assert.Single(awaiting);
        Assert.Equal("key-1", awaiting[0].IncidentKey);
    }

    [Fact]
    public async Task IncidentStore_SaveSameKeyTwice_UpdatesRowAndKeepsAttempts()
    {
        using var fixture = new Fixture();
        var incident = Incident("key-2");
        await fixture.Store.SaveAsync(incident, CancellationToken.None);

        incident.Attempts = 3;
        incident.Status = EvacuationIncidentStatuses.Escalated;
        incident.Reason = EvacuationReasonCodes.AttemptsExhausted;
        incident.UpdatedAt = Start.AddSeconds(90);
        await fixture.Store.SaveAsync(incident, CancellationToken.None);

        await using var context = fixture.Factory.CreateDbContext();
        var rows = await context.EvacuationIncidents.AsNoTracking().ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(3, row.Attempts);
        Assert.Equal(EvacuationIncidentStatuses.Escalated, row.Status);
        Assert.Equal(EvacuationReasonCodes.AttemptsExhausted, row.Reason);
    }

    [Fact]
    public async Task Reservation_EvacuationOrder_ReplacesHoldAtomicallyAndWritesHistory()
    {
        using var fixture = new Fixture();
        var holdResource = Guid.NewGuid();
        var routeResource = Guid.NewGuid();
        var mapVersion = Guid.NewGuid();

        var hold = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, TrafficHold.OrderId(Robot), mapVersion, [
                new ReservationWindow(holdResource, Start, Start.AddHours(1)),
            ]),
            CancellationToken.None);
        Assert.True(hold.Accepted);

        await fixture.AdvanceAsync(10);

        var evacuation = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, "EVAC_order1", mapVersion, [
                new ReservationWindow(routeResource, Start.AddSeconds(10), Start.AddMinutes(5)),
                new ReservationWindow(holdResource, Start.AddSeconds(10), Start.AddMinutes(5)),
            ]),
            CancellationToken.None);

        Assert.True(evacuation.Accepted);
        var rows = await fixture.ReadReservationsAsync();
        var holdRow = Assert.Single(rows, row => row.OrderId == TrafficHold.OrderId(Robot));
        Assert.Equal((short)ReservationStatus.Released, holdRow.Status);
        Assert.Equal(2, rows.Count(row => row.OrderId == "EVAC_order1" && row.Status == (short)ReservationStatus.Reserved));

        var history = await fixture.ReadHistoryAsync();
        Assert.Contains(history, row => row.Reason == "стоянка снята: робот получил заказ");
        Assert.Equal(3, history.Count(row => row.Reason == ReservationReasons.Reserved));
    }

    [Fact]
    public async Task Reservation_EvacuationConflict_RollsBackAndKeepsHold()
    {
        using var fixture = new Fixture();
        var holdResource = Guid.NewGuid();
        var routeResource = Guid.NewGuid();
        var neighbourResource = Guid.NewGuid();
        var mapVersion = Guid.NewGuid();

        await fixture.SeedConflictAsync(routeResource, neighbourResource);
        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, TrafficHold.OrderId(Robot), mapVersion, [
                new ReservationWindow(holdResource, Start, Start.AddHours(1)),
            ]),
            CancellationToken.None);
        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(OtherRobot, "ORD_OTHER", mapVersion, [
                new ReservationWindow(neighbourResource, Start, Start.AddMinutes(5)),
            ]),
            CancellationToken.None);

        await fixture.AdvanceAsync(10);
        var evacuation = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, "EVAC_conflict", mapVersion, [
                new ReservationWindow(routeResource, Start.AddSeconds(10), Start.AddMinutes(4)),
                new ReservationWindow(holdResource, Start.AddSeconds(10), Start.AddMinutes(4)),
            ]),
            CancellationToken.None);

        Assert.False(evacuation.Accepted);
        Assert.Equal(OtherRobot, evacuation.BlockedRobotId);
        Assert.Equal(neighbourResource, evacuation.BlockedResourceId);

        var rows = await fixture.ReadReservationsAsync();
        var holdRow = Assert.Single(rows, row => row.OrderId == TrafficHold.OrderId(Robot));
        Assert.Equal((short)ReservationStatus.Reserved, holdRow.Status);
        Assert.DoesNotContain(rows, row => row.OrderId == "EVAC_conflict");
        Assert.DoesNotContain(await fixture.ReadHistoryAsync(), row => row.Reason == "стоянка снята: робот получил заказ");
    }

    [Fact]
    public async Task Reservation_SameEvacuationOrder_SecondAttemptReplacesOwnWindows()
    {
        using var fixture = new Fixture();
        var firstTarget = Guid.NewGuid();
        var secondTarget = Guid.NewGuid();
        var mapVersion = Guid.NewGuid();

        var first = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, "EVAC_same", mapVersion, [
                new ReservationWindow(firstTarget, Start, Start.AddMinutes(5)),
            ]),
            CancellationToken.None);
        Assert.True(first.Accepted);

        await fixture.AdvanceAsync(15);
        var second = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, "EVAC_same", mapVersion, [
                new ReservationWindow(secondTarget, Start.AddSeconds(20), Start.AddMinutes(6)),
            ]),
            CancellationToken.None);

        Assert.True(second.Accepted);
        var rows = await fixture.ReadReservationsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal((short)ReservationStatus.Released, Assert.Single(rows, row => row.ResourceId == firstTarget).Status);
        Assert.Equal((short)ReservationStatus.Reserved, Assert.Single(rows, row => row.ResourceId == secondTarget).Status);
        Assert.Contains(
            await fixture.ReadHistoryAsync(),
            row => row.Reason == "резерв заменен новым расчетом заказа"
                && row.FromStatus == (short)ReservationStatus.Reserved
                && row.ToStatus == (short)ReservationStatus.Released);
    }

    [Fact]
    public async Task ActiveReservationSnapshot_IncludesOrderIdAndDistinguishesHold()
    {
        using var fixture = new Fixture();
        var holdResource = Guid.NewGuid();
        var orderResource = Guid.NewGuid();
        var mapVersion = Guid.NewGuid();

        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, TrafficHold.OrderId(Robot), mapVersion, [
                new ReservationWindow(holdResource, Start, Start.AddHours(1)),
            ]),
            CancellationToken.None);
        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(OtherRobot, "ORD_1", mapVersion, [
                new ReservationWindow(orderResource, Start, Start.AddHours(1)),
            ]),
            CancellationToken.None);

        var active = await fixture.Engine.GetAllActiveAsync(CancellationToken.None);

        Assert.Equal(2, active.Count);
        var hold = Assert.Single(active, item => item.RobotId == Robot);
        Assert.True(hold.IsHold);
        Assert.Equal(TrafficHold.OrderId(Robot), hold.OrderId);
        var order = Assert.Single(active, item => item.RobotId == OtherRobot);
        Assert.False(order.IsHold);
        Assert.Equal("ORD_1", order.OrderId);
    }

    private static EvacuationIncident Incident(string key) => new()
    {
        Id = Guid.NewGuid(),
        IncidentKey = key,
        MapId = "801",
        RobotId = Robot,
        CycleKey = Robot + "," + OtherRobot,
        Status = EvacuationIncidentStatuses.Open,
        WindowStartedAt = Start,
        CreatedAt = Start,
        UpdatedAt = Start,
    };

    private sealed class Fixture : IDisposable
    {
        private readonly TestTimeProvider _time = new(Start);

        public Fixture()
        {
            Factory = SqliteContextFactory.Create();
            var options = Options.Create(new ReservationOptions());
            Engine = new ReservationEngine(Factory, options, _time, new RecordingLogger<ReservationEngine>());
            Store = new EvacuationIncidentStore(Factory);
        }

        public SqliteContextFactory Factory { get; }
        public ReservationEngine Engine { get; }
        public EvacuationIncidentStore Store { get; }

        public Task AdvanceAsync(double seconds)
        {
            _time.Now = _time.Now.AddSeconds(seconds);
            return Task.CompletedTask;
        }

        public async Task<List<ReservationRecord>> ReadReservationsAsync()
        {
            await using var context = Factory.CreateDbContext();
            return await context.Reservations.AsNoTracking().ToListAsync();
        }

        public async Task<List<ReservationHistoryRecord>> ReadHistoryAsync()
        {
            await using var context = Factory.CreateDbContext();
            return await context.ReservationHistory.AsNoTracking().ToListAsync();
        }

        public async Task SeedConflictAsync(Guid first, Guid second)
        {
            await using var context = Factory.CreateDbContext();
            context.TrafficConflicts.Add(new TrafficConflictRecord
            {
                Id = Guid.NewGuid(),
                FirstResourceId = first,
                SecondResourceId = second,
                Kind = 1,
                CreatedAt = Start,
            });
            await context.SaveChangesAsync();
        }

        public void Dispose() => Factory.Dispose();
    }
}
