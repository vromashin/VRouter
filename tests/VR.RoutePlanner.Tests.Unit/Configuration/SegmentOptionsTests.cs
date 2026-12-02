using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Tests.Unit.Support;

namespace VR.RoutePlanner.Tests.Unit.Configuration;

/// <summary>
/// Параметры участков <c>Routing:Segments</c>: значения по спеке этапа 4 и проверка на старте.
/// </summary>
public sealed class SegmentOptionsTests
{
    [Fact]
    public void Defaults_MatchSpec()
    {
        var segments = new SegmentOptions();

        Assert.Equal(25, segments.HorizonSeconds);
        Assert.Equal(50, segments.ExtendAtPercent);
        Assert.Equal(50, segments.MaxSegmentsPerOrder);
        Assert.True(segments.Enabled);
    }

    [Fact]
    public void Validate_Defaults_ReturnNull() => Assert.Null(new SegmentOptions().Validate());

    [Theory]
    [InlineData(0, 50, 50)]
    [InlineData(25, 0, 50)]
    [InlineData(25, 100, 50)]
    [InlineData(25, 50, 0)]
    public void Validate_WrongValues_ReturnError(double horizon, int extendAt, int maxSegments)
    {
        var segments = new SegmentOptions
        {
            HorizonSeconds = horizon,
            ExtendAtPercent = extendAt,
            MaxSegmentsPerOrder = maxSegments,
        };

        Assert.NotNull(segments.Validate());
    }

    [Fact]
    public void Validate_NegativeDetourPenalty_ReturnError()
    {
        var segments = new SegmentOptions { DetourPenaltySeconds = -1 };

        Assert.NotNull(segments.Validate());
    }

    [Fact]
    public void RoutePlannerOptions_Validate_RejectsBrokenSegments()
    {
        var options = new RoutePlannerOptions
        {
            AgvProfiles = TestProfiles.Create(),
            DefaultAgvProfile = TestProfiles.Name,
            Segments = new SegmentOptions { HorizonSeconds = 0 },
        };

        Assert.Equal("Routing:Segments:HorizonSeconds должен быть больше нуля, получено 0.", options.Validate());
    }
}
