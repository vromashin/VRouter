using System.Text.Json;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>Событие задачи из топика <c>tasks-events</c>.</summary>
/// <param name="TaskId">Идентификатор задачи WMS.</param>
/// <param name="Status">Статус: <c>Running</c>, <c>Finished</c>, <c>Failed</c> либо <c>Cancelled</c>.</param>
/// <param name="AgvId">Идентификатор робота из события; у наших публикаций это <c>Guid</c> таблицы <c>Agvs</c>.</param>
/// <param name="AgvSerialNumber">Серийный номер робота, если событие его несет.</param>
public sealed record TaskEventMessage(
    string TaskId,
    string Status,
    string? AgvId = null,
    string? AgvSerialNumber = null)
{
    /// <summary>Статус отмены задачи (О-10).</summary>
    public const string CancelledStatus = "Cancelled";

    /// <summary>Событие отменяет задачу.</summary>
    public bool IsCancelled => string.Equals(Status, CancelledStatus, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Разбор событий задач из топика <c>tasks-events</c>.</summary>
public static class TaskEventParser
{
    /// <summary>
    /// Разбирает тело события. Сообщения без <c>TaskId</c> или <c>Status</c> считаются чужими
    /// и пропускаются: в топик пишут и другие сервисы.
    /// </summary>
    /// <param name="payload">Тело сообщения.</param>
    /// <returns>Событие либо <c>null</c>, если тело не разобрано.</returns>
    public static TaskEventMessage? Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var taskId = ReadString(root, "taskId", "TaskId");
            var status = ReadString(root, "status", "Status");
            if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(status))
            {
                return null;
            }

            return new TaskEventMessage(
                taskId,
                status,
                ReadString(root, "agvId", "AgvId"),
                ReadString(root, "agvSerialNumber", "AgvSerialNumber"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Первое непустое строковое либо числовое свойство из списка имен.</summary>
    private static string? ReadString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value))
            {
                continue;
            }

            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            };

            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }
}
