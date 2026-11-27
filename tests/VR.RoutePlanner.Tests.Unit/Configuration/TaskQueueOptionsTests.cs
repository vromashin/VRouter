using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Tests.Unit.Configuration;

/// <summary>
/// Проверки параметров Routing:TaskQueue: дефолты, границы и тексты ошибок.
/// </summary>
public sealed class TaskQueueOptionsTests
{
    [Fact]
    public void Defaults_MatchSpecification()
    {
        var options = new TaskQueueOptions();

        Assert.Equal(200, options.MaxQueueLength);
        Assert.Equal(10, options.AgingAfterMinutes);
        Assert.Equal(1, options.AgingStep);
        Assert.Equal(-1000, options.MinEffectivePriority);
        Assert.Equal(30, options.MaxWaitMinutes);
        Assert.Equal("Routing:TaskQueue", TaskQueueOptions.SectionName);
    }

    [Fact]
    public void Validate_Defaults_ReturnsNull()
    {
        Assert.Null(new TaskQueueOptions().Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Validate_NonPositiveMaxQueueLength_ReturnsError(int maxQueueLength)
    {
        var options = new TaskQueueOptions { MaxQueueLength = maxQueueLength };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Routing:TaskQueue:MaxQueueLength", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-10.0)]
    public void Validate_NonPositiveAgingAfterMinutes_ReturnsError(double agingAfterMinutes)
    {
        var options = new TaskQueueOptions { AgingAfterMinutes = agingAfterMinutes };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Routing:TaskQueue:AgingAfterMinutes", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_NegativeAgingStep_ReturnsError()
    {
        var options = new TaskQueueOptions { AgingStep = -1 };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Routing:TaskQueue:AgingStep", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ZeroAgingStep_Passes()
    {
        var options = new TaskQueueOptions { AgingStep = 0 };

        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Validate_NonNegativeMinEffectivePriority_ReturnsError(int minEffectivePriority)
    {
        var options = new TaskQueueOptions { MinEffectivePriority = minEffectivePriority };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Routing:TaskQueue:MinEffectivePriority", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-30.0)]
    public void Validate_NonPositiveMaxWaitMinutes_ReturnsError(double maxWaitMinutes)
    {
        var options = new TaskQueueOptions { MaxWaitMinutes = maxWaitMinutes };

        var error = options.Validate();

        Assert.NotNull(error);
        Assert.Contains("Routing:TaskQueue:MaxWaitMinutes", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_InvalidOptions_ReturnsFailure()
    {
        var result = new TaskQueueOptionsValidator().Validate(null, new TaskQueueOptions { MaxQueueLength = 0 });

        Assert.False(result.Succeeded);
        Assert.Contains("Routing:TaskQueue:MaxQueueLength", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_ValidOptions_ReturnsSuccess()
    {
        var result = new TaskQueueOptionsValidator().Validate(null, new TaskQueueOptions());

        Assert.True(result.Succeeded);
    }
}
