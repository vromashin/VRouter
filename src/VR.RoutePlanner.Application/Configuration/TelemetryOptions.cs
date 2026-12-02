using System.Globalization;
using Microsoft.Extensions.Options;

namespace VR.RoutePlanner.Application.Configuration;

/// <summary>
/// Параметры телеметрии маршрутов, секция <c>Telemetry</c>. Телеметрия пишется в отдельную базу
/// <c>vrp_telemetry</c>; пустая строка подключения выключает ее целиком, сервис работает как раньше.
/// </summary>
public sealed class TelemetryOptions
{
    /// <summary>Имя секции конфигурации.</summary>
    public const string SectionName = "Telemetry";

    /// <summary>Число весов метрики <c>J = w1*T + w2*D + w3*W + w4*R + w5*C</c>.</summary>
    public const int MetricWeightCount = 5;

    /// <summary>
    /// Строка подключения к базе <c>vrp_telemetry</c>. Пустое значение выключает телеметрию:
    /// ни контекст базы, ни фоновый писатель не регистрируются.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Размер пачки записей, сбрасываемой одной транзакцией.</summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>Период сброса накопленных записей, секунды.</summary>
    public double FlushSeconds { get; set; } = 2;

    /// <summary>Предел очереди телеметрии в памяти.</summary>
    public int ChannelCapacity { get; set; } = 10000;

    /// <summary>Срок хранения сырых данных, сутки. Агрегаты не чистятся.</summary>
    public int RawRetentionDays { get; set; } = 90;

    /// <summary>Сколько альтернатив маршрута хранить на заказ.</summary>
    public int AlternativesLimit { get; set; } = 3;

    /// <summary>Веса <c>w1..w5</c> метрики: время, пробег, ожидание, перепланирования, заторы.</summary>
    public double[] MetricWeights { get; set; } = [1, 1, 1, 1, 1];

    /// <summary>
    /// Сценарий прогона <c>Telemetry:ScenarioId</c>: попадает в каждую запись заказа.
    /// Пустое значение означает, что прогон идет вне справочника сценариев.
    /// </summary>
    public Guid? ScenarioId { get; set; }

    /// <summary>Телеметрия включена: строка подключения задана.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(ConnectionString);

    /// <summary>
    /// Разбирает веса из строки вида <c>1,1,1,1,1</c>: так секция задается одним ключом
    /// <c>Telemetry:MetricWeights</c>.
    /// </summary>
    /// <param name="text">Строка с весами через запятую или точку с запятой.</param>
    /// <param name="weights">Разобранные веса.</param>
    /// <returns><c>true</c>, если строка разобрана в <see cref="MetricWeightCount"/> чисел.</returns>
    public static bool TryParseMetricWeights(string? text, out double[] weights)
    {
        weights = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != MetricWeightCount)
        {
            return false;
        }

        var parsed = new double[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            if (!double.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[index]))
            {
                return false;
            }
        }

        weights = parsed;
        return true;
    }

    /// <summary>
    /// Проверяет параметры на этапе старта: все значения положительные, весов ровно пять.
    /// Пустая строка подключения допустима и означает выключенную телеметрию.
    /// </summary>
    /// <returns>Текст ошибки либо <c>null</c>, если параметры корректны.</returns>
    public string? Validate()
    {
        if (BatchSize <= 0)
        {
            return $"Telemetry:BatchSize должен быть больше нуля, значение {BatchSize}.";
        }

        if (FlushSeconds <= 0)
        {
            return $"Telemetry:FlushSeconds должен быть больше нуля, значение {FlushSeconds}.";
        }

        if (ChannelCapacity <= 0)
        {
            return $"Telemetry:ChannelCapacity должен быть больше нуля, значение {ChannelCapacity}.";
        }

        if (RawRetentionDays <= 0)
        {
            return $"Telemetry:RawRetentionDays должен быть больше нуля, значение {RawRetentionDays}.";
        }

        if (AlternativesLimit <= 0)
        {
            return $"Telemetry:AlternativesLimit должен быть больше нуля, значение {AlternativesLimit}.";
        }

        if (MetricWeights is null || MetricWeights.Length != MetricWeightCount)
        {
            return $"Telemetry:MetricWeights должен содержать {MetricWeightCount} значения через запятую, "
                + $"например 1,1,1,1,1 (сейчас {(MetricWeights is null ? "не задан" : MetricWeights.Length.ToString(CultureInfo.InvariantCulture))}).";
        }

        for (var index = 0; index < MetricWeights.Length; index++)
        {
            if (MetricWeights[index] <= 0)
            {
                return $"Telemetry:MetricWeights[{index}] должен быть больше нуля, значение {MetricWeights[index]}.";
            }
        }

        return null;
    }
}

/// <summary>
/// Проверка <see cref="TelemetryOptions"/> по правилам конфигурации.
/// </summary>
public sealed class TelemetryOptionsValidator : IValidateOptions<TelemetryOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TelemetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var error = options.Validate();
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
