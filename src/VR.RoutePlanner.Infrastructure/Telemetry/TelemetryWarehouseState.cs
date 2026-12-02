using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Счетчики склада для <c>vrt_TelemetrySnapshot</c>: активные роботы из
/// <see cref="IRobotStateReader"/>, занятые и зарезервированные ресурсы из
/// <see cref="IReservationEngine.GetActiveAsync"/> по карте и ресурсам маршрута, глубина очереди
/// задач из <see cref="RobotTaskQueue"/>.
///
/// Любой источник может отсутствовать (резервы выключены, очередь не зарегистрирована):
/// тогда его показатель равен нулю, и снимок все равно пишется.
/// </summary>
public sealed class TelemetryWarehouseState : ITelemetryWarehouseState
{
    private readonly IRobotStateReader? _robots;
    private readonly IReservationEngine? _reservations;
    private readonly RobotTaskQueue? _queue;

    /// <summary>
    /// Создает источник счетчиков склада.
    /// </summary>
    /// <param name="robots">Последние состояния роботов; <c>null</c> — считать нечего.</param>
    /// <param name="reservations">Движок резервов этапа 3; <c>null</c> — резервов нет.</param>
    /// <param name="queue">Очередь задач робота; <c>null</c> — очередь не подключена.</param>
    public TelemetryWarehouseState(
        IRobotStateReader? robots = null,
        IReservationEngine? reservations = null,
        RobotTaskQueue? queue = null)
    {
        _robots = robots;
        _reservations = reservations;
        _queue = queue;
    }

    /// <inheritdoc />
    public async Task<TelemetryWarehouseCounts> GetAsync(
        TelemetryWarehouseQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var activeRobots = 0;
        if (_robots is not null)
        {
            var states = await _robots.GetAllAsync(ct).ConfigureAwait(false);
            activeRobots = states.Count;
        }

        var occupied = 0;
        var reserved = 0;
        if (_reservations is not null && query.ResourceIds.Count > 0)
        {
            var active = await _reservations
                .GetActiveAsync(
                    new ActiveReservationQuery(query.MapVersionId, query.ResourceIds, query.From, query.To),
                    ct)
                .ConfigureAwait(false);

            occupied = active
                .Where(reservation => reservation.Status == ReservationStatus.Occupied)
                .Select(reservation => reservation.ResourceId)
                .Distinct()
                .Count();

            reserved = active
                .Where(reservation => reservation.Status == ReservationStatus.Reserved)
                .Select(reservation => reservation.ResourceId)
                .Distinct()
                .Count();
        }

        return new TelemetryWarehouseCounts(activeRobots, occupied, reserved, _queue?.Count ?? 0);
    }
}
