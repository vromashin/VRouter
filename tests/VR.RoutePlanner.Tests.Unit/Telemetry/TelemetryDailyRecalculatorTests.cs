using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Domain.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Пересчет суточных агрегатов за период: повторный расчет того же дня обновляет строку,
/// а не добавляет вторую, а день без заказов теряет строку.
/// </summary>
public sealed class TelemetryDailyRecalculatorTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);
    private static readonly Guid ScenarioId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task Recalculate_FirstRun_WritesOneRowPerDayAndScenario()
    {
        var store = new FakeStore();
        store.Orders.Add(Order("ORD-1", Day, durationSeconds: 10));
        store.Orders.Add(Order("ORD-2", Day, durationSeconds: 20));
        store.Orders.Add(Order("ORD-3", Day.AddDays(1), durationSeconds: 30));

        var recalculator = new TelemetryDailyRecalculator(store, TimeProvider.System);
        var aggregates = await recalculator.RecalculateAsync(Day, Day.AddDays(1), CancellationToken.None);

        Assert.Equal(2, aggregates.Count);
        Assert.Equal(2, store.Daily.Count);

        var first = store.Daily.Single(row => row.Day == Day);
        Assert.Equal(ScenarioId, first.ScenarioId);
        Assert.Equal(2, first.OrdersCompleted);
        Assert.Equal(15, first.AverageDurationSeconds, 6);
        // Оба заказа созданы в 12:00:00 и завершились за 20 с, период не меньше минуты.
        Assert.Equal(120, first.ThroughputPerHour, 6);
    }

    [Fact]
    public async Task Recalculate_SameDayTwice_UpdatesRowInsteadOfDuplicating()
    {
        var store = new FakeStore();
        store.Orders.Add(Order("ORD-1", Day, durationSeconds: 10));

        var recalculator = new TelemetryDailyRecalculator(store, TimeProvider.System);
        await recalculator.RecalculateAsync(Day, Day, CancellationToken.None);
        var id = Assert.Single(store.Daily).Id;

        store.Orders.Add(Order("ORD-2", Day, durationSeconds: 30));
        await recalculator.RecalculateAsync(Day, Day, CancellationToken.None);

        var row = Assert.Single(store.Daily);
        Assert.Equal(id, row.Id);
        Assert.Equal(2, row.OrdersCompleted);
        Assert.Equal(20, row.AverageDurationSeconds, 6);
        Assert.Equal(20, row.DistanceMeters, 6);
    }

    [Fact]
    public async Task Recalculate_DayWithoutOrders_RemovesStaleRow()
    {
        var store = new FakeStore();
        store.Orders.Add(Order("ORD-1", Day, durationSeconds: 10));

        var recalculator = new TelemetryDailyRecalculator(store, TimeProvider.System);
        await recalculator.RecalculateAsync(Day, Day, CancellationToken.None);
        Assert.Single(store.Daily);

        store.Orders.Clear();
        await recalculator.RecalculateAsync(Day, Day, CancellationToken.None);

        Assert.Empty(store.Daily);
    }

    [Fact]
    public async Task Recalculate_RejectsBackwardsPeriod()
    {
        var recalculator = new TelemetryDailyRecalculator(new FakeStore(), TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => recalculator.RecalculateAsync(Day, Day.AddDays(-1), CancellationToken.None));
    }

    private static TelemetryOrderRecord Order(string orderId, DateOnly day, double durationSeconds)
    {
        var createdAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        return new TelemetryOrderRecord
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            RobotId = "RB-1",
            ScenarioId = ScenarioId,
            MapVersionId = Guid.Empty,
            StartNodeId = "N1",
            TargetNodeId = "N2",
            Status = RobotOrderStatuses.Completed,
            AlgorithmVersion = "1.0.0",
            ParametersHash = new string('a', 64),
            CreatedAt = createdAt,
            CompletedAt = createdAt.AddSeconds(durationSeconds),
            ActualDurationSeconds = durationSeconds,
            ActualWaitingSeconds = 1,
            ActualDistanceMeters = 10,
        };
    }

    private sealed class FakeStore : ITelemetryDailyStore
    {
        public List<TelemetryOrderRecord> Orders { get; } = [];

        public List<TelemetryDailyRecord> Daily { get; } = [];

        public Task<IReadOnlyList<TelemetryOrderRecord>> ReadOrdersAsync(
            DateOnly from,
            DateOnly to,
            CancellationToken ct)
        {
            var orders = Orders
                .Where(order =>
                {
                    var day = DateOnly.FromDateTime(order.CreatedAt.UtcDateTime);
                    return day >= from && day <= to;
                })
                .ToList();

            return Task.FromResult<IReadOnlyList<TelemetryOrderRecord>>(orders);
        }

        public Task<IReadOnlyList<TelemetryDailyRecord>> ReadDailyAsync(
            DateOnly from,
            DateOnly to,
            CancellationToken ct)
        {
            var rows = Daily.Where(row => row.Day >= from && row.Day <= to).ToList();
            return Task.FromResult<IReadOnlyList<TelemetryDailyRecord>>(rows);
        }

        public Task SaveAsync(
            IReadOnlyList<TelemetryDailyRecord> written,
            IReadOnlyList<Guid> removed,
            CancellationToken ct)
        {
            foreach (var id in removed)
            {
                Daily.RemoveAll(row => row.Id == id);
            }

            foreach (var record in written)
            {
                var existing = Daily.FindIndex(row => row.Id == record.Id);
                if (existing >= 0)
                {
                    Daily[existing] = record;
                }
                else
                {
                    Daily.Add(record);
                }
            }

            return Task.CompletedTask;
        }
    }
}
