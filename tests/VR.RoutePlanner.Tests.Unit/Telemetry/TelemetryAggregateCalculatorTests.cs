using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Domain.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Расчет суточных агрегатов телеметрии: средние, медиана, p95, p99, пропускная способность,
/// доли незавершенных и заблокированных заказов и оценка <c>J</c> по весам.
/// </summary>
public sealed class TelemetryAggregateCalculatorTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);

    private static readonly Guid ScenarioId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Calculate_OnPreparedOrders_ComputesAveragesPercentilesAndThroughput()
    {
        var orders = new List<TelemetryOrderRecord>();
        for (var index = 1; index <= 10; index++)
        {
            orders.Add(Order(
                $"ORD-{index}",
                durationSeconds: index * 10,
                waitingSeconds: index,
                distanceMeters: 5,
                replans: 1,
                conflicts: 0,
                status: RobotOrderStatuses.Completed));
        }

        var aggregate = Assert.Single(TelemetryAggregateCalculator.Calculate(orders));

        Assert.Equal(Day, aggregate.Day);
        Assert.Equal(ScenarioId, aggregate.ScenarioId);
        Assert.Equal(10, aggregate.Orders);
        Assert.Equal(10, aggregate.OrdersCompleted);
        Assert.Equal(0, aggregate.OrdersFailed);
        Assert.Equal(0, aggregate.OrdersCancelled);

        Assert.Equal(55, aggregate.AverageDurationSeconds, 6);
        Assert.Equal(55, aggregate.MedianDurationSeconds, 6);
        Assert.Equal(95.5, aggregate.P95DurationSeconds, 6);
        Assert.Equal(99.1, aggregate.P99DurationSeconds, 6);

        Assert.Equal(5.5, aggregate.AverageWaitingSeconds, 6);
        Assert.Equal(5.5, aggregate.MedianWaitingSeconds, 6);
        Assert.Equal(9.55, aggregate.P95WaitingSeconds, 6);
        Assert.Equal(9.91, aggregate.P99WaitingSeconds, 6);

        Assert.Equal(50, aggregate.DistanceMeters, 6);
        Assert.Equal(5, aggregate.AverageDistanceMeters, 6);
        Assert.Equal(10, aggregate.Replans);
        Assert.Equal(1, aggregate.AverageReplans, 6);
        Assert.Equal(0, aggregate.AverageConflicts, 6);

        // Пропускная способность: десять завершенных заказов за фактический период выборки.
        // Заказы созданы в 12:00:00, последний завершился через 100 с, поэтому 10 / (100 / 3600).
        Assert.Equal(360, aggregate.ThroughputPerHour, 6);
        Assert.Equal(0, aggregate.IncompleteShare, 6);
        Assert.Equal(0, aggregate.BlockedShare, 6);
    }

    [Fact]
    public void Calculate_CountsFailedCancelledIncompleteAndBlocked()
    {
        var orders = new List<TelemetryOrderRecord>
        {
            Order("ORD-1", 10, 1, 5, 0, 0, RobotOrderStatuses.Completed),
            Order("ORD-2", 20, 2, 5, 0, 3, RobotOrderStatuses.Completed),
            Order("ORD-3", null, null, null, 0, 0, RobotOrderStatuses.Failed),
            Order("ORD-4", null, null, null, 0, 0, RobotOrderStatuses.Cancelled, completed: false),
        };

        var aggregate = Assert.Single(TelemetryAggregateCalculator.Calculate(orders));

        Assert.Equal(4, aggregate.Orders);
        Assert.Equal(2, aggregate.OrdersCompleted);
        Assert.Equal(1, aggregate.OrdersFailed);
        Assert.Equal(1, aggregate.OrdersCancelled);

        // Перцентили считаются только по заказам с фактическим временем.
        Assert.Equal(15, aggregate.AverageDurationSeconds, 6);
        Assert.Equal(15, aggregate.MedianDurationSeconds, 6);
        Assert.Equal(19.5, aggregate.P95DurationSeconds, 6);

        Assert.Equal(0.25, aggregate.IncompleteShare, 6);
        Assert.Equal(0.25, aggregate.BlockedShare, 6);

        // Два завершенных заказа за 20 с выборки, но период не меньше минуты: 2 / (60 / 3600).
        Assert.Equal(120, aggregate.ThroughputPerHour, 6);
    }

    [Fact]
    public void Throughput_UsesActualPeriodOfSample()
    {
        var start = new DateTimeOffset(Day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var orders = new List<TelemetryOrderRecord>();
        for (var index = 0; index < 6; index++)
        {
            var created = start.AddSeconds(index * 100);
            var order = Order($"ORD-{index}", durationSeconds: 100, waitingSeconds: 0, distanceMeters: 5,
                replans: 0, conflicts: 0, status: RobotOrderStatuses.Completed);
            order.CreatedAt = created;
            order.CompletedAt = created.AddSeconds(100);
            orders.Add(order);
        }

        // Шесть завершенных заказов ровно за десять минут: 6 / (10 минут) = 36 в час, а не 6 / 24.
        var aggregate = Assert.Single(TelemetryAggregateCalculator.Calculate(orders));

        Assert.Equal(6, aggregate.OrdersCompleted);
        Assert.Equal(36, aggregate.ThroughputPerHour, 6);
    }

    [Fact]
    public void Throughput_ClipsPeriodToDayBoundaries()
    {
        var dayStart = new DateTimeOffset(Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        // Заказ создан в 23:55 и завершился в 00:05 следующего дня. Он относится к своему дню
        // создания, а период обрезается границей суток: пять минут, а не сутки.
        var order = Order("ORD-NIGHT", durationSeconds: 600, waitingSeconds: 0, distanceMeters: 5,
            replans: 0, conflicts: 0, status: RobotOrderStatuses.Completed);
        order.CreatedAt = dayStart.AddMinutes(23 * 60 + 55);
        order.CompletedAt = dayStart.AddDays(1).AddMinutes(5);

        var aggregate = Assert.Single(TelemetryAggregateCalculator.Calculate([order]));

        Assert.Equal(12, aggregate.ThroughputPerHour, 6);
    }

    [Fact]
    public void Calculate_OnSeveralDaysAndScenarios_GroupsAndOrdersRows()
    {
        var otherScenario = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var orders = new List<TelemetryOrderRecord>
        {
            Order("ORD-1", 10, 1, 5, 0, 0, RobotOrderStatuses.Completed, day: Day),
            Order("ORD-2", 20, 2, 5, 0, 0, RobotOrderStatuses.Completed, day: Day.AddDays(1)),
            Order("ORD-3", 30, 3, 5, 0, 0, RobotOrderStatuses.Completed, day: Day, scenarioId: otherScenario),
        };

        var aggregates = TelemetryAggregateCalculator.Calculate(orders);

        Assert.Equal(3, aggregates.Count);
        Assert.Equal(Day, aggregates[0].Day);
        Assert.Equal(ScenarioId, aggregates[0].ScenarioId);
        Assert.Equal(1, aggregates[0].Orders);
        Assert.Equal(Day, aggregates[1].Day);
        Assert.Equal(otherScenario, aggregates[1].ScenarioId);
        Assert.Equal(Day.AddDays(1), aggregates[2].Day);
    }

    [Fact]
    public void Score_EqualsWeightedSumOfComponents()
    {
        var aggregate = new TelemetryDailyAggregate
        {
            Day = Day,
            Orders = 4,
            OrdersCompleted = 4,
            AverageDurationSeconds = 10,
            AverageWaitingSeconds = 2,
            DistanceMeters = 40,
            Replans = 8,
            Conflicts = 4,
        };

        // D = 10, R = 2, C = 1.
        Assert.Equal(10 + 10 + 2 + 2 + 1, aggregate.Score([1, 1, 1, 1, 1]), 6);
        Assert.Equal(20 + 40 + 4 + 6 + 5, aggregate.Score([2, 4, 2, 3, 5]), 6);
    }

    [Fact]
    public void Score_ChangesWhenWeightsChange()
    {
        var aggregate = new TelemetryDailyAggregate
        {
            Day = Day,
            Orders = 2,
            OrdersCompleted = 2,
            AverageDurationSeconds = 60,
            AverageWaitingSeconds = 10,
            DistanceMeters = 200,
            Replans = 2,
            Conflicts = 2,
        };

        var equal = aggregate.Score([1, 1, 1, 1, 1]);
        var timeFocused = aggregate.Score([1, 0.5, 1, 1, 1]);
        var conflictsFocused = aggregate.Score([1, 1, 1, 1, 10]);

        Assert.NotEqual(equal, timeFocused, 6);
        Assert.NotEqual(equal, conflictsFocused, 6);
        Assert.True(timeFocused < equal, "Снижение веса пробега уменьшает оценку при пробеге больше нуля.");
        Assert.True(conflictsFocused > equal, "Рост веса заторов увеличивает оценку при заторах.");
    }

    [Fact]
    public void Score_RejectsWrongNumberOfWeights()
    {
        var aggregate = new TelemetryDailyAggregate { Day = Day, Orders = 1, OrdersCompleted = 1 };

        Assert.Throws<ArgumentException>(() => aggregate.Score([1, 1, 1]));
    }

    [Fact]
    public void Percentile_InterpolatesLikePercentileCont()
    {
        Assert.Equal(0, TelemetryAggregateCalculator.Percentile([], 0.95), 6);
        Assert.Equal(7, TelemetryAggregateCalculator.Percentile([7], 0.95), 6);
        Assert.Equal(1, TelemetryAggregateCalculator.Percentile([1, 2, 3, 4], 0), 6);
        Assert.Equal(4, TelemetryAggregateCalculator.Percentile([1, 2, 3, 4], 1), 6);
        Assert.Equal(2.5, TelemetryAggregateCalculator.Percentile([1, 2, 3, 4], 0.5), 6);
        Assert.Equal(3.85, TelemetryAggregateCalculator.Percentile([1, 2, 3, 4], 0.95), 6);
    }

    private static TelemetryOrderRecord Order(
        string orderId,
        double? durationSeconds,
        double? waitingSeconds,
        double? distanceMeters,
        int replans,
        int conflicts,
        string status,
        bool completed = true,
        DateOnly? day = null,
        Guid? scenarioId = null)
    {
        var createdDay = day ?? Day;
        var createdAt = new DateTimeOffset(createdDay.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        return new TelemetryOrderRecord
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            RobotId = "RB-1",
            ScenarioId = scenarioId ?? ScenarioId,
            MapVersionId = Guid.Empty,
            StartNodeId = "N1",
            TargetNodeId = "N2",
            Status = status,
            AlgorithmVersion = "1.0.0",
            ParametersHash = new string('a', 64),
            CreatedAt = createdAt,
            CompletedAt = completed ? createdAt.AddSeconds(durationSeconds ?? 0) : null,
            ActualDurationSeconds = durationSeconds,
            ActualWaitingSeconds = waitingSeconds,
            ActualDistanceMeters = distanceMeters,
            Replans = replans,
            Conflicts = conflicts,
        };
    }
}
