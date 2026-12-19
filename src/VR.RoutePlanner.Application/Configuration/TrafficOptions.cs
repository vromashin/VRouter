namespace VR.RoutePlanner.Application.Configuration;

/// <summary>
/// Параметры дорожного движения из секции <c>Routing:Traffic</c>: консервативные габариты робота,
/// запас, окна блокировок и веса приоритета очереди.
/// </summary>
public sealed class TrafficOptions
{
    /// <summary>Имя секции внутри <c>Routing</c>.</summary>
    public const string SectionName = "Traffic";

    /// <summary>Ширина робота в метрах: консервативный габарит для классификации коридоров.</summary>
    public double RobotWidthMeters { get; set; } = 1.2;

    /// <summary>Длина робота в метрах.</summary>
    public double RobotLengthMeters { get; set; } = 1.8;

    /// <summary>Запас с каждой стороны в метрах: прибавляется к ширине робота.</summary>
    public double ClearanceMeters { get; set; } = 0.3;

    /// <summary>Радиус разворота в метрах.</summary>
    public double TurnRadiusMeters { get; set; } = 1.5;

    /// <summary>Окно устойчивой блокировки в секундах: цикл ожиданий короче не считается deadlock.</summary>
    public double DeadlockWindowSeconds { get; set; } = 20;

    /// <summary>Порог голодания в секундах: после него робот получает приоритет выше остальных.</summary>
    public double MaxWaitSeconds { get; set; } = 120;

    /// <summary>Через сколько секунд эскалации заказ получает причину <c>TRAFFIC_DEADLOCK</c>.</summary>
    public double EscalationTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Период публикации метрик трафика в журнал, секунды. Окно короче удобно на стенде,
    /// на промплощадке его можно увеличить.
    /// </summary>
    public double MetricsSeconds { get; set; } = 60;

    /// <summary>Вес времени ожидания в формуле приоритета.</summary>
    public double Alpha { get; set; } = 1;

    /// <summary>Вес близости дедлайна в формуле приоритета.</summary>
    public double Beta { get; set; } = 1;

    /// <summary>Вес бизнес-приоритета в формуле приоритета.</summary>
    public double Gamma { get; set; } = 1;

    /// <summary>
    /// Ширина проезда, при которой коридор ещё направленный: <see cref="RobotWidthMeters"/> + <see cref="ClearanceMeters"/>.
    /// </summary>
    public double RequiredPassageWidthMeters => RobotWidthMeters + ClearanceMeters;

    /// <summary>
    /// Радиус заметаемой окружности при развороте на месте: половина диагонали корпуса
    /// с зазором. Внутри этого радиуса другой робот мешает вращению.
    /// </summary>
    public double RotationRadiusMeters => Math.Sqrt(
        (RobotLengthMeters / 2) * (RobotLengthMeters / 2)
        + (RobotWidthMeters / 2 + ClearanceMeters) * (RobotWidthMeters / 2 + ClearanceMeters));

    /// <summary>
    /// Ручное переопределение радиуса разворота, метры. Ноль означает расчет из габаритов
    /// (<see cref="RotationRadiusMeters"/>). Нужно, когда на объекте требуется запас больше
    /// геометрического: например, если робот разворачивается с грузом, выступающим за корпус.
    /// </summary>
    public double RotationRadiusOverrideMeters { get; set; }

    /// <summary>
    /// Фактический радиус зоны разворота: переопределение, если задано, иначе расчет из габаритов.
    /// </summary>
    public double EffectiveRotationRadiusMeters =>
        RotationRadiusOverrideMeters > 0 ? RotationRadiusOverrideMeters : RotationRadiusMeters;

    /// <summary>
    /// Защитное поле вдоль маршрута, метры: буфер добирает следующие ребра, пока сумма длин
    /// не достигнет этого значения. Не меньше 1,8 м.
    /// </summary>
    public double SafetyFieldMeters { get; set; } = 1.8;

    /// <summary>Максимум буферных ребер на одну базовую проходку ребра горизонта.</summary>
    public int MaxBufferedEdges { get; set; } = 3;

    /// <summary>
    /// Запас окна синтетического ресурса узкого коридора до входа в группу и после выхода,
    /// секунды. Не меньше нуля.
    /// </summary>
    public double CorridorMarginSeconds { get; set; } = 15;

    /// <summary>
    /// Проверяет параметры. Вызывается при старте сервиса и при загрузке карты.
    /// </summary>
    /// <returns>Текст ошибки либо <c>null</c>, если параметры корректны.</returns>
    public string? Validate()
    {
        if (RobotWidthMeters <= 0)
        {
            return $"Routing:Traffic:RobotWidthMeters должен быть больше нуля, получено {RobotWidthMeters}.";
        }

        if (RobotLengthMeters <= 0)
        {
            return $"Routing:Traffic:RobotLengthMeters должен быть больше нуля, получено {RobotLengthMeters}.";
        }

        if (RobotLengthMeters < RobotWidthMeters)
        {
            return $"Routing:Traffic:RobotLengthMeters не может быть меньше RobotWidthMeters, "
                + $"получено Length={RobotLengthMeters}, Width={RobotWidthMeters}.";
        }

        if (ClearanceMeters <= 0)
        {
            return $"Routing:Traffic:ClearanceMeters должен быть больше нуля, получено {ClearanceMeters}.";
        }

        if (TurnRadiusMeters <= 0)
        {
            return $"Routing:Traffic:TurnRadiusMeters должен быть больше нуля, получено {TurnRadiusMeters}.";
        }

        if (DeadlockWindowSeconds <= 0)
        {
            return $"Routing:Traffic:DeadlockWindowSeconds должен быть больше нуля, получено {DeadlockWindowSeconds}.";
        }

        if (MaxWaitSeconds <= 0)
        {
            return $"Routing:Traffic:MaxWaitSeconds должен быть больше нуля, получено {MaxWaitSeconds}.";
        }

        if (EscalationTimeoutSeconds <= 0)
        {
            return $"Routing:Traffic:EscalationTimeoutSeconds должен быть больше нуля, получено {EscalationTimeoutSeconds}.";
        }

        if (MetricsSeconds <= 0)
        {
            return $"Routing:Traffic:MetricsSeconds должен быть больше нуля, получено {MetricsSeconds}.";
        }

        if (RotationRadiusOverrideMeters < 0)
        {
            return $"Routing:Traffic:RotationRadiusOverrideMeters не может быть отрицательным, получено {RotationRadiusOverrideMeters}.";
        }

        if (double.IsNaN(SafetyFieldMeters) || double.IsInfinity(SafetyFieldMeters))
        {
            return $"Routing:Traffic:SafetyFieldMeters должен быть конечным числом, получено {SafetyFieldMeters}.";
        }

        if (SafetyFieldMeters < 1.8)
        {
            return $"Routing:Traffic:SafetyFieldMeters не может быть меньше 1.8, получено {SafetyFieldMeters}.";
        }

        if (MaxBufferedEdges < 1 || MaxBufferedEdges > 32)
        {
            return $"Routing:Traffic:MaxBufferedEdges должен быть в диапазоне 1..32, получено {MaxBufferedEdges}.";
        }

        if (double.IsNaN(CorridorMarginSeconds) || double.IsInfinity(CorridorMarginSeconds) || CorridorMarginSeconds < 0)
        {
            return $"Routing:Traffic:CorridorMarginSeconds должен быть конечным неотрицательным числом, получено {CorridorMarginSeconds}.";
        }

        foreach (var (name, value) in new[] { ("Alpha", Alpha), ("Beta", Beta), ("Gamma", Gamma) })
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return $"Routing:Traffic:{name} должен быть конечным числом, получено {value}.";
            }

            if (value < 0)
            {
                return $"Routing:Traffic:{name} не может быть отрицательным, получено {value}.";
            }
        }

        return null;
    }
}
