using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Planning;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Graph;
using VR.RoutePlanner.Domain.Planning;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Support;
using VR.RoutePlanner.Tests.Unit.Traffic;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Выдача движения участками (этап 4, шаг 4) в потоке заказа: при <c>Routing:Segments:Enabled</c>
/// робот получает первый участок, остальные уходят обновлениями заказа по мере прохождения,
/// участки живут в <c>vrt_RouteSegment</c>, а при <c>false</c> публикуется весь маршрут.
/// </summary>
public sealed class SegmentOrderDeliveryTests
{
    private const string Serial = "98001";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Node0Resource = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Node2Resource = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Node4Resource = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid Node6Resource = Guid.Parse("30000000-0000-0000-0000-000000000004");

    private static readonly Guid Edge0Resource = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid Edge1Resource = Guid.Parse("40000000-0000-0000-0000-000000000002");
    private static readonly Guid Edge2Resource = Guid.Parse("40000000-0000-0000-0000-000000000003");

    [Fact]
    public async Task Enabled_FirstSegmentPublishedAsOrder_RestStaysInPlan()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        var message = JsonNode.Parse(Assert.Single(fixture.Publisher.Orders).Payload)!;
        var nodes = message["nodes"]!.AsArray();

        // Первый участок: wa0 - wa2 (ребро e0), остальной маршрут в сообщение не попал.
        Assert.Equal(2, nodes.Count);
        Assert.Single(message["edges"]!.AsArray());
        Assert.Equal(0, message["orderUpdateId"]!.GetValue<int>());

        // Полный план сохранен: из него режется следующий участок.
        Assert.Contains("\"wa6\"", order.PlanJson, StringComparison.Ordinal);

        // Первый участок зарезервирован, второй ждет своей выдачи.
        Assert.Equal(
            [RouteSegmentStatus.Reserved, RouteSegmentStatus.Planned],
            fixture.Store.Statuses(order.OrderId));

        // Резерв выдан только на ресурсы первого участка: ребер следующих участков в заявке нет.
        var request = fixture.Engine.Requests[0];
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == Edge1Resource);
        Assert.DoesNotContain(request.Windows, window => window.ResourceId == Edge2Resource);
        Assert.Contains(request.Windows, window => window.ResourceId == Edge0Resource);
    }

    [Fact]
    public async Task Enabled_RobotPassedExtendAtPercent_PublishesNextSegmentWithGrowingUpdateId()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        // Робот доехал до последнего узла первого участка (wa2, sequenceId 2).
        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        Assert.Equal(2, fixture.Publisher.Orders.Count);
        var update = JsonNode.Parse(fixture.Publisher.Orders[1].Payload)!;

        Assert.Equal(order.OrderId, update["orderId"]!.GetValue<string>());
        Assert.Equal(1, update["orderUpdateId"]!.GetValue<int>());

        // Продолжение начинается с достигнутого узла и кончается последним узлом следующего участка.
        var nodeIds = update["nodes"]!.AsArray()
            .Select(node => node!["nodeId"]!.GetValue<string>())
            .ToList();
        Assert.Equal(["wa2", "wa4", "wa6"], nodeIds);
        Assert.Equal(2, update["edges"]!.AsArray().Count);

        // Жизненный цикл: пройденный участок закрыт, выданный зарезервирован.
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Reserved],
            fixture.Store.Statuses(order.OrderId));
    }

    [Fact]
    public async Task Enabled_StaleProgressBeyondPublishedChunk_DoesNotExtendOrReserve()
    {
        var fixture = Create(enabled: true);
        var order = await fixture.Service.CreateTaskOrderAsync(
            "801", Serial, "wa6", hasLoad: false, "wa6", "pick", CancellationToken.None);
        var requests = fixture.Engine.Requests.Count;

        // Симулятор после нового заказа еще присылает последний узел прошлого маршрута:
        // номер больше опубликованного участка, прогрессом текущего заказа он не считается.
        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 6, nodeId: "wa6"), CancellationToken.None);

        var saved = fixture.Orders.Orders[order.OrderId];
        Assert.Equal(0, saved.OrderUpdateId);
        Assert.DoesNotContain(saved.Nodes, node => node.Reached);
        Assert.Single(fixture.Publisher.Orders);
        Assert.Equal(requests, fixture.Engine.Requests.Count);
        Assert.Equal(
            [RouteSegmentStatus.Reserved, RouteSegmentStatus.Planned],
            fixture.Store.Statuses(order.OrderId));
    }

    [Fact]
    public async Task Enabled_TimeoutRetryWithStaleProgress_DoesNotExtendOrReserve()
    {
        var fixture = Create(enabled: true);
        var order = await fixture.Service.CreateTaskOrderAsync(
            "801", Serial, "wa6", hasLoad: false, "wa6", "pick", CancellationToken.None);
        var requests = fixture.Engine.Requests.Count;

        // Пришел state исполнения с чужим номером узла, он сохранен как последний снимок робота.
        var saved = await fixture.Service.ApplyStateAsync(
            Reached(order, sequenceId: 6, nodeId: "wa6"), CancellationToken.None);
        Assert.Equal(RobotOrderStatuses.Executing, saved!.Status);
        fixture.States.Snapshots[Serial] = Reached(saved, sequenceId: 6, nodeId: "wa6");

        // Таймер повторяет выдачу по последнему снимку: тот же чужой прогресс не должен продлить заказ.
        await fixture.Service.CheckTimeoutsAsync(CancellationToken.None);

        var after = fixture.Orders.Orders[order.OrderId];
        Assert.Equal(0, after.OrderUpdateId);
        Assert.Single(fixture.Publisher.Orders);
        Assert.Equal(requests, fixture.Engine.Requests.Count);
        Assert.Equal(
            [RouteSegmentStatus.Reserved, RouteSegmentStatus.Planned],
            fixture.Store.Statuses(order.OrderId));
    }

    [Fact]
    public async Task Enabled_ContinuationWithoutPreplannedSegment_CreatesNextSegmentWithOwnKey()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        // Стенд: начальный расчет оставил в vrt_RouteSegment один участок, следующий не нарезан.
        fixture.Store.Rows.RemoveAll(row => row.Status == RouteSegmentStatus.Planned);
        var first = Assert.Single(fixture.Store.Rows);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        // Продление создает следующий участок: номер растет, границы свои, ключ выдачи свой.
        var planLastSequenceId = JsonNode.Parse(order.PlanJson!)!["nodes"]!.AsArray()[^1]!["sequenceId"]!
            .GetValue<int>();
        var second = Assert.Single(fixture.Store.Rows, row => row.Sequence == 2);
        Assert.Equal(first.LastNodeSequenceId, second.FirstNodeSequenceId);
        Assert.Equal(planLastSequenceId, second.LastNodeSequenceId);
        Assert.Equal($"{order.OrderId}:2", second.IdempotencyKey);
        Assert.Equal(RouteSegmentStatus.Reserved, second.Status);
        Assert.Equal(2, fixture.Store.Rows.Count);
        Assert.Equal(2, fixture.Publisher.Orders.Count);

        // Повторное продление по тому же достигнутому узлу второй участок не дублирует.
        var updated = fixture.Orders.Orders[order.OrderId];
        await fixture.Service.ApplyStateAsync(Reached(updated, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        Assert.Equal(2, fixture.Store.Rows.Count);
        Assert.Single(fixture.Store.Rows, row => row.Sequence == 2);
        Assert.Equal(2, fixture.Publisher.Orders.Count);
    }

    [Fact]
    public async Task Enabled_ContinuationIsPublishedAtPreviousSegmentBoundary()
    {
        var fixture = Create(enabled: true);
        var order = await fixture.Service.CreateTaskOrderAsync(
            "801", Serial, "wa6", hasLoad: false, "wa6", "pick", CancellationToken.None);
        var first = Assert.Single(fixture.Store.Rows, row => row.Sequence == 1);

        await fixture.Service.ApplyStateAsync(
            Reached(order, first.LastNodeSequenceId, "wa" + first.LastNodeSequenceId), CancellationToken.None);

        Assert.Equal(2, fixture.Publisher.Orders.Count);
        Assert.Contains(fixture.Store.Rows, row => row.Sequence == 2 && row.Status == RouteSegmentStatus.Reserved);
    }

    [Fact]
    public async Task Enabled_ContinuationContainsOnlyNewNodesAndGrowsUpdateId()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        var published = JsonNode.Parse(fixture.Publisher.Orders[0].Payload)!;
        var update = JsonNode.Parse(fixture.Publisher.Orders[1].Payload)!;
        var sequences = update["nodes"]!.AsArray()
            .Select(node => node!["sequenceId"]!.GetValue<int>())
            .ToList();

        Assert.Equal(0, published["orderUpdateId"]!.GetValue<int>());
        Assert.Equal(1, update["orderUpdateId"]!.GetValue<int>());

        // Первый узел продолжения - стык с последним опубликованным узлом заказа.
        var lastPublished = published["nodes"]!.AsArray()[^1]!["sequenceId"]!.GetValue<int>();
        Assert.Equal(lastPublished, sequences[0]);

        // Остальные узлы только новые и по порядку: уже отправленные не повторяются.
        Assert.Equal(sequences.OrderBy(sequence => sequence), sequences);
        Assert.All(sequences.Skip(1), sequence => Assert.True(sequence > lastPublished));
    }

    [Fact]
    public async Task Enabled_PublishedNodesCoverRouteWithoutGapsOrDuplicates()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        var published = fixture.Publisher.Orders
            .SelectMany(message => JsonNode.Parse(message.Payload)!["nodes"]!.AsArray()
                .Select(node => node!["sequenceId"]!.GetValue<int>()))
            .ToList();

        // Стык повторяет уже отправленный узел 2, и это единственный повтор.
        Assert.Equal([0, 2, 2, 4, 6], published);
        // Без пропусков: маршрут wa0-wa6 покрыт шагом плана.
        Assert.Equal([0, 2, 4, 6], published.Distinct().OrderBy(sequence => sequence));
    }

    [Fact]
    public async Task Enabled_SegmentAlreadyPublished_NoRepeatPublication()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);
        Assert.Equal(2, fixture.Publisher.Orders.Count);

        // Участок целиком укладывается в уже опубликованные узлы 2..6.
        await fixture.Flow.CreateAsync(
            [new RouteSegmentDraft(order.OrderId, Serial, 3, 2, 6, $"{order.OrderId}:3")],
            CancellationToken.None);

        fixture.Time.Now = Now.AddSeconds(10);
        var updated = fixture.Orders.Orders[order.OrderId];
        await fixture.Service.ApplyStateAsync(Reached(updated, sequenceId: 4, nodeId: "wa4"), CancellationToken.None);

        // Повторной публикации нет: робот уже получил эти узлы, повтор он отвергнет.
        Assert.Equal(2, fixture.Publisher.Orders.Count);
        var row = Assert.Single(fixture.Store.Rows, item => item.Sequence == 3);
        Assert.Equal(RouteSegmentStatus.Planned, row.Status);
        Assert.Equal(1, fixture.Orders.Orders[order.OrderId].OrderUpdateId);
    }

    [Fact]
    public async Task Enabled_NextSegmentReserveFails_SegmentStaysPlannedAndWaits()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        // Пока робот ехал, ребро следующего участка занял другой робот: резерв не выдается.
        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD:2",
                TrafficFixtures.MapVersionId,
                [new ReservationWindow(Edge1Resource, Now, Now.AddSeconds(2000))]),
            CancellationToken.None);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        // Продолжения нет: робот доезжает до конца текущего участка и ждет там.
        Assert.Single(fixture.Publisher.Orders);

        // Участок остается PLANNED: отказ это ожидание, а не провал. Иначе маршрут обрывается
        // на середине и продолжение уже никогда не выдается.
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Planned],
            fixture.Store.Statuses(order.OrderId));

        // Резервов по этому участку нет: его ресурсы роботу не выданы.
        Assert.DoesNotContain(
            fixture.Engine.Rows,
            row => string.Equals(row.RobotId, Serial, StringComparison.Ordinal) && row.ResourceId == Edge1Resource);

        var warning = Assert.Single(fixture.Logger.Warnings);
        Assert.Contains("ждёт освобождения ресурса", warning, StringComparison.Ordinal);
        Assert.Contains("98002", warning, StringComparison.Ordinal);
        Assert.Contains("узле 2", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enabled_NextSegmentReserveFails_AfterReleaseRetryPublishesContinuation()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        await fixture.Engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD:2",
                TrafficFixtures.MapVersionId,
                [new ReservationWindow(Edge1Resource, Now, Now.AddSeconds(2000))]),
            CancellationToken.None);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);
        var waiting = Assert.Single(fixture.Store.Rows, row => row.Sequence == 2);
        Assert.Equal(RouteSegmentStatus.Planned, waiting.Status);
        Assert.Single(fixture.Publisher.Orders);

        // Ресурс освободился: повтор выдачи проходит по тому же участку и издает продолжение.
        await fixture.Engine.ReleaseAsync("98002", ReservationReleaseReason.Completed, CancellationToken.None);
        fixture.Time.Now = Now.AddSeconds(10);

        var updated = fixture.Orders.Orders[order.OrderId];
        await fixture.Service.ApplyStateAsync(Reached(updated, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);

        var issued = Assert.Single(fixture.Store.Rows, row => row.Sequence == 2);
        Assert.Equal(RouteSegmentStatus.Reserved, issued.Status);
        Assert.Equal(waiting.Id, issued.Id);
        Assert.Equal(2, fixture.Publisher.Orders.Count);
    }

    [Fact]
    public async Task Enabled_RobotReportsNewerUpdateId_ContinuationStillIssued()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        // Робот применил наше обновление раньше, чем оно сохранилось: он сообщает номер
        // на единицу больше нашего. Продление не должно блокироваться навсегда.
        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);
        var extended = fixture.Orders.Orders[order.OrderId];

        var ahead = Reached(extended, sequenceId: 4, nodeId: "wa4") with
        {
            OrderUpdateId = extended.OrderUpdateId + 1,
        };

        await fixture.Service.ApplyStateAsync(ahead, CancellationToken.None);

        // Номер подтянут к роботу, следующий участок выдан.
        Assert.Equal(ahead.OrderUpdateId, fixture.Orders.Orders[order.OrderId].OrderUpdateId);
        Assert.Equal(2, fixture.Publisher.Orders.Count);
    }

    [Fact]
    public async Task Enabled_OrderCompleted_LastNodePassed_SegmentBecomesCompleted()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        // Робот прошел первый участок, второй выдан и зарезервирован.
        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Reserved],
            fixture.Store.Statuses(order.OrderId));

        fixture.Time.Now = Now.AddSeconds(10);
        var updated = fixture.Orders.Orders[order.OrderId];

        // Робот доехал до цели: последний узел второго участка (wa6, sequenceId 6) пройден.
        await fixture.Service.ApplyStateAsync(
            OrderTestData.Snapshot(
                orderId: updated.OrderId,
                orderUpdateId: updated.OrderUpdateId,
                driving: false,
                nodes: [("wa0", 0, true), ("wa2", 2, true), ("wa4", 4, true), ("wa6", 6, true)],
                lastNodeId: "wa6",
                lastNodeSequenceId: 6),
            CancellationToken.None);

        Assert.Equal(RobotOrderStatuses.Completed, fixture.Orders.Orders[order.OrderId].Status);

        // Пройденный участок закрывается прохождением, а не освобождением.
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Completed],
            fixture.Store.Statuses(order.OrderId));
    }

    [Fact]
    public async Task Enabled_OrderCompleted_SegmentNotPassed_BecomesReleased()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        // Робот закрыл заказ, не проехав второй участок: снимок без lastNodeSequenceId.
        await fixture.Service.ApplyStateAsync(
            OrderTestData.Snapshot(
                orderId: null,
                driving: false,
                nodes: [("wa0", 0, true), ("wa2", 2, true)],
                lastNodeId: "wa6"),
            CancellationToken.None);

        Assert.Equal(RobotOrderStatuses.Completed, fixture.Orders.Orders[order.OrderId].Status);

        // Опубликованный участок закрыт прохождением, невыданный освобожден.
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Released],
            fixture.Store.Statuses(order.OrderId));
    }

    [Fact]
    public async Task Enabled_CancelOrder_ReleasesSegmentsAndReservations()
    {
        var fixture = Create(enabled: true);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Reserved],
            fixture.Store.Statuses(order.OrderId));

        await fixture.Service.SendInstantActionAsync(Serial, "cancelOrder", "act-1", CancellationToken.None);

        // Начатый участок закрыт прохождением, выданный, но не начатый - освобожден.
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Released],
            fixture.Store.Statuses(order.OrderId));
        Assert.Contains(fixture.Engine.Releases, release => string.Equals(release.RobotId, Serial, StringComparison.Ordinal));
        Assert.Empty(fixture.Engine.Rows);
    }

    [Fact]
    public async Task Concurrent_ApplyState_And_CheckTimeouts_ExtendOnceWithSingleUpdateId()
    {
        var fixture = Create(enabled: true);
        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);
        fixture.States.Snapshots[Serial] = Reached(order, sequenceId: 2, nodeId: "wa2");

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        fixture.Publisher.AfterPublish = _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        };

        var applyTask = Task.Run(() =>
            fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "ApplyState не дошел до публикации продления");

        // Таймер стартует, пока state держит семафор робота: тик пропускается, второго
        // продления с тем же orderUpdateId не возникает.
        var failed = await fixture.Service.CheckTimeoutsAsync(CancellationToken.None);
        release.Set();
        await applyTask;

        Assert.Equal(0, failed);
        Assert.Equal(2, fixture.Publisher.Orders.Count);
        var updates = fixture.Publisher.Orders
            .Skip(1)
            .Select(item => JsonNode.Parse(item.Payload)!["orderUpdateId"]!.GetValue<int>())
            .ToList();
        Assert.Equal([1], updates);
        Assert.Equal(1, fixture.Orders.Orders[order.OrderId].OrderUpdateId);
        Assert.Equal(RobotOrderStatuses.Executing, fixture.Orders.Orders[order.OrderId].Status);
    }

    [Fact]
    public async Task Disabled_PublishesWholeRouteInOneMessage()
    {
        var fixture = Create(enabled: false);

        var order = await fixture.Service.CreateTaskOrderAsync(
            "801",
            Serial,
            "wa6",
            hasLoad: false,
            "wa6",
            "pick",
            CancellationToken.None);

        var message = JsonNode.Parse(Assert.Single(fixture.Publisher.Orders).Payload)!;

        // Прежнее поведение: весь маршрут в одном сообщении, участков нет.
        Assert.Equal(4, message["nodes"]!.AsArray().Count);
        Assert.Equal(3, message["edges"]!.AsArray().Count);
        Assert.Empty(fixture.Store.Rows);

        await fixture.Service.ApplyStateAsync(Reached(order, sequenceId: 2, nodeId: "wa2"), CancellationToken.None);
        Assert.Single(fixture.Publisher.Orders);
        Assert.Empty(fixture.Store.Rows);
    }

    /// <summary>Снимок робота, проехавшего узел плана <paramref name="sequenceId"/>.</summary>
    private static RobotSnapshot Reached(RobotOrder order, int sequenceId, string nodeId) =>
        OrderTestData.Snapshot(
            orderId: order.OrderId,
            orderUpdateId: order.OrderUpdateId,
            driving: true,
            nodes: [("wa0", 0, true), (nodeId, sequenceId, true)],
            lastNodeId: nodeId,
            lastNodeSequenceId: sequenceId);

    [Fact]
    public async Task Planner_DetourCheaperThanWait_TakesDetourForOrder()
    {
        var nodes = new[]
        {
            Node("wa0", 0, 0),
            Node("wa2", 10, 0),
            Node("wa4", 20, 0),
        };

        var graph = PlanningFixtures.Graph(
            nodes,
            [Edge("801-e0", nodes[0], nodes[1]), Edge("801-e1", nodes[1], nodes[2])]);

        var map = new FakeTrafficResourceMap()
            .Node("wa0", Node0Resource)
            .Node("wa2", Node2Resource)
            .Node("wa4", Node4Resource)
            .Edge("801-e0", Edge0Resource, fromNodeId: "wa0")
            .Edge("801-e1", Edge1Resource, fromNodeId: "wa2");

        var options = PlanningFixtures.Options();
        options.DefaultAgvProfile = TrafficFixtures.Profile;
        options.Segments = new SegmentOptions { Enabled = true, HorizonSeconds = 15, DetourPenaltySeconds = 5 };

        var engine = new FakeReservationEngine();
        await engine.TryReserveAsync(
            new ReservationRequest(
                "98002",
                "ORD:2",
                TrafficFixtures.MapVersionId,
                [new ReservationWindow(Edge0Resource, Now, Now.AddSeconds(120))]),
            CancellationToken.None);

        var detourResource = Guid.Parse("50000000-0000-0000-0000-000000000001");
        var detour = new FakeDetourSource(new RouteDetourResult(
            [
                new RouteTimeLeg(
                    "801-e9",
                    detourResource,
                    new RouteTimeNode("wa0", Node0Resource, SafeWaitPoint.WaypointNodeType),
                    new RouteTimeNode("wa4", Node4Resource, SafeWaitPoint.WaypointNodeType),
                    LengthMeters: 12,
                    ClearanceMeters: 2,
                    TurnDegrees: 0,
                    WaitSeconds: 0),
            ],
            ExtraSeconds: 1,
            [Edge0Resource]));

        var segmentOptions = new FixedOptions<SegmentOptions>(options.Segments);
        var planner = new SegmentOrderPlanner(
            new SegmentRoutePlanner(
                new RouteTimelineCalculator(new EdgeCostCalculator(new CostOptions()), headwaySeconds: 2),
                new ResourceWindowPlanner(detourPenaltySeconds: 5),
                engine,
                segmentOptions),
            new FakeTrafficResourceLookup(map),
            new SegmentTimelineCache(),
            new FixedOptions<RoutePlannerOptions>(options),
            logger: null,
            detour: detour);

        var plan = await planner.PlanAsync(
            new SegmentOrderPlanningRequest(
                Serial,
                "801",
                "ORD_04331",
                Now,
                HasLoad: false,
                new PlannedRoute(
                    [
                        new RouteSegment("801-e0", RouteEdgeDirection.Forward, 10, 1, 2, 10, 10, false, Edge0Resource, true),
                        new RouteSegment("801-e1", RouteEdgeDirection.Forward, 10, 1, 2, 10, 20, false, Edge1Resource, true),
                    ],
                    20,
                    2,
                    2,
                    0,
                    2,
                    false,
                    null),
                graph),
            CancellationToken.None);

        // Обход дешевле ожидания: маршрут заказа идет по ребру обхода, исход - Detour.
        Assert.Equal(SegmentOrderPlanningOutcome.Planned, plan.Outcome);
        Assert.Equal(SegmentRouteOutcome.Detour, plan.RouteOutcome);
        Assert.Contains(plan.Timeline!.Entries, entry => entry.ResourceId == detourResource);
        Assert.NotEmpty(plan.Segments!);

        // Источник обхода получил запрет на занятый ресурс и карту с узлами маршрута.
        var request = Assert.Single(detour.Requests);
        Assert.Equal("801", request.MapId);
        Assert.Equal("wa0", request.FromNodeCode);
        Assert.Equal("wa4", request.ToNodeCode);
        Assert.Contains(Edge0Resource, request.BannedResourceIds);
    }

    /// <summary>Источник обхода в памяти: отдает заранее заданный вариант и запоминает запросы.</summary>
    private sealed class FakeDetourSource(RouteDetourResult? result) : IRouteDetourSource
    {
        public List<RouteDetourRequest> Requests { get; } = [];

        public Task<RouteDetourResult?> DetourAsync(RouteDetourRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(result);
        }
    }

    private static Fixture Create(bool enabled)
    {
        var nodes = new[]
        {
            Node("wa0", 0, 0),
            Node("wa2", 10, 0),
            Node("wa4", 20, 0),
            Node("wa6", 30, 0),
        };

        var edges = new[]
        {
            Edge("801-e0", nodes[0], nodes[1]),
            Edge("801-e1", nodes[1], nodes[2]),
            Edge("801-e2", nodes[2], nodes[3]),
        };

        var graph = PlanningFixtures.Graph(nodes, edges);

        var map = new FakeTrafficResourceMap()
            .Node("wa0", Node0Resource)
            .Node("wa2", Node2Resource)
            .Node("wa4", Node4Resource)
            .Node("wa6", Node6Resource)
            .Edge("801-e0", Edge0Resource, fromNodeId: "wa0")
            .Edge("801-e1", Edge1Resource, fromNodeId: "wa2")
            .Edge("801-e2", Edge2Resource, fromNodeId: "wa4");

        var options = PlanningFixtures.Options();
        options.DefaultAgvProfile = TrafficFixtures.Profile;
        options.ReservationHorizonSeconds = 30;
        options.ReleaseHorizonSeconds = 60;
        options.ReleaseHorizonNodes = 15;
        options.Segments = new SegmentOptions
        {
            Enabled = enabled,
            HorizonSeconds = 25,
            ExtendAtPercent = 50,
            MaxSegmentsPerOrder = 50,
            DetourPenaltySeconds = 5,
        };

        // План целиком: продолжение выдается участками, а не кусками ReleasedNodes.
        options.Order = new OrderOptions { ReleasedNodes = 0 };

        var planner = new TablePlanner();
        planner.Routes[(nodes[0].Id, nodes[3].Id)] = new PlannedRoute(
            [
                new RouteSegment("801-e0", RouteEdgeDirection.Forward, 500, 1, 2, 500, 500, false, Edge0Resource, true),
                new RouteSegment("801-e1", RouteEdgeDirection.Forward, 1, 1, 2, 1, 501, false, Edge1Resource, true),
                new RouteSegment("801-e2", RouteEdgeDirection.Forward, 1, 1, 2, 1, 502, false, Edge2Resource, true),
            ],
            502,
            3,
            3,
            0,
            3,
            false,
            null);

        var engine = new FakeReservationEngine();
        var cache = new SegmentTimelineCache();
        var time = new TestTimeProvider(Now);
        var segmentOptions = new FixedOptions<SegmentOptions>(options.Segments);
        var routingOptions = new FixedOptions<RoutePlannerOptions>(options);

        var segments = new SegmentOrderPlanner(
            new SegmentRoutePlanner(
                new RouteTimelineCalculator(new EdgeCostCalculator(new CostOptions()), headwaySeconds: 2),
                new ResourceWindowPlanner(detourPenaltySeconds: 5),
                engine,
                segmentOptions),
            new FakeTrafficResourceLookup(map),
            cache,
            routingOptions);

        var store = new InMemorySegmentStore();
        var flow = new SegmentOrderFlow(
            new SegmentManager(store, time),
            store,
            segmentOptions);

        var traffic = new TrafficCoordinator(
            new FakeTrafficResourceLookup(map),
            engine,
            new DirectionalQueue(routingOptions),
            new TrafficWaitRegistry(),
            new TrafficMetrics(),
            routingOptions,
            new FixedOptions<ReservationOptions>(new ReservationOptions()),
            segmentOptions,
            cache,
            time,
            NullLogger<TrafficCoordinator>.Instance);

        var orders = new FakeOrderRepository();
        var states = new FakeStateReader();
        states.Snapshots[Serial] = OrderTestData.Snapshot(orderId: null);
        var publisher = new FakePublisher();
        var logger = new RecordingLogger<RobotOrderService>();

        var service = new RobotOrderService(
            planner,
            new FakeComposer(),
            new HeaderIds(),
            new FakeGraphRepository(graph),
            new FakeNumberSource(),
            publisher,
            orders,
            states,
            routingOptions,
            time,
            logger,
            traffic,
            simulatorReset: null,
            segments: segments,
            segmentFlow: flow);

        return new Fixture(service, orders, publisher, engine, store, logger, flow, time, states);
    }

    private static WarehouseNode Node(string code, double x, double y) => new(
        Guid.NewGuid(),
        code,
        Guid.Empty,
        x,
        y,
        0,
        null,
        null,
        SafeWaitPoint.WaypointNodeType,
        null,
        null,
        true);

    private static WarehouseEdge Edge(string code, WarehouseNode from, WarehouseNode to) => new(
        Guid.NewGuid(),
        code,
        from.Id,
        to.Id,
        Guid.Empty,
        10,
        1.0,
        true,
        null,
        null,
        null,
        null,
        true,
        new[] { new MapPoint(from.X, from.Y, null), new MapPoint(to.X, to.Y, null) },
        null,
        true);

    /// <summary>Собранный стенд заказа с участками.</summary>
    private sealed record Fixture(
        RobotOrderService Service,
        FakeOrderRepository Orders,
        FakePublisher Publisher,
        FakeReservationEngine Engine,
        InMemorySegmentStore Store,
        RecordingLogger<RobotOrderService> Logger,
        SegmentOrderFlow Flow,
        TestTimeProvider Time,
        FakeStateReader States);

    /// <summary>
    /// Хранилище участков в памяти: ключ идемпотентности, смена статуса только из ожидаемого,
    /// как в PostgreSQL-реализации.
    /// </summary>
    private sealed class InMemorySegmentStore : IRouteSegmentRepository
    {
        public List<RouteSegmentEntry> Rows { get; } = [];

        /// <summary>Статусы участков заказа в порядке выдачи.</summary>
        public IReadOnlyList<RouteSegmentStatus> Statuses(string orderId) => Rows
            .Where(row => string.Equals(row.OrderId, orderId, StringComparison.Ordinal))
            .OrderBy(row => row.Sequence)
            .Select(row => row.Status)
            .ToList();

        public Task<RouteSegmentEntry?> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Rows.FirstOrDefault(row => row.Id == id));

        public Task<RouteSegmentEntry?> GetByKeyAsync(string idempotencyKey, CancellationToken ct) =>
            Task.FromResult(Rows.FirstOrDefault(row =>
                string.Equals(row.IdempotencyKey, idempotencyKey, StringComparison.Ordinal)));

        public Task<RouteSegmentEntry?> AddAsync(RouteSegmentEntry segment, CancellationToken ct)
        {
            var existing = Rows.FirstOrDefault(row =>
                string.Equals(row.IdempotencyKey, segment.IdempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return Task.FromResult<RouteSegmentEntry?>(existing);
            }

            Rows.Add(segment);
            return Task.FromResult<RouteSegmentEntry?>(null);
        }

        public Task<bool> TryChangeStatusAsync(
            RouteSegmentEntry segment,
            RouteSegmentStatus expectedStatus,
            CancellationToken ct)
        {
            var index = Rows.FindIndex(row => row.Id == segment.Id && row.Status == expectedStatus);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            Rows[index] = segment;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<RouteSegmentEntry>> GetByOrderAsync(string orderId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RouteSegmentEntry>>(Rows
                .Where(row => string.Equals(row.OrderId, orderId, StringComparison.Ordinal))
                .OrderBy(row => row.Sequence)
                .ToList());
    }
}
