using System.Text.Json;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>Действие задачи WMS.</summary>
public sealed record WmsTaskAction(int ActionOrder, string Location, int ActionType);

/// <summary>Задача WMS из топика <c>simple-tasks</c>.</summary>
/// <param name="TaskId">Идентификатор задачи: ключ дедупликации очереди (О-3).</param>
/// <param name="AreaWmsId">Карта задачи.</param>
/// <param name="CreatedAt">Момент создания у источника; третий ключ порядка очереди (О-2).</param>
/// <param name="Actions">Действия задачи в порядке выполнения.</param>
/// <param name="Priority">Приоритет из payload: меньшее число важнее (О-1), по умолчанию 0.</param>
/// <param name="IsHighestPriority">Флаг payload <c>isHighestPriority</c>: задача выше всех (О-1).</param>
public sealed record WmsTask(
    string TaskId,
    string AreaWmsId,
    DateTimeOffset CreatedAt,
    IReadOnlyList<WmsTaskAction> Actions,
    int Priority = 0,
    bool IsHighestPriority = false);

/// <summary>Разбор сообщений задач WMS.</summary>
public static class WmsTaskParser
{
    /// <summary>Тип действия: подбор груза.</summary>
    public const int PickUp = 0;

    /// <summary>Тип действия: выгрузка груза.</summary>
    public const int DropOff = 1;

    public static WmsTask? Parse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;

            if (!root.TryGetProperty("taskId", out var taskId) || taskId.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var area = root.TryGetProperty("areaWmsId", out var areaElement) && areaElement.ValueKind == JsonValueKind.String
                ? areaElement.GetString() ?? "801"
                : "801";

            var actions = new List<WmsTaskAction>();
            if (root.TryGetProperty("actions", out var actionsElement) && actionsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in actionsElement.EnumerateArray())
                {
                    var order = item.TryGetProperty("actionOrder", out var orderElement) ? orderElement.GetInt32() : 0;
                    var location = item.TryGetProperty("location", out var locationElement)
                        ? locationElement.GetString() ?? string.Empty
                        : string.Empty;
                    var type = item.TryGetProperty("actionType", out var typeElement) ? typeElement.GetInt32() : 0;

                    if (!string.IsNullOrWhiteSpace(location))
                    {
                        actions.Add(new WmsTaskAction(order, location, type));
                    }
                }
            }

            if (actions.Count == 0)
            {
                return null;
            }

            var createdAt = root.TryGetProperty("createdAt", out var createdElement)
                && createdElement.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(createdElement.GetString(), out var parsed)
                    ? parsed
                    : DateTimeOffset.MinValue;

            // Приоритет и флаг высшего приоритета читаются как есть (О-1): отрицательные
            // значения допустимы, отсутствие или иной тип поля дает базовый приоритет WMS.
            var priority = root.TryGetProperty("priority", out var priorityElement)
                && priorityElement.ValueKind == JsonValueKind.Number
                && priorityElement.TryGetInt32(out var parsedPriority)
                    ? parsedPriority
                    : 0;

            var highest = root.TryGetProperty("isHighestPriority", out var highestElement)
                && highestElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                && highestElement.GetBoolean();

            actions.Sort((left, right) => left.ActionOrder.CompareTo(right.ActionOrder));
            return new WmsTask(taskId.GetString()!, area, createdAt, actions, priority, highest);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
