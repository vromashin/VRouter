using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Api.Controllers;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Infrastructure;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Регистрация очереди задач: очередь, реестр и сервис операторских запросов приходят из
/// <see cref="ServiceCollectionExtensions.AddInfrastructure"/> (О-1, О-8). Сам снимок
/// <c>GET /api/tasks/queue</c> Api больше не собирает: очередь и реестр живут в процессе Workers,
/// а контроллер проксирует снимок оттуда по HTTP.
/// </summary>
public sealed class TaskQueueRegistrationTests
{
    [Fact]
    public async Task AddInfrastructure_RegistersQueueRegistryAndOperatorService()
    {
        await using var provider = Build();

        var queue = provider.GetRequiredService<RobotTaskQueue>();
        var registry = provider.GetRequiredService<RobotTaskRegistry>();
        var time = provider.GetRequiredService<TimeProvider>();

        Assert.Same(queue, provider.GetRequiredService<RobotTaskQueue>());
        Assert.Same(registry, provider.GetRequiredService<RobotTaskRegistry>());
        Assert.Same(time, provider.GetRequiredService<TimeProvider>());

        // Операторские эндпоинты идут через очередь: сервис собирается целиком, включая
        // заказы и автопереезды.
        var operatorTasks = provider.GetRequiredService<OperatorTaskService>();
        Assert.NotNull(operatorTasks);
        Assert.NotNull(new LegacyOrderController(provider.GetRequiredService<RobotOrderService>(), operatorTasks));
    }

    [Fact]
    public async Task AddInfrastructure_BindsTaskQueueDefaults()
    {
        await using var provider = Build();

        var options = provider.GetRequiredService<IOptions<TaskQueueOptions>>().Value;

        Assert.Equal(200, options.MaxQueueLength);
        Assert.Equal(-1000, options.MinEffectivePriority);
    }

    private static ServiceProvider Build()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{ServiceCollectionExtensions.ConnectionStringName}"] =
                    "Host=127.0.0.1;Port=1;Database=rms_none;Username=none;Password=none",
                ["Routing:TaskQueue:MaxQueueLength"] = "200",
                // Граф заказов этапа 4 резолвит SegmentOrderPlanner, а тот читает параметры Routing:
                // без валидного профиля IOptions<RoutePlannerOptions>.Value падает на проверке.
                ["Routing:DefaultAgvProfile"] = "test-profile",
                ["Routing:AgvProfiles:test-profile:WidthMeters"] = "0.5",
                ["Routing:AgvProfiles:test-profile:LengthMeters"] = "1.0",
                ["Routing:AgvProfiles:test-profile:HeightMeters"] = "0.3",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);

        // Провайдер с проверкой областей видимости, как в рабочем запуске Api: captive dependency
        // LegacyAgvRepository (синглтон со scoped-контекстом) устранена, репозиторий берет контекст
        // из IDbContextFactory (см. LegacyAgvRepositoryRegistrationTests).
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
