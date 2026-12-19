using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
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
/// <item>уступает самый низкий по приоритету выхода: внутренние заказы (<c>ORD_</c>, возврат
/// на парковку, автопереезд) ниже задач WMS (<c>TSK:</c>), внутри одной ступени уступает тот,
/// кто встал в ожидание позже;</item>
/// <item>уступающий не должен находиться внутри ребра (коридора): снятие резерва на проезде
/// пустило бы встречного в тот же коридор. Такой цикл уходит оператору без автоматики.</item>
/// </list>
/// </summary>
public sealed class TrafficDeadlockWatchdog
{
    private readonly IReservationEngine _engine;
    private readonly ITrafficWaitRegistry _waits;
    private readonly IRobotOrderFailure _orders;
    private readonly TrafficMetrics _metrics;
    private readonly IOptions<ReservationOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficDeadlockWatchdog> _logger;
    private readonly EvacuationCycleObserver? _evacuation;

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
    /// <param name="metrics">Метрики трафика.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficDeadlockWatchdog(
        IReservationEngine engine,
        ITrafficWaitRegistry waits,
        IRobotOrderFailure orders,
        TrafficMetrics metrics,
        IOptions<ReservationOptions> options,
        TimeProvider time,
        ILogger<TrafficDeadlockWatchdog> logger,
        EvacuationCycleObserver? evacuation = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _engine = engine;
        _waits = waits;
        _orders = orders;
        _metrics = metrics;
        _options = options;
        _time = time;
        _logger = logger;
        _evacuation = evacuation;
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

            // Подтвержденный цикл ожиданий передается наблюдателю эвакуации: если участники
            // свободны и пусты (их заказы уже отменены), координатор выберет жертву перестановки.
            RecordEvacuationCycle(cycle, waits, reservations, now);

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
    /// Записывает ребра цикла ожиданий для эвакуации: робот ждет ресурс, занятый другим
    /// участником цикла. Только подтвержденные владельцы из активных резервов.
    /// </summary>
    private void RecordEvacuationCycle(
        TrafficDeadlockCycle cycle,
        IReadOnlyList<TrafficWait> waits,
        IReadOnlyList<ActiveReservation> reservations,
        DateTimeOffset now)
    {
        if (_evacuation is null)
        {
            return;
        }

        var recorded = 0;
        foreach (var robot in cycle.Robots)
        {
            var wait = waits.FirstOrDefault(item =>
                string.Equals(item.RobotId, robot, StringComparison.Ordinal)
                && item.ResourceId is not null);
            if (wait?.ResourceId is not { } resourceId)
            {
                continue;
            }

            var owner = wait.OwnerRobotId;
            if (string.IsNullOrWhiteSpace(owner))
            {
                owner = reservations
                    .Where(item => item.ResourceId == resourceId && item.IsActive)
                    .OrderBy(item => item.StartTime)
                    .Select(item => item.RobotId)
                    .FirstOrDefault();
            }

            if (string.IsNullOrWhiteSpace(owner)
                || !cycle.Robots.Contains(owner, StringComparer.Ordinal)
                || string.Equals(owner, robot, StringComparison.Ordinal))
            {
                continue;
            }

            var resourceCode = reservations
                .Where(item => item.ResourceId == resourceId && item.IsActive)
                .Select(item => item.ResourceCode)
                .FirstOrDefault(code => !string.IsNullOrWhiteSpace(code));
            if (_evacuation.RecordBlocked(robot, owner, resourceCode, wait.NodeId, now))
            {
                recorded++;
            }
        }

        _logger.LogInformation(
            "TRAFFIC_DEADLOCK: цикл {Robots}, ребер для эвакуации записано {Recorded}, ожиданий {Waits}",
            string.Join(" -> ", cycle.Robots),
            recorded,
            waits.Count);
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

        // Приоритет выхода: сначала уступает внутренний заказ, затем тот, кто встал в ожидание позже.
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var robot in cycle.Robots)
        {
            var orderId = await _orders.GetActiveOrderIdAsync(robot, ct).ConfigureAwait(false);
            ranks[robot] = ExitRank(orderId);
        }

        var victim = cycle.Robots
            .OrderBy(robot => ranks[robot])
            .ThenByDescending(robot => since.TryGetValue(robot, out var at) ? at : DateTimeOffset.MinValue)
            .First();

        var text = string.Join(" -> ", cycle.Robots);

        if (TrafficDeadlockDetector.HoldsEdge(victim, reservations))
        {
            if (_escalated.Add(cycle.Key))
            {
                _metrics.Deadlock(escalated: true);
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

        _metrics.Deadlock(escalated: false);
        _logger.LogError(
            "TRAFFIC_DEADLOCK: цикл {Robots}, заказ робота {Victim} провален с {Reason}, резервы освобождены",
            text,
            victim,
            RobotOrderService.ReasonTrafficDeadlock);

        return victim;
    }

    /// <summary>
    /// Ступень приоритета выхода: чем меньше, тем охотнее робот уступает. Внутренние заказы
    /// (<c>ORD_</c>: возврат на парковку, переезд, операторский запрос) уступают задачам WMS
    /// (<c>TSK:</c>) независимо от времени ожидания. Заказ без номера считается внутренним.
    /// </summary>
    /// <param name="orderId">Номер активного заказа либо <c>null</c>.</param>
    /// <returns>0 для внутренних заказов, 1 для задач WMS.</returns>
    private static int ExitRank(string? orderId) =>
        orderId is not null && orderId.StartsWith("TSK:", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}
