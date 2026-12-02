using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Support;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Классификация ресурсов по ширине проезда и консервативным габаритам робота.
/// </summary>
public sealed class ResourceClassifierTests
{
    [Fact]
    public void ClassifyCorridor_NarrowerThanRequired_IsDirectionalWithOneSlot()
    {
        var options = new TrafficOptions();

        var kind = ResourceClassifier.ClassifyCorridor(1.4, options, out var capacity);

        Assert.Equal(TrafficResourceKind.DIRECTIONAL, kind);
        Assert.Equal(1, capacity);
    }

    [Fact]
    public void ClassifyCorridor_ExactlyRequiredWidth_IsParallelWithOneSlot()
    {
        var options = new TrafficOptions();

        var kind = ResourceClassifier.ClassifyCorridor(1.5, options, out var capacity);

        // Ровно по габариту два робота не расходятся: место одно, но встречное движение уже разрешено.
        Assert.Equal(TrafficResourceKind.PARALLEL, kind);
        Assert.Equal(1, capacity);
    }

    [Theory]
    [InlineData(2.0, 1)]
    [InlineData(3.0, 2)]
    [InlineData(4.8, 3)]
    [InlineData(6.1, 4)]
    public void ClassifyCorridor_Wide_UsesFloorOfWidthOverRequired(double widthMeters, int expectedCapacity)
    {
        var options = new TrafficOptions();

        var kind = ResourceClassifier.ClassifyCorridor(widthMeters, options, out var capacity);

        Assert.Equal(TrafficResourceKind.PARALLEL, kind);
        Assert.Equal(expectedCapacity, capacity);
    }

    [Fact]
    public void ClassifyCorridor_UsesConfiguredDimensions()
    {
        var options = new TrafficOptions { RobotWidthMeters = 1.2, ClearanceMeters = 0.3 };

        // 2.0 / (1.2 + 0.3) = 1.33: одно место, а не два.
        Assert.Equal(1, ResourceClassifier.ParallelCapacity(2.0, options));

        options.ClearanceMeters = 0.2;
        Assert.Equal(TrafficResourceKind.PARALLEL, ResourceClassifier.ClassifyCorridor(1.4, options, out _));
        Assert.Equal(TrafficResourceKind.DIRECTIONAL, ResourceClassifier.ClassifyCorridor(1.35, options, out _));
    }

    [Theory]
    [InlineData("WORKING")]
    [InlineData("PARKING")]
    [InlineData("CHARGING")]
    [InlineData("WO-01")]
    [InlineData("WAYPOINT")]
    public void ClassifyNode_AnyNodeType_IsExclusiveWithCapacityOne(string nodeType)
    {
        var classification = ResourceClassifier.ClassifyNode(nodeType, degree: 1);

        Assert.Equal(TrafficResourceKind.EXCLUSIVE, classification.Kind);
        Assert.Equal(1, classification.Capacity);
        Assert.False(classification.IsConflictPoint);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(5, true)]
    public void ClassifyNode_CrossroadIsDetectedByDegree(int degree, bool expectedConflictPoint)
    {
        var classification = ResourceClassifier.ClassifyNode("WAYPOINT", degree);

        Assert.Equal(expectedConflictPoint, classification.IsConflictPoint);
        Assert.Equal(expectedConflictPoint, ResourceClassifier.IsConflictPoint(degree));
        Assert.Equal(TrafficResourceKind.EXCLUSIVE, classification.Kind);
        Assert.Equal(1, classification.Capacity);
    }

    [Fact]
    public void AxisDirection_FromGeometry_ReturnsDegrees()
    {
        var north = ResourceClassifier.AxisDirection(new[] { new MapPoint(1, 1, null), new MapPoint(1, 2, null) });

        Assert.Equal(90.0, north!.Value, 3);
        Assert.Equal(270.0, ResourceClassifier.OppositeAxisDirection(north)!.Value, 3);
        Assert.Null(ResourceClassifier.AxisDirection(new[] { new MapPoint(1, 1, null) }));
    }

    [Fact]
    public void Options_DefaultsMatchOwnerDecision()
    {
        var options = new TrafficOptions();

        Assert.Equal(1.2, options.RobotWidthMeters, 3);
        Assert.Equal(1.8, options.RobotLengthMeters, 3);
        Assert.Equal(0.3, options.ClearanceMeters, 3);
        Assert.Equal(1.5, options.TurnRadiusMeters, 3);
        Assert.Equal(20, options.DeadlockWindowSeconds, 3);
        Assert.Equal(120, options.MaxWaitSeconds, 3);
        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData(0.0, 0.3, 1.8, "RobotWidthMeters")]
    [InlineData(1.2, 0.0, 1.8, "ClearanceMeters")]
    [InlineData(-1.0, 0.3, 1.8, "RobotWidthMeters")]
    [InlineData(1.2, 0.3, 1.0, "RobotLengthMeters")]
    public void Options_InvalidDimensions_ReturnError(double width, double clearance, double length, string expectedFragment)
    {
        var options = new TrafficOptions
        {
            RobotWidthMeters = width,
            ClearanceMeters = clearance,
            RobotLengthMeters = length,
        };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains(expectedFragment, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_NegativeWeight_ReturnsError()
    {
        var options = new TrafficOptions { Alpha = -1 };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Alpha", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RoutePlannerOptions_BrokenTraffic_ReturnsTrafficError()
    {
        var options = new RoutePlannerOptions
        {
            AgvProfiles = TestProfiles.Create(),
            DefaultAgvProfile = TestProfiles.Name,
            Traffic = new TrafficOptions { MaxWaitSeconds = 0 },
        };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Routing:Traffic:MaxWaitSeconds", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RoutePlannerOptions_DefaultTraffic_IsValid()
    {
        var options = new RoutePlannerOptions
        {
            AgvProfiles = TestProfiles.Create(),
            DefaultAgvProfile = TestProfiles.Name,
        };

        Assert.Null(options.Validate());
        Assert.Equal(1.5, options.Traffic.RequiredPassageWidthMeters, 3);
    }
}
