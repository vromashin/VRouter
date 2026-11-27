using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Workers;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Прослушиватель снимка очереди в процессе Workers: отдает тот же JSON, что раньше собирал
/// <c>TaskQueueController</c>, отвечает 404 на чужой путь, а остановка освобождает порт.
/// </summary>
public sealed class TaskQueueSnapshotListenerTests
{
    [Fact]
    public async Task Listener_ServesSnapshotAndRejectsForeignPath()
    {
        var port = TestPorts.Free();
        var queue = BuildQueue();
        var registry = BuildRegistry();
        var listener = BuildListener(port, queue, registry);

        try
        {
            await listener.StartAsync(CancellationToken.None);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var address = $"http://127.0.0.1:{port}";

            using var response = await client.GetAsync(address + "/queue");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var json = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            Assert.Equal(1, root.GetProperty("count").GetInt32());

            var item = root.GetProperty("queue")[0];
            Assert.Equal(1, item.GetProperty("position").GetInt32());
            Assert.Equal("Operator", item.GetProperty("source").GetString());
            Assert.Equal("operator:R-1:MoveToCharge:node-7", item.GetProperty("key").GetString());
            Assert.Equal("node-7", item.GetProperty("target").GetString());

            var robot = root.GetProperty("robots")[0];
            Assert.Equal("task-1", robot.GetProperty("taskId").GetString());
            Assert.Equal("R-1", robot.GetProperty("serialNumber").GetString());
            Assert.Equal("Running", robot.GetProperty("state").GetString());

            using var foreign = await client.GetAsync(address + "/not-queue");
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Stop_ReleasesPort()
    {
        var port = TestPorts.Free();
        var first = BuildListener(port, BuildQueue(), BuildRegistry());

        await first.StartAsync(CancellationToken.None);
        Assert.Equal(port, first.Port);

        await first.StopAsync(CancellationToken.None);
        Assert.Null(first.Port);

        // Повторный прослушиватель на том же порту поднимается только если порт освобожден.
        var second = BuildListener(port, BuildQueue(), BuildRegistry());

        try
        {
            await second.StartAsync(CancellationToken.None);
            Assert.Equal(port, second.Port);
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void PortZero_DisablesListener()
    {
        var listener = BuildListener(0, BuildQueue(), BuildRegistry());

        Assert.Null(listener.Port);
    }

    private static RobotTaskQueue BuildQueue()
    {
        var queue = new RobotTaskQueue(
            Options.Create(new TaskQueueOptions()),
            TimeProvider.System);

        var enqueued = queue.Enqueue(RobotTaskQueueItem.Operator(
            "R-1",
            RobotTaskKind.MoveToCharge,
            "node-7",
            TimeProvider.System.GetUtcNow()));

        Assert.True(enqueued.Queued);
        return queue;
    }

    private static RobotTaskRegistry BuildRegistry()
    {
        var registry = new RobotTaskRegistry(TimeProvider.System);
        Assert.True(registry.TryStart("task-1", "R-1"));

        return registry;
    }

    private static TaskQueueSnapshotListener BuildListener(int port, RobotTaskQueue queue, RobotTaskRegistry registry) =>
        new(
            Options.Create(new TaskQueueOptions { SnapshotPort = port }),
            queue,
            registry,
            TimeProvider.System,
            NullLogger<TaskQueueSnapshotListener>.Instance);
}