using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Приоритет робота в очереди направленного ресурса:
/// <c>P = base + Alpha * T_wait + Beta * P_deadline + Gamma * P_business</c>.
///
/// Шкалы слагаемых: <c>base</c> 0/50/100 (WMS, авто, оператор), <c>T_wait</c> в секундах,
/// <c>P_deadline</c> и <c>P_business</c> нормированы к 0..100. Чем больше <c>P</c>, тем раньше робот.
/// </summary>
public static class DirectionalQueuePriority
{
    /// <summary>База задач WMS: низшая ступень приоритета.</summary>
    public const double WmsBase = 0;

    /// <summary>База автопереездов на зарядку и в парковку.</summary>
    public const double AutoBase = 50;

    /// <summary>База запросов оператора: высшая ступень приоритета.</summary>
    public const double OperatorBase = 100;

    /// <summary>Верх шкалы <c>P_deadline</c> и <c>P_business</c>.</summary>
    public const double ScoreCap = 100;

    /// <summary>
    /// База приоритета по источнику задачи: WMS 0, авто 50, оператор 100.
    /// </summary>
    /// <param name="source">Источник задачи.</param>
    /// <returns>База приоритета.</returns>
    public static double Base(RobotTaskSource source) => source switch
    {
        RobotTaskSource.Operator => OperatorBase,
        RobotTaskSource.Auto => AutoBase,
        RobotTaskSource.Wms => WmsBase,
        _ => WmsBase,
    };

    /// <summary>
    /// Секунды ожидания в очереди: отрицательное значение считается нулем.
    /// </summary>
    /// <param name="enqueuedAt">Момент постановки в очередь.</param>
    /// <param name="now">Текущий момент.</param>
    /// <returns>Секунды ожидания.</returns>
    public static double WaitSeconds(DateTimeOffset enqueuedAt, DateTimeOffset now) =>
        Math.Max(0, (now - enqueuedAt).TotalSeconds);

    /// <summary>
    /// Достиг ли робот порога голодания <c>Routing:Traffic:MaxWaitSeconds</c>.
    /// </summary>
    /// <param name="enqueuedAt">Момент постановки в очередь.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="options">Параметры <c>Routing:Traffic</c>.</param>
    /// <returns><c>true</c>, если ожидание не меньше порога.</returns>
    public static bool IsStarving(DateTimeOffset enqueuedAt, DateTimeOffset now, TrafficOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WaitSeconds(enqueuedAt, now) >= options.MaxWaitSeconds;
    }

    /// <summary>
    /// Возраст задачи, нормированный к 0..100: <c>MaxWaitSeconds</c> возраста дает верх шкалы.
    /// Чем старше задача, тем выше <c>P_deadline</c>.
    /// </summary>
    /// <param name="createdAt">Момент создания задачи; <c>null</c>, если он неизвестен.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="options">Параметры <c>Routing:Traffic</c>.</param>
    /// <returns>Значение 0..100.</returns>
    public static double Deadline(DateTimeOffset? createdAt, DateTimeOffset now, TrafficOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (createdAt is not { } created)
        {
            return 0;
        }

        var age = Math.Max(0, (now - created).TotalSeconds);
        var scale = options.MaxWaitSeconds > 0 ? options.MaxWaitSeconds : 1;

        return Math.Min(ScoreCap, age / scale * ScoreCap);
    }

    /// <summary>
    /// Бизнес-приоритет к 0..100: флаг <c>isHighestPriority</c> дает верх шкалы, иначе берется
    /// <c>priority</c> задачи WMS, где меньшее число важнее.
    /// </summary>
    /// <param name="businessPriority">Приоритет из payload задачи WMS.</param>
    /// <param name="isHighestPriority">Признак <c>isHighestPriority</c> из payload.</param>
    /// <returns>Значение 0..100.</returns>
    public static double Business(int businessPriority, bool isHighestPriority) =>
        isHighestPriority ? ScoreCap : Math.Clamp(-businessPriority, 0, ScoreCap);

    /// <summary>
    /// Считает <c>P</c> по формуле приоритета на текущий момент.
    /// </summary>
    /// <param name="request">Запрос: источник, приоритет и возраст задачи.</param>
    /// <param name="enqueuedAt">Момент постановки в очередь.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="options">Параметры <c>Routing:Traffic</c>: веса и порог голодания.</param>
    /// <returns>Приоритет: чем больше, тем раньше робот проходит.</returns>
    public static double Compute(
        DirectionalQueueRequest request,
        DateTimeOffset enqueuedAt,
        DateTimeOffset now,
        TrafficOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        return Base(request.Source)
            + (options.Alpha * WaitSeconds(enqueuedAt, now))
            + (options.Beta * Deadline(request.TaskCreatedAt, now, options))
            + (options.Gamma * Business(request.BusinessPriority, request.IsHighestPriority));
    }
}
