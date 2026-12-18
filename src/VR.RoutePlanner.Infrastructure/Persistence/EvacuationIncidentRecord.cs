using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Строка таблицы <c>public."vrt_EvacuationIncident"</c>: устойчивый инцидент эвакуации
/// из цикла <c>CAPACITY_BLOCKED</c> и лимиты попыток, переживающие рестарт.
/// </summary>
[Table("vrt_EvacuationIncident")]
public sealed class EvacuationIncidentRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Устойчивый ключ инцидента: карта, цикл, кандидат.</summary>
    [MaxLength(128)]
    public string IncidentKey { get; set; } = string.Empty;

    /// <summary>Карта.</summary>
    [MaxLength(64)]
    public string MapId { get; set; } = string.Empty;

    /// <summary>Робот-кандидат.</summary>
    [MaxLength(64)]
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Ключ цикла: отсортированные роботы.</summary>
    [MaxLength(512)]
    public string? IncidentCycleKey { get; set; }

    /// <summary>Участники инцидента через запятую.</summary>
    [MaxLength(512)]
    public string? Participants { get; set; }

    /// <summary>Ресурсы инцидента через запятую.</summary>
    [MaxLength(512)]
    public string? Resources { get; set; }

    /// <summary>Исходный узел робота.</summary>
    [MaxLength(64)]
    public string? FromNodeId { get; set; }

    /// <summary>Выбранная цель эвакуации.</summary>
    [MaxLength(64)]
    public string? TargetNodeId { get; set; }

    /// <summary>Заказ-эвакуация.</summary>
    [MaxLength(64)]
    public string? OrderId { get; set; }

    /// <summary>Статус инцидента.</summary>
    [MaxLength(32)]
    public string Status { get; set; } = string.Empty;

    /// <summary>Последняя причина.</summary>
    [MaxLength(256)]
    public string? Reason { get; set; }

    /// <summary>Число попыток за окно.</summary>
    public int Attempts { get; set; }

    /// <summary>Начало окна попыток, UTC.</summary>
    public DateTimeOffset WindowStartedAt { get; set; }

    /// <summary>Момент последней попытки, UTC.</summary>
    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>Пауза до момента, UTC.</summary>
    public DateTimeOffset? PauseUntil { get; set; }

    /// <summary>Запрет цели до момента, UTC.</summary>
    public DateTimeOffset? TargetBannedUntil { get; set; }

    /// <summary>Момент выдачи заказа, UTC.</summary>
    public DateTimeOffset? OrderedAt { get; set; }

    /// <summary>Момент подтвержденного прибытия, UTC.</summary>
    public DateTimeOffset? ArrivedAt { get; set; }

    /// <summary>Запрещенные цели через запятую.</summary>
    [MaxLength(512)]
    public string? ForbiddenTargets { get; set; }

    /// <summary>Инструкция оператора.</summary>
    [MaxLength(256)]
    public string? OperatorResolution { get; set; }

    /// <summary>Момент создания, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Момент изменения, UTC.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
