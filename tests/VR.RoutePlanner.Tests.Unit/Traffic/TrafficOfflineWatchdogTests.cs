using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Сторож офлайна: молчащий робот сначала попадает в тревогу, затем теряет резервы.
/// Проверяется без базы: движок резервов и состояния роботов подменены.
/// </summary>
public sealed class TrafficOfflineWatchdogTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private const string Robot = "98002";

    [Fact]
    public async Task Sweep_AliveRobot_KeepsReservations()
    {
        var (watchdog, engine, states, time) = Create();
        await ReserveAsync(engine, time.Now);

        // Робот присылает состояние: момент последнего state свежий относительно проверки.
        time.Now = Start.AddSeconds(600);
        states.Snapshots[Robot] = Snapshot(time.Now);

        var result = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Empty(result.Alarmed);
        Assert.Empty(result.Released);
        Assert.Empty(engine.Releases);
        Assert.Single(engine.Rows);
    }

    [Fact]
    public async Task Sweep_StaleState_SilenceCountedFromLastSeen()
    {
        var (watchdog, engine, states, time) = Create();
        await ReserveAsync(engine, time.Now);

        // Последнее состояние было минуту назад: молчание считается от него, а не от первого тика.
        states.Snapshots[Robot] = Snapshot(Start);

        time.Now = Start.AddSeconds(65);
        var result = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Empty(result.Released);
        Assert.Equal([Robot], result.Alarmed);
    }

    [Fact]
    public async Task Sweep_SilentRobot_AlarmsAfterAlarmSeconds()
    {
        var (watchdog, engine, states, time) = Create();
        await ReserveAsync(engine, time.Now);
        _ = states;

        await watchdog.SweepAsync(CancellationToken.None);

        time.Now = Start.AddSeconds(59);
        var early = await watchdog.SweepAsync(CancellationToken.None);
        Assert.Empty(early.Alarmed);
        Assert.Empty(engine.Releases);

        time.Now = Start.AddSeconds(61);
        var alarmed = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Equal([Robot], alarmed.Alarmed);
        Assert.Empty(alarmed.Released);
        Assert.Empty(engine.Releases);
    }

    [Fact]
    public async Task Sweep_SilentRobot_ReportsAlarmOnlyOnce()
    {
        var (watchdog, engine, _, time) = Create();
        await ReserveAsync(engine, time.Now);

        await watchdog.SweepAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(61);
        await watchdog.SweepAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(90);
        var second = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Empty(second.Alarmed);
        Assert.Empty(engine.Releases);
    }

    [Fact]
    public async Task Sweep_SilentRobot_ReleasesReservationsAfterReleaseSeconds()
    {
        var (watchdog, engine, _, time) = Create();
        await ReserveAsync(engine, time.Now);

        await watchdog.SweepAsync(CancellationToken.None);

        time.Now = Start.AddSeconds(299);
        var early = await watchdog.SweepAsync(CancellationToken.None);
        Assert.Empty(early.Released);
        Assert.Single(engine.Rows);

        time.Now = Start.AddSeconds(301);
        var released = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Equal([Robot], released.Released);
        Assert.Equal([(Robot, ReservationReleaseReason.RobotOffline)], engine.Releases);
        Assert.Empty(engine.Rows);
    }

    [Fact]
    public async Task Sweep_RobotComesBack_StartsSilenceCountFromScratch()
    {
        var (watchdog, engine, states, time) = Create();
        await ReserveAsync(engine, time.Now);

        await watchdog.SweepAsync(CancellationToken.None);
        time.Now = Start.AddSeconds(61);
        await watchdog.SweepAsync(CancellationToken.None);

        // Робот вернулся: отсчет молчания снят, резервы остались.
        states.Snapshots[Robot] = Snapshot(time.Now);
        await watchdog.SweepAsync(CancellationToken.None);
        Assert.Single(engine.Rows);

        // Ушел снова: отсчет идет от последнего состояния, значит снимать резервы еще рано.
        states.Snapshots.Clear();
        time.Now = Start.AddSeconds(200);
        await watchdog.SweepAsync(CancellationToken.None);

        time.Now = Start.AddSeconds(300);
        var result = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Empty(result.Released);
        Assert.Single(engine.Rows);
    }

    [Fact]
    public async Task Sweep_NoReservations_DoesNothing()
    {
        var (watchdog, engine, _, time) = Create();
        time.Now = Start.AddSeconds(600);

        var result = await watchdog.SweepAsync(CancellationToken.None);

        Assert.Empty(result.Alarmed);
        Assert.Empty(result.Released);
        Assert.Empty(engine.Releases);
    }

    private static (TrafficOfflineWatchdog Watchdog, FakeReservationEngine Engine, FakeStateReader States, TestTimeProvider Time)
        Create()
    {
        var engine = new FakeReservationEngine();
        var states = new FakeStateReader();
        var time = new TestTimeProvider(Start);
        var options = Options.Create(new ReservationOptions
        {
            SilentAlarmSeconds = 60,
            SilentReleaseSeconds = 300,
            WatchdogSeconds = 30,
        });

        var watchdog = new TrafficOfflineWatchdog(
            engine,
            states,
            new TrafficMetrics(),
            options,
            time,
            NullLogger<TrafficOfflineWatchdog>.Instance);

        return (watchdog, engine, states, time);
    }

    private static Task ReserveAsync(FakeReservationEngine engine, DateTimeOffset now) =>
        engine.TryReserveAsync(
            new ReservationRequest(
                Robot,
                "TSK:ABCDEF",
                TrafficFixtures.MapVersionId,
                ReservationWindows.Build(
                    [new ReservationWindowSource(Guid.NewGuid(), now, now.AddSeconds(120))],
                    headwaySeconds: 0)),
            CancellationToken.None);

    private static RobotSnapshot Snapshot(DateTimeOffset receivedAt) =>
        new(
            Robot,
            "ONLINE",
            false,
            null,
            1,
            1,
            0,
            0,
            null,
            0,
            Array.Empty<string>(),
            Array.Empty<RobotNodeState>(),
            receivedAt,
            "2.1");
}
