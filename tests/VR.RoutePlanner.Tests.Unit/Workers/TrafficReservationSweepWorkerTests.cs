using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Traffic;
using VR.RoutePlanner.Workers;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Workers;

/// <summary>
/// Свип резервов по расписанию: период берется из <c>Routing:Reservation:SweepSeconds</c>,
/// момент времени для движка — текущий момент источника времени.
/// </summary>
public sealed class TrafficReservationSweepWorkerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Interval_ComesFromSweepSeconds()
    {
        var worker = Create(new FakeReservationEngine(), new TestTimeProvider(Start), sweepSeconds: 45);

        Assert.Equal(TimeSpan.FromSeconds(45), worker.Interval);
    }

    [Fact]
    public async Task SweepOnce_PassesCurrentTimeToEngine()
    {
        var engine = new FakeReservationEngine();
        var time = new TestTimeProvider(Start);
        var worker = Create(engine, time, sweepSeconds: 30);

        await worker.SweepOnceAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(30);
        await worker.SweepOnceAsync(CancellationToken.None);

        Assert.Equal([Start, Start.AddSeconds(30)], engine.Sweeps);
    }

    [Fact]
    public async Task SweepOnce_ExpiresReservationsOlderThanNow()
    {
        var engine = new FakeReservationEngine();
        var time = new TestTimeProvider(Start);
        var worker = Create(engine, time, sweepSeconds: 30);

        var resourceId = Guid.NewGuid();
        await engine.TryReserveAsync(
            new ReservationRequest(
                "98001",
                "ORD_04331",
                TrafficFixtures.MapVersionId,
                ReservationWindows.Build(
                    [new ReservationWindowSource(resourceId, Start, Start.AddSeconds(10))],
                    headwaySeconds: 0)),
            CancellationToken.None);

        time.Now = Start.AddSeconds(11);
        var expired = await worker.SweepOnceAsync(CancellationToken.None);

        Assert.Equal(1, expired);
        Assert.Empty(engine.Rows);
    }

    private static TrafficReservationSweepWorker Create(
        FakeReservationEngine engine,
        TestTimeProvider time,
        double sweepSeconds) =>
        new(
            engine,
            new FixedOptions<ReservationOptions>(new ReservationOptions { SweepSeconds = sweepSeconds }),
            time,
            NullLogger<TrafficReservationSweepWorker>.Instance);
}
