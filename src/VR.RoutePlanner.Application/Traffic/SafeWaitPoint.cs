namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Безопасная точка ожидания: узел типа <c>WAYPOINT</c>, не рабочий и не зарядный.
/// В такой точке робот может стоять, не мешая стеллажам, поэтому только там разрешен
/// сдвиг по времени (ожидание); в середине ребра и в рабочем узле ожидание запрещено.
/// </summary>
public static class SafeWaitPoint
{
    /// <summary>Тип узла, в котором разрешено ожидание.</summary>
    public const string WaypointNodeType = "WAYPOINT";

    /// <summary>Тип рабочего узла: ожидание запрещено, робот мешает стеллажу.</summary>
    public const string WorkingNodeType = "WORKING";

    /// <summary>Тип зарядного узла: ожидание запрещено, узел занят зарядкой.</summary>
    public const string ChargingNodeType = "CHARGING";

    /// <summary>
    /// Является ли узел безопасной точкой ожидания.
    /// </summary>
    /// <param name="nodeType">Тип узла из <c>Nodes.NodeType</c>.</param>
    /// <returns><c>true</c>, если в узле разрешено ждать.</returns>
    public static bool IsSafe(string? nodeType) =>
        !string.IsNullOrWhiteSpace(nodeType)
        && string.Equals(nodeType, WaypointNodeType, StringComparison.Ordinal);
}
