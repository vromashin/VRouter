using System.Text.Json;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Итог построения окон с буфером: окна, коды ресурсов для диагностики,
/// предупреждения о неполном покрытии или отказ до вызова движка.
/// </summary>
internal sealed record TrafficBufferResult(
    IReadOnlyList<ReservationWindow> Windows,
    IReadOnlyDictionary<Guid, string> ResourceCodes,
    IReadOnlyList<string> Warnings,
    string? FailureCode = null,
    string? FailureMessage = null);

/// <summary>
/// Буфер резервов вдоль маршрута: к окнам горизонта добавляет окна следующих физических ребер,
/// пока сумма длин не достигнет защитного поля. Ограниченная эвристика, не гарантия расстояния.
/// </summary>
internal static class TrafficRouteBufferBuilder
{
    private const string VirtualEdgePrefix = "VIRTUAL_START_";

    /// <summary>
    /// Строит окна горизонта и буфера по временам ресурсов и полному плану заказа.
    /// </summary>
    /// <param name="horizon">Горизонт ресурсов впереди робота.</param>
    /// <param name="map">Разрешение ресурсов карты: источник правил буферных ребер.</param>
    /// <param name="timeline">Времена ресурсов с метаданными прохождений.</param>
    /// <param name="planJson">Полный сохраненный план заказа.</param>
    /// <param name="lastNodeSequenceId">Последний достигнутый узел из <c>state</c>.</param>
    /// <param name="releaseHorizonNodes">Число узлов горизонта из <c>Routing</c>.</param>
    /// <param name="now">Текущий момент: начало горизонта.</param>
    /// <param name="safetyFieldMeters">Защитное поле вдоль маршрута, метры.</param>
    /// <param name="maxBufferedEdges">Максимум буферных ребер на одну базу.</param>
    /// <returns>Окна, коды ресурсов и диагностика.</returns>
    public static TrafficBufferResult Build(
        TrafficHorizon horizon,
        ITrafficResourceMap map,
        RouteTimeline timeline,
        string? planJson,
        int? lastNodeSequenceId,
        int releaseHorizonNodes,
        DateTimeOffset now,
        double safetyFieldMeters,
        int maxBufferedEdges)
    {
        ArgumentNullException.ThrowIfNull(horizon);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(timeline);

        var codes = new Dictionary<Guid, string>();
        var rules = new Dictionary<Guid, ResourceRule>();
        var accumulators = new Dictionary<Guid, WindowAccumulator>();
        var horizonEntries = new Dictionary<Guid, TrafficHorizonEntry>();
        var warnings = new List<string>();

        foreach (var entry in horizon.Entries)
        {
            horizonEntries.TryAdd(entry.ResourceId, entry);
            codes[entry.ResourceId] = entry.ResourceCode;
            var rule = RuleFromHorizon(entry);
            if (rules.TryGetValue(entry.ResourceId, out var existing) && !existing.IsCompatible(rule))
            {
                return Fail(
                    codes,
                    warnings,
                    entry.ResourceCode,
                    $"Ресурс {entry.ResourceCode}: несовместимые Kind/Capacity/направление в горизонте");
            }

            rules[entry.ResourceId] = rule;
        }

        foreach (var entry in timeline.Entries)
        {
            if (entry.ResourceId == Guid.Empty
                || !rules.TryGetValue(entry.ResourceId, out var rule)
                || entry.WindowEnd <= now
                || entry.WindowEnd <= entry.WindowStart)
            {
                continue;
            }

            Accumulate(accumulators, entry.ResourceId, entry.WindowStart, entry.WindowEnd, rule);
        }

        var passages = CollectPassages(timeline);
        var planEdges = ParsePlanEdges(planJson);
        if (planEdges is null || planEdges.Count != passages.Count)
        {
            var code = passages.Count > 0 ? passages[0].EdgeCode : "PlanJson";
            return Fail(
                codes,
                warnings,
                code,
                $"Ребро {code}: полный план не сопоставлен с прохождениями маршрута "
                + $"(план {planEdges?.Count ?? 0}, маршрут {passages.Count})");
        }

        for (var index = 0; index < passages.Count; index++)
        {
            var passage = passages[index];
            var edge = planEdges[index];
            if (!string.Equals(passage.EdgeCode, edge.EdgeId, StringComparison.Ordinal)
                || !string.Equals(passage.FromNodeCode, edge.StartNodeId, StringComparison.Ordinal)
                || !string.Equals(passage.ToNodeCode, edge.EndNodeId, StringComparison.Ordinal))
            {
                return Fail(
                    codes,
                    warnings,
                    passage.EdgeCode,
                    $"Ребро {passage.EdgeCode}: неоднозначное сопоставление с планом "
                    + $"(ребро плана {edge.EdgeId}, {edge.StartNodeId}->{edge.EndNodeId}, "
                    + $"маршрут {passage.FromNodeCode}->{passage.ToNodeCode})");
            }

            if (index > 0 && !string.Equals(planEdges[index - 1].EndNodeId, edge.StartNodeId, StringComparison.Ordinal))
            {
                return Fail(
                    codes,
                    warnings,
                    passage.EdgeCode,
                    $"Ребро {passage.EdgeCode}: разрыв маршрута между ребрами плана");
            }
        }

        if (planEdges.Select(edge => edge.SequenceId).Distinct().Count() != planEdges.Count)
        {
            var code = passages.Count > 0 ? passages[0].EdgeCode : "PlanJson";
            return Fail(codes, warnings, code, $"Ребро {code}: неоднозначные sequenceId ребер плана");
        }

        var start = Math.Max(0, lastNodeSequenceId ?? 0);
        var horizonEnd = start + (2 * Math.Max(0, releaseHorizonNodes));

        for (var index = 0; index < passages.Count; index++)
        {
            var passage = passages[index];
            var planEdge = planEdges[index];

            if (!horizonEntries.TryGetValue(passage.ResourceId, out var horizonEntry)
                || horizonEntry.IsNode
                || planEdge.SequenceId < start
                || planEdge.SequenceId >= horizonEnd
                || passage.WindowEnd <= now
                || passage.WindowEnd <= passage.WindowStart)
            {
                continue;
            }

            if (!IsValidLength(passage.LengthMeters))
            {
                return Fail(
                    codes,
                    warnings,
                    passage.EdgeCode,
                    $"Ребро {passage.EdgeCode}: недопустимая длина {passage.LengthMeters}");
            }

            var sum = passage.LengthMeters;
            var added = 0;
            string? stopReason = null;

            while (sum < safetyFieldMeters)
            {
                if (added >= maxBufferedEdges)
                {
                    stopReason = $"достигнут лимит MaxBufferedEdges={maxBufferedEdges}";
                    break;
                }

                var nextIndex = index + added + 1;
                if (nextIndex >= passages.Count)
                {
                    stopReason = "достигнут конец маршрута";
                    break;
                }

                var candidate = passages[nextIndex];
                if (!IsValidLength(candidate.LengthMeters))
                {
                    return Fail(
                        codes,
                        warnings,
                        candidate.EdgeCode,
                        $"Ребро {candidate.EdgeCode}: недопустимая длина {candidate.LengthMeters}");
                }

                var resource = map.FindEdge(candidate.EdgeCode, candidate.FromNodeCode);
                if (resource is null)
                {
                    return Fail(
                        codes,
                        warnings,
                        candidate.EdgeCode,
                        $"Ребро {candidate.EdgeCode}: ресурс не разрешен картой для узла {candidate.FromNodeCode}");
                }

                if (resource.ResourceType == TrafficResourceType.INDEPENDENT)
                {
                    return Fail(
                        codes,
                        warnings,
                        resource.ResourceCode,
                        $"Ребро {candidate.EdgeCode}: ресурс {resource.ResourceCode} INDEPENDENT, буфер невозможен");
                }

                if (resource.ResourceId == Guid.Empty
                    || resource.ResourceId != candidate.ResourceId)
                {
                    return Fail(
                        codes,
                        warnings,
                        candidate.EdgeCode,
                        $"Ребро {candidate.EdgeCode}: ресурс карты {resource.ResourceId} не совпадает с прохождением {candidate.ResourceId}");
                }

                var direction = ReservationDirections.Resolve(
                    resource.Kind,
                    resource.AxisDirection,
                    resource.Direction);
                var rule = new ResourceRule(
                    resource.Kind,
                    resource.Capacity,
                    direction,
                    IsNode: false);
                if (rules.TryGetValue(resource.ResourceId, out var existing) && !existing.IsCompatible(rule))
                {
                    return Fail(
                        codes,
                        warnings,
                        resource.ResourceCode,
                        $"Ресурс {resource.ResourceCode}: несовместимые Kind/Capacity/направление "
                        + $"(буферное ребро {candidate.EdgeCode})");
                }

                rules[resource.ResourceId] = rule;
                codes[resource.ResourceId] = resource.ResourceCode;
                // Буферное ребро держится своим расчетным окном, а не окном базового:
                // иначе все следующие 1.8 м заняты на время текущего ребра и встречный
                // робот не может пройти после того, как база уже освободилась.
                Accumulate(
                    accumulators,
                    resource.ResourceId,
                    candidate.WindowStart,
                    candidate.WindowEnd,
                    rule);
                sum += candidate.LengthMeters;
                added++;
            }

            if (sum < safetyFieldMeters)
            {
                warnings.Add(
                    $"Буфер ребра {passage.EdgeCode}: неполное покрытие, {stopReason}, "
                    + $"сумма длин {sum:F2} м при SafetyFieldMeters={safetyFieldMeters:F2} м");
            }
        }

        var windows = accumulators.Values
            .Select(accumulator => new ReservationWindow(
                accumulator.ResourceId,
                accumulator.Start,
                accumulator.End,
                accumulator.Rule.Kind,
                accumulator.Rule.Capacity,
                accumulator.Rule.Direction))
            .ToList();

        return new TrafficBufferResult(ReservationWindows.Sort(windows), codes, warnings);
    }

    private static TrafficBufferResult Fail(
        IReadOnlyDictionary<Guid, string> codes,
        IReadOnlyList<string> warnings,
        string code,
        string message) =>
        new([], new Dictionary<Guid, string>(codes), warnings, code, message);

    private static IReadOnlyList<RouteEdgePassage> CollectPassages(RouteTimeline timeline)
    {
        var source = timeline.EdgePassages.Count > 0
            ? timeline.EdgePassages
            : timeline.Entries.Where(entry => !entry.IsNode).SelectMany(entry => entry.EdgePassages);

        return source
            .Where(passage => !passage.EdgeCode.StartsWith(VirtualEdgePrefix, StringComparison.Ordinal))
            .OrderBy(passage => passage.Index)
            .ToList();
    }

    private static ResourceRule RuleFromHorizon(TrafficHorizonEntry entry) =>
        new(
            entry.Kind,
            entry.Capacity,
            ReservationDirections.Resolve(entry.Kind, entry.AxisDirection, entry.Direction),
            entry.IsNode);

    private static void Accumulate(
        Dictionary<Guid, WindowAccumulator> accumulators,
        Guid resourceId,
        DateTimeOffset start,
        DateTimeOffset end,
        ResourceRule rule)
    {
        if (!accumulators.TryGetValue(resourceId, out var accumulator))
        {
            accumulator = new WindowAccumulator(resourceId, start, end, rule);
            accumulators[resourceId] = accumulator;
            return;
        }

        if (start < accumulator.Start)
        {
            accumulator.Start = start;
        }

        if (end > accumulator.End)
        {
            accumulator.End = end;
        }
    }

    private static bool IsValidLength(double lengthMeters) =>
        !double.IsNaN(lengthMeters)
        && !double.IsInfinity(lengthMeters)
        && lengthMeters > 0;

    private static List<PlanEdge>? ParsePlanEdges(string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(planJson);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("edges", out var edges)
                || edges.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = new List<PlanEdge>();
            foreach (var edge in edges.EnumerateArray())
            {
                if (edge.ValueKind != JsonValueKind.Object
                    || !edge.TryGetProperty("sequenceId", out var sequenceValue)
                    || sequenceValue.ValueKind != JsonValueKind.Number
                    || !sequenceValue.TryGetInt32(out var sequence)
                    || !edge.TryGetProperty("edgeId", out var idValue)
                    || idValue.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                var edgeId = idValue.GetString();
                if (string.IsNullOrWhiteSpace(edgeId))
                {
                    return null;
                }

                var startNodeId = edge.TryGetProperty("startNodeId", out var startValue)
                    ? startValue.GetString()
                    : null;
                var endNodeId = edge.TryGetProperty("endNodeId", out var endValue)
                    ? endValue.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(startNodeId) || string.IsNullOrWhiteSpace(endNodeId))
                {
                    return null;
                }

                // Нулевое ребро начала сообщения (узел-якорь и его дубль) может иметь
                // идентификатор как VIRTUAL_START_*, так и без префикса. Физического
                // проезда у self-loop нет, в прохождениях оно не участвует.
                if (edgeId.StartsWith(VirtualEdgePrefix, StringComparison.Ordinal)
                    || string.Equals(startNodeId, endNodeId, StringComparison.Ordinal))
                {
                    continue;
                }

                result.Add(new PlanEdge(edgeId, startNodeId!, endNodeId!, sequence));
            }

            return result;
        }
    }

    private sealed record PlanEdge(string EdgeId, string StartNodeId, string EndNodeId, int SequenceId);

    private sealed record ResourceRule(
        TrafficResourceKind Kind,
        int Capacity,
        short? Direction,
        bool IsNode)
    {
        public bool IsCompatible(ResourceRule other) =>
            IsNode == other.IsNode
            && Kind == other.Kind
            && Capacity == other.Capacity
            && Direction == other.Direction;
    }

    private sealed class WindowAccumulator(
        Guid resourceId,
        DateTimeOffset start,
        DateTimeOffset end,
        ResourceRule rule)
    {
        public Guid ResourceId { get; } = resourceId;

        public DateTimeOffset Start { get; set; } = start;

        public DateTimeOffset End { get; set; } = end;

        public ResourceRule Rule { get; } = rule;
    }
}
