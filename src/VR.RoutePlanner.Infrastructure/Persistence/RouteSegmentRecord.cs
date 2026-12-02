namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Строка таблицы <c>public."vrt_RouteSegment"</c>: участок маршрута в выдаче движения участками.
/// Ключ идемпотентности уникален, поэтому повторная выдача с тем же ключом не создает второй участок.
/// </summary>
public sealed class RouteSegmentRecord
{
    /// <summary>Идентификатор участка.</summary>
    public Guid Id { get; set; }

    /// <summary>Заказ робота.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Серийный номер робота.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Номер участка в заказе, начиная с единицы.</summary>
    public int Sequence { get; set; }

    /// <summary>Номер первого узла участка в плане заказа.</summary>
    public int FirstNodeSequenceId { get; set; }

    /// <summary>Номер последнего узла участка в плане заказа.</summary>
    public int LastNodeSequenceId { get; set; }

    /// <summary>Статус из <c>RouteSegmentStatus</c>: 1 <c>PLANNED</c> ... 7 <c>FAILED</c>.</summary>
    public short Status { get; set; }

    /// <summary>Ключ выдачи: уникален, повторная выдача возвращает тот же участок.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>Момент построения участка, UTC.</summary>
    public DateTimeOffset PlannedAt { get; set; }

    /// <summary>Момент начала движения по участку, UTC; <c>null</c>, пока не начат.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>Момент прохода последнего узла участка, UTC; <c>null</c>, пока не закончен.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Создание записи, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Последнее изменение записи, UTC.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
