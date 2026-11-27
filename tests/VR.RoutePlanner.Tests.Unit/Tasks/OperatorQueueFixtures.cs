using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Сборка операторских запросов и автопереездов на подстановках: сервис очереди нужен стендам
/// обработчика задач и тестам эндпоинтов <c>api/Order/*</c>.
/// </summary>
internal static class OperatorQueueFixtures
{
    /// <summary>Сервис автопереездов на подстановках без базы, MQTT и Kafka.</summary>
    public static RobotRelocationService Relocation(
        WarehouseGraph graph,
        FakeOrderRepository orders,
        FakeStateReader states,
        RobotOrderService orderService,
        TestTimeProvider time) =>
        new(
            new FakeGraphRepository(graph),
            orders,
            states,
            orderService,
            new FakeRobotEventPublisher(),
            new FixedOptions<ChargingOptions>(new ChargingOptions()),
            new FixedOptions<RoutePlannerOptions>(PlanningFixtures.Options()),
            time,
            NullLogger<RobotRelocationService>.Instance);

    /// <summary>Сервис операторских запросов на подстановках.</summary>
    public static OperatorTaskService Service(
        RobotRelocationService relocation,
        RobotOrderService orders,
        FakeOrderRepository repository,
        TestTimeProvider time,
        RobotTaskQueue? queue = null,
        ILogger<OperatorTaskService>? logger = null) =>
        new(
            queue ?? new RobotTaskQueue(new FixedOptions<TaskQueueOptions>(new TaskQueueOptions()), time),
            repository,
            orders,
            relocation,
            time,
            logger ?? NullLogger<OperatorTaskService>.Instance);
}
