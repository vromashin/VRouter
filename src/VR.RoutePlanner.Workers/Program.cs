using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VR.RoutePlanner.Application.Configuration;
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
builder.Services.AddHostedService<TrafficReservationSweepWorker>();
builder.Services.AddSingleton<TrafficOfflineWatchdog>();
builder.Services.AddHostedService<TrafficOfflineWatchdogWorker>();
builder.Services.AddSingleton<TrafficDeadlockWatchdog>();
builder.Services.AddHostedService<TrafficDeadlockWorker>();
builder.Services.AddHostedService<TrafficMetricsWorker>();
builder.Services.AddHostedService<TrafficHoldWorker>();

// Снимок очереди задач отдается наружу по HTTP на 127.0.0.1: очередь и реестр диспетчера
// живут в этом процессе, а Api только проксирует GET /api/tasks/queue (О-8).
builder.Services.AddHostedService<TaskQueueSnapshotListener>();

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
    // Очередь задач робота приходит из AddInfrastructure: настройки Routing:TaskQueue
    // и синглтоны очереди и реестра регистрируются там же, где Api берет снимок (О-1, О-8).
    builder.Services.AddHostedService<SimpleTaskWorker>();

    // Отмена задач по событию Cancelled из tasks-events (О-10).
    builder.Services.AddHostedService<TaskCancellationWorker>();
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

// Эвакуация из циклов ожиданий должна тикать всегда, а не только вместе с автоперемещением.
builder.Services.AddHostedService<EvacuationWorker>();

var host = builder.Build();
host.Run();
