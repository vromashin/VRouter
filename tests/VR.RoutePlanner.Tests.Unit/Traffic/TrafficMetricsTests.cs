using VR.RoutePlanner.Application.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Метрики трафика: отказы по причинам, ожидания и предел <c>MaxWaitSeconds</c>,
/// разбор блокировок и работа сторожа офлайна. Окно обнуляется при сборе.
/// </summary>
public sealed class TrafficMetricsTests
{
    [Fact]
    public void Collect_EmptyWindow_NoActivity()
    {
        var metrics = new TrafficMetrics();

        var snapshot = metrics.Collect();

        Assert.False(snapshot.HasActivity);
        Assert.Equal(0, snapshot.Refused);
        Assert.Equal(0, snapshot.MaxWaitSeconds);
    }

    [Fact]
    public void Collect_CountsRefusalsByReason()
    {
        var metrics = new TrafficMetrics();
        metrics.Refused(TrafficReservationResult.ReasonBlocked);
        metrics.Refused(TrafficReservationResult.ReasonBlocked);
        metrics.Refused(TrafficReservationResult.ReasonDirectionQueue);
        metrics.Refused(TrafficReservationResult.ReasonNoResource);
        metrics.Reserved();

        var snapshot = metrics.Collect();

        Assert.Equal(4, snapshot.Refused);
        Assert.Equal(2, snapshot.RefusedBlocked);
        Assert.Equal(1, snapshot.RefusedQueue);
        Assert.Equal(1, snapshot.RefusedNoResource);
        Assert.Equal(1, snapshot.Reserved);
        Assert.True(snapshot.HasActivity);
    }

    [Fact]
    public void Collect_KeepsMaxWaitAndCountsStarved()
    {
        var metrics = new TrafficMetrics();
        metrics.WaitFinished(waitSeconds: 12, starved: false);
        metrics.WaitFinished(waitSeconds: 130, starved: true);
        metrics.WaitFinished(waitSeconds: 40, starved: false);

        var snapshot = metrics.Collect();

        Assert.Equal(3, snapshot.Waits);
        Assert.Equal(130, snapshot.MaxWaitSeconds);
        Assert.Equal(1, snapshot.StarvedWaits);
    }

    [Fact]
    public void Collect_SecondWindowStartsFromScratch()
    {
        var metrics = new TrafficMetrics();
        metrics.WaitFinished(waitSeconds: 130, starved: true);
        metrics.Deadlock(escalated: false);

        var first = metrics.Collect();
        var second = metrics.Collect();

        Assert.Equal(130, first.MaxWaitSeconds);
        Assert.Equal(1, first.Deadlocks);
        Assert.False(second.HasActivity);
        Assert.Equal(0, second.MaxWaitSeconds);
        Assert.Equal(0, second.Deadlocks);
    }

    [Fact]
    public void DeadlockAndOffline_CountedSeparately()
    {
        var metrics = new TrafficMetrics();
        metrics.Deadlock(escalated: false);
        metrics.Deadlock(escalated: true);
        metrics.Deadlock(escalated: true);
        metrics.Offline(alarm: true);
        metrics.Offline(alarm: false);

        var snapshot = metrics.Collect();

        Assert.Equal(1, snapshot.Deadlocks);
        Assert.Equal(2, snapshot.DeadlockEscalated);
        Assert.Equal(1, snapshot.OfflineAlarmed);
        Assert.Equal(1, snapshot.OfflineReleased);
    }
}
