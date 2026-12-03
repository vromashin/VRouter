using VR.RoutePlanner.Application.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Реестр ожиданий трафика: вход детектора блокировок.
/// </summary>
public sealed class TrafficWaitRegistryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Snapshot_RepeatedRefusal_KeepsStartAndRefreshesSeen()
    {
        var registry = new TrafficWaitRegistry();
        var resource = Guid.NewGuid();

        registry.NoteBlocked("98002", resource, null, Start);
        registry.NoteBlocked("98002", resource, "98001", Start.AddSeconds(10));

        var wait = Assert.Single(registry.Snapshot(Start.AddSeconds(10), TimeSpan.FromSeconds(30)));
        Assert.Equal(Start, wait.Since);
        Assert.Equal("98001", wait.OwnerRobotId);
        Assert.Equal(resource, wait.ResourceId);
    }

    [Fact]
    public void Snapshot_DropsStaleWaits()
    {
        var registry = new TrafficWaitRegistry();
        registry.NoteBlocked("98002", Guid.NewGuid(), "98001", Start);

        var fresh = registry.Snapshot(Start.AddSeconds(29), TimeSpan.FromSeconds(30));
        Assert.Single(fresh);

        var stale = registry.Snapshot(Start.AddSeconds(31), TimeSpan.FromSeconds(30));
        Assert.Empty(stale);
    }

    [Fact]
    public void Clear_RemovesWait()
    {
        var registry = new TrafficWaitRegistry();
        registry.NoteBlocked("98002", Guid.NewGuid(), "98001", Start);

        registry.Clear("98002");

        Assert.Empty(registry.Snapshot(Start, TimeSpan.FromSeconds(30)));
    }
}
