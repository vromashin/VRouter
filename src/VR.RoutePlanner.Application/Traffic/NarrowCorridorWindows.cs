using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Окна синтетического ресурса узкого коридора: добавляются, когда путь задевает
/// реберный или узловой ресурс группы, и перекрывают весь проезд с запасом
/// <c>Traffic:CorridorMarginSeconds</c>.
/// </summary>
public static class NarrowCorridorWindows
{
    /// <summary>Запас окна коридора по умолчанию, секунды.</summary>
    public const double DefaultMarginSeconds = 15.0;

    /// <summary>
    /// Добавляет в набор окон окна ресурсов коридора для всех задетых групп.
    /// </summary>
    /// <param name="mapVersionId">Версия карты.</param>
    /// <param name="windows">Окна ребер и узлов маршрута.</param>
    /// <param name="catalog">Каталог групп; <c>null</c> отключает добавление.</param>
    /// <param name="marginSeconds">Запас до входа и после выхода из группы, секунды.</param>
    /// <returns>Исходные окна и окна ресурсов коридора.</returns>
    public static IReadOnlyList<ReservationWindow> Expand(
        Guid mapVersionId,
        IReadOnlyList<ReservationWindow> windows,
        INarrowCorridorCatalog? catalog,
        double marginSeconds)
    {
        ArgumentNullException.ThrowIfNull(windows);

        if (catalog is null || windows.Count == 0)
        {
            return windows;
        }

        var margin = TimeSpan.FromSeconds(marginSeconds > 0 ? marginSeconds : 0);
        var existing = new HashSet<Guid>();
        var touched = new Dictionary<Guid, (NarrowCorridorResource Group, DateTimeOffset Start, DateTimeOffset End)>();
        var corridorMembers = new Dictionary<Guid, NarrowCorridorResource>();

        foreach (var window in windows)
        {
            existing.Add(window.ResourceId);

            if (window.Kind == TrafficResourceKind.NARROW_CORRIDOR)
            {
                var direct = catalog.FindByResource(mapVersionId, window.ResourceId);
                if (direct is not null)
                {
                    corridorMembers[direct.ResourceId] = direct;
                }

                continue;
            }

            var group = catalog.FindByMember(mapVersionId, window.ResourceId);
            if (group is null)
            {
                continue;
            }

            if (!touched.TryGetValue(group.ResourceId, out var span))
            {
                touched[group.ResourceId] = (group, window.StartTime, window.EndTime);
                continue;
            }

            touched[group.ResourceId] = (
                group,
                window.StartTime < span.Start ? window.StartTime : span.Start,
                window.EndTime > span.End ? window.EndTime : span.End);
        }

        if (touched.Count == 0)
        {
            return windows;
        }

        var result = new List<ReservationWindow>(windows.Count + touched.Count);
        result.AddRange(windows);

        foreach (var (_, span) in touched)
        {
            if (existing.Contains(span.Group.ResourceId))
            {
                continue;
            }

            result.Add(new ReservationWindow(
                span.Group.ResourceId,
                span.Start - margin,
                span.End + margin,
                TrafficResourceKind.NARROW_CORRIDOR,
                Capacity: 1));
        }

        return result;
    }
}
