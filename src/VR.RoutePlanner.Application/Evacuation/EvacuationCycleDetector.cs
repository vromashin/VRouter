namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Поиск циклов ожидания по графу актуальных отказов <c>CAPACITY_BLOCKED</c>:
/// сильно связные компоненты размера два и более. Граф пересчитывается на каждом тике
/// по живым ребрам неопубликованных задач.
/// </summary>
public static class EvacuationCycleDetector
{
    /// <summary>
    /// Отбирает актуальные ребра: без петель, не старше <paramref name="maxAge"/>,
    /// с известным владельцем и не совпадающие с самим роботом.
    /// </summary>
    /// <param name="edges">Наблюдавшиеся ребра отказов.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="maxAge">Максимальный возраст ребра.</param>
    /// <returns>Отсортированный список актуальных ребер.</returns>
    public static IReadOnlyList<EvacuationEdge> LiveEdges(
        IEnumerable<EvacuationEdge> edges,
        DateTimeOffset now,
        TimeSpan maxAge)
    {
        ArgumentNullException.ThrowIfNull(edges);

        var cutoff = now - maxAge;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<EvacuationEdge>();

        foreach (var edge in edges)
        {
            if (edge is null || edge.ObservedAt < cutoff)
            {
                continue;
            }

            var from = NodeFrom(edge);
            var to = NodeTo(edge);
            if (from is null || to is null || string.Equals(from, to, StringComparison.Ordinal))
            {
                continue;
            }

            var key = string.Join(
                '|',
                from,
                to,
                edge.Kind,
                edge.ResourceCode ?? string.Empty,
                edge.FromNodeId ?? string.Empty,
                edge.ResourceId?.ToString("D") ?? string.Empty,
                edge.Direction?.ToString() ?? string.Empty);
            if (seen.Add(key))
            {
                result.Add(edge);
            }
        }

        result.Sort(CompareEdges);
        return result;
    }

    /// <summary>
    /// Находит SCC размера два и более. Роботы и ребра внутри цикла отсортированы,
    /// порядок циклов детерминирован ключом.
    /// </summary>
    /// <param name="edges">Ребра отказов, включая устаревшие и петли.</param>
    /// <returns>Циклы ожидания.</returns>
    public static IReadOnlyList<EvacuationCycle> FindCycles(IEnumerable<EvacuationEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(edges);

        var all = new List<(string From, string To, EvacuationEdge Edge)>();
        foreach (var edge in edges)
        {
            if (edge is null)
            {
                continue;
            }

            var from = NodeFrom(edge);
            var to = NodeTo(edge);
            if (from is null || to is null || string.Equals(from, to, StringComparison.Ordinal))
            {
                continue;
            }

            all.Add((from, to, edge));
        }

        var adjacency = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (from, to, _) in all)
        {
            if (!adjacency.TryGetValue(from, out var set))
            {
                set = new SortedSet<string>(StringComparer.Ordinal);
                adjacency[from] = set;
            }

            set.Add(to);

            if (!adjacency.ContainsKey(to))
            {
                adjacency[to] = new SortedSet<string>(StringComparer.Ordinal);
            }
        }

        var cycles = new List<EvacuationCycle>();
        foreach (var component in ComputeStronglyConnected(adjacency))
        {
            if (component.Count < 2)
            {
                continue;
            }

            // Роботы узла графа: R:{serial}. Цикл через типизированные узлы (очередь,
            // резерв, активный заказ, физический узел) засчитывается, если в SCC два и более робота.
            var robots = component
                .Where(node => node.StartsWith("R:", StringComparison.Ordinal))
                .Select(node => node[2..])
                .OrderBy(robot => robot, StringComparer.Ordinal)
                .ToList();
            if (robots.Count < 2)
            {
                continue;
            }

            var members = new HashSet<string>(component, StringComparer.Ordinal);
            var internalEdges = all
                .Where(item => members.Contains(item.From) && members.Contains(item.To))
                .Select(item => item.Edge)
                .OrderBy(edge => edge.FromRobotId, StringComparer.Ordinal)
                .ThenBy(edge => edge.ToRobotId, StringComparer.Ordinal)
                .ThenBy(edge => edge.FromNodeKey ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(edge => edge.ToNodeKey ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(edge => edge.ResourceCode ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(edge => edge.FromNodeId ?? string.Empty, StringComparer.Ordinal)
                .ToList();

            cycles.Add(new EvacuationCycle(robots, internalEdges));
        }

        cycles.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        return cycles;
    }

    /// <summary>Типизированный узел источника ребра.</summary>
    /// <param name="edge">Ребро ожидания.</param>
    /// <returns>Ключ узла либо <c>null</c>.</returns>
    public static string? NodeFrom(EvacuationEdge edge)
    {
        if (!string.IsNullOrWhiteSpace(edge.FromRobotId))
        {
            return EvacuationEdge.RobotNode(edge.FromRobotId);
        }

        return string.IsNullOrWhiteSpace(edge.FromNodeKey) ? null : edge.FromNodeKey;
    }

    /// <summary>Типизированный узел цели ребра.</summary>
    /// <param name="edge">Ребро ожидания.</param>
    /// <returns>Ключ узла либо <c>null</c>.</returns>
    public static string? NodeTo(EvacuationEdge edge)
    {
        if (!string.IsNullOrWhiteSpace(edge.ToRobotId))
        {
            return EvacuationEdge.RobotNode(edge.ToRobotId);
        }

        return string.IsNullOrWhiteSpace(edge.ToNodeKey) ? null : edge.ToNodeKey;
    }

    private static int CompareEdges(EvacuationEdge left, EvacuationEdge right)
    {
        var result = string.CompareOrdinal(left.FromRobotId, right.FromRobotId);
        if (result != 0)
        {
            return result;
        }

        result = string.CompareOrdinal(left.ToRobotId, right.ToRobotId);
        if (result != 0)
        {
            return result;
        }

        result = string.CompareOrdinal(left.FromNodeKey ?? string.Empty, right.FromNodeKey ?? string.Empty);
        if (result != 0)
        {
            return result;
        }

        result = string.CompareOrdinal(left.ToNodeKey ?? string.Empty, right.ToNodeKey ?? string.Empty);
        if (result != 0)
        {
            return result;
        }

        result = string.CompareOrdinal(left.ResourceCode ?? string.Empty, right.ResourceCode ?? string.Empty);
        if (result != 0)
        {
            return result;
        }

        result = ((int)left.Kind).CompareTo((int)right.Kind);
        if (result != 0)
        {
            return result;
        }

        return left.ObservedAt.CompareTo(right.ObservedAt);
    }

    /// <summary>
    /// Итеративный Тарьян: рекурсия на глубоком графе отказов может переполнить стек.
    /// </summary>
    private static IReadOnlyList<List<string>> ComputeStronglyConnected(
        SortedDictionary<string, SortedSet<string>> adjacency)
    {
        var nextIndex = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLinks = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var components = new List<List<string>>();

        foreach (var root in adjacency.Keys)
        {
            if (indices.ContainsKey(root))
            {
                continue;
            }

            var work = new Stack<(string Node, IEnumerator<string> Children)>();
            indices[root] = nextIndex;
            lowLinks[root] = nextIndex;
            nextIndex++;
            stack.Push(root);
            onStack.Add(root);
            work.Push((root, adjacency[root].GetEnumerator()));

            while (work.Count > 0)
            {
                var (node, children) = work.Peek();
                if (children.MoveNext())
                {
                    var next = children.Current;
                    if (!indices.ContainsKey(next))
                    {
                        indices[next] = nextIndex;
                        lowLinks[next] = nextIndex;
                        nextIndex++;
                        stack.Push(next);
                        onStack.Add(next);
                        work.Push((next, adjacency[next].GetEnumerator()));
                    }
                    else if (onStack.Contains(next))
                    {
                        lowLinks[node] = Math.Min(lowLinks[node], indices[next]);
                    }

                    continue;
                }

                work.Pop();
                if (work.Count > 0)
                {
                    var parent = work.Peek().Node;
                    lowLinks[parent] = Math.Min(lowLinks[parent], lowLinks[node]);
                }

                if (lowLinks[node] != indices[node])
                {
                    continue;
                }

                var component = new List<string>();
                while (stack.Count > 0)
                {
                    var member = stack.Pop();
                    onStack.Remove(member);
                    component.Add(member);
                    if (string.Equals(member, node, StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                components.Add(component);
            }
        }

        return components;
    }
}
