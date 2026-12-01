namespace VR.RoutePlanner.Application.Configuration;

/// <summary>
/// Параметры выдачи движения участками из секции <c>Routing:Segments</c>.
/// При <see cref="Enabled"/> = <c>false</c> работает прежнее поведение: весь маршрут выдается сразу.
/// </summary>
public sealed class SegmentOptions
{
    /// <summary>Имя вложенной секции конфигурации.</summary>
    public const string SectionName = "Segments";

    /// <summary>Длина участка по времени: до ближайшей безопасной точки за горизонтом, секунды.</summary>
    public double HorizonSeconds { get; set; } = 25;

    /// <summary>Процент прохождения участка, на котором выдается следующий, 1..99.</summary>
    public int ExtendAtPercent { get; set; } = 50;

    /// <summary>Предохранитель: предельное число участков на один заказ.</summary>
    public int MaxSegmentsPerOrder { get; set; } = 50;

    /// <summary>Выключатель участков: при <c>false</c> работает прежнее поведение.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Порог сравнения обхода с ожиданием, секунды: обход выбирается, только если он короче
    /// ожидания больше чем на это значение. Ноль означает сравнение без запаса.
    /// </summary>
    public double DetourPenaltySeconds { get; set; } = 5;

    /// <summary>Проверяет параметры на старте сервиса.</summary>
    /// <returns>Текст ошибки либо <c>null</c>, если параметры корректны.</returns>
    public string? Validate()
    {
        if (HorizonSeconds <= 0)
        {
            return $"Routing:{SectionName}:HorizonSeconds должен быть больше нуля, получено {HorizonSeconds}.";
        }

        if (ExtendAtPercent is < 1 or > 99)
        {
            return $"Routing:{SectionName}:ExtendAtPercent должен быть в диапазоне 1..99, получено {ExtendAtPercent}.";
        }

        if (MaxSegmentsPerOrder <= 0)
        {
            return $"Routing:{SectionName}:MaxSegmentsPerOrder должен быть больше нуля, получено {MaxSegmentsPerOrder}.";
        }

        if (DetourPenaltySeconds < 0)
        {
            return $"Routing:{SectionName}:DetourPenaltySeconds не может быть отрицательным, получено {DetourPenaltySeconds}.";
        }

        return null;
    }
}
