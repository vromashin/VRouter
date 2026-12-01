using Microsoft.Extensions.Options;

namespace VR.RoutePlanner.Application.Configuration;

/// <summary>
/// Параметры очереди задач робота из секции <c>Routing:TaskQueue</c>: предел длины (О-5),
/// защита от голодания (О-4) и предел ожидания (О-5).
/// </summary>
public sealed class TaskQueueOptions
{
    /// <summary>Имя секции конфигурации.</summary>
    public const string SectionName = "Routing:TaskQueue";

    /// <summary>Предел длины очереди: сверх него задача отклоняется с причиной <c>QUEUE_FULL</c>.</summary>
    public int MaxQueueLength { get; set; } = 200;

    /// <summary>Ожидание, после которого включается защита от голодания, минуты.</summary>
    public double AgingAfterMinutes { get; set; } = 10;

    /// <summary>Сдвиг эффективного приоритета за каждую минуту ожидания сверх <see cref="AgingAfterMinutes"/>.</summary>
    public int AgingStep { get; set; } = 1;

    /// <summary>Нижняя граница эффективного приоритета: задача не поднимается выше этого числа.</summary>
    public int MinEffectivePriority { get; set; } = -1000;

    /// <summary>Предельное ожидание в очереди, минуты: дольше — снятие с причиной <c>QUEUE_TIMEOUT</c>.</summary>
    public double MaxWaitMinutes { get; set; } = 30;

    /// <summary>
    /// Порт HTTP-прослушивателя снимка очереди в процессе Workers на <c>127.0.0.1</c>.
    /// Он же адрес, по которому Api забирает снимок для <c>GET /api/tasks/queue</c>. Ноль выключает
    /// прослушиватель: тогда Api отвечает <c>503</c>.
    /// </summary>
    public int SnapshotPort { get; set; } = 5321;

    /// <summary>
    /// Проверяет параметры на старте сервиса.
    /// </summary>
    /// <returns>Текст ошибки с полным именем ключа либо <c>null</c>, если параметры корректны.</returns>
    public string? Validate()
    {
        if (MaxQueueLength <= 0)
        {
            return $"Routing:TaskQueue:MaxQueueLength должен быть больше нуля, получено {MaxQueueLength}.";
        }

        if (AgingAfterMinutes <= 0)
        {
            return $"Routing:TaskQueue:AgingAfterMinutes должен быть больше нуля, получено {AgingAfterMinutes}.";
        }

        if (AgingStep < 0)
        {
            return $"Routing:TaskQueue:AgingStep не может быть отрицательным, получено {AgingStep}.";
        }

        if (MinEffectivePriority >= 0)
        {
            return "Routing:TaskQueue:MinEffectivePriority должен быть отрицательным: меньшее число важнее, "
                + $"получено {MinEffectivePriority}.";
        }

        if (MaxWaitMinutes <= 0)
        {
            return $"Routing:TaskQueue:MaxWaitMinutes должен быть больше нуля, получено {MaxWaitMinutes}.";
        }

        if (SnapshotPort is < 0 or > 65535)
        {
            return $"Routing:TaskQueue:SnapshotPort должен быть в диапазоне от 0 до 65535 (0 выключает "
                + $"прослушиватель), получено {SnapshotPort}.";
        }

        return null;
    }
}

/// <summary>
/// Проверка <see cref="TaskQueueOptions"/> при старте сервиса.
/// </summary>
public sealed class TaskQueueOptionsValidator : IValidateOptions<TaskQueueOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TaskQueueOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var error = options.Validate();
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
