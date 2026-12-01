using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Api.Controllers;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Workers;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Api как прокси снимка очереди: очередь и реестр живут в процессе Workers, поэтому
/// <c>GET /api/tasks/queue</c> отдает JSON прослушивателя воркеров как есть, а при недоступности
/// воркеров — <c>503</c> с признаком, что очередь в отдельном процессе.
/// </summary>
public sealed class TaskQueueProxyTests
{
    [Fact]
    public async Task GetQueue_ReturnsSnapshotJsonFromWorkers()
    {
        var port = TestPorts.Free();
        var listener = BuildListener(port);

        await listener.StartAsync(CancellationToken.None);

        try
        {
            await using var provider = BuildHttpClientFactory();
            var controller = BuildController(provider, port);

            var result = await controller.GetQueue(CancellationToken.None);

            var content = Assert.IsType<ContentResult>(result);
            Assert.Equal(TaskQueueSnapshotListener.ContentType, content.ContentType);
            Assert.NotNull(content.Content);
            Assert.Contains("\"count\":1", content.Content, StringComparison.Ordinal);
            Assert.Contains("operator:R-1:MoveToCharge:node-7", content.Content, StringComparison.Ordinal);
            Assert.Contains("\"taskId\":\"task-1\"", content.Content, StringComparison.Ordinal);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetQueue_Returns503WhenWorkersUnavailable()
    {
        // Порт свободен: воркеры не подняты, соединение отклоняется.
        var port = TestPorts.Free();

        await using var provider = BuildHttpClientFactory();
        var controller = BuildController(provider, port);

        var result = await controller.GetQueue(CancellationToken.None);

        var unavailable = Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, unavailable.StatusCode);

        var view = Assert.IsType<TaskQueueUnavailableView>(unavailable.Value);
        Assert.Equal(TaskQueueController.UnavailableCode, view.Code);
        Assert.Equal(TaskQueueController.QueueOwner, view.QueueOwner);
        Assert.Equal(port, view.Port);
        Assert.Contains("vrp-workers", view.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetQueue_Returns503WhenListenerDisabled()
    {
        await using var provider = BuildHttpClientFactory();
        var controller = BuildController(provider, 0);

        var result = await controller.GetQueue(CancellationToken.None);

        var unavailable = Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, unavailable.StatusCode);

        var view = Assert.IsType<TaskQueueUnavailableView>(unavailable.Value);
        Assert.Equal(0, view.Port);
    }

    private static ServiceProvider BuildHttpClientFactory()
    {
        var services = new ServiceCollection();
        services.AddHttpClient(
            TaskQueueController.HttpClientName,
            client => client.Timeout = TimeSpan.FromSeconds(5));

        return services.BuildServiceProvider();
    }

    private static TaskQueueController BuildController(IServiceProvider provider, int port) =>
        new(
            provider.GetRequiredService<IHttpClientFactory>(),
            Options.Create(new TaskQueueOptions { SnapshotPort = port }),
            NullLogger<TaskQueueController>.Instance);

    private static TaskQueueSnapshotListener BuildListener(int port)
    {
        var queue = new RobotTaskQueue(Options.Create(new TaskQueueOptions()), TimeProvider.System);
        var enqueued = queue.Enqueue(RobotTaskQueueItem.Operator(
            "R-1",
            RobotTaskKind.MoveToCharge,
            "node-7",
            TimeProvider.System.GetUtcNow()));
        Assert.True(enqueued.Queued);

        var registry = new RobotTaskRegistry(TimeProvider.System);
        Assert.True(registry.TryStart("task-1", "R-1"));

        return new TaskQueueSnapshotListener(
            Options.Create(new TaskQueueOptions { SnapshotPort = port }),
            queue,
            registry,
            TimeProvider.System,
            NullLogger<TaskQueueSnapshotListener>.Instance);
    }
}