using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Диспетчер трафика: считает горизонт робота по сохраненному плану и ведет резервы
/// в <see cref="IReservationEngine"/> (таблица <c>vrt_Reservation</c>).
///
/// Резерв ставится только по <c>vrt_TrafficResource.Id</c> и только на то, что робот держит
/// впереди себя: проеханное получает <c>PassedAt</c> и снимается через <c>ReleaseHorizonSeconds</c>.
/// Отказ трафика на <c>state</c> не меняет статус заказа: он только логируется.
/// </summary>
public sealed class TrafficCoordinator : ITrafficCoordinator
{
    /// <summary>Владелец в отказе, если движок не назвал робота-владельца ресурса.</summary>
    private const string UnknownOwner = "неизвестен";

    private readonly ITrafficResourceLookup _lookup;
    private readonly IReservationEngine _engine;
    private readonly IOptions<RoutePlannerOptions> _options;
    private readonly IOptions<ReservationOptions> _reservation;
    private readonly TimeProvider _time;
    private readonly ILogger<TrafficCoordinator> _logger;

    /// <summary>
    /// Создает диспетчер трафика.
    /// </summary>
    /// <param name="lookup">Разрешение ресурсов карты и профиля.</param>
    /// <param name="engine">Движок резервов на PostgreSQL.</param>
    /// <param name="options">Параметры <c>Routing</c>.</param>
    /// <param name="reservation">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал.</param>
    public TrafficCoordinator(
        ITrafficResourceLookup lookup,
        IReservationEngine engine,
        IOptions<RoutePlannerOptions> options,
        IOptions<ReservationOptions> reservation,
        TimeProvider time,
        ILogger<TrafficCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _lookup = lookup;
        _engine = engine;
        _options = options;
        _reservation = reservation;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TrafficReservationResult> TryReserveForOrderAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var resolved = await ResolveAsync(snapshot, planJson, ct).ConfigureAwait(false);
        if (resolved is not { } value)
        {
            return TrafficReservationResult.NoResource(snapshot.MapId);
        }

        var windows = BuildWindows(value.Horizon, _time.GetUtcNow());
        if (windows.Count == 0)
        {
            return MissingEdges(snapshot, value.Horizon) ?? TrafficReservationResult.Accept();
        }

        var request = new ReservationRequest(
            snapshot.SerialNumber,
            OrderId(snapshot),
            value.Map.MapVersionId,
            windows);

        var result = await _engine.TryReserveAsync(request, ct).ConfigureAwait(false);
        if (!result.Accepted)
        {
            var resourceCode = ResourceCode(value.Horizon, result.BlockedResourceId);
            _logger.LogInformation(
                "Робот {Serial}: заказ {Order} не выдан, трафик занят ресурсом {Resource} робота {Owner}",
                snapshot.SerialNumber,
                request.OrderId,
                resourceCode,
                result.BlockedRobotId);

            return TrafficReservationResult.Blocked(
                result.BlockedRobotId ?? UnknownOwner,
                result.BlockedResourceId ?? Guid.Empty,
                resourceCode);
        }

        return MissingEdges(snapshot, value.Horizon) ?? TrafficReservationResult.Accept();
    }

    /// <inheritdoc />
    public async Task<TrafficReservationResult> OnStateAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var resolved = await ResolveAsync(snapshot, planJson, ct).ConfigureAwait(false);
        if (resolved is not { } value)
        {
            return TrafficReservationResult.NoResource(snapshot.MapId);
        }

        // Резервы робота двигаются по фактическому прогрессу: все ресурсы до последнего
        // достигнутого узла переходят в OCCUPIED либо RELEASED (ReservationProgress).
        var changed = await _engine
            .MarkOccupiedAsync(snapshot.SerialNumber, snapshot.LastNodeSequenceId ?? 0, ct)
            .ConfigureAwait(false);

        if (changed > 0)
        {
            _logger.LogDebug(
                "Робот {Serial}: резервов переведено по state до узла {Sequence}: {Count}",
                snapshot.SerialNumber,
                snapshot.LastNodeSequenceId ?? 0,
                changed);
        }

        return MissingEdges(snapshot, value.Horizon) ?? TrafficReservationResult.Accept();
    }

    /// <inheritdoc />
    public async Task<int> ReleaseAsync(string agvSerialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agvSerialNumber);

        // У интерфейса нет причины освобождения: любой вызов ReleaseAsync - это завершение
        // работы робота с заказом (терминальный статус, провал по таймауту, смена заказа).
        var released = await _engine
            .ReleaseAsync(agvSerialNumber, ReservationReleaseReason.Completed, ct)
            .ConfigureAwait(false);

        if (released > 0)
        {
            _logger.LogInformation("Робот {Serial}: снято резервов {Count}", agvSerialNumber, released);
        }

        return released;
    }

    /// <inheritdoc />
    public Task<int> SweepAsync(DateTimeOffset now, CancellationToken ct) =>
        _engine.SweepExpiredAsync(now, ct);

    /// <summary>
    /// Окна резервов по горизонту. В <c>PlanJson</c> нет отметок времени, поэтому точного времени
    /// прибытия на ресурс нет: окно считается по существующему горизонту - весь горизонт от
    /// текущего момента, длиной <c>Routing:ReservationHorizonSeconds</c>, плюс запас
    /// <c>Routing:Reservation:HeadwaySeconds</c> до и после окна.
    /// </summary>
    /// <param name="horizon">Горизонт ресурсов впереди робота.</param>
    /// <param name="now">Текущий момент: начало горизонта.</param>
    /// <returns>Окна в порядке вставки.</returns>
    private IReadOnlyList<ReservationWindow> BuildWindows(TrafficHorizon horizon, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(horizon);

        if (horizon.Entries.Count == 0)
        {
            return [];
        }

        var seconds = _options.Value.ReservationHorizonSeconds;
        var departure = now.AddSeconds(seconds > 0 ? seconds : 1);
        var sources = horizon.Entries
            .Select(entry => new ReservationWindowSource(entry.ResourceId, now, departure));

        return ReservationWindows.Build(sources, _reservation.Value.HeadwaySeconds);
    }

    /// <summary>
    /// Заказ, к которому относится резерв: идентификатор из <c>state</c> либо серийный номер
    /// робота, пока заказ не выдан (резерв ставится до публикации заказа).
    /// </summary>
    /// <param name="snapshot">Снимок робота.</param>
    /// <returns>Идентификатор заказа для <c>vrt_Reservation.OrderId</c>.</returns>
    private static string OrderId(RobotSnapshot snapshot) =>
        string.IsNullOrWhiteSpace(snapshot.OrderId) ? snapshot.SerialNumber : snapshot.OrderId!;

    /// <summary>Код ресурса горизонта по его идентификатору: для журнала и текста отказа.</summary>
    /// <param name="horizon">Горизонт ресурсов.</param>
    /// <param name="resourceId">Ресурс из отказа движка.</param>
    /// <returns>Код ресурса либо идентификатор строкой, если код не найден.</returns>
    private static string ResourceCode(TrafficHorizon horizon, Guid? resourceId)
    {
        if (resourceId is not { } id)
        {
            return UnknownOwner;
        }

        var entry = horizon.Entries.FirstOrDefault(item => item.ResourceId == id);
        return entry?.ResourceCode ?? id.ToString();
    }

    /// <summary>
    /// Ребра плана без ресурса: повод вернуть <c>TRAFFIC_NO_RESOURCE</c> и записать предупреждение,
    /// а не молча пускать (риск Р-5).
    /// </summary>
    private TrafficReservationResult? MissingEdges(RobotSnapshot snapshot, TrafficHorizon horizon)
    {
        if (horizon.MissingEdgeIds.Count == 0)
        {
            return null;
        }

        _logger.LogWarning(
            "Робот {Serial}: ресурс не найден для ребер {Edges} (TRAFFIC_NO_RESOURCE)",
            snapshot.SerialNumber,
            string.Join(", ", horizon.MissingEdgeIds));

        return TrafficReservationResult.NoResource(horizon.MissingEdgeIds[0]);
    }

    /// <summary>
    /// Разрешает ресурсы карты и считает горизонт по плану.
    /// </summary>
    /// <param name="snapshot">Снимок робота.</param>
    /// <param name="planJson">Сохраненный план заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Разрешение и горизонт, либо <c>null</c>, если плана, карты или ресурсов нет.</returns>
    private async Task<(ITrafficResourceMap Map, TrafficHorizon Horizon)?> ResolveAsync(
        RobotSnapshot snapshot,
        string? planJson,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planJson) || string.IsNullOrWhiteSpace(snapshot.MapId))
        {
            return null;
        }

        var options = _options.Value;
        var map = await _lookup
            .GetAsync(snapshot.MapId!, options.DefaultAgvProfile, ct)
            .ConfigureAwait(false);

        if (map is null)
        {
            _logger.LogWarning(
                "Робот {Serial}: ресурсов трафика для карты {Map} и профиля {Profile} нет (TRAFFIC_NO_RESOURCE)",
                snapshot.SerialNumber,
                snapshot.MapId,
                options.DefaultAgvProfile);
            return null;
        }

        var horizon = TrafficHorizonCalculator.Calculate(
            planJson,
            snapshot.LastNodeSequenceId,
            map,
            options);

        return (map, horizon);
    }
}
