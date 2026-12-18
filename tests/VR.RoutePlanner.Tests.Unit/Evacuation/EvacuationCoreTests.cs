using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Evacuation;

/// <summary>
/// Чистые правила эвакуации: граф CAPACITY_BLOCKED и SCC, живой наблюдатель ребер,
/// допуск робота, выбор цели PARKING с диагностикой и проверкой маршрута.
/// </summary>
public sealed class EvacuationCoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FindCycles_TwoRobots_ReturnsCycleSorted()
    {
        var edges = new[]
        {
            Edge("B", "A", Now),
            Edge("A", "B", Now),
            Edge("C", "A", Now),
        };

        var cycles = EvacuationCycleDetector.FindCycles(edges);

        var cycle = Assert.Single(cycles);
        Assert.Equal(new[] { "A", "B" }, cycle.Robots);
        Assert.Equal(2, cycle.Edges.Count);
        Assert.Equal("A,B", cycle.Key);
    }

    [Fact]
    public void FindCycles_ThreeRobots_OneComponentWithAllEdges()
    {
        var edges = new[]
        {
            Edge("1", "2", Now),
            Edge("2", "3", Now),
            Edge("3", "1", Now),
            Edge("3", "4", Now),
        };

        var cycle = Assert.Single(EvacuationCycleDetector.FindCycles(edges));

        Assert.Equal(new[] { "1", "2", "3" }, cycle.Robots);
        Assert.Equal(3, cycle.Edges.Count);
    }

    [Fact]
    public void FindCycles_ChainAndSelfLoop_NoCycle()
    {
        var edges = new[]
        {
            Edge("A", "B", Now),
            Edge("B", "C", Now),
            Edge("C", "C", Now),
        };

        Assert.Empty(EvacuationCycleDetector.FindCycles(edges));
    }

    [Fact]
    public void LiveEdges_DropsStaleAndDuplicates()
    {
        var edges = new[]
        {
            Edge("A", "B", Now.AddSeconds(-200)),
            Edge("A", "B", Now.AddSeconds(-10)),
            Edge("A", "B", Now.AddSeconds(-5)),
            Edge("B", "C", Now),
        };

        var live = EvacuationCycleDetector.LiveEdges(edges, Now, TimeSpan.FromSeconds(120));

        Assert.Equal(2, live.Count);
        Assert.Equal("A", live[0].FromRobotId);
        Assert.Equal("B", live[1].FromRobotId);
    }

    [Fact]
    public void Observer_RecordsClearsAndExpiresEdges()
    {
        var observer = new EvacuationCycleObserver();

        Assert.True(observer.RecordBlocked("A", "B", "801-node", null, Now));
        Assert.False(observer.RecordBlocked("A", "A", "self", null, Now));
        Assert.False(observer.RecordBlocked("A", null, "none", null, Now));
        Assert.Single(observer.Snapshot(Now, TimeSpan.FromMinutes(1)));

        observer.ClearRobot("B");
        Assert.Single(observer.Snapshot(Now, TimeSpan.FromMinutes(1)));
        observer.ClearRobot("A");
        Assert.Empty(observer.Snapshot(Now, TimeSpan.FromMinutes(1)));

        observer.RecordBlocked("A", "B", "r", null, Now);
        Assert.Empty(observer.Snapshot(Now.AddMinutes(5), TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Admission_RejectsOfflineStaleLoadedOrderedDrivingAndQuarantine()
    {
        var fresh = Snapshot(Now.AddSeconds(-1));
        Assert.True(EvacuationAdmission.Evaluate(fresh, false, false, false, Now, TimeSpan.FromSeconds(15)).Admitted);

        Assert.Equal(
            EvacuationReasonCodes.RobotOffline,
            EvacuationAdmission.Evaluate(null, false, false, false, Now, TimeSpan.FromSeconds(15)).Reason);
        Assert.Equal(
            EvacuationReasonCodes.RobotOffline,
            EvacuationAdmission.Evaluate(Snapshot(Now.AddSeconds(-30)), false, false, false, Now, TimeSpan.FromSeconds(15)).Reason);
        Assert.Equal(
            EvacuationReasonCodes.RobotHasLoad,
            EvacuationAdmission.Evaluate(fresh, false, true, false, Now, TimeSpan.FromSeconds(15)).Reason);
        Assert.Equal(
            EvacuationReasonCodes.RobotHasOrder,
            EvacuationAdmission.Evaluate(fresh, true, false, false, Now, TimeSpan.FromSeconds(15)).Reason);
        Assert.Equal(
            EvacuationReasonCodes.RobotQuarantined,
            EvacuationAdmission.Evaluate(fresh, false, false, true, Now, TimeSpan.FromSeconds(15)).Reason);
        Assert.Equal(
            EvacuationReasonCodes.RobotBusy,
            EvacuationAdmission.Evaluate(Snapshot(Now.AddSeconds(-1), driving: true), false, false, false, Now, TimeSpan.FromSeconds(15)).Reason);
    }

    [Fact]
    public async Task TargetSelector_PicksNearestAllowedParkingWithRoute()
    {
        var probe = new RecordingProbe(target => target == "P2"
            ? EvacuationRouteProbeResult.Ok()
            : EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.ReservationBlocked, "занят"));
        var context = new EvacuationTargetContext(
            "R1",
            "801",
            Now,
            "N1",
            0,
            0,
            [
                new("P0", 1, 0),
                new("P1", 5, 0),
                new("P2", 10, 0),
                new("P3", 20, 0),
            ],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["P1"] = "R2" },
            new HashSet<string>(StringComparer.Ordinal) { "P2" },
            new HashSet<string>(StringComparer.Ordinal));

        var choice = await EvacuationTargetSelector.SelectAsync(context, probe, CancellationToken.None);

        Assert.Null(choice.TargetNodeId);
        Assert.Equal(new[] { "P0", "P3" }, probe.Calls);
        Assert.Contains(choice.Diagnostics, item => item.NodeId == "P0" && item.Reason == EvacuationReasonCodes.ReservationBlocked);
        Assert.Contains(choice.Diagnostics, item => item.NodeId == "P1" && item.Reason == EvacuationReasonCodes.TargetOccupied && item.Detail == "R2");
        Assert.Contains(choice.Diagnostics, item => item.NodeId == "P2" && item.Reason == EvacuationReasonCodes.TargetForbidden);
    }

    [Fact]
    public async Task TargetSelector_SkipsReverseOccupiedForbiddenAndPicksFirstWithRoute()
    {
        var probe = new RecordingProbe(target =>
            target == "P3" ? EvacuationRouteProbeResult.Ok() : EvacuationRouteProbeResult.Denied(EvacuationReasonCodes.NoRoute));
        var context = new EvacuationTargetContext(
            "R1",
            "801",
            Now,
            "P1",
            0,
            0,
            [
                new("P1", 0, 0),
                new("P2", 1, 0),
                new("P3", 2, 0),
                new("P4", 3, 0),
            ],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["P2"] = "R2",
                ["P4"] = "R1",
            },
            new HashSet<string>(StringComparer.Ordinal) { "P2" },
            new HashSet<string>(StringComparer.Ordinal));

        var choice = await EvacuationTargetSelector.SelectAsync(context, probe, CancellationToken.None);

        Assert.Equal("P3", choice.TargetNodeId);
        Assert.Equal(new[] { "P3" }, probe.Calls);
        Assert.Contains(choice.Diagnostics, item => item.NodeId == "P1" && item.Reason == EvacuationReasonCodes.TargetReverse);
        Assert.Contains(choice.Diagnostics, item => item.NodeId == "P2" && item.Reason == EvacuationReasonCodes.TargetForbidden);
        Assert.Contains(choice.Diagnostics, item => item.NodeId == "P3" && !item.Excluded);
    }

    [Fact]
    public async Task TargetSelector_BannedTargetAndOwnOccupied_Handled()
    {
        var probe = new RecordingProbe(_ => EvacuationRouteProbeResult.Ok());
        var context = new EvacuationTargetContext(
            "R1",
            "801",
            Now,
            "N1",
            0,
            0,
            [new("P1", 1, 0), new("P2", 2, 0)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["P2"] = "R1" },
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal) { "P1" });

        var choice = await EvacuationTargetSelector.SelectAsync(context, probe, CancellationToken.None);

        Assert.Equal("P2", choice.TargetNodeId);
        Assert.Single(probe.Calls, "P2");
    }

    private static EvacuationEdge Edge(string from, string to, DateTimeOffset at) =>
        new(from, to, "res-" + from + to, null, at);

    private static RobotSnapshot Snapshot(DateTimeOffset receivedAt, bool driving = false) =>
        new(
            "R1",
            "ONLINE",
            driving,
            null,
            0,
            0,
            0,
            0,
            "801",
            80,
            [],
            [],
            receivedAt,
            "2.1.0",
            "N1");

    private sealed class RecordingProbe(Func<string, EvacuationRouteProbeResult> answer) : IEvacuationRouteProbe
    {
        public List<string> Calls { get; } = [];

        public Task<EvacuationRouteProbeResult> ProbeAsync(EvacuationRouteProbeRequest request, CancellationToken ct)
        {
            Calls.Add(request.ToNodeId);
            return Task.FromResult(answer(request.ToNodeId));
        }
    }
}
