using VR.RoutePlanner.Application.Telemetry;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Регистрация телеметрии в DI: секция <c>Telemetry</c> проверяется всегда, контекст базы
/// <c>vrp_telemetry</c> регистрируется только при заданной строке подключения.
/// Пустая строка означает выключенную телеметрию: сервис работает как раньше.
/// </summary>
public static class TelemetryServiceCollectionExtensions
{
    /// <summary>
    /// Добавляет параметры телеметрии и, если строка подключения задана, фабрику контекста
    /// базы <c>vrp_telemetry</c> со своей историей миграций.
    /// </summary>
    /// <param name="services">Коллекция сервисов.</param>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <returns>Та же коллекция сервисов.</returns>
    public static IServiceCollection AddTelemetry(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(TelemetryOptions.SectionName);

        services.AddOptions<TelemetryOptions>()
            .Bind(section)
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TelemetryOptions>, TelemetryOptionsValidator>());

        // Веса задаются двумя способами: строкой "1,1,1,1,1" и ключами MetricWeights:0..4.
        // Связыватель дописывает значения к массиву по умолчанию, поэтому веса выставляются
        // здесь целиком: неразобранное значение оставляет пустой массив, и проверка параметров
        // падает на старте с понятным сообщением.
        services.PostConfigure<TelemetryOptions>(options => ApplyMetricWeights(section, options));

        // Телеметрия:ScenarioId: пустое значение означает прогон вне справочника сценариев.
        services.PostConfigure<TelemetryOptions>(options => ApplyScenarioId(section, options));

        services.TryAddSingleton<TelemetryCounters>();

        // Наполнитель телеметрии потока заказа регистрируется всегда: при выключенной
        // телеметрии он работает поверх NullTelemetrySink и ничего не пишет.
        services.TryAddSingleton<ITelemetryWarehouseState>(provider => new TelemetryWarehouseState(
            provider.GetService<IRobotStateReader>(),
            provider.GetService<IReservationEngine>(),
            provider.GetService<RobotTaskQueue>()));

        services.TryAddSingleton<OrderTelemetryRecorder>();

        var connectionString = section[nameof(TelemetryOptions.ConnectionString)];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // Телеметрия выключена: писателя нет, а точка постановки записей принимает все
            // записи и молча их отбрасывает, чтобы вызывающий код не проверял флаг сам.
            services.TryAddSingleton<ITelemetrySink, NullTelemetrySink>();
            return services;
        }

        services.AddDbContextFactory<TelemetryDbContext>((_, builder) => builder.UseNpgsql(
            connectionString,
            npgsql => npgsql.MigrationsHistoryTable(TelemetryMigrationRunner.HistoryTable)));

        // Миграции телеметрии применяются первыми: писатель поднимается уже после них.
        services.AddHostedService<TelemetryStartupService>();

        services.TryAddSingleton<TelemetryWriter>();
        services.TryAddSingleton<ITelemetrySink>(provider => provider.GetRequiredService<TelemetryWriter>());
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<TelemetryWriter>());

        // Суточные агрегаты: расчет за день и ручной пересчет за период поверх той же базы.
        services.TryAddSingleton<ITelemetryDailyStore, TelemetryDailyStore>();
        services.TryAddSingleton(provider => new TelemetryDailyRecalculator(
            provider.GetRequiredService<ITelemetryDailyStore>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddHostedService(provider => new TelemetryAggregateService(
            provider.GetRequiredService<TelemetryDailyRecalculator>(),
            provider.GetRequiredService<IOptions<TelemetryOptions>>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<ILogger<TelemetryAggregateService>>()));

        // Чистка сырых строк по сроку Telemetry:RawRetentionDays: агрегаты и сценарии не трогает.
        services.AddHostedService(provider => new TelemetryCleanupService(
            provider.GetRequiredService<IDbContextFactory<TelemetryDbContext>>(),
            provider.GetRequiredService<IOptions<TelemetryOptions>>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<ILogger<TelemetryCleanupService>>()));

        return services;
    }

    private static void ApplyMetricWeights(IConfigurationSection section, TelemetryOptions options)    {
        var text = section[nameof(TelemetryOptions.MetricWeights)];
        if (!string.IsNullOrWhiteSpace(text))
        {
            options.MetricWeights = TelemetryOptions.TryParseMetricWeights(text, out var parsed)
                ? parsed
                : Array.Empty<double>();
            return;
        }

        var children = section.GetSection(nameof(TelemetryOptions.MetricWeights)).GetChildren().ToList();
        if (children.Count == 0)
        {
            return;
        }

        var weights = new double[children.Count];
        for (var index = 0; index < children.Count; index++)
        {
            if (!double.TryParse(children[index].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out weights[index]))
            {
                options.MetricWeights = Array.Empty<double>();
                return;
            }
        }

        options.MetricWeights = weights;
    }

    private static void ApplyScenarioId(IConfigurationSection section, TelemetryOptions options)
    {
        var text = section[nameof(TelemetryOptions.ScenarioId)];
        options.ScenarioId = Guid.TryParse(text, out var scenarioId) ? scenarioId : null;
    }
}
