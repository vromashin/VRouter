using VR.RoutePlanner.Application.Tasks;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Выбор робота под задачу (О-12): ближайший к узлу первого действия по квадрату расстояния,
/// при нескольких действиях груженый робот не берется.
/// </summary>
public sealed class RobotCandidateSelectorTests
{
    [Fact]
    public void Select_TakesNearestByDistanceSquared()
    {
        RobotCandidate[] candidates =
        [
            new("98002", 9, 0, false),
            new("98003", 2, 1, false),
            new("98004", 4, 0, false),
        ];

        var selected = RobotCandidateSelector.Select(candidates, 5, 0, requiresEmpty: false);

        Assert.NotNull(selected);
        Assert.Equal("98004", selected!.SerialNumber);
    }

    [Fact]
    public void Select_SeveralActions_SkipsLoadedRobot()
    {
        RobotCandidate[] candidates =
        [
            // Ближайший робот везет груз: задаче из нескольких действий он не подходит.
            new("98002", 4.1, 0, true),
            new("98003", 0, 0, false),
        ];

        var selected = RobotCandidateSelector.Select(candidates, 4, 0, requiresEmpty: true);

        Assert.NotNull(selected);
        Assert.Equal("98003", selected!.SerialNumber);
    }

    [Fact]
    public void Select_SingleAction_LoadDoesNotMatter()
    {
        RobotCandidate[] candidates =
        [
            new("98002", 4.1, 0, true),
            new("98003", 0, 0, false),
        ];

        var selected = RobotCandidateSelector.Select(candidates, 4, 0, requiresEmpty: false);

        Assert.NotNull(selected);
        Assert.Equal("98002", selected!.SerialNumber);
    }

    [Fact]
    public void Select_OnlyLoadedRobots_SeveralActions_NoCandidate()
    {
        RobotCandidate[] candidates = [new("98002", 4.1, 0, true)];

        Assert.Null(RobotCandidateSelector.Select(candidates, 4, 0, requiresEmpty: true));
    }

    [Fact]
    public void Select_UnknownPosition_DoesNotBecomeNearest()
    {
        RobotCandidate[] candidates =
        [
            new("98002", null, null, false),
            new("98003", 30, 30, false),
        ];

        var selected = RobotCandidateSelector.Select(candidates, 4, 0, requiresEmpty: false);

        Assert.NotNull(selected);
        Assert.Equal("98003", selected!.SerialNumber);
    }
}
