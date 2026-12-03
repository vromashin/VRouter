using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Итог одной проверки сторожа офлайна.
/// </summary>
/// <param name="Alarmed">Роботы, по которым выдана тревога о молчании.</param>
/// <param name="Released">Роботы, чьи резервы сняты принудительно.</param>
public sealed record TrafficWatchdogResult(IReadOnlyList<string> Alarmed, IReadOnlyList<string> Released)
{
    /// <summary>Проверка ничего не сделала: все владельцы резервов живы.</summary>
    public static TrafficWatchdogResult Empty { get; } = new([], []);
}

/// <summary>
/// Сторож офлайна: не дает потерянному роботу держать ресурсы трафика вечно.
///
/// Правило двух ступеней: робот, который молчит дольше <c>SilentAlarmSeconds</c>, попадает
/// в журнал как тревога (оператор должен проверить его физическое положение), а дольше
/// <c>SilentReleaseSeconds</c> — теряет резервы с причиной <c>ROBOT_OFFLINE</c>, и коридор
/// освобождается для остальных.
///
/// Ограничение принято осознанно: после снятия резервов никто не проверяет, что робот
/// действительно убран с ресурса. Поэтому тревога идет раньше снятия, а снятие пишется
/// в историю резервов и журнал уровнем ошибки.
/// </summary>
public sealed class TrafficOfflineWatchdog
{
    private readonly IReservationEngine _engine;
    private readonly IRobotStateReader _states;
    private readonly TrafficMetrics _metrics;
    private readonly IOptions<ReservationOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficOfflineWatchdog> _logger;

    /// <summary>Роботы, замеченные молчащими: серийный номер и начало молчания.</summary>
    private readonly Dictionary<string, DateTimeOffset> _silentSince = new(StringComparer.Ordinal);

    /// <summary>Роботы, по которым тревога уже выдана: чтобы не спамить журнал каждый тик.</summary>
    private readonly HashSet<string> _alarmed = new(StringComparer.Ordinal);

    /// <summary>
    /// Создает сторож офлайна.
    /// </summary>
    /// <param name="engine">Движок резервов на PostgreSQL.</param>
    /// <param name="states">Последние состояния роботов.</param>
    /// <param name="metrics">Метрики трафика.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficOfflineWatchdog(
        IReservationEngine engine,
        IRobotStateReader states,
        TrafficMetrics metrics,
        IOptions<ReservationOptions> options,
        TimeProvider time,
        ILogger<TrafficOfflineWatchdog> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _engine = engine;
        _states = states;
        _metrics = metrics;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Одна проверка: сверяет владельцев активных резервов с живыми состояниями роботов.
    /// </summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Кого оповестили и у кого сняли резервы.</returns>
    public async Task<TrafficWatchdogResult> SweepAsync(CancellationToken ct)
    {
        var options = _options.Value;
        var now = _time.GetUtcNow();

        var owners = await _engine.GetActiveRobotIdsAsync(ct).ConfigureAwait(false);
        if (owners.Count == 0)
        {
            // Живых владельцев нет: накопленные отметки молчания больше не нужны.
            _silentSince.Clear();
            _alarmed.Clear();
            return TrafficWatchdogResult.Empty;
        }

        var alive = (await _states.GetLastSeenAsync(ct).ConfigureAwait(false));

        var alarmed = new List<string>();
        var released = new List<string>();

        foreach (var robot in owners)
        {
            // Молчание считается по времени последнего состояния, а не по фильтру
            // AgvMonitoring:StaleStateSeconds: тот задается под карту и может быть большим.
            if (alive.TryGetValue(robot, out var seen) && (now - seen).TotalSeconds < options.SilentAlarmSeconds)
            {
                Forget(robot);
                continue;
            }

            if (!_silentSince.TryGetValue(robot, out var since))
            {
                // Молчание считается от времени последнего состояния; если его нет вовсе,
                // отсчет начинается с этого тика.
                since = alive.TryGetValue(robot, out var last) ? last : now;
                _silentSince[robot] = since;
            }

            if (alive.TryGetValue(robot, out var fresh) && fresh > since)
            {
                // Состояние пришло: робот жив, отсчет снимается.
                _silentSince[robot] = fresh;
                continue;
            }

            var silentSeconds = (now - since).TotalSeconds;

            if (silentSeconds >= options.SilentReleaseSeconds)
            {
                var count = await _engine
                    .ReleaseAsync(robot, ReservationReleaseReason.RobotOffline, ct)
                    .ConfigureAwait(false);

                _logger.LogError(
                    "Сторож офлайна: робот {Serial} молчит {Silent:F0} с, снято резервов {Count}: " +
                    "коридор освобожден, проверьте физическое положение робота",
                    robot,
                    silentSeconds,
                    count);

                released.Add(robot);
                _metrics.Offline(alarm: false);
                Forget(robot);
                continue;
            }

            if (silentSeconds >= options.SilentAlarmSeconds && _alarmed.Add(robot))
            {
                _logger.LogError(
                    "Сторож офлайна: робот {Serial} молчит {Silent:F0} с и держит ресурсы трафика, " +
                    "резервы будут сняты через {Left:F0} с, нужен разбор",
                    robot,
                    silentSeconds,
                    options.SilentReleaseSeconds - silentSeconds);

                _metrics.Offline(alarm: true);
                alarmed.Add(robot);
            }
        }

        return new TrafficWatchdogResult(alarmed, released);
    }

    /// <summary>Снимает отметки молчания робота: он снова в сети либо резервы уже сняты.</summary>
    /// <param name="robot">Серийный номер робота.</param>
    private void Forget(string robot)
    {
        _silentSince.Remove(robot);
        _alarmed.Remove(robot);
    }
}
