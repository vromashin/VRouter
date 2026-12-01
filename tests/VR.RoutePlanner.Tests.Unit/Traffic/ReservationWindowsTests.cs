using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Расчет окон резерва: запас до/после окна и порядок сортировки.
/// </summary>
public sealed class ReservationWindowsTests
{
    private static readonly DateTimeOffset Arrival = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Build_AppliesHeadwayToArrivalAndDeparture()
    {
        var resourceId = Guid.NewGuid();

        var windows = ReservationWindows.Build(
            [new ReservationWindowSource(resourceId, Arrival, Arrival.AddSeconds(30))],
            headwaySeconds: 2);

        var window = Assert.Single(windows);
        Assert.Equal(resourceId, window.ResourceId);
        Assert.Equal(Arrival.AddSeconds(-2), window.StartTime);
        Assert.Equal(Arrival.AddSeconds(32), window.EndTime);
    }

    [Fact]
    public void Build_WithoutHeadway_KeepsArrivalAndDeparture()
    {
        var resourceId = Guid.NewGuid();

        var window = Assert.Single(ReservationWindows.Build(
            [new ReservationWindowSource(resourceId, Arrival, Arrival.AddSeconds(5))],
            headwaySeconds: 0));

        Assert.Equal(Arrival, window.StartTime);
        Assert.Equal(Arrival.AddSeconds(5), window.EndTime);
    }

    [Fact]
    public void Build_SortsWindowsByResourceId()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var windows = ReservationWindows.Build(
            [
                new ReservationWindowSource(ids[2], Arrival, Arrival.AddSeconds(10)),
                new ReservationWindowSource(ids[0], Arrival, Arrival.AddSeconds(10)),
                new ReservationWindowSource(ids[1], Arrival, Arrival.AddSeconds(10)),
            ],
            headwaySeconds: 2);

        var expected = ids.OrderBy(id => id).ToList();
        Assert.Equal(expected, windows.Select(window => window.ResourceId).ToList());
    }

    [Fact]
    public void Build_Throws_WhenWindowIsEmpty()
    {
        Assert.Throws<ArgumentException>(() => ReservationWindows.Build(
            [new ReservationWindowSource(Guid.NewGuid(), Arrival, Arrival)],
            headwaySeconds: 0));
    }

    [Fact]
    public void Build_Throws_WhenResourceIsMissing()
    {
        Assert.Throws<ArgumentException>(() => ReservationWindows.Build(
            [new ReservationWindowSource(Guid.Empty, Arrival, Arrival.AddSeconds(10))],
            headwaySeconds: 2));
    }

    [Fact]
    public void Overlaps_IgnoresTouchingIntervals()
    {
        var window = new ReservationWindow(Guid.NewGuid(), Arrival, Arrival.AddSeconds(10));

        Assert.True(window.Overlaps(Arrival.AddSeconds(5), Arrival.AddSeconds(15)));
        Assert.False(window.Overlaps(Arrival.AddSeconds(-10), Arrival));
        Assert.False(window.Overlaps(Arrival.AddSeconds(10), Arrival.AddSeconds(20)));
    }
}
