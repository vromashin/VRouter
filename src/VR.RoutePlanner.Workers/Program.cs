using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Infrastructure;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Workers;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddInfrastructure(builder.Configuration);

// Workers — единственный владелец резервов трафика: перекрываем заглушку из AddInfrastructure
// (ее получает Api) настоящим диспетчером (риск Р-2).
builder.Services.AddSingleton<ITrafficCoordinator, TrafficCoordinator>();

builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<GraphWarmupWorker>();
builder.Services.AddHostedService<TrafficReservationCleanupWorker>();

var mqttOptions = builder.Configuration
    .GetSection(RoutePlannerOptions.SectionName)
    .GetSection(MqttOptions.SectionName)
    .Get<MqttOptions>() ?? new MqttOptions();

if (mqttOptions.Enabled)
{
    builder.Services.AddHostedService<MqttRobotStateWorker>();
    builder.Services.AddHostedService<RobotOrderWorker>();
}

var kafkaOptions = builder.Configuration
    .GetSection(KafkaOptions.SectionName)
    .Get<KafkaOptions>() ?? new KafkaOptions();

if (kafkaOptions.Enabled)
{
    // Очередь задач робота: одна на все источники (О-1). Параметры Routing:TaskQueue
    // проверяются на старте по образцу Routing:Charging.
    builder.Services.AddOptions<TaskQueueOptions>()
        .Bind(builder.Configuration.GetSection(TaskQueueOptions.SectionName))
        .ValidateOnStart();
    builder.Services.TryAddEnumerable(
        ServiceDescriptor.Singleton<IValidateOptions<TaskQueueOptions>, TaskQueueOptionsValidator>());
    builder.Services.AddSingleton<RobotTaskQueue>();

    builder.Services.AddHostedService<SimpleTaskWorker>();
}

// Автопереезды на зарядку и парковку: фоновые триггеры включаются только флагом
// Routing:Charging:Enabled, эндпоинты move-to-charge/move-to-parking работают всегда.
var chargingOptions = builder.Configuration
    .GetSection(ChargingOptions.SectionName)
    .Get<ChargingOptions>() ?? new ChargingOptions();

if (chargingOptions.Enabled)
{
    builder.Services.AddHostedService<RobotRelocationWorker>();
}

var host = builder.Build();
host.Run();
