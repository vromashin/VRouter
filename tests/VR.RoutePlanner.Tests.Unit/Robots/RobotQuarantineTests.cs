using VR.RoutePlanner.Application.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Карантин робота после провала заказа: снимается по времени или когда робот ушел с узла.
/// </summary>
public sealed class RobotQuarantineTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(5);

    private const string Robot = "98003";

    [Fact]
    public void IsQuarantined_AfterMark_True()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, "wo-1-6", Start, Duration);

        Assert.True(quarantine.IsQuarantined(Robot, Start.AddSeconds(10)));
    }

    [Fact]
    public void IsQuarantined_AfterDuration_False()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, "wo-1-6", Start, Duration);

        Assert.False(quarantine.IsQuarantined(Robot, Start.Add(Duration)));
    }

    [Fact]
    public void IsQuarantined_OtherRobot_False()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, "wo-1-6", Start, Duration);

        Assert.False(quarantine.IsQuarantined("98001", Start));
    }

    [Fact]
    public void ClearIfMoved_NewNode_ClearsQuarantine()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, "wo-1-6", Start, Duration);

        Assert.True(quarantine.ClearIfMoved(Robot, "wa165"));
        Assert.False(quarantine.IsQuarantined(Robot, Start));
    }

    [Fact]
    public void ClearIfMoved_SameNode_KeepsQuarantine()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, "wo-1-6", Start, Duration);

        Assert.False(quarantine.ClearIfMoved(Robot, "wo-1-6"));
        Assert.True(quarantine.IsQuarantined(Robot, Start.AddSeconds(60)));
    }

    [Fact]
    public void ClearIfMoved_UnknownNode_KeepsQuarantine()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, null, Start, Duration);

        Assert.False(quarantine.ClearIfMoved(Robot, "wa165"));
        Assert.True(quarantine.IsQuarantined(Robot, Start.AddSeconds(60)));
    }

    [Fact]
    public void Clear_RemovesQuarantine()
    {
        var quarantine = new RobotQuarantine();
        quarantine.Mark(Robot, "wo-1-6", Start, Duration);

        quarantine.Clear(Robot);

        Assert.False(quarantine.IsQuarantined(Robot, Start));
    }
}
