using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Tests.Unit.Configuration;

/// <summary>
/// Проверка параметров буфера трафика <c>Routing:Traffic</c> на этапе старта.
/// </summary>
public sealed class TrafficOptionsTests
{
    [Fact]
    public void Defaults_MatchSpec()
    {
        var options = new TrafficOptions();

        Assert.Equal(1.8, options.SafetyFieldMeters, 6);
        Assert.Equal(3, options.MaxBufferedEdges);
        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData(1.8)]
    [InlineData(5.0)]
    public void SafetyFieldAtOrAboveMinimum_IsValid(double meters)
    {
        var options = new TrafficOptions { SafetyFieldMeters = meters };

        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData(1.79)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void InvalidSafetyField_IsRejected(double meters)
    {
        var options = new TrafficOptions { SafetyFieldMeters = meters };

        Assert.Contains("SafetyFieldMeters", options.Validate(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public void MaxBufferedEdgesBounds_AreValid(int count)
    {
        var options = new TrafficOptions { MaxBufferedEdges = count };

        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    [InlineData(-1)]
    public void MaxBufferedEdgesOutOfRange_IsRejected(int count)
    {
        var options = new TrafficOptions { MaxBufferedEdges = count };

        Assert.Contains("MaxBufferedEdges", options.Validate(), StringComparison.Ordinal);
    }
}
