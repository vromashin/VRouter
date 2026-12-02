using VR.RoutePlanner.Application.Configuration;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Configuration;

/// <summary>
/// Проверка параметров <c>Routing:Reservation</c> на этапе старта.
/// </summary>
public sealed class ReservationOptionsTests
{
    [Fact]
    public void Defaults_MatchSpec()
    {
        var options = new ReservationOptions();

        Assert.Equal(2, options.HeadwaySeconds);
        Assert.Equal(300, options.ReservedExpirySeconds);
        Assert.Equal(600, options.OccupiedExpirySeconds);
        Assert.True(options.HistoryEnabled);
        Assert.Equal(30, options.SweepSeconds);
        Assert.Equal(3, options.DeadlockRetryCount);
        Assert.Equal(50, options.DeadlockRetryDelayMs);
        Assert.Null(options.Validate());
    }

    [Fact]
    public void NegativeHeadway_IsRejected()
    {
        var options = new ReservationOptions { HeadwaySeconds = -1 };

        Assert.Contains("HeadwaySeconds", options.Validate(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NonPositiveExpiry_IsRejected(double seconds)
    {
        Assert.Contains(
            "ReservedExpirySeconds",
            new ReservationOptions { ReservedExpirySeconds = seconds }.Validate(),
            StringComparison.Ordinal);

        Assert.Contains(
            "OccupiedExpirySeconds",
            new ReservationOptions { OccupiedExpirySeconds = seconds }.Validate(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void NonPositiveSweep_IsRejected()
    {
        Assert.Contains(
            "SweepSeconds",
            new ReservationOptions { SweepSeconds = 0 }.Validate(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveDeadlockRetryCount_IsRejected(int count)
    {
        Assert.Contains(
            "DeadlockRetryCount",
            new ReservationOptions { DeadlockRetryCount = count }.Validate(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void NegativeDeadlockRetryDelay_IsRejected()
    {
        Assert.Contains(
            "DeadlockRetryDelayMs",
            new ReservationOptions { DeadlockRetryDelayMs = -1 }.Validate(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_ReturnsFailureForInvalidOptions()
    {
        var result = new ReservationOptionsValidator().Validate(
            name: null,
            new ReservationOptions { SweepSeconds = -1 });

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Validator_ReturnsSuccessForDefaults()
    {
        var result = new ReservationOptionsValidator().Validate(name: null, new ReservationOptions());

        Assert.True(result.Succeeded);
    }
}
