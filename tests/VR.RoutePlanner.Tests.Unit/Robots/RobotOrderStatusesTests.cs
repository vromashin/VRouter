using VR.RoutePlanner.Domain.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Признак активного заказа: по нему <c>Agvs.CurrentOrderId</c> держит ссылку только на заказ
/// в работе и очищает ее после закрытия.
/// </summary>
public sealed class RobotOrderStatusesTests
{
    [Theory]
    [InlineData(RobotOrderStatuses.Sent)]
    [InlineData(RobotOrderStatuses.Accepted)]
    [InlineData(RobotOrderStatuses.Executing)]
    public void IsActive_WorkStatuses_True(string status) => Assert.True(RobotOrderStatuses.IsActive(status));

    [Theory]
    [InlineData(RobotOrderStatuses.Completed)]
    [InlineData(RobotOrderStatuses.Cancelled)]
    [InlineData(RobotOrderStatuses.Failed)]
    [InlineData(RobotOrderStatuses.Rejected)]
    [InlineData(RobotOrderStatuses.Draft)]
    [InlineData(null)]
    [InlineData("")]
    public void IsActive_TerminalOrEmpty_False(string? status) => Assert.False(RobotOrderStatuses.IsActive(status));
}
