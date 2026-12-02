namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Расчет окон резервов: запас <c>HeadwaySeconds</c> до прибытия и после убытия и
/// сортировка по <c>ResourceId</c>, чтобы вставка шла в одном порядке во всех процессах
/// и не давала взаимных блокировок.
/// </summary>
public static class ReservationWindows
{
    /// <summary>Запас окна из секунд конфигурации.</summary>
    /// <param name="headwaySeconds">Запас в секундах; отрицательное значение считается нулем.</param>
    /// <returns>Запас как <see cref="TimeSpan"/>.</returns>
    public static TimeSpan Headway(double headwaySeconds) =>
        TimeSpan.FromSeconds(Math.Max(0, headwaySeconds));

    /// <summary>
    /// Строит окна из прибытия и убытия: <c>StartTime = Arrival - запас</c>,
    /// <c>EndTime = Departure + запас</c>, затем сортирует по ресурсу.
    /// </summary>
    /// <param name="sources">Окна ресурсов из маршрута.</param>
    /// <param name="headwaySeconds">Запас в секундах.</param>
    /// <returns>Окна в порядке вставки.</returns>
    /// <exception cref="ArgumentException">Окно пустое или ресурс не задан.</exception>
    public static IReadOnlyList<ReservationWindow> Build(
        IEnumerable<ReservationWindowSource> sources,
        double headwaySeconds)
    {
        ArgumentNullException.ThrowIfNull(sources);

        var headway = Headway(headwaySeconds);
        var windows = new List<ReservationWindow>();

        foreach (var source in sources)
        {
            if (source.ResourceId == Guid.Empty)
            {
                throw new ArgumentException("Окно резерва без ресурса: vrt_TrafficResource.Id не задан.", nameof(sources));
            }

            var start = source.Arrival - headway;
            var end = source.Departure + headway;

            if (end <= start)
            {
                throw new ArgumentException(
                    $"Окно ресурса {source.ResourceId} пустое: прибытие {source.Arrival:O}, убытие {source.Departure:O}.",
                    nameof(sources));
            }

            windows.Add(new ReservationWindow(source.ResourceId, start, end, source.Kind, source.Capacity, source.Direction));
        }

        return Sort(windows);
    }

    /// <summary>
    /// Сортирует окна по <c>ResourceId</c>, затем по началу интервала.
    /// </summary>
    /// <param name="windows">Окна резервов.</param>
    /// <returns>Окна в порядке вставки.</returns>
    public static IReadOnlyList<ReservationWindow> Sort(IEnumerable<ReservationWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        // Порядок сравнения Guid у .NET и PostgreSQL разный, но он одинаков во всех процессах
        // сервиса: для сериализации блокировок этого достаточно, требуется лишь один и тот же порядок.
        return windows
            .OrderBy(window => window.ResourceId)
            .ThenBy(window => window.StartTime)
            .ToList();
    }
}
