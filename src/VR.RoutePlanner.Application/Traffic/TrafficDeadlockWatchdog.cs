using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Итог одной проверки блокировок.
/// </summary>
/// <param name="Cycles">Найденные циклы ожидания.</param>
/// <param name="Escalated">Роботы циклов, переданных оператору: автоматический разбор небезопасен.</param>
/// <param name="Failed">Роботы, чьи заказы провалены ради разрыва цикла.</param>
public sealed record TrafficDeadlockResult(
    IReadOnlyList<TrafficDeadlockCycle> Cycles,
    IReadOnlyList<string> Escalated,
    IReadOnlyList<string> Failed)
{
    /// <summary>Проверка ничего не нашла.</summary>
    public static TrafficDeadlockResult Empty { get; } = new([], [], []);
}

/// <summary>
/// Разбор взаимных блокировок живых роботов.
///
/// Сторож офлайна закрывает случай «робот потерял связь». Здесь другой случай: оба робота живы,
/// каждый ждет ресурс, который держит другой, и никто не двигается. Ожидание трафика больше
/// не проваливает заказ по <c>PROGRESS_TIMEOUT</c>, поэтому такой круг без детектора не
/// разорвется никогда.
///
/// Правила разбора:
/// <list type="bullet">
/// <item>цикл должен простоять <c>DeadlockPersistSeconds</c>, случайные кратковременные
/// пересечения блокировкой не считаются;</item>
/// <item>уступает тот, кто встал в ожидание позже: приоритет у того, кто уже едет;</item>
/// <item>уступающий не должен находиться внутри ребра (коридора): снятие резерва на проезде
/// пустило бы встречного в тот же коридор. Такой цикл уходит оператору без автоматики.</item>
/// </list>
/// </summary>
public sealed class TrafficDeadlockWatchdog
{
    private readonly IReservationEngine _engine;
    private readonly ITrafficWaitRegistry _waits;
    private readonly IRobotOrderFailure _orders;
    private readonly IOptions<ReservationOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficDeadlockWatchdog> _logger;

    /// <summary>Наблюдаемые циклы: ключ участников и момент первого обнаружения.</summary>
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    /// <summary>Циклы, по которым оператор уже оповещен: чтобы не повторять тревогу каждый тик.</summary>
    private readonly HashSet<string> _escalated = new(StringComparer.Ordinal);

    /// <summary>
    /// Создает разбор блокировок.
    /// </summary>
    /// <param name="engine">Движок резервов: активные резервы и владельцы ресурсов.</param>
    /// <param name="waits">Реестр ожиданий трафика.</param>
    /// <param name="orders">Заказы роботов: провал уступающего заказа.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficDeadlockWatchdog(
        IReservationEngine engine,
        ITrafficWaitRegistry waits,
        IRobotOrderFailure orders,
        IOptions<ReservationOptions> options,
        TimeProvider time,
        ILogger<TrafficDeadlockWatchdog> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _engine = engine;
        _waits = waits;
        _orders = orders;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Одна проверка: найти циклы, выдержать их по времени и разобрать.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Что найдено и что сделано.</returns>
    public async Task<TrafficDeadlockResult> CheckAsync(CancellationToken ct)
    {
        var options = _options.Value;
        var now = _time.GetUtcNow();

        var reservations = await _engine.GetAllActiveAsync(ct).ConfigureAwait(false);
        var waits = reservations.Count == 0
            ? []
            : _waits.Snapshot(now, TimeSpan.FromSeconds(options.WaitStaleSeconds));
        var cycles = reservations.Count == 0
            ? []
            : TrafficDeadlockDetector.Find(waits, reservations);

        var escalated = new List<string>();
        var failed = new List<string>();
        var currentKeys = cycles.Select(cycle => cycle.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var cycle in cycles)
        {
            if (!_seen.TryGetValue(cycle.Key, out var since))
            {
                _seen[cycle.Key] = now;
                continue;
            }

            if ((now - since).TotalSeconds < options.DeadlockPersistSeconds)
            {
                continue;
            }

            var victim = await ResolveAsync(cycle, waits, reservations, escalated, ct).ConfigureAwait(false);
            if (victim is null)
            {
                continue;
            }

            failed.Add(victim);
            _seen.Remove(cycle.Key);
            _escalated.Remove(cycle.Key);
        }

        // Распавшиеся циклы забываются: следующий случай снова должен быть замечен и оповещен.
        foreach (var key in _seen.Keys.Where(key => !currentKeys.Contains(key)).ToList())
        {
            _seen.Remove(key);
            _escalated.Remove(key);
        }

        return new TrafficDeadlockResult(cycles, escalated, failed);
    }

    /// <summary>
    /// Разбирает один цикл: уступающего проваливает, если он не находится внутри ребра.
    /// </summary>
    /// <param name="cycle">Найденный цикл.</param>
    /// <param name="waits">Живые ожидания: по ним выбирается самый поздний участник.</param>
    /// <param name="reservations">Активные резервы: проверка, стоит ли робот в ребре.</param>
    /// <param name="escalated">Список для роботов циклов, переданных оператору.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Робот, чей заказ провален, либо <c>null</c>, если автоматика запрещена.</returns>
    private async Task<string?> ResolveAsync(
        TrafficDeadlockCycle cycle,
        IReadOnlyList<TrafficWait> waits,
        IReadOnlyList<ActiveReservation> reservations,
        List<string> escalated,
        CancellationToken ct)
    {
        var since = waits
            .Where(wait => cycle.Robots.Contains(wait.RobotId, StringComparer.Ordinal))
            .ToDictionary(wait => wait.RobotId, wait => wait.Since, StringComparer.Ordinal);

        var victim = cycle.Robots
            .OrderBy(robot => since.TryGetValue(robot, out var at) ? at : DateTimeOffset.MinValue)
            .Last();

        var text = string.Join(" -> ", cycle.Robots);

        if (TrafficDeadlockDetector.HoldsEdge(victim, reservations))
        {
            if (_escalated.Add(cycle.Key))
            {
                _logger.LogError(
                    "TRAFFIC_DEADLOCK: цикл {Robots}, уступающий робот {Victim} находится в ребре, "
                    + "автоматическое снятие резервов запрещено, требуется разбор оператора",
                    text,
                    victim);
                escalated.Add(victim);
            }

            return null;
        }

        await _orders
            .FailOrderAsync(victim, RobotOrderService.ReasonTrafficDeadlock, ct)
            .ConfigureAwait(false);

        _logger.LogError(
            "TRAFFIC_DEADLOCK: цикл {Robots}, заказ робота {Victim} провален с {Reason}, резервы освобождены",
            text,
            victim,
            RobotOrderService.ReasonTrafficDeadlock);

        return victim;
    }
}
