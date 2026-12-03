using Microsoft.Extensions.Options;

namespace VR.RoutePlanner.Application.Configuration;

/// <summary>
/// Параметры резервирования ресурсов в PostgreSQL, секция <c>Routing:Reservation</c>.
/// Значения читаются <c>ReservationEngine</c>: запас окна, сроки истечения и период свипа.
/// </summary>
public sealed class ReservationOptions
{
    /// <summary>Имя секции конфигурации.</summary>
    public const string SectionName = "Routing:Reservation";

    /// <summary>Запас до и после окна резерва, секунды.</summary>
    public double HeadwaySeconds { get; set; } = 2;

    /// <summary>Сколько секунд ждать перехода <c>RESERVED</c> в <c>OCCUPIED</c>.</summary>
    public double ReservedExpirySeconds { get; set; } = 300;

    /// <summary>Сколько секунд ждать подтверждения состояния для <c>OCCUPIED</c>.</summary>
    public double OccupiedExpirySeconds { get; set; } = 600;

    /// <summary>Писать историю переходов резервов в <c>vrt_ReservationHistory</c>.</summary>
    public bool HistoryEnabled { get; set; } = true;

    /// <summary>Период свипа просроченных резервов, секунды.</summary>
    public double SweepSeconds { get; set; } = 30;

    /// <summary>
    /// Период проверки сторожем офлайна, секунды.
    /// </summary>
    public double WatchdogSeconds { get; set; } = 30;

    /// <summary>Период проверки взаимных блокировок, секунды.</summary>
    public double DeadlockCheckSeconds { get; set; } = 10;

    /// <summary>Сколько секунд цикл ожидания должен продержаться до разбора.</summary>
    public double DeadlockPersistSeconds { get; set; } = 20;

    /// <summary>Сколько секунд ожидание робота считается живым без повторного отказа.</summary>
    public double WaitStaleSeconds { get; set; } = 30;

    /// <summary>
    /// Сколько секунд робот может молчать, держа резервы, до тревоги в журнал.
    /// </summary>
    public double SilentAlarmSeconds { get; set; } = 60;

    /// <summary>
    /// Сколько секунд робот может молчать, держа резервы, до их принудительного освобождения.
    /// Значение больше <see cref="SilentAlarmSeconds"/>: сначала оператор видит тревогу.
    /// </summary>
    public double SilentReleaseSeconds { get; set; } = 300;

    /// <summary>
    /// Сколько раз повторять вставку окон при <c>deadlock detected</c> (<c>40P01</c>) и
    /// <c>serialization_failure</c> (<c>40001</c>). Первая попытка входит в это число.
    /// </summary>
    public int DeadlockRetryCount { get; set; } = 3;

    /// <summary>Базовая пауза перед повтором после deadlock, миллисекунды. Растет с номером попытки.</summary>
    public int DeadlockRetryDelayMs { get; set; } = 50;

    /// <summary>
    /// Проверяет параметры на этапе старта.
    /// </summary>
    /// <returns>Текст ошибки либо <c>null</c>, если параметры корректны.</returns>
    public string? Validate()
    {
        if (HeadwaySeconds < 0)
        {
            return $"Routing:Reservation:HeadwaySeconds не может быть отрицательным, значение {HeadwaySeconds}.";
        }

        if (ReservedExpirySeconds <= 0)
        {
            return $"Routing:Reservation:ReservedExpirySeconds должен быть больше нуля, значение {ReservedExpirySeconds}.";
        }

        if (OccupiedExpirySeconds <= 0)
        {
            return $"Routing:Reservation:OccupiedExpirySeconds должен быть больше нуля, значение {OccupiedExpirySeconds}.";
        }

        if (SweepSeconds <= 0)
        {
            return $"Routing:Reservation:SweepSeconds должен быть больше нуля, значение {SweepSeconds}.";
        }

        if (DeadlockRetryCount < 1)
        {
            return $"Routing:Reservation:DeadlockRetryCount должен быть не меньше единицы, значение {DeadlockRetryCount}.";
        }

        if (DeadlockRetryDelayMs < 0)
        {
            return $"Routing:Reservation:DeadlockRetryDelayMs не может быть отрицательным, значение {DeadlockRetryDelayMs}.";
        }

        if (WatchdogSeconds <= 0)
        {
            return $"Routing:Reservation:WatchdogSeconds должен быть больше нуля, значение {WatchdogSeconds}.";
        }

        if (SilentAlarmSeconds <= 0)
        {
            return $"Routing:Reservation:SilentAlarmSeconds должен быть больше нуля, значение {SilentAlarmSeconds}.";
        }

        if (SilentReleaseSeconds <= SilentAlarmSeconds)
        {
            return $"Routing:Reservation:SilentReleaseSeconds должен быть больше SilentAlarmSeconds ({SilentAlarmSeconds}), значение {SilentReleaseSeconds}.";
        }

        if (DeadlockCheckSeconds <= 0)
        {
            return $"Routing:Reservation:DeadlockCheckSeconds должен быть больше нуля, значение {DeadlockCheckSeconds}.";
        }

        if (DeadlockPersistSeconds <= 0)
        {
            return $"Routing:Reservation:DeadlockPersistSeconds должен быть больше нуля, значение {DeadlockPersistSeconds}.";
        }

        if (WaitStaleSeconds <= 0)
        {
            return $"Routing:Reservation:WaitStaleSeconds должен быть больше нуля, значение {WaitStaleSeconds}.";
        }

        return null;
    }
}

/// <summary>
/// Проверка <see cref="ReservationOptions"/> по правилам конфигурации.
/// </summary>
public sealed class ReservationOptionsValidator : IValidateOptions<ReservationOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ReservationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var error = options.Validate();
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
