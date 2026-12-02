using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Telemetry;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Хеш параметров маршрутизации: одинаковый при одинаковой конфигурации и разный при изменении
/// стоимости, штрафов поворотов, участков, резервирования или версии сборки. Параметры
/// телеметрии в хеш не входят.
/// </summary>
public sealed class RoutingParametersFingerprintTests
{
    private const string Version = "1.2.3.4";

    [Fact]
    public void Compute_SameConfiguration_ReturnsSameHash()
    {
        var first = RoutingParametersFingerprint.Compute(new RoutePlannerOptions(), new ReservationOptions(), Version);
        var second = RoutingParametersFingerprint.Compute(new RoutePlannerOptions(), new ReservationOptions(), Version);

        Assert.Equal(first, second);
        Assert.Equal(RoutingParametersFingerprint.HashLength, first.Length);
        Assert.Equal(first, first.ToLowerInvariant());
    }

    [Fact]
    public void Compute_WithoutOptions_UsesDefaultsAndKeepsHashStable()
    {
        var explicitDefaults = RoutingParametersFingerprint.Compute(
            new RoutePlannerOptions(),
            new ReservationOptions(),
            Version);

        Assert.Equal(explicitDefaults, RoutingParametersFingerprint.Compute(null, null, Version));
    }

    [Theory]
    [InlineData("turn")]
    [InlineData("length")]
    [InlineData("segments")]
    [InlineData("reservation")]
    [InlineData("version")]
    public void Compute_WhenRoutingParameterChanges_ReturnsDifferentHash(string changed)
    {
        var routing = new RoutePlannerOptions();
        var reservation = new ReservationOptions();
        var version = Version;
        var baseline = RoutingParametersFingerprint.Compute(routing, reservation, version);

        switch (changed)
        {
            case "turn":
                routing.Cost.TurnPenaltySeconds = 7.5;
                break;
            case "length":
                routing.Cost.LengthWeight = 3;
                break;
            case "segments":
                routing.Segments.HorizonSeconds = 40;
                break;
            case "reservation":
                reservation.HeadwaySeconds = 5;
                break;
            case "version":
                version = "9.9.9.9";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(changed), changed, "Неизвестный параметр.");
        }

        var changedHash = RoutingParametersFingerprint.Compute(routing, reservation, version);

        Assert.NotEqual(baseline, changedHash);
    }

    [Fact]
    public void Recorder_TakesHashFromRoutingParametersOnly()
    {
        var routing = new RoutePlannerOptions();

        var first = Recorder(hashSource: routing, weights: [1, 1, 1, 1, 1]);
        var withOtherWeights = Recorder(hashSource: routing, weights: [3, 2, 1, 2, 4]);

        routing.Cost.TurnPenaltySeconds = 12;
        var withOtherRouting = Recorder(hashSource: routing, weights: [1, 1, 1, 1, 1]);

        Assert.Equal(first, withOtherWeights);
        Assert.NotEqual(first, withOtherRouting);
    }

    private static string Recorder(RoutePlannerOptions hashSource, double[] weights)
    {
        var sink = new CapturingSink();
        var recorder = new OrderTelemetryRecorder(
            sink,
            Microsoft.Extensions.Options.Options.Create(new TelemetryOptions { MetricWeights = weights }),
            TimeProvider.System,
            logger: null,
            warehouse: null,
            segments: null,
            Microsoft.Extensions.Options.Options.Create(hashSource),
            Microsoft.Extensions.Options.Options.Create(new ReservationOptions()));

        var createdAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        recorder.RecordOrderPlanned(new OrderTelemetryPlan(
            "ORD-1",
            null,
            "RB-1",
            Guid.Empty,
            "N1",
            "N2",
            10,
            20,
            1,
            5,
            createdAt,
            [],
            []));

        return Assert.Single(sink.Orders).ParametersHash;
    }

    private sealed class CapturingSink : ITelemetrySink
    {
        public List<TelemetryOrderRecord> Orders { get; } = [];

        public bool EnqueueOrder(TelemetryOrderRecord record)
        {
            Orders.Add(record);
            return true;
        }

        public bool EnqueueSegment(TelemetrySegmentRecord record) => true;

        public bool EnqueueAlternative(TelemetryAlternativeRecord record) => true;

        public bool EnqueueSnapshot(TelemetrySnapshotRecord record) => true;

        public bool EnqueueScenario(TelemetryScenarioRecord record) => true;
    }
}
