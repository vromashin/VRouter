namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Узел-кандидат цели эвакуации (тип <c>PARKING</c>) с координатами.
/// </summary>
/// <param name="NodeId">Код узла VDA.</param>
/// <param name="X">Координата X, метры.</param>
/// <param name="Y">Координата Y, метры.</param>
public sealed record EvacuationTargetCandidate(string NodeId, double X, double Y);

/// <summary>
/// Контекст выбора цели эвакуации.
/// </summary>
/// <param name="RobotId">Робот-кандидат.</param>
/// <param name="MapId">Карта.</param>
/// <param name="Now">Текущий момент для расчета времени маршрута.</param>
/// <param name="FromNodeId">Узел, где стоит робот.</param>
/// <param name="FromX">Координата X робота.</param>
/// <param name="FromY">Координата Y робота.</param>
/// <param name="Candidates">Узлы <c>PARKING</c> карты.</param>
/// <param name="OccupiedNodes">Занятые узлы: код узла - владелец (робот, стоянка, заказ).</param>
/// <param name="ForbiddenTargets">Запрещенные цели инцидента.</param>
/// <param name="BannedTargets">Цели, еще не доступные по сроку запрета.</param>
public sealed record EvacuationTargetContext(
    string RobotId,
    string MapId,
    DateTimeOffset Now,
    string FromNodeId,
    double FromX,
    double FromY,
    IReadOnlyList<EvacuationTargetCandidate> Candidates,
    IReadOnlyDictionary<string, string> OccupiedNodes,
    IReadOnlySet<string> ForbiddenTargets,
    IReadOnlySet<string> BannedTargets);

/// <summary>
/// Диагностика по одной цели: почему исключена либо выбрана.
/// </summary>
/// <param name="NodeId">Код узла.</param>
/// <param name="Excluded">Цель исключена.</param>
/// <param name="Reason">Код причины либо <c>null</c> у выбранной.</param>
/// <param name="Detail">Подробность: владелец, ресурс, причина отказа маршрута.</param>
public sealed record EvacuationTargetDiagnostic(
    string NodeId,
    bool Excluded,
    string? Reason,
    string? Detail = null);

/// <summary>
/// Итог выбора цели: выбранный узел и полная диагностика исключений.
/// </summary>
/// <param name="TargetNodeId">Выбранная цель либо <c>null</c>.</param>
/// <param name="Diagnostics">Диагностика по всем рассмотренным целям.</param>
public sealed record EvacuationTargetChoice(
    string? TargetNodeId,
    IReadOnlyList<EvacuationTargetDiagnostic> Diagnostics);

/// <summary>
/// Проверка реального маршрута до цели по всем ограничениям трафика (с диагностическим
/// исключением только стоянки кандидата).
/// </summary>
public interface IEvacuationRouteProbe
{
    /// <summary>Строит реальный маршрут и проверяет резервы.</summary>
    /// <param name="request">Запрос проверки.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Допуск маршрута либо причина и владелец конфликта.</returns>
    Task<EvacuationRouteProbeResult> ProbeAsync(EvacuationRouteProbeRequest request, CancellationToken ct);
}

/// <summary>
/// Запрос проверки маршрута эвакуации.
/// </summary>
/// <param name="RobotId">Робот-кандидат.</param>
/// <param name="MapId">Карта.</param>
/// <param name="FromNodeId">Исходный узел.</param>
/// <param name="ToNodeId">Цель.</param>
/// <param name="Start">Начало движения.</param>
public sealed record EvacuationRouteProbeRequest(
    string RobotId,
    string MapId,
    string FromNodeId,
    string ToNodeId,
    DateTimeOffset Start);

/// <summary>
/// Итог проверки маршрута эвакуации.
/// </summary>
/// <param name="Allowed">Маршрут допустим по всем ограничениям.</param>
/// <param name="Reason">Код причины отказа.</param>
/// <param name="Detail">Подробность: ресурс и владелец.</param>
/// <param name="BlockedResourceCode">Код конфликтного ресурса.</param>
/// <param name="BlockedByRobotId">Владелец конфликтного ресурса.</param>
public sealed record EvacuationRouteProbeResult(
    bool Allowed,
    string? Reason = null,
    string? Detail = null,
    string? BlockedResourceCode = null,
    string? BlockedByRobotId = null)
{
    /// <summary>Маршрут допустим.</summary>
    public static EvacuationRouteProbeResult Ok() => new(true);

    /// <summary>Маршрут отвергнут ограничениями.</summary>
    public static EvacuationRouteProbeResult Denied(
        string reason,
        string? detail = null,
        string? blockedResourceCode = null,
        string? blockedByRobotId = null) =>
        new(false, reason, detail, blockedResourceCode, blockedByRobotId);
}

/// <summary>
/// Выбор цели эвакуации: свободные <c>PARKING</c> и транзитные <c>WAYPOINT</c>, ближайшие
/// первыми, без запретных, занятых и без обратного переезда; каждая цель проверяется реальным
/// маршрутом. Слоты <c>WORKING</c> и <c>CHARGING</c> целями не выбираются.
/// </summary>
public static class EvacuationTargetSelector
{
    /// <summary>
    /// Выбирает первую цель, прошедшую все проверки.
    /// </summary>
    /// <param name="context">Контекст выбора.</param>
    /// <param name="probe">Проверка реального маршрута.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Выбранная цель и диагностика исключений.</returns>
    public static async Task<EvacuationTargetChoice> SelectAsync(
        EvacuationTargetContext context,
        IEvacuationRouteProbe probe,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(probe);

        var diagnostics = new List<EvacuationTargetDiagnostic>();

        var ordered = context.Candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.NodeId))
            .DistinctBy(candidate => candidate.NodeId, StringComparer.Ordinal)
            .OrderBy(candidate => DistanceSquared(candidate, context.FromX, context.FromY))
            .ThenBy(candidate => candidate.NodeId, StringComparer.Ordinal)
            .ToList();

        foreach (var candidate in ordered)
        {
            if (string.Equals(candidate.NodeId, context.FromNodeId, StringComparison.Ordinal))
            {
                diagnostics.Add(new(
                    candidate.NodeId,
                    true,
                    EvacuationReasonCodes.TargetReverse,
                    "обратный переезд на исходный узел запрещен"));
                continue;
            }

            if (context.ForbiddenTargets.Contains(candidate.NodeId))
            {
                diagnostics.Add(new(
                    candidate.NodeId,
                    true,
                    EvacuationReasonCodes.TargetForbidden,
                    "цель уже запрещена в инциденте"));
                continue;
            }

            if (context.BannedTargets.Contains(candidate.NodeId))
            {
                diagnostics.Add(new(
                    candidate.NodeId,
                    true,
                    EvacuationReasonCodes.TargetForbidden,
                    "цель на сроке запрета"));
                continue;
            }

            if (context.OccupiedNodes.TryGetValue(candidate.NodeId, out var owner)
                && !string.Equals(owner, context.RobotId, StringComparison.Ordinal))
            {
                diagnostics.Add(new(
                    candidate.NodeId,
                    true,
                    EvacuationReasonCodes.TargetOccupied,
                    owner));
                continue;
            }

            var probeResult = await probe.ProbeAsync(
                new EvacuationRouteProbeRequest(
                    context.RobotId,
                    context.MapId,
                    context.FromNodeId,
                    candidate.NodeId,
                    context.Now),
                ct).ConfigureAwait(false);
            if (!probeResult.Allowed)
            {
                diagnostics.Add(new(
                    candidate.NodeId,
                    true,
                    probeResult.Reason ?? EvacuationReasonCodes.NoRoute,
                    probeResult.Detail
                        ?? (probeResult.BlockedByRobotId is not null
                            ? $"ресурс {probeResult.BlockedResourceCode ?? "нет"} занят роботом {probeResult.BlockedByRobotId}"
                            : null)));
                continue;
            }

            diagnostics.Add(new(candidate.NodeId, false, null));
            return new EvacuationTargetChoice(candidate.NodeId, diagnostics);
        }

        return new EvacuationTargetChoice(null, diagnostics);
    }

    private static double DistanceSquared(EvacuationTargetCandidate candidate, double x, double y)
    {
        var dx = candidate.X - x;
        var dy = candidate.Y - y;
        return dx * dx + dy * dy;
    }
}
