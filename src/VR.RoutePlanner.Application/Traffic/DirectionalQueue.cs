using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Очередь направленного ресурса в памяти процесса. Ресурс <c>DIRECTIONAL</c> пропускает роботов
/// одного направления: пока направление держит разрешение, противоположное ждет. Переключение
/// направления идет, только когда очередь текущего направления пуста или голова обратной очереди
/// ждет дольше <c>Routing:Traffic:MaxWaitSeconds</c>. Внутри направления порядок задает
/// <see cref="DirectionalQueuePriority"/>, голодающий робот идет раньше остальных.
/// </summary>
public sealed class DirectionalQueue : IDirectionalQueue
{
    private readonly object _sync = new();
    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly Dictionary<Guid, ResourceState> _resources = [];

    /// <summary>
    /// Создает очередь направленных ресурсов.
    /// </summary>
    /// <param name="options">Параметры <c>Routing</c>: секция <c>Traffic</c> с весами и порогом голодания.</param>
    public DirectionalQueue(IOptions<RoutePlannerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public DirectionalQueueDecision Acquire(DirectionalQueueRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RobotId);

        if (request.ResourceId == Guid.Empty)
        {
            throw new ArgumentException("Очередь направления без ресурса: vrt_TrafficResource.Id не задан.", nameof(request));
        }

        if (request.Direction != ReservationDirections.AlongAxis
            && request.Direction != ReservationDirections.AgainstAxis)
        {
            throw new ArgumentException(
                $"Направление проезда должно быть 1 или 2, получено {request.Direction}.",
                nameof(request));
        }

        lock (_sync)
        {
            var options = _options.Value.Traffic;
            var state = GetState(request.ResourceId);

            // Робот уже держит разрешение этого ресурса: повторный запрос в том же направлении
            // ничего не меняет, смена направления снимает выданное разрешение.
            if (state.Holders.TryGetValue(request.RobotId, out var held))
            {
                if (held.Direction == request.Direction)
                {
                    return DirectionalQueueDecision.Allowed(request.Direction);
                }

                state.Holders.Remove(request.RobotId);
            }

            state.Upsert(request, now);

            var sorted = Sorted(state, request.Direction, options, now);
            var place = sorted.FindIndex(entry => string.Equals(entry.RobotId, request.RobotId, StringComparison.Ordinal)) + 1;
            if (place <= 0)
            {
                place = sorted.Count;
            }

            var granted = ChooseDirection(state, options, now);

            // Разрешение выдается только голове допущенного направления и только когда ресурс
            // никем не держится: иначе встречный робот получил бы проезд одновременно с текущим.
            if (state.Holders.Count == 0
                && granted == request.Direction
                && place == 1)
            {
                return DirectionalQueueDecision.Allowed(request.Direction);
            }

            return DirectionalQueueDecision.Waiting(request.Direction, place);
        }
    }

    /// <inheritdoc />
    public bool Confirm(string robotId, Guid resourceId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        lock (_sync)
        {
            if (!_resources.TryGetValue(resourceId, out var state))
            {
                return false;
            }

            if (state.Holders.ContainsKey(robotId))
            {
                return true;
            }

            var entry = state.RemoveWaiting(robotId);
            if (entry is null)
            {
                return false;
            }

            state.Holders[robotId] = new ResourceState.Holder(entry.Direction, now);
            state.GrantedDirection = entry.Direction;

            return true;
        }
    }

    /// <inheritdoc />
    public int DropTask(string taskKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskKey);

        lock (_sync)
        {
            var removed = 0;
            var empty = new List<Guid>();

            foreach (var (resourceId, state) in _resources)
            {
                removed += state.DropTask(taskKey);

                if (state.Holders.Count == 0 && state.Waiting.Count == 0)
                {
                    empty.Add(resourceId);
                }
            }

            foreach (var resourceId in empty)
            {
                _resources.Remove(resourceId);
            }

            return removed;
        }
    }

    /// <inheritdoc />
    public int ReleaseHolders(string robotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        lock (_sync)
        {
            var removed = 0;
            var empty = new List<Guid>();

            foreach (var (resourceId, state) in _resources)
            {
                if (state.Holders.Remove(robotId))
                {
                    removed++;
                }

                if (state.Holders.Count == 0 && state.Waiting.Count == 0)
                {
                    empty.Add(resourceId);
                }
            }

            foreach (var resourceId in empty)
            {
                _resources.Remove(resourceId);
            }

            return removed;
        }
    }

    /// <inheritdoc />
    public int Leave(string robotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        lock (_sync)
        {
            var removed = 0;
            var empty = new List<Guid>();

            foreach (var (resourceId, state) in _resources)
            {
                removed += state.Leave(robotId);

                if (state.Holders.Count == 0 && state.Waiting.Count == 0)
                {
                    empty.Add(resourceId);
                }
            }

            foreach (var resourceId in empty)
            {
                _resources.Remove(resourceId);
            }

            return removed;
        }
    }

    /// <inheritdoc />
    public DirectionalQueueSnapshot Snapshot(DateTimeOffset now)
    {
        lock (_sync)
        {
            var options = _options.Value.Traffic;
            var resources = new List<DirectionalQueueResourceSnapshot>(_resources.Count);

            foreach (var (resourceId, state) in _resources)
            {
                var waiting = new List<DirectionalQueueEntrySnapshot>(state.Waiting.Count);

                foreach (var direction in new[] { ReservationDirections.AlongAxis, ReservationDirections.AgainstAxis })
                {
                    var sorted = Sorted(state, direction, options, now);

                    for (var index = 0; index < sorted.Count; index++)
                    {
                        var entry = sorted[index];
                        waiting.Add(new DirectionalQueueEntrySnapshot(
                            entry.RobotId,
                            direction,
                            index + 1,
                            DirectionalQueuePriority.WaitSeconds(entry.EnqueuedAt, now),
                            DirectionalQueuePriority.Compute(entry.Request, entry.EnqueuedAt, now, options),
                            entry.EnqueuedAt,
                            entry.Request.TaskKey));
                    }
                }

                if (waiting.Count == 0 && state.Holders.Count == 0 && state.GrantedDirection is null)
                {
                    continue;
                }

                // GrantedDirection это только последнее выданное направление: владельцами
                // считаются записи Holders. Направление без держателей владельца не имеет.
                var holders = state.Holders
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new DirectionalQueueHolderSnapshot(
                        pair.Key,
                        pair.Value.Direction,
                        pair.Value.AcquiredAt))
                    .ToList();

                resources.Add(new DirectionalQueueResourceSnapshot(resourceId, state.GrantedDirection, waiting, holders));
            }

            return new DirectionalQueueSnapshot(
                now,
                resources.OrderBy(resource => resource.ResourceId).ToList());
        }
    }

    /// <summary>
    /// Направление, которое сейчас допущено: <c>null</c>, если ресурс кем-то держится или ждать некого.
    /// </summary>
    private static short? ChooseDirection(ResourceState state, TrafficOptions options, DateTimeOffset now)
    {
        if (state.Holders.Count > 0)
        {
            return null;
        }

        if (state.GrantedDirection is not { } granted)
        {
            return Pick(state, options, now);
        }

        // Очередь текущего направления не пуста: обратное получит проезд только по голоданию.
        if (state.WaitingFor(granted).Count == 0)
        {
            return Pick(state, options, now);
        }

        var opposite = Opposite(granted);
        var starving = state.WaitingFor(opposite).Any(entry =>
            DirectionalQueuePriority.IsStarving(entry.EnqueuedAt, now, options));

        return starving ? opposite : granted;
    }

    /// <summary>
    /// Выбор направления, когда ресурс свободен и предыдущее направление очередь не держит:
    /// сначала голодающая голова, затем больший приоритет, затем более ранняя постановка.
    /// </summary>
    private static short? Pick(ResourceState state, TrafficOptions options, DateTimeOffset now)
    {
        var along = state.WaitingFor(ReservationDirections.AlongAxis);
        var against = state.WaitingFor(ReservationDirections.AgainstAxis);

        if (along.Count == 0)
        {
            return against.Count == 0 ? null : ReservationDirections.AgainstAxis;
        }

        if (against.Count == 0)
        {
            return ReservationDirections.AlongAxis;
        }

        var headAlong = Sorted(state, ReservationDirections.AlongAxis, options, now)[0];
        var headAgainst = Sorted(state, ReservationDirections.AgainstAxis, options, now)[0];

        var starvingAlong = DirectionalQueuePriority.IsStarving(headAlong.EnqueuedAt, now, options);
        var starvingAgainst = DirectionalQueuePriority.IsStarving(headAgainst.EnqueuedAt, now, options);

        if (starvingAlong != starvingAgainst)
        {
            return starvingAlong ? ReservationDirections.AlongAxis : ReservationDirections.AgainstAxis;
        }

        var alongPriority = DirectionalQueuePriority.Compute(headAlong.Request, headAlong.EnqueuedAt, now, options);
        var againstPriority = DirectionalQueuePriority.Compute(headAgainst.Request, headAgainst.EnqueuedAt, now, options);

        if (alongPriority != againstPriority)
        {
            return alongPriority > againstPriority
                ? ReservationDirections.AlongAxis
                : ReservationDirections.AgainstAxis;
        }

        return headAlong.EnqueuedAt <= headAgainst.EnqueuedAt
            ? ReservationDirections.AlongAxis
            : ReservationDirections.AgainstAxis;
    }

    /// <summary>
    /// Ожидающие одного направления в порядке допуска: голодающие первыми, затем по приоритету
    /// <c>P</c>, затем по времени постановки и серийному номеру для устойчивого порядка.
    /// </summary>
    private static List<Waiting> Sorted(
        ResourceState state,
        short direction,
        TrafficOptions options,
        DateTimeOffset now) =>
        state.WaitingFor(direction)
            .OrderBy(entry => DirectionalQueuePriority.IsStarving(entry.EnqueuedAt, now, options) ? 0 : 1)
            .ThenByDescending(entry => DirectionalQueuePriority.Compute(entry.Request, entry.EnqueuedAt, now, options))
            .ThenBy(entry => entry.EnqueuedAt)
            .ThenBy(entry => entry.RobotId, StringComparer.Ordinal)
            .ToList();

    /// <summary>Противоположное направление проезда.</summary>
    private static short Opposite(short direction) =>
        direction == ReservationDirections.AlongAxis
            ? ReservationDirections.AgainstAxis
            : ReservationDirections.AlongAxis;

    private ResourceState GetState(Guid resourceId)
    {
        if (!_resources.TryGetValue(resourceId, out var state))
        {
            state = new ResourceState();
            _resources[resourceId] = state;
        }

        return state;
    }

    /// <summary>
    /// Ожидающая запись: робот, направление, время постановки и данные приоритета.
    /// </summary>
    /// <param name="RobotId">Серийный номер робота.</param>
    /// <param name="Direction">Направление проезда.</param>
    /// <param name="EnqueuedAt">Момент постановки в очередь: не меняется при повторных запросах.</param>
    /// <param name="Request">Запрос с источником и бизнес-приоритетом.</param>
    private sealed record Waiting(
        string RobotId,
        short Direction,
        DateTimeOffset EnqueuedAt,
        DirectionalQueueRequest Request);

    /// <summary>
    /// Состояние одного направленного ресурса: выданное направление, держатели и ожидающие.
    /// </summary>
    private sealed class ResourceState
    {
        /// <summary>Направление с разрешением; <c>null</c>, если ресурс еще никого не пропускал.</summary>
        public short? GrantedDirection { get; set; }

        /// <summary>Роботы, получившие разрешение и не освободившие ресурс.</summary>
        public Dictionary<string, Holder> Holders { get; } = new(StringComparer.Ordinal);

        /// <summary>Держатель разрешения: направление и момент подтверждения.</summary>
        /// <param name="Direction">Направление проезда.</param>
        /// <param name="AcquiredAt">Момент подтверждения.</param>
        public sealed record Holder(short Direction, DateTimeOffset AcquiredAt);

        /// <summary>Ожидающие обоих направлений.</summary>
        public List<Waiting> Waiting { get; } = [];

        /// <summary>Ожидающие указанного направления.</summary>
        /// <param name="direction">Направление проезда.</param>
        /// <returns>Записи направления в порядке постановки.</returns>
        public List<Waiting> WaitingFor(short direction) =>
            Waiting.Where(entry => entry.Direction == direction).ToList();

        /// <summary>
        /// Ставит робота в очередь либо обновляет его запрос, сохраняя время постановки:
        /// повторный запрос не двигает робота в конец очереди.
        /// </summary>
        /// <param name="request">Запрос робота.</param>
        /// <param name="now">Текущий момент.</param>
        /// <returns>Запись в очереди.</returns>
        public Waiting Upsert(DirectionalQueueRequest request, DateTimeOffset now)
        {
            for (var index = 0; index < Waiting.Count; index++)
            {
                var existing = Waiting[index];
                if (!string.Equals(existing.RobotId, request.RobotId, StringComparison.Ordinal))
                {
                    continue;
                }

                var updated = existing with { Direction = request.Direction, Request = request };
                Waiting[index] = updated;

                return updated;
            }

            var added = new Waiting(request.RobotId, request.Direction, now, request);
            Waiting.Add(added);

            return added;
        }

        /// <summary>
        /// Снимает ожидание задачи со всех ресурсов: отмена задачи, не получившей разрешения.
        /// </summary>
        /// <param name="taskKey">Ключ задачи в очереди задач.</param>
        /// <returns>Сколько записей ожидания снято.</returns>
        public int DropTask(string taskKey) =>
            Waiting.RemoveAll(entry =>
                string.Equals(entry.Request.TaskKey, taskKey, StringComparison.Ordinal));

        /// <summary>Снимает робота из ожидания.</summary>
        /// <param name="robotId">Серийный номер робота.</param>
        /// <returns>Снятая запись либо <c>null</c>, если робот не ждал.</returns>
        public Waiting? RemoveWaiting(string robotId)
        {
            for (var index = 0; index < Waiting.Count; index++)
            {
                if (!string.Equals(Waiting[index].RobotId, robotId, StringComparison.Ordinal))
                {
                    continue;
                }

                var removed = Waiting[index];
                Waiting.RemoveAt(index);

                return removed;
            }

            return null;
        }

        /// <summary>
        /// Снимает робота из ожидания и из держателей разрешения.
        /// </summary>
        /// <param name="robotId">Серийный номер робота.</param>
        /// <returns>Сколько записей снято.</returns>
        public int Leave(string robotId)
        {
            var removed = RemoveWaiting(robotId) is null ? 0 : 1;

            if (Holders.Remove(robotId))
            {
                removed++;
            }

            return removed;
        }
    }
}
