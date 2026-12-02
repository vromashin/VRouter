using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Направление резерва по оси ребра: сравнение <c>vrt_TrafficResourceEdge.AxisDirection</c>
/// с направлением перегона из плана заказа.
/// </summary>
public sealed class ReservationDirectionsTests
{
    [Theory]
    [InlineData(0, RouteEdgeDirection.Forward, ReservationDirections.AlongAxis)]
    [InlineData(0, RouteEdgeDirection.Backward, ReservationDirections.AgainstAxis)]
    [InlineData(90, RouteEdgeDirection.Forward, ReservationDirections.AlongAxis)]
    [InlineData(90, RouteEdgeDirection.Backward, ReservationDirections.AgainstAxis)]
    [InlineData(350, RouteEdgeDirection.Forward, ReservationDirections.AlongAxis)]
    [InlineData(350, RouteEdgeDirection.Backward, ReservationDirections.AgainstAxis)]
    [InlineData(180, RouteEdgeDirection.Forward, ReservationDirections.AlongAxis)]
    [InlineData(180, RouteEdgeDirection.Backward, ReservationDirections.AgainstAxis)]
    public void Resolve_Directional_ComparesAxisWithLeg(double axis, RouteEdgeDirection leg, short expected)
    {
        var direction = ReservationDirections.Resolve(TrafficResourceKind.DIRECTIONAL, axis, leg);

        Assert.Equal(expected, direction);
    }

    [Theory]
    [InlineData(RouteEdgeDirection.Forward, ReservationDirections.AlongAxis)]
    [InlineData(RouteEdgeDirection.Backward, ReservationDirections.AgainstAxis)]
    public void Resolve_DirectionalWithoutAxis_UsesLegDirection(RouteEdgeDirection leg, short expected)
    {
        var direction = ReservationDirections.Resolve(TrafficResourceKind.DIRECTIONAL, axisDirection: null, leg);

        Assert.Equal(expected, direction);
    }

    [Fact]
    public void Resolve_WithoutLegDirection_ReturnsNull()
    {
        Assert.Null(ReservationDirections.Resolve(TrafficResourceKind.DIRECTIONAL, 90, legDirection: null));
    }

    [Fact]
    public void Resolve_ExclusiveResource_ReturnsNull()
    {
        Assert.Null(ReservationDirections.Resolve(TrafficResourceKind.EXCLUSIVE, 90, RouteEdgeDirection.Forward));
    }

    [Theory]
    [InlineData(RouteEdgeDirection.Forward, ReservationDirections.AlongAxis)]
    [InlineData(RouteEdgeDirection.Backward, ReservationDirections.AgainstAxis)]
    public void Resolve_Parallel_ComparesAxisLikeDirectional(RouteEdgeDirection leg, short expected)
    {
        // Встречное движение запрещено и на параллельном ресурсе, поэтому направление нужно и ему.
        var direction = ReservationDirections.Resolve(TrafficResourceKind.PARALLEL, 90, leg);

        Assert.Equal(expected, direction);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(360, 0)]
    [InlineData(-90, 270)]
    [InlineData(725, 5)]
    public void Normalize_ReturnsAngleWithinFullTurn(double input, double expected)
    {
        Assert.Equal(expected, ReservationDirections.Normalize(input), 6);
    }
}
