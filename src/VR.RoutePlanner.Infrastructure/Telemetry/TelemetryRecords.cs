namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Строка таблицы <c>public."vrt_TelemetryOrder"</c>: заказ и его плановые и фактические
/// показатели. Связь с базой <c>rms</c> только по <c>OrderId</c>, <c>RobotId</c> и <c>MapVersionId</c>.
/// </summary>
public sealed class TelemetryOrderRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Заказ вида <c>TSK:</c> или <c>ORD_</c>.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Задача WMS, если есть.</summary>
    public string? TaskId { get; set; }

    /// <summary>Робот.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Сценарий прогона, если прогон идет по справочнику сценариев.</summary>
    public Guid? ScenarioId { get; set; }

    /// <summary>Версия карты, по которой считался маршрут.</summary>
    public Guid MapVersionId { get; set; }

    /// <summary>Начальный узел.</summary>
    public string StartNodeId { get; set; } = string.Empty;

    /// <summary>Целевой узел.</summary>
    public string TargetNodeId { get; set; } = string.Empty;

    /// <summary>Длина по плану, метры.</summary>
    public double PlannedDistanceMeters { get; set; }

    /// <summary>Время по плану, секунды.</summary>
    public double PlannedDurationSeconds { get; set; }

    /// <summary>Ожидание по плану, секунды.</summary>
    public double PlannedWaitingSeconds { get; set; }

    /// <summary>Время расчета маршрута, миллисекунды.</summary>
    public int CalculationTimeMs { get; set; }

    /// <summary>Фактическое время, секунды; <c>null</c>, пока заказ не завершен.</summary>
    public double? ActualDurationSeconds { get; set; }

    /// <summary>Фактическое ожидание, секунды.</summary>
    public double? ActualWaitingSeconds { get; set; }

    /// <summary>Фактический пробег, метры.</summary>
    public double? ActualDistanceMeters { get; set; }

    /// <summary>Число остановок.</summary>
    public int? Stops { get; set; }

    /// <summary>Число перепланирований.</summary>
    public int Replans { get; set; }

    /// <summary>Число конфликтов резервов.</summary>
    public int Conflicts { get; set; }

    /// <summary>Статус: <c>Completed</c>, <c>Failed</c> или <c>Cancelled</c>.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Причина провала или отмены.</summary>
    public string? FailureReason { get; set; }

    /// <summary>Версия кода, посчитавшего маршрут.</summary>
    public string AlgorithmVersion { get; set; } = string.Empty;

    /// <summary>Хеш параметров маршрутизации.</summary>
    public string ParametersHash { get; set; } = string.Empty;

    /// <summary>Создание записи, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Момент завершения заказа, UTC; <c>null</c>, пока заказ идет.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_TelemetrySegment"</c>: участок заказа с плановыми и
/// фактическими метками. Позволяет мерить ожидание по ресурсам.
/// </summary>
public sealed class TelemetrySegmentRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Заказ.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Робот.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Номер участка в заказе, начиная с единицы.</summary>
    public int Sequence { get; set; }

    /// <summary>Номер первого узла участка в плане заказа.</summary>
    public int FirstNodeSequenceId { get; set; }

    /// <summary>Номер последнего узла участка в плане заказа.</summary>
    public int LastNodeSequenceId { get; set; }

    /// <summary>Плановое начало, UTC.</summary>
    public DateTimeOffset PlannedStart { get; set; }

    /// <summary>Плановое окончание, UTC.</summary>
    public DateTimeOffset PlannedEnd { get; set; }

    /// <summary>Фактическое начало, UTC.</summary>
    public DateTimeOffset? ActualStart { get; set; }

    /// <summary>Фактическое окончание, UTC.</summary>
    public DateTimeOffset? ActualEnd { get; set; }

    /// <summary>Ожидание на участке, секунды.</summary>
    public double WaitSeconds { get; set; }

    /// <summary>Число занятых ресурсов участка.</summary>
    public int ResourceCount { get; set; }

    /// <summary>Статус участка.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Причина ожидания или провала.</summary>
    public string? Reason { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_TelemetryAlternative"</c>: рассмотренный вариант маршрута.
/// Ранг 1 - главный вариант, 2-3 - альтернативы; сколько хранить, задает <c>Telemetry:AlternativesLimit</c>.
/// </summary>
public sealed class TelemetryAlternativeRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Заказ.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Ранг варианта: 1 главный, 2-3 альтернативы.</summary>
    public short Rank { get; set; }

    /// <summary>Длина варианта, метры.</summary>
    public double DistanceMeters { get; set; }

    /// <summary>Время варианта, секунды.</summary>
    public double DurationSeconds { get; set; }

    /// <summary>Ожидание варианта, секунды.</summary>
    public double WaitingSeconds { get; set; }

    /// <summary>Оценка <c>J</c> варианта.</summary>
    public double Score { get; set; }

    /// <summary>Вариант выбран к исполнению.</summary>
    public bool Chosen { get; set; }

    /// <summary>Причина выбора или отказа.</summary>
    public string? Reason { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_TelemetrySnapshot"</c>: снимок состояния склада на расчет
/// маршрута, чтобы прогон можно было воспроизвести.
/// </summary>
public sealed class TelemetrySnapshotRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Заказ, на расчете которого снят снимок.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Робот.</summary>
    public string RobotId { get; set; } = string.Empty;

    /// <summary>Момент снимка, UTC.</summary>
    public DateTimeOffset TakenAt { get; set; }

    /// <summary>Число активных роботов.</summary>
    public int ActiveRobots { get; set; }

    /// <summary>Число занятых ресурсов.</summary>
    public int OccupiedResources { get; set; }

    /// <summary>Число зарезервированных ресурсов.</summary>
    public int ReservedResources { get; set; }

    /// <summary>Глубина очереди задач.</summary>
    public int QueuedTasks { get; set; }

    /// <summary>Число узких секций на маршруте.</summary>
    public int NarrowSections { get; set; }

    /// <summary>Число встречных потоков.</summary>
    public int OppositeFlows { get; set; }

    /// <summary>Интенсивность поступления задач, задач в минуту.</summary>
    public double TaskRate { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_TelemetryScenario"</c>: справочник сценариев прогона.
/// Хранит карту, роботов, стартовые позы, параметры, хеш и версию кода.
/// </summary>
public sealed class TelemetryScenarioRecord
{
    /// <summary>Идентификатор сценария.</summary>
    public Guid Id { get; set; }

    /// <summary>Имя сценария.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Идентификатор карты, например 801.</summary>
    public string MapId { get; set; } = string.Empty;

    /// <summary>Число роботов в сценарии.</summary>
    public int RobotCount { get; set; }

    /// <summary>Стартовые позы роботов, JSON.</summary>
    public string StartPoses { get; set; } = "[]";

    /// <summary>Параметры маршрутизации, JSON.</summary>
    public string Parameters { get; set; } = "{}";

    /// <summary>Хеш параметров маршрутизации.</summary>
    public string ParametersHash { get; set; } = string.Empty;

    /// <summary>Версия кода.</summary>
    public string AlgorithmVersion { get; set; } = string.Empty;

    /// <summary>Создание сценария, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Заметки к сценарию.</summary>
    public string? Notes { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_TelemetryDaily"</c>: агрегаты по дню и сценарию.
/// Сырые данные чистятся по сроку хранения, агрегаты остаются бессрочно.
/// </summary>
public sealed class TelemetryDailyRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>День агрегата, UTC.</summary>
    public DateOnly Day { get; set; }

    /// <summary>Сценарий прогона; <c>null</c> для заказов вне сценария.</summary>
    public Guid? ScenarioId { get; set; }

    /// <summary>Число завершенных заказов.</summary>
    public int OrdersCompleted { get; set; }

    /// <summary>Число проваленных и отмененных заказов.</summary>
    public int OrdersFailed { get; set; }

    /// <summary>Среднее время заказа, секунды.</summary>
    public double AverageDurationSeconds { get; set; }

    /// <summary>Медиана времени заказа, секунды.</summary>
    public double MedianDurationSeconds { get; set; }

    /// <summary>95-й перцентиль времени заказа, секунды.</summary>
    public double P95DurationSeconds { get; set; }

    /// <summary>99-й перцентиль времени заказа, секунды.</summary>
    public double P99DurationSeconds { get; set; }

    /// <summary>Среднее ожидание, секунды.</summary>
    public double AverageWaitingSeconds { get; set; }

    /// <summary>Медиана ожидания, секунды.</summary>
    public double MedianWaitingSeconds { get; set; }

    /// <summary>95-й перцентиль ожидания, секунды.</summary>
    public double P95WaitingSeconds { get; set; }

    /// <summary>99-й перцентиль ожидания, секунды.</summary>
    public double P99WaitingSeconds { get; set; }

    /// <summary>Суммарный пробег, метры.</summary>
    public double DistanceMeters { get; set; }

    /// <summary>Число перепланирований.</summary>
    public int Replans { get; set; }

    /// <summary>Число конфликтов резервов.</summary>
    public int Conflicts { get; set; }

    /// <summary>Пропускная способность: завершенных заказов в час.</summary>
    public double ThroughputPerHour { get; set; }

    /// <summary>Момент расчета агрегата, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}
