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
