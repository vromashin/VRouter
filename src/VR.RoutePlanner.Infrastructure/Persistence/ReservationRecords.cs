namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Строка таблицы <c>public."vrt_Reservation"</c>: резерв ресурса на интервал времени.
/// Пересечения интервалов по одному ресурсу запрещены ограничением БД для статусов
/// <c>RESERVED</c> и <c>OCCUPIED</c>.
/// </summary>
public sealed class ReservationRecord
{
    /// <summary>Идентификатор резерва.</summary>
    public Guid Id { get; set; }

    /// <summary>Серийный номер робота.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Заказ, к которому относится резерв.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Версия карты из <c>vrt_MapVersion.Id</c>.</summary>
    public Guid MapVersionId { get; set; }

    /// <summary>Ресурс из <c>vrt_TrafficResource.Id</c>.</summary>
    public Guid ResourceId { get; set; }

    /// <summary>Сегмент маршрута, зарезервировано под этап 4.</summary>
    public Guid? SegmentId { get; set; }

    /// <summary>Начало интервала <c>[StartTime, EndTime)</c>.</summary>
    public DateTimeOffset StartTime { get; set; }

    /// <summary>Конец интервала.</summary>
    public DateTimeOffset EndTime { get; set; }

    /// <summary>Направление, зарезервировано под этап 6.</summary>
    public short? Direction { get; set; }

    /// <summary>Вид ресурса из <c>TrafficResourceKind</c>: по нему движок применяет правила.</summary>
    public short Kind { get; set; } = 1;

    /// <summary>Статус из <c>ReservationStatus</c>.</summary>
    public short Status { get; set; }

    /// <summary>Создание записи, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Последнее изменение записи, UTC.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_ReservationHistory"</c>: переход статуса резерва.
/// Пишется в той же транзакции, что и изменение резерва.
/// </summary>
public sealed class ReservationHistoryRecord
{
    /// <summary>Идентификатор записи истории.</summary>
    public Guid Id { get; set; }

    /// <summary>Резерв, к которому относится переход.</summary>
    public Guid ReservationId { get; set; }

    /// <summary>Серийный номер робота.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Ресурс из <c>vrt_TrafficResource.Id</c>.</summary>
    public Guid ResourceId { get; set; }

    /// <summary>Статус до перехода; <c>null</c> для создания резерва.</summary>
    public short? FromStatus { get; set; }

    /// <summary>Статус после перехода.</summary>
    public short ToStatus { get; set; }

    /// <summary>Причина перехода.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Момент перехода, UTC.</summary>
    public DateTimeOffset ChangedAt { get; set; }
}
