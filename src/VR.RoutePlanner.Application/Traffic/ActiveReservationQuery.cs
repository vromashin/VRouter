namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Запрос активных резервов (<c>RESERVED</c>, <c>OCCUPIED</c>) по версии карты, набору ресурсов
/// и интервалу времени. Используется безопасными интервалами этапа 4, чтобы не читать
/// всю таблицу <c>vrt_Reservation</c>.
/// </summary>
/// <param name="MapVersionId">Версия карты <c>vrt_Reservation.MapVersionId</c>: резервы чужих карт не нужны.</param>
/// <param name="ResourceIds">Ресурсы маршрута <c>vrt_TrafficResource.Id</c>; пустой набор означает пустую выборку.</param>
/// <param name="From">Начало интервала интереса: окно ресурса начинается не раньше.</param>
/// <param name="To">Конец интервала интереса: окно ресурса кончается не позже.</param>
public sealed record ActiveReservationQuery(
    Guid MapVersionId,
    IReadOnlyCollection<Guid> ResourceIds,
    DateTimeOffset From,
    DateTimeOffset To)
{
    /// <summary>
    /// Запрос по ресурсам маршрута: интервал берется с запасом, потому что окна резервов шире
    /// времени движения по ресурсу на <c>HeadwaySeconds</c>.
    /// </summary>
    /// <param name="mapVersionId">Версия карты.</param>
    /// <param name="resourceIds">Ресурсы маршрута.</param>
    /// <param name="from">Начало интервала.</param>
    /// <param name="to">Конец интервала.</param>
    /// <returns>Запрос для <see cref="IReservationEngine.GetActiveAsync"/>.</returns>
    public static ActiveReservationQuery ForResources(
        Guid mapVersionId,
        IEnumerable<Guid> resourceIds,
        DateTimeOffset from,
        DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(resourceIds);

        var distinct = resourceIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        return new ActiveReservationQuery(mapVersionId, distinct, from, to);
    }

    /// <summary>Есть ли что выбирать: без ресурсов выборка пустая.</summary>
    public bool HasResources => ResourceIds.Count > 0;

    /// <summary>Пересекается ли интервал интереса с окном резерва.</summary>
    /// <param name="start">Начало окна резерва.</param>
    /// <param name="end">Конец окна резерва.</param>
    /// <returns><c>true</c>, если интервалы перекрываются.</returns>
    public bool Overlaps(DateTimeOffset start, DateTimeOffset end) => From < end && start < To;
}
