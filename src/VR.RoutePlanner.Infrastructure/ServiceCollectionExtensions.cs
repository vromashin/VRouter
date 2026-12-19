using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Graph;
using VR.RoutePlanner.Application.Legacy;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Startup;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Infrastructure.Evacuation;
using VR.RoutePlanner.Infrastructure.Graph;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Legacy;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Startup;
using VR.RoutePlanner.Infrastructure.Telemetry;
using VR.RoutePlanner.Infrastructure.Traffic;

namespace VR.RoutePlanner.Infrastructure;

/// <summary>
/// Регистрация инфраструктурных сервисов. Наполняется по мере этапов плана.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Имя строки подключения к базе <c>rms</c>.</summary>
    public const string ConnectionStringName = "Rms";

    /// <summary>
    /// Регистрирует контекст базы <c>rms</c>, кэши, чтение графа, растр, построитель ресурсов
    /// и стартовый сервис миграций.
    /// </summary>
    /// <param name="services">Коллекция сервисов.</param>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <returns>Та же коллекция сервисов.</returns>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Не задана строка подключения ConnectionStrings:{ConnectionStringName} к базе rms. "
                + "Значение задается переменной окружения ConnectionStrings__"
                + $"{ConnectionStringName} или в appsettings.Development.json локально.");
        }

        services.AddOptions<RoutePlannerOptions>()
            .Bind(configuration.GetSection(RoutePlannerOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<RoutePlannerOptions>, RoutePlannerOptionsValidator>());

        services.AddOptions<AgvMonitoringOptions>()
            .Bind(configuration.GetSection(AgvMonitoringOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AgvMonitoringOptions>, AgvMonitoringOptionsValidator>());
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName));

        services.AddOptions<WarmupOptions>()
            .Bind(configuration.GetSection(WarmupOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<WarmupOptions>, WarmupOptionsValidator>());

        services.AddOptions<MqttOptions>()
            .Bind(configuration.GetSection(RoutePlannerOptions.SectionName).GetSection(MqttOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<MqttOptions>, MqttOptionsValidator>());

        services.AddOptions<ChargingOptions>()
            .Bind(configuration.GetSection(ChargingOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<ChargingOptions>, ChargingOptionsValidator>());

        services.AddOptions<ReservationOptions>()
            .Bind(configuration.GetSection(ReservationOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<ReservationOptions>, ReservationOptionsValidator>());

        services.AddMemoryCache();

        // Очередь задач робота: одна на все источники (О-1). Регистрируется здесь, а не в Workers,
        // чтобы снимок очереди (GET /api/tasks/queue) собирался в том же процессе, что и Api.
        services.AddOptions<TaskQueueOptions>()
            .Bind(configuration.GetSection(TaskQueueOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TaskQueueOptions>, TaskQueueOptionsValidator>());
        services.TryAddSingleton<RobotTaskQueue>();
        services.TryAddSingleton<RobotTaskRegistry>();

        // Офсеты задач WMS: один экземпляр на процесс, общий для читателя задач и обработчика
        // отмены. Иначе офсет задачи, снятой из очереди отменой, не подтверждается никогда.
        services.TryAddSingleton<TaskOffsetTracker>();

        // Эксклюзивная работа с роботом: блокировка общая для диспетчера задач и автопереездов.
        services.TryAddSingleton<IRobotOperationLock, RobotOperationLock>();

        services.AddDbContextFactory<RoutePlannerDbContext>((_, options) => options
            .UseNpgsql(connectionString, npgsql => npgsql
                .MigrationsHistoryTable(MigrationRunner.HistoryTable)));

        services.AddSingleton<IWarehouseGraphRepository, WarehouseGraphRepository>();
        services.AddSingleton<IEdgeWidthRepository, EdgeWidthRepository>();
        services.AddSingleton<IEdgePassabilityRepository, EdgePassabilityRepository>();
        services.AddSingleton<IResourceEdgeRepository, ResourceEdgeRepository>();
        services.AddSingleton<IWaitEstimator, ZeroWaitEstimator>();
        services.AddSingleton<IPathPlanner, AStarPathPlanner>();
        services.AddSingleton<IResourceRepository, ResourceRepository>();

        // Трафик: владельцем резервов объявлен только Workers, он перекрывает ITrafficCoordinator
        // настоящим диспетчером. Api получает заглушку со своей пустой памятью (риск Р-2).
        services.AddSingleton<ITrafficResourceLookup, TrafficResourceLookup>();

        // Движок резервов этапа 3: таблица vrt_Reservation и ограничение БД. TrafficCoordinator
        // работает только через него, резервов в памяти процесса больше нет.
        services.TryAddSingleton<IReservationEngine, ReservationEngine>();

        // Этап 6 шаг 3: очередь направленных ресурсов в памяти процесса. Резервы ведутся в БД,
        // а арбитраж направления и приоритет ожидания живут только в памяти Workers.
        services.TryAddSingleton<IDirectionalQueue, DirectionalQueue>();

        // Этап 6.1: синтетические ресурсы узких коридоров. Каталог заполняет построитель ресурсов,
        // читают движок резервов и координатор трафика.
        services.TryAddSingleton<INarrowCorridorCatalog, NarrowCorridorCatalog>();
        services.AddSingleton<IOptions<TrafficOptions>>(provider =>
            Options.Create(provider.GetRequiredService<IOptions<RoutePlannerOptions>>().Value.Traffic));

        // Реестр ожиданий трафика: память процесса Workers. По нему детектор блокировок строит
        // граф «кто кого ждет» и находит взаимные ожидания живых роботов.
        services.TryAddSingleton<ITrafficWaitRegistry, TrafficWaitRegistry>();
        services.TryAddSingleton<TrafficMetrics>();
        services.AddSingleton<ITrafficCoordinator, NoOpTrafficCoordinator>();

        // Этап 4: безопасные интервалы. Параметры Routing:Segments уже внутри RoutePlannerOptions,
        // поэтому отдельная секция не биндится, а берется из проверенных параметров Routing.
        services.AddSingleton<IOptions<SegmentOptions>>(provider =>
            Options.Create(provider.GetRequiredService<IOptions<RoutePlannerOptions>>().Value.Segments));
        services.TryAddSingleton<ISegmentTimelineCache, SegmentTimelineCache>();
        services.TryAddSingleton<ResourceWindowPlanner>(provider =>
            new ResourceWindowPlanner(provider.GetRequiredService<IOptions<SegmentOptions>>().Value));
        services.TryAddSingleton<RouteTimelineCalculator>(provider => new RouteTimelineCalculator(
            new EdgeCostCalculator(provider.GetRequiredService<IOptions<RoutePlannerOptions>>().Value.Cost),
            provider.GetRequiredService<IOptions<ReservationOptions>>().Value));
        services.TryAddSingleton<SegmentRoutePlanner>();

        // Этап 4 шаг 3: участки маршрута, их хранилище и планирование заказа с безопасными
        // интервалами. SegmentOrderPlanner - единственное место, где маршрут A* превращается
        // в времена ресурсов для окон резервов и для vrt_RouteSegment.
        services.TryAddSingleton<IRouteSegmentRepository, RouteSegmentRepository>();
        services.TryAddSingleton<SegmentManager>();
        services.TryAddSingleton<SegmentOrderPlanner>();

        // Этап 4 шаг 4: выдача движения участками. Обход строится планером A* с запретом занятых
        // ресурсов, участки ведутся в vrt_RouteSegment, продление заказа режется по горизонту.
        services.TryAddSingleton<IRouteDetourSource, PlannerRouteDetourSource>();
        services.TryAddSingleton<SegmentOrderFlow>();
        services.AddSingleton<MqttRobotStateReader>();
        services.AddSingleton<IRobotVisualizationReader>(
            provider => provider.GetRequiredService<MqttRobotStateReader>());
        services.AddSingleton<IRobotStateReader, DatabaseRobotStateReader>();
        services.AddSingleton<RobotSessionService>();
        services.AddSingleton<IRobotOrderTransport, MqttOrderTransport>();
        services.AddSingleton<IRobotOrderPublisher, VdaOrderPublisher>();
        services.AddSingleton<IRobotOrderNumberSource, VrtRobotOrderNumberSource>();
        services.AddSingleton<IRobotSessionRepository, RobotSessionRepository>();
        services.AddSingleton<IRobotOrderRepository, RobotOrderRepository>();
        services.AddSingleton<IVdaOrderComposer, VdaOrderComposer>();
        services.AddSingleton<IHeaderIdSource, TimerHeaderIdSource>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IRobotLastNodeResolver, RobotLastNodeResolver>();
        services.TryAddSingleton<RobotQuarantine>();
        services.AddSingleton<RobotOrderService>();
        services.AddSingleton<IRobotOrderFailure>(provider => provider.GetRequiredService<RobotOrderService>());
        services.AddSingleton<IRobotEventPublisher, KafkaRobotEventPublisher>();
        services.AddSingleton<ITaskEventPublisher, KafkaTaskEventPublisher>();
        services.AddSingleton<RobotRelocationService>();
        services.TryAddSingleton<EvacuationCycleObserver>();
        services.TryAddSingleton<IEvacuationIncidentStore, EvacuationIncidentStore>();
        services.TryAddSingleton<IEvacuationLoadReader, EvacuationLoadReader>();
        services.TryAddSingleton<IEvacuationOrderGateway, EvacuationOrderGateway>();
        services.TryAddSingleton<IEvacuationRouteProbe, EvacuationRouteProbe>();
        services.TryAddSingleton<EvacuationMetrics>();
        services.AddSingleton<EvacuationService>();
        services.AddSingleton<OperatorTaskService>();
        services.AddSingleton<IMapRasterProvider, MapRasterProvider>();
        services.AddSingleton<TrafficResourceBuilder>();
        services.AddSingleton<ITrafficResourceBuilder>(provider => provider.GetRequiredService<TrafficResourceBuilder>());
        services.AddDbContextFactory<LegacyReadDbContext>((_, options) => options.UseNpgsql(connectionString));
        services.AddSingleton<ILegacyAgvRepository, LegacyAgvRepository>();
        services.Configure<KafkaOptions>(configuration.GetSection(KafkaOptions.SectionName));
        services.Configure<LegacyOptions>(configuration.GetSection(LegacyOptions.SectionName));
        services.AddSingleton<ILegacyAgvStateWriter, LegacyAgvStateWriter>();
        services.AddSingleton<ILegacyAgvVisualizationWriter, LegacyAgvVisualizationWriter>();
        services.AddSingleton<RobotVisualizationWriter>();
        services.AddSingleton<IMapVersionRepository, MapVersionRepository>();
        services.AddSingleton<IWarmupLock, PostgresWarmupLock>();
        services.AddSingleton<IWarmupStateRepository, WarmupStateRepository>();
        services.AddSingleton<IGraphWarmupService, GraphWarmupService>();
        services.AddHostedService<DatabaseStartupService>();

        // Этап 4.5: телеметрия в отдельной базе vrp_telemetry. Контекст регистрируется только
        // при заданной строке подключения, пустая строка оставляет сервис без телеметрии.
        services.AddTelemetry(configuration);

        return services;
    }
}
