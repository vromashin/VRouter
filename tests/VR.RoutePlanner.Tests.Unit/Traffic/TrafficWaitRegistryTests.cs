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
    public async Task NoteBlocked_AcceptedReservation_KeepsWaitWhileRobotStuck()
    {
        var registry = new TrafficWaitRegistry();
        registry.NoteBlocked("98002", Guid.NewGuid(), "98001", Start, "wa62");

        // Робот стоит на том же узле: ожидание не снимается, иначе цикл не наберет возраст.
        registry.ClearUnlessStuck("98002", "wa62");

        var wait = Assert.Single(registry.Snapshot(Start.AddSeconds(1), TimeSpan.FromHours(1)));
        Assert.Equal("wa62", wait.NodeId);
    }

    [Fact]
    public void ClearUnlessStuck_RobotMoved_RemovesWait()
    {
        var registry = new TrafficWaitRegistry();
        registry.NoteBlocked("98002", Guid.NewGuid(), "98001", Start, "wa62");

        registry.ClearUnlessStuck("98002", "wa64");

        Assert.Empty(registry.Snapshot(Start.AddSeconds(1), TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Touch_SameNode_KeepsWaitAlive()
    {
        var registry = new TrafficWaitRegistry();
        registry.NoteBlocked("98002", Guid.NewGuid(), "98001", Start, "wa62");

        registry.Touch("98002", "wa62", Start.AddSeconds(20));

        // Подтверждение на том же узле продлевает ожидание.
        Assert.Single(registry.Snapshot(Start.AddSeconds(25), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Touch_RobotMoved_DoesNotRefresh()
    {
        var registry = new TrafficWaitRegistry();
        registry.NoteBlocked("98002", Guid.NewGuid(), "98001", Start, "wa62");

        registry.Touch("98002", "wa64", Start.AddSeconds(20));

        // Ушел с узла: запись не продлена и истекает по возрасту.
        Assert.Empty(registry.Snapshot(Start.AddSeconds(25), TimeSpan.FromSeconds(10)));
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
