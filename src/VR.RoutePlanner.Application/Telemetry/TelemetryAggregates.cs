using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Application.Telemetry;

/// <summary>
/// Агрегаты одного дня и одного сценария: счетчики заказов, перцентили времени и ожидания,
/// пробег, перепланирования, конфликты, пропускная способность и доли незавершенных
/// и заблокированных заказов. Считается по строкам <c>vrt_TelemetryOrder</c> за день.
/// </summary>
public sealed record TelemetryDailyAggregate
{
    /// <summary>День агрегата, UTC.</summary>
    public required DateOnly Day { get; init; }

    /// <summary>Сценарий прогона; <c>null</c> для заказов вне справочника сценариев.</summary>
    public Guid? ScenarioId { get; init; }

    /// <summary>Всего заказов за день и сценарий.</summary>
    public int Orders { get; init; }

    /// <summary>Завершенные заказы.</summary>
    public int OrdersCompleted { get; init; }

    /// <summary>Проваленные заказы, без отмененных.</summary>
    public int OrdersFailed { get; init; }

    /// <summary>Отмененные заказы.</summary>
    public int OrdersCancelled { get; init; }

    /// <summary>Среднее время заказа, секунды.</summary>
    public double AverageDurationSeconds { get; init; }

    /// <summary>Медиана времени заказа, секунды.</summary>
    public double MedianDurationSeconds { get; init; }

    /// <summary>95-й перцентиль времени заказа, секунды.</summary>
    public double P95DurationSeconds { get; init; }

    /// <summary>99-й перцентиль времени заказа, секунды.</summary>
    public double P99DurationSeconds { get; init; }

    /// <summary>Среднее ожидание, секунды.</summary>
    public double AverageWaitingSeconds { get; init; }

    /// <summary>Медиана ожидания, секунды.</summary>
    public double MedianWaitingSeconds { get; init; }

    /// <summary>95-й перцентиль ожидания, секунды.</summary>
    public double P95WaitingSeconds { get; init; }

    /// <summary>99-й перцентиль ожидания, секунды.</summary>
    public double P99WaitingSeconds { get; init; }

    /// <summary>Суммарный пробег, метры.</summary>
    public double DistanceMeters { get; init; }

    /// <summary>Суммарное число перепланирований.</summary>
    public int Replans { get; init; }

    /// <summary>Суммарное число конфликтов резервов.</summary>
    public int Conflicts { get; init; }

    /// <summary>Пропускная способность: завершенных заказов в час за фактический период выборки.</summary>
    public double ThroughputPerHour { get; init; }

    /// <summary>Доля заказов без завершения.</summary>
    public double IncompleteShare { get; init; }

    /// <summary>Доля заказов, у которых были конфликты резервов.</summary>
    public double BlockedShare { get; init; }

    /// <summary>Средний пробег одного заказа, метры: компонент <c>D</c> метрики.</summary>
    public double AverageDistanceMeters => Orders == 0 ? 0 : DistanceMeters / Orders;

    /// <summary>Среднее число перепланирований: компонент <c>R</c> метрики.</summary>
    public double AverageReplans => Orders == 0 ? 0 : (double)Replans / Orders;

    /// <summary>Среднее число конфликтов: компонент <c>C</c> метрики.</summary>
    public double AverageConflicts => Orders == 0 ? 0 : (double)Conflicts / Orders;

    /// <summary>
    /// Оценка <c>J = w1*T + w2*D + w3*W + w4*R + w5*C</c> по весам <c>Telemetry:MetricWeights</c>.
    /// </summary>
    /// <param name="weights">Веса <c>w1..w5</c> в порядке время, пробег, ожидание, перепланирования, конфликты.</param>
    /// <returns>Значение оценки <c>J</c>.</returns>
    public double Score(IReadOnlyList<double> weights) => TelemetryMetricScore.Compute(
        weights,
        AverageDurationSeconds,
        AverageDistanceMeters,
        AverageWaitingSeconds,
        AverageReplans,
        AverageConflicts);
}

/// <summary>
/// Функция оценки <c>J = w1*T + w2*D + w3*W + w4*R + w5*C</c>: <c>T</c> время, <c>D</c> пробег,
/// <c>W</c> ожидание, <c>R</c> перепланирования, <c>C</c> заторы. Веса задаются параметром
/// <c>Telemetry:MetricWeights</c>, поэтому одна и та же выборка при разных весах дает разные
/// значения <c>J</c>.
/// </summary>
public static class TelemetryMetricScore
{
    /// <summary>Считает оценку <c>J</c> по весам и компонентам метрики.</summary>
    /// <param name="weights">Веса <c>w1..w5</c>.</param>
    /// <param name="totalTimeSeconds">Компонент <c>T</c>: время, секунды.</param>
    /// <param name="distanceMeters">Компонент <c>D</c>: пробег, метры.</param>
    /// <param name="waitingSeconds">Компонент <c>W</c>: ожидание, секунды.</param>
    /// <param name="replans">Компонент <c>R</c>: перепланирования.</param>
    /// <param name="conflicts">Компонент <c>C</c>: заторы.</param>
    /// <returns>Значение оценки <c>J</c>.</returns>
    public static double Compute(
        IReadOnlyList<double> weights,
        double totalTimeSeconds,
        double distanceMeters,
        double waitingSeconds,
        double replans,
        double conflicts)
    {
        ArgumentNullException.ThrowIfNull(weights);
        if (weights.Count != TelemetryOptions.MetricWeightCount)
        {
            throw new ArgumentException(
                $"Весов метрики должно быть {TelemetryOptions.MetricWeightCount}, получено {weights.Count}.",
                nameof(weights));
        }

        return (weights[0] * totalTimeSeconds)
            + (weights[1] * distanceMeters)
            + (weights[2] * waitingSeconds)
            + (weights[3] * replans)
            + (weights[4] * conflicts);
    }
}

/// <summary>
/// Расчет суточных агрегатов по строкам <c>vrt_TelemetryOrder</c>. Перцентили считаются тем же
/// способом, что <c>percentile_cont</c> в PostgreSQL: линейная интерполяция по рангу
/// <c>p * (n - 1)</c>, поэтому фоновая запись и представление <c>vw_TelemetryScenarioSummary</c>
/// дают одинаковые значения. Заказы без фактического времени и ожидания в перцентили не входят.
/// </summary>
public static class TelemetryAggregateCalculator
{
    /// <summary>Часов в сутках: границы суточного агрегата.</summary>
    public const double HoursPerDay = 24;

    /// <summary>
    /// Наименьший период пропускной способности, секунды. Без этого предела выборка за секунды
    /// давала бы нереальные сотни заказов в час.
    /// </summary>
    public const double MinimumPeriodSeconds = 60;

    /// <summary>
    /// Пропускная способность за день: завершенные заказы в час по фактической длительности
    /// периода, от создания первого завершенного заказа до завершения последнего, в границах
    /// суток UTC и не меньше <see cref="MinimumPeriodSeconds"/>.
    /// </summary>
    /// <param name="items">Заказы одного дня и сценария.</param>
    /// <param name="day">День агрегата, UTC.</param>
    /// <returns>Завершенных заказов в час; ноль, если завершенных заказов нет.</returns>
    public static double ThroughputPerHour(IReadOnlyList<TelemetryOrderRecord> items, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(items);

        var completed = 0;
        DateTimeOffset? firstCreatedAt = null;
        DateTimeOffset? lastCompletedAt = null;

        foreach (var item in items)
        {
            if (!string.Equals(item.Status, RobotOrderStatuses.Completed, StringComparison.Ordinal))
            {
                continue;
            }

            completed++;
            if (firstCreatedAt is not { } first || item.CreatedAt < first)
            {
                firstCreatedAt = item.CreatedAt;
            }

            if (item.CompletedAt is { } completedAt && (lastCompletedAt is not { } last || completedAt > last))
            {
                lastCompletedAt = completedAt;
            }
        }

        if (completed == 0 || firstCreatedAt is not { } created)
        {
            return 0;
        }

        // Границы суток: период выборки обрезается ими, поэтому сутки из одних коротких
        // заказов дают не 24 часа, а фактическую длительность работы.
        var dayStart = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var dayEnd = dayStart.AddHours(HoursPerDay);
        var start = created > dayStart ? created : dayStart;
        var end = lastCompletedAt is { } finished && finished < dayEnd ? finished : dayEnd;
        var seconds = Math.Max(MinimumPeriodSeconds, (end - start).TotalSeconds);

        return completed / (seconds / 3600);
    }

    /// <summary>
    /// Группирует заказы по дню создания (UTC) и сценарию и считает агрегаты каждой группы.
    /// </summary>
    /// <param name="orders">Заказы за интересующий период.</param>
    /// <returns>Агрегаты по дням и сценариям, упорядоченные по дню и сценарию.</returns>
    public static IReadOnlyList<TelemetryDailyAggregate> Calculate(IEnumerable<TelemetryOrderRecord> orders)
    {
        ArgumentNullException.ThrowIfNull(orders);

        var groups = new Dictionary<(DateOnly Day, Guid? ScenarioId), List<TelemetryOrderRecord>>();
        foreach (var order in orders)
        {
            ArgumentNullException.ThrowIfNull(order);

            var key = (DateOnly.FromDateTime(order.CreatedAt.UtcDateTime), order.ScenarioId);
            if (!groups.TryGetValue(key, out var items))
            {
                items = [];
                groups[key] = items;
            }

            items.Add(order);
        }

        var aggregates = new List<TelemetryDailyAggregate>(groups.Count);
        foreach (var (key, items) in groups)
        {
            aggregates.Add(Build(key.Day, key.ScenarioId, items));
        }

        aggregates.Sort((left, right) =>
        {
            var byDay = left.Day.CompareTo(right.Day);
            if (byDay != 0)
            {
                return byDay;
            }

            return Nullable.Compare(left.ScenarioId, right.ScenarioId);
        });

        return aggregates;
    }

    /// <summary>
    /// Перцентиль по возрастающему ряду значений, как <c>percentile_cont</c>: линейная интерполяция
    /// между соседними значениями. Пустой ряд дает ноль.
    /// </summary>
    /// <param name="sortedAscending">Значения по возрастанию.</param>
    /// <param name="percentile">Доля от 0 до 1, например 0.95.</param>
    /// <returns>Перцентиль.</returns>
    public static double Percentile(IReadOnlyList<double> sortedAscending, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedAscending);

        if (sortedAscending.Count == 0)
        {
            return 0;
        }

        if (percentile <= 0)
        {
            return sortedAscending[0];
        }

        if (percentile >= 1)
        {
            return sortedAscending[^1];
        }

        var rank = percentile * (sortedAscending.Count - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sortedAscending[lower];
        }

        return sortedAscending[lower] + ((sortedAscending[upper] - sortedAscending[lower]) * (rank - lower));
    }

    private static TelemetryDailyAggregate Build(
        DateOnly day,
        Guid? scenarioId,
        List<TelemetryOrderRecord> items)
    {
        var durations = SortedValues(items, order => order.ActualDurationSeconds);
        var waitings = SortedValues(items, order => order.ActualWaitingSeconds);
        var completed = items.Count(order => order.Status == RobotOrderStatuses.Completed);
        var failed = items.Count(order => order.Status == RobotOrderStatuses.Failed);
        var cancelled = items.Count(order => order.Status == RobotOrderStatuses.Cancelled);

        return new TelemetryDailyAggregate
        {
            Day = day,
            ScenarioId = scenarioId,
            Orders = items.Count,
            OrdersCompleted = completed,
            OrdersFailed = failed,
            OrdersCancelled = cancelled,
            AverageDurationSeconds = durations.Count == 0 ? 0 : durations.Average(),
            MedianDurationSeconds = Percentile(durations, 0.5),
            P95DurationSeconds = Percentile(durations, 0.95),
            P99DurationSeconds = Percentile(durations, 0.99),
            AverageWaitingSeconds = waitings.Count == 0 ? 0 : waitings.Average(),
            MedianWaitingSeconds = Percentile(waitings, 0.5),
            P95WaitingSeconds = Percentile(waitings, 0.95),
            P99WaitingSeconds = Percentile(waitings, 0.99),
            DistanceMeters = items.Sum(order => order.ActualDistanceMeters ?? 0),
            Replans = items.Sum(order => order.Replans),
            Conflicts = items.Sum(order => order.Conflicts),
            ThroughputPerHour = ThroughputPerHour(items, day),
            IncompleteShare = items.Count == 0
                ? 0
                : (double)items.Count(order => order.CompletedAt is null) / items.Count,
            BlockedShare = items.Count == 0
                ? 0
                : (double)items.Count(order => order.Conflicts > 0) / items.Count,
        };
    }

    private static List<double> SortedValues(
        List<TelemetryOrderRecord> items,
        Func<TelemetryOrderRecord, double?> selector)
    {
        var values = new List<double>(items.Count);
        foreach (var item in items)
        {
            if (selector(item) is { } value)
            {
                values.Add(value);
            }
        }

        values.Sort();
        return values;
    }
}
