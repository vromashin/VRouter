using VR.RoutePlanner.Application.Configuration;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Configuration;

/// <summary>
/// Параметры секции <c>Telemetry</c>: значения по умолчанию, проверка положительных значений
/// и выключение телеметрии пустой строкой подключения.
/// </summary>
public sealed class TelemetryOptionsTests
{
    [Fact]
    public void Defaults_MatchSpec()
    {
        var options = new TelemetryOptions();

        Assert.Equal(string.Empty, options.ConnectionString);
        Assert.Equal(200, options.BatchSize);
        Assert.Equal(2, options.FlushSeconds);
        Assert.Equal(10000, options.ChannelCapacity);
        Assert.Equal(90, options.RawRetentionDays);
        Assert.Equal(3, options.AlternativesLimit);
        Assert.Equal(new double[] { 1, 1, 1, 1, 1 }, options.MetricWeights);
        Assert.Null(options.Validate());
    }

    [Fact]
    public void EmptyConnectionString_DisablesTelemetry()
    {
        Assert.False(new TelemetryOptions().Enabled);
        Assert.False(new TelemetryOptions { ConnectionString = "   " }.Enabled);
    }

    [Fact]
    public void NonEmptyConnectionString_EnablesTelemetry()
    {
        var options = new TelemetryOptions
        {
            ConnectionString = "Host=192.168.89.131;Port=5432;Database=vrp_telemetry;Username=rms;Password=ntls",
        };

        Assert.True(options.Enabled);
        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveBatchSize_IsRejected(int value)
    {
        Assert.Contains(
            "BatchSize",
            new TelemetryOptions { BatchSize = value }.Validate(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.5)]
    public void NonPositiveFlushSeconds_IsRejected(double value)
    {
        Assert.Contains(
            "FlushSeconds",
            new TelemetryOptions { FlushSeconds = value }.Validate(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void NonPositiveChannelCapacity_IsRejected(int value)
    {
        Assert.Contains(
            "ChannelCapacity",
            new TelemetryOptions { ChannelCapacity = value }.Validate(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-90)]
    public void NonPositiveRawRetentionDays_IsRejected(int value)
    {
        Assert.Contains(
            "RawRetentionDays",
            new TelemetryOptions { RawRetentionDays = value }.Validate(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void NonPositiveAlternativesLimit_IsRejected(int value)
    {
        Assert.Contains(
            "AlternativesLimit",
            new TelemetryOptions { AlternativesLimit = value }.Validate(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void WrongWeightCount_IsRejected()
    {
        Assert.Contains(
            "MetricWeights",
            new TelemetryOptions { MetricWeights = [1, 1, 1] }.Validate(),
            StringComparison.Ordinal);

        Assert.Contains(
            "MetricWeights",
            new TelemetryOptions { MetricWeights = [] }.Validate(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void NonPositiveWeight_IsRejected()
    {
        Assert.Contains(
            "MetricWeights[2]",
            new TelemetryOptions { MetricWeights = [1, 1, 0, 1, 1] }.Validate(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TryParseMetricWeights_ParsesCommaSeparatedString()
    {
        Assert.True(TelemetryOptions.TryParseMetricWeights("2, 1, 0.5, 3, 1", out var weights));
        Assert.Equal(new double[] { 2, 1, 0.5, 3, 1 }, weights);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,1,1")]
    [InlineData("1,1,1,1,1,1")]
    [InlineData("1,x,1,1,1")]
    public void TryParseMetricWeights_RejectsInvalidText(string text)
    {
        Assert.False(TelemetryOptions.TryParseMetricWeights(text, out var weights));
        Assert.Empty(weights);
    }

    [Fact]
    public void Validator_ReturnsFailureForInvalidOptions()
    {
        var result = new TelemetryOptionsValidator().Validate(
            name: null,
            new TelemetryOptions { BatchSize = 0 });

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Validator_ReturnsSuccessForDefaults()
    {
        var result = new TelemetryOptionsValidator().Validate(name: null, new TelemetryOptions());

        Assert.True(result.Succeeded);
    }
}
