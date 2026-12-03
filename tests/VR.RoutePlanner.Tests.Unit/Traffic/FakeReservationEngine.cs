using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Движок резервов в памяти: проверка окон по перекрытию интервалов на одном ресурсе.
/// Нужен только диспетчеру трафика в юнит-тестах, БД не поднимает.
/// </summary>
internal sealed class FakeReservationEngine : IReservationEngine
{
    private readonly List<Row> _rows = [];

    public List<ReservationRequest> Requests { get; } = [];

    public List<bool> Accepted { get; } = [];

    public List<(string RobotId, int Sequence)> Occupied { get; } = [];

    public List<(string RobotId, ReservationReleaseReason Reason)> Releases { get; } = [];

    public List<DateTimeOffset> Sweeps { get; } = [];

    /// <summary>Резервы в памяти: робот, заказ и окно.</summary>
    public IReadOnlyList<(string RobotId, string OrderId, Guid ResourceId, DateTimeOffset Start, DateTimeOffset End)>
        Rows => _rows.Select(row => (row.RobotId, row.OrderId, row.ResourceId, row.StartTime, row.EndTime)).ToList();

    public Task<ReservationResult> TryReserveAsync(ReservationRequest request, CancellationToken ct)
    {
        Requests.Add(request);

        foreach (var window in request.Windows)
        {
            var conflict = _rows
                .Where(row => row.ResourceId == window.ResourceId
                    && window.Overlaps(row.StartTime, row.EndTime)
                    && !(string.Equals(row.RobotId, request.RobotId, StringComparison.Ordinal)
                        && string.Equals(row.OrderId, request.OrderId, StringComparison.Ordinal)))
                .OrderBy(row => row.StartTime)
                .FirstOrDefault();

            if (conflict is not null)
            {
                Accepted.Add(false);
                return Task.FromResult(ReservationResult.Blocked(
                    conflict.ResourceId,
                    conflict.RobotId,
                    conflict.OrderId,
                    conflict.StartTime,
                    conflict.EndTime));
            }
        }

        foreach (var window in request.Windows)
        {
            _rows.Add(new Row(
                request.RobotId,
                request.OrderId,
                request.MapVersionId,
                window.ResourceId,
                window.StartTime,
                window.EndTime,
                window.Kind,
                window.Direction));
        }

        Accepted.Add(true);
        return Task.FromResult(ReservationResult.Reserved());
    }

    public Task<IReadOnlyList<ActiveReservation>> GetActiveAsync(ActiveReservationQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var resources = new HashSet<Guid>(query.ResourceIds);

        var found = _rows
            .Where(row => row.MapVersionId == query.MapVersionId
                && resources.Contains(row.ResourceId)
                && query.Overlaps(row.StartTime, row.EndTime))
            .Select(row => new ActiveReservation(
                row.ResourceId,
                row.RobotId,
                ReservationStatus.Reserved,
                row.StartTime,
                row.EndTime))
            .ToList();

        return Task.FromResult<IReadOnlyList<ActiveReservation>>(found);
    }

    public Task<IReadOnlyList<ActiveReservation>> GetAllActiveAsync(CancellationToken ct)
    {
        var found = _rows
            .Select(row => new ActiveReservation(
                row.ResourceId,
                row.RobotId,
                ReservationStatus.Reserved,
                row.StartTime,
                row.EndTime,
                row.Kind,
                row.Direction))
            .ToList();

        return Task.FromResult<IReadOnlyList<ActiveReservation>>(found);
    }

    public Task<IReadOnlyList<string>> GetActiveRobotIdsAsync(CancellationToken ct)
    {
        var robots = _rows
            .Select(row => row.RobotId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(robot => robot, StringComparer.Ordinal)
            .ToList();

        return Task.FromResult<IReadOnlyList<string>>(robots);
    }

    public Task<int> MarkOccupiedAsync(string robotId, int lastNodeSequenceId, CancellationToken ct)
    {
        Occupied.Add((robotId, lastNodeSequenceId));

        var changed = _rows.Count(row => string.Equals(row.RobotId, robotId, StringComparison.Ordinal));
        return Task.FromResult(changed);
    }

    public Task<int> ReleaseAsync(string robotId, ReservationReleaseReason reason, CancellationToken ct)
    {
        Releases.Add((robotId, reason));

        var released = _rows.RemoveAll(row => string.Equals(row.RobotId, robotId, StringComparison.Ordinal));
        return Task.FromResult(released);
    }

    public Task<int> RefreshHoldsAsync(DateTimeOffset now, CancellationToken ct) =>

        Task.FromResult(0);


    public Task<int> SweepExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        Sweeps.Add(now);

        var expired = _rows.RemoveAll(row => row.EndTime < now);
        return Task.FromResult(expired);
    }

    /// <summary>Резерв в памяти.</summary>
    private sealed record Row(
        string RobotId,
        string OrderId,
        Guid MapVersionId,
        Guid ResourceId,
        DateTimeOffset StartTime,
        DateTimeOffset EndTime,
        TrafficResourceKind Kind = TrafficResourceKind.EXCLUSIVE,
        short? Direction = null);
}
