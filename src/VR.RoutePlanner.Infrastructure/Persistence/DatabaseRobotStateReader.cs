using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Mqtt;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Состояние роботов с приоритетом памяти процесса и переходом на таблицу
/// <c>vrt_RobotSession</c>. Нужен, чтобы API видел состояние, записанное процессом Workers.
/// </summary>
public sealed class DatabaseRobotStateReader : IRobotStateReader
{
    private readonly MqttRobotStateReader _memory;
    private readonly IRobotVisualizationReader _visualizations;
    private readonly IRobotSessionRepository _sessions;
    private readonly IOptions<AgvMonitoringOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<DatabaseRobotStateReader> _logger;

    /// <summary>
    /// Создает читатель состояния.
    /// </summary>
    /// <param name="memory">Снимки процесса, читающего MQTT.</param>
    /// <param name="visualizations">Живые позиции из <c>visualization</c>.</param>
    /// <param name="sessions">Хранилище сессий.</param>
    /// <param name="options">Параметры <c>AgvMonitoring</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public DatabaseRobotStateReader(
        MqttRobotStateReader memory,
        IRobotVisualizationReader visualizations,
        IRobotSessionRepository sessions,
        IOptions<AgvMonitoringOptions> options,
        TimeProvider time,
        ILogger<DatabaseRobotStateReader> logger)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(visualizations);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _memory = memory;
        _visualizations = visualizations;
        _sessions = sessions;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<RobotSnapshot?> GetLatestAsync(string serialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        var now = _time.GetUtcNow();
        var stale = TimeSpan.FromSeconds(_options.Value.StaleStateSeconds);

        var fromMemory = await _memory.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);
        if (fromMemory is not null && now - fromMemory.ReceivedAt <= stale)
        {
            return WithVisualization(fromMemory);
        }

        var session = await _sessions.GetAsync(serialNumber, ct).ConfigureAwait(false);
        if (session is null)
        {
            return null;
        }

        if (now - session.LastSeenAt > stale)
        {
            _logger.LogDebug(
                "Состояние робота {Serial} протухло: последнее сообщение {Ago:F1} с назад",
                serialNumber,
                (now - session.LastSeenAt).TotalSeconds);
            return null;
        }

        return WithVisualization(ToSnapshot(session));
    }

    /// <summary>
    /// Подставляет позицию из визуализации, если она свежее состояния.
    /// </summary>
    private RobotSnapshot WithVisualization(RobotSnapshot snapshot)
    {
        var visualization = _visualizations.GetLatest(snapshot.SerialNumber);
        if (visualization is null || visualization.ReceivedAt < snapshot.ReceivedAt)
        {
            return snapshot;
        }

        return snapshot with
        {
            PositionX = visualization.PositionX,
            PositionY = visualization.PositionY,
            Theta = visualization.Theta,
            MapId = visualization.MapId ?? snapshot.MapId,
            BatteryCharge = visualization.BatteryCharge,
        };
    }

    /// <inheritdoc />
    public async Task<RobotSnapshot?> GetLastKnownAsync(string serialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        var fromMemory = await _memory.GetLatestAsync(serialNumber, ct).ConfigureAwait(false);
        if (fromMemory is not null)
        {
            return WithVisualization(fromMemory);
        }

        // Свежесть здесь не проверяется намеренно: для планирования нужна последняя известная
        // позиция. Сразу после рестарта стенда живого state еще нет, и строгая проверка
        // давала ложное «узел не найден» на существующей карте.
        var session = await _sessions.GetAsync(serialNumber, ct).ConfigureAwait(false);

        return session is null ? null : WithVisualization(ToSnapshot(session));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<RobotSnapshot>> GetAllAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var stale = TimeSpan.FromSeconds(_options.Value.StaleStateSeconds);
        var result = new Dictionary<string, RobotSnapshot>(StringComparer.Ordinal);

        foreach (var snapshot in await _memory.GetAllAsync(ct).ConfigureAwait(false))
        {
            if (now - snapshot.ReceivedAt <= stale)
            {
                result[snapshot.SerialNumber] = snapshot;
            }
        }

        return result.Values.ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> GetLastSeenAsync(CancellationToken ct)
    {
        // Основной источник - снимки state в памяти процесса. Таблица vrt_RobotSession может
        // обновляться и по visualization, поэтому она используется только как запасной источник
        // для роботов, по которым в памяти снимков нет (например, в процессе API).
        var seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var memory = await _memory.GetLastSeenAsync(ct).ConfigureAwait(false);

        foreach (var pair in memory)
        {
            seen[pair.Key] = pair.Value;
        }

        foreach (var session in await _sessions.GetAllAsync(ct).ConfigureAwait(false))
        {
            if (!seen.ContainsKey(session.AgvSerialNumber))
            {
                seen[session.AgvSerialNumber] = session.LastSeenAt;
            }
        }

        return seen;
    }

    private static RobotSnapshot ToSnapshot(RobotSession session)
    {
        if (!string.IsNullOrWhiteSpace(session.StateJson)
            && RobotStateParser.TryParse(session.StateJson, out var parsed, out _)
            && parsed is not null)
        {
            return parsed with
            {
                ConnectionState = session.ConnectionState ?? parsed.ConnectionState,
                ReceivedAt = session.LastSeenAt,
            };
        }

        return new RobotSnapshot(
            session.AgvSerialNumber,
            session.ConnectionState ?? "UNKNOWN",
            false,
            null,
            0,
            0,
            0,
            0,
            null,
            0,
            Array.Empty<string>(),
            Array.Empty<RobotNodeState>(),
            session.LastSeenAt,
            session.ProtocolVersion ?? string.Empty);
    }
}
