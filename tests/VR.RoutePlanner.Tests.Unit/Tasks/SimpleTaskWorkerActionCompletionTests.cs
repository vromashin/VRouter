using System.Text.Json;
using System.Text.Json.Nodes;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Mqtt;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Ожидание действия предыдущего плеча перед публикацией следующего: одних <c>HasLoad</c>,
/// <c>LastNodeId</c> и <c>!Driving</c> недостаточно, пока вилочное действие в свежем state
/// еще RUNNING/INITIALIZING. Без <c>actionId</c> в плане остается прежняя проверка.
/// </summary>
public sealed class SimpleTaskWorkerActionCompletionTests
{
    [Theory]
    [InlineData("RUNNING")]
    [InlineData("INITIALIZING")]
    public async Task PublishLegs_HasLoadAndNotDrivingButActionActive_DoesNotPublishNextLeg(string status)
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var task = WmsTaskParser.Parse(TaskPayload("T-WAIT"))!;
        var serial = OrderTestData.Serial;

        var legs = stand.Worker.PublishLegsAsync(task, serial, cts.Token);
        await WaitAsync(() => stand.Publisher.Orders.Count == 1 && stand.Orders.Snapshot().Count == 1);

        var order = Assert.Single(stand.Orders.Snapshot());
        var actionId = FindPlanActionId(order.PlanJson, WorkerStand.PickNodeId, "pick");
        Assert.False(string.IsNullOrWhiteSpace(actionId));

        var row = stand.Agvs.Rows.Single(item => item.SerialNumber == serial);
        row.LastNodeId = WorkerStand.PickNodeId;
        row.Driving = false;
        row.HasLoad = true;
        var state = stand.States.Snapshots[serial];
        stand.States.Snapshots[serial] = state with
        {
            ActionStates = [new RobotActionState(actionId!, "pick", status)],
        };

        // Робот в узле подбора с грузом и не едет, но действие еще не терминальное.
        await Task.Delay(TimeSpan.FromMilliseconds(1300));
        Assert.False(legs.IsCompleted);
        Assert.Single(stand.Publisher.Orders);
        Assert.Equal(0, stand.Orders.Snapshot().Single().OrderUpdateId);

        stand.States.Snapshots[serial] = state with
        {
            ActionStates = [new RobotActionState(actionId!, "pick", "FINISHED")],
        };

        var result = await legs.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("TSK:T-WAIT", result.OrderId);
        Assert.True(stand.Publisher.Orders.Count >= 2);
        var updated = stand.Orders.Snapshot().Single();
        Assert.Equal(WorkerStand.DropNodeId, updated.TargetNodeId);
        Assert.False(string.IsNullOrWhiteSpace(FindPlanActionId(updated.PlanJson, WorkerStand.DropNodeId, "drop")));
    }

    [Fact]
    public async Task PublishLegs_PlanWithoutActionId_FallsBackToLoadAndDriving()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var task = WmsTaskParser.Parse(TaskPayload("T-OLD"))!;
        var serial = OrderTestData.Serial;

        var legs = stand.Worker.PublishLegsAsync(task, serial, cts.Token);
        await WaitAsync(() => stand.Publisher.Orders.Count == 1 && stand.Orders.Snapshot().Count == 1);

        var order = Assert.Single(stand.Orders.Snapshot());
        Assert.NotNull(FindPlanActionId(order.PlanJson, WorkerStand.PickNodeId, "pick"));
        var legacyPlan = RemoveActionIds(order.PlanJson!);
        Assert.Null(FindPlanActionId(legacyPlan, WorkerStand.PickNodeId, "pick"));
        stand.Orders.Orders[order.OrderId] = order with { PlanJson = legacyPlan };

        var row = stand.Agvs.Rows.Single(item => item.SerialNumber == serial);
        row.LastNodeId = WorkerStand.PickNodeId;
        row.Driving = false;
        row.HasLoad = true;

        var result = await legs.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("TSK:T-OLD", result.OrderId);
        Assert.Equal(WorkerStand.DropNodeId, stand.Orders.Snapshot().Single().TargetNodeId);
        Assert.True(stand.Publisher.Orders.Count >= 2);
    }

    private static string TaskPayload(string taskId)
    {
        var items = new[]
        {
            new Dictionary<string, object>
            {
                ["actionOrder"] = 1,
                ["location"] = WorkerStand.PickNodeId,
                ["actionType"] = WmsTaskParser.PickUp,
            },
            new Dictionary<string, object>
            {
                ["actionOrder"] = 2,
                ["location"] = WorkerStand.DropNodeId,
                ["actionType"] = WmsTaskParser.DropOff,
            },
        };
        var body = new Dictionary<string, object>
        {
            ["taskId"] = taskId,
            ["areaWmsId"] = OrderFixtures.MapId,
            ["actions"] = items,
        };
        return JsonSerializer.Serialize(body);
    }

    private static string? FindPlanActionId(string? planJson, string nodeId, string actionType)
    {
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return null;
        }

        using var document = JsonDocument.Parse(planJson);
        if (!document.RootElement.TryGetProperty("nodes", out var nodes))
        {
            return null;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            if (!string.Equals(node.GetProperty("nodeId").GetString(), nodeId, StringComparison.Ordinal)
                || !node.TryGetProperty("actions", out var actions))
            {
                continue;
            }

            foreach (var action in actions.EnumerateArray())
            {
                if (action.TryGetProperty("actionType", out var type)
                    && string.Equals(type.GetString(), actionType, StringComparison.OrdinalIgnoreCase)
                    && action.TryGetProperty("actionId", out var id))
                {
                    return id.GetString();
                }
            }
        }

        return null;
    }

    private static string RemoveActionIds(string planJson)
    {
        var root = JsonNode.Parse(planJson)!.AsObject();
        foreach (var node in root["nodes"]!.AsArray())
        {
            if (node?["actions"] is not JsonArray actions)
            {
                continue;
            }

            foreach (var action in actions)
            {
                action?.AsObject().Remove("actionId");
            }
        }

        return root.ToJsonString();
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5);
        }

        Assert.Fail("Условие не выполнено за 10 секунд");
    }
}
