using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Разбор взаимных блокировок: цикл должен продержаться, уступает поздний участник,
/// робот внутри ребра автоматически не разбирается.
/// </summary>
public sealed class TrafficDeadlockWatchdogTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private const string First = "98001";
    private const string Second = "98002";

    [Fact]
    public async Task Check_NoCycles_DoesNothing()
    {
        var (watchdog, engine, _, time) = Create();

        // Резерв есть, но никто его не ждет: цикла нет.
        await engine.ReserveAsync(First, Guid.NewGuid(), TrafficResourceKind.EXCLUSIVE, time.Now);

        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Empty(result.Cycles);
        Assert.Empty(result.Failed);
        Assert.Empty(result.Escalated);
    }

    [Fact]
    public async Task Check_CycleYoungerThanPersist_IsOnlyObserved()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time);

        time.Now = Start.AddSeconds(5);
        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Single(result.Cycles);
        Assert.Empty(result.Failed);
        Assert.Empty(result.Escalated);
    }

    [Fact]
    public async Task Check_CycleWhereOneRobotHasWmsTaskInternalYieldsFirst()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time);

        // 98001 выполняет задачу WMS, 98002 возвращается на парковку внутренним заказом.
        // Несмотря на то что 98001 встал в ожидание позже, уступает внутренний заказ 98002.
        engine.Orders[First] = "TSK:ABCDEF";
        engine.Orders[Second] = "ORD_00330";
        time.Now = Start.AddSeconds(5);
        await watchdog.CheckAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(25);
        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Equal([Second], result.Failed);
        Assert.Equal([(Second, RobotOrderService.ReasonTrafficDeadlock)], engine.Failures);
    }

    [Fact]
    public async Task Check_BothWms_LaterWaiterYields()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time);

        engine.Orders[First] = "TSK:AAAA";
        engine.Orders[Second] = "TSK:BBBB";
        time.Now = Start.AddSeconds(5);
        await watchdog.CheckAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(25);
        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Equal([Second], result.Failed);
    }

    [Fact]
    public async Task Check_CyclePersisted_FailsYoungestWaiterOutsideEdge()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time);

        // Первый тик только замечает цикл.
        time.Now = Start.AddSeconds(5);
        Assert.Empty((await watchdog.CheckAsync(CancellationToken.None)).Failed);

        // Цикл держится дольше DeadlockPersistSeconds: уступает тот, кто встал в ожидание позже.
        time.Now = Start.AddSeconds(25);
        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Equal([Second], result.Failed);
        Assert.Equal([(Second, RobotOrderService.ReasonTrafficDeadlock)], engine.Failures);
        Assert.Empty(result.Escalated);
    }

    [Fact]
    public async Task Check_VictimInsideEdge_IsEscalatedWithoutFailing()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time, edgeHolder: Second);

        time.Now = Start.AddSeconds(5);
        await watchdog.CheckAsync(CancellationToken.None);

        time.Now = Start.AddSeconds(25);
        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Empty(result.Failed);
        Assert.Equal([Second], result.Escalated);
        Assert.Empty(engine.Failures);
    }

    [Fact]
    public async Task Check_EscalationReportedOnce()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time, edgeHolder: Second);

        time.Now = Start.AddSeconds(5);
        await watchdog.CheckAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(25);
        await watchdog.CheckAsync(CancellationToken.None);

        // Ожидания подтверждены снова: цикл тот же, тревога повторно не идет.
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        waits.NoteBlocked(First, second, Second, time.Now);
        waits.NoteBlocked(Second, first, First, time.Now);
        time.Now = Start.AddSeconds(45);
        var secondCheck = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Empty(secondCheck.Escalated);
        Assert.Empty(engine.Failures);
    }

    [Fact]
    public async Task Check_CycleGone_StartsCountFromScratchNextTime()
    {
        var (watchdog, engine, waits, time) = Create();
        await ArrangeCycleAsync(engine, waits, time);

        // Цикл распался: ожидания сняты, резервы освобождены.
        time.Now = Start.AddSeconds(10);
        waits.Clear(First);
        waits.Clear(Second);
        await watchdog.CheckAsync(CancellationToken.None);

        // Цикл собрался заново: прежний отсчет не должен его сразу разбирать.
        time.Now = Start.AddSeconds(20);
        await ArrangeCycleAsync(engine, waits, time);
        var result = await watchdog.CheckAsync(CancellationToken.None);

        Assert.Empty(result.Failed);
        Assert.Empty(engine.Failures);
    }

    /// <summary>
    /// Собирает цикл: 98001 держит ресурс A и ждет B, 98002 держит B и ждет A.
    /// Уступающий (позже вставший в ожидание) - 98002.
    /// </summary>
    private static async Task ArrangeCycleAsync(
        FakeDeadlockEngine engine,
        TrafficWaitRegistry waits,
        TestTimeProvider time,
        string? edgeHolder = null)
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await engine.ReserveAsync(First, first, TrafficResourceKind.EXCLUSIVE, time.Now);
        await engine.ReserveAsync(Second, second, TrafficResourceKind.EXCLUSIVE, time.Now);

        if (string.Equals(edgeHolder, Second, StringComparison.Ordinal))
        {
            await engine.ReserveAsync(Second, Guid.NewGuid(), TrafficResourceKind.PARALLEL, time.Now);
        }

        waits.NoteBlocked(First, second, null, time.Now);
        waits.NoteBlocked(Second, first, null, time.Now.AddSeconds(1));
    }

    private static (TrafficDeadlockWatchdog Watchdog, FakeDeadlockEngine Engine, TrafficWaitRegistry Waits, TestTimeProvider Time)
        Create()
    {
        var engine = new FakeDeadlockEngine();
        var waits = new TrafficWaitRegistry();
        var time = new TestTimeProvider(Start);
        var options = Options.Create(new ReservationOptions
        {
            DeadlockCheckSeconds = 5,
            DeadlockPersistSeconds = 20,
            WaitStaleSeconds = 30,
        });

        var watchdog = new TrafficDeadlockWatchdog(
            engine,
            waits,
            new FakeOrderFailure(engine),
            new TrafficMetrics(),
            options,
            time,
            NullLogger<TrafficDeadlockWatchdog>.Instance);

        return (watchdog, engine, waits, time);
    }

    /// <summary>Движок резервов для разбора блокировок: активные резервы и провал заказов.</summary>
    private sealed class FakeDeadlockEngine : IReservationEngine
    {
        private readonly List<ActiveReservation> _active = [];

        public List<(string Robot, string Reason)> Failures { get; } = [];

        /// <summary>Активный заказ по роботу: префикс задает приоритет выхода.</summary>
        public Dictionary<string, string> Orders { get; } = new(StringComparer.Ordinal);

        public void ClearFailures() => Failures.Clear();

        public Task ReserveAsync(string robot, Guid resource, TrafficResourceKind kind, DateTimeOffset at)
        {
            _active.Add(new ActiveReservation(
                resource,
                robot,
                ReservationStatus.Reserved,
                at,
                at.AddMinutes(5),
                kind));

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ActiveReservation>> GetAllActiveAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ActiveReservation>>(_active);

        public Task<ReservationResult> TryReserveAsync(ReservationRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ActiveReservation>> GetActiveAsync(ActiveReservationQuery query, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetActiveRobotIdsAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> MarkOccupiedAsync(string robotId, int lastNodeSequenceId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> ReleaseAsync(string robotId, ReservationReleaseReason reason, CancellationToken ct) =>
            Task.FromResult(_active.RemoveAll(row => string.Equals(row.RobotId, robotId, StringComparison.Ordinal)));

        public Task<int> RefreshHoldsAsync(DateTimeOffset now, CancellationToken ct) =>

            Task.FromResult(0);


        public Task<int> SweepExpiredAsync(DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>Провал заказа: фиксирует вызов и снимает резервы робота, как настоящий сервис.</summary>
    private sealed class FakeOrderFailure : IRobotOrderFailure
    {
        private readonly FakeDeadlockEngine _engine;

        public FakeOrderFailure(FakeDeadlockEngine engine) => _engine = engine;

        public Task<string?> GetActiveOrderIdAsync(string serialNumber, CancellationToken ct) =>
            Task.FromResult<string?>(
                _engine.Orders.TryGetValue(serialNumber, out var orderId) ? orderId : null);

        public async Task<bool> FailOrderAsync(string serialNumber, string reason, CancellationToken ct)
        {
            _engine.Failures.Add((serialNumber, reason));
            await _engine.ReleaseAsync(serialNumber, ReservationReleaseReason.Completed, ct);
            return true;
        }
    }
}
