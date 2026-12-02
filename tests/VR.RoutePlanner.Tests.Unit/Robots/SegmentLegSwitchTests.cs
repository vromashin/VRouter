using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Robots;

/// <summary>
/// Смена плеча и участки: применяется правило завершения заказа - опубликованные участки
/// получают <c>COMPLETED</c> с фактическими метками, <c>RELEASED</c> остается только невыданным
/// (стенд: TSK:DZHMB18QH45MSA0ZMDBM99VGRM, участок 14..24 освобождался при смене плеча
/// и остался <c>RELEASED</c> без меток, хотя робот его проехал).
/// </summary>
public sealed class SegmentLegSwitchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AppendLeg_TwoSegmentsPublished_SecondCompletedThirdReleased()
    {
        var stand = CreateStand();
        var order = await stand.ArrangeAsync(publishedThrough: 24);

        await stand.Stand.Service.AppendLegAsync(
            order.OrderId,
            stand.Stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: "pick",
            targetActionType: "drop",
            CancellationToken.None);

        var rows = stand.Repository.Rows.OrderBy(row => row.Sequence).ToList();
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Completed, RouteSegmentStatus.Released],
            rows.Select(row => row.Status).ToList());

        // Метки проезда: время публикации участка и время закрытия плеча.
        Assert.NotNull(rows[0].StartedAt);
        Assert.NotNull(rows[0].CompletedAt);
        Assert.NotNull(rows[1].StartedAt);
        Assert.NotNull(rows[1].CompletedAt);
        Assert.Null(rows[2].StartedAt);
        Assert.Null(rows[2].CompletedAt);
    }

    [Fact]
    public async Task AppendLeg_OneSegmentPublished_OnlyFirstCompleted()
    {
        var stand = CreateStand();
        var order = await stand.ArrangeAsync(publishedThrough: 14);

        await stand.Stand.Service.AppendLegAsync(
            order.OrderId,
            stand.Stand.Drop.NodeId,
            hasLoad: true,
            anchorActionType: "pick",
            targetActionType: "drop",
            CancellationToken.None);

        var rows = stand.Repository.Rows.OrderBy(row => row.Sequence).ToList();
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Released, RouteSegmentStatus.Released],
            rows.Select(row => row.Status).ToList());
        Assert.NotNull(rows[0].CompletedAt);
        Assert.Null(rows[1].StartedAt);
        Assert.Null(rows[2].StartedAt);
    }

    private static LegSwitchStand CreateStand()
    {
        var repository = new InMemoryRouteSegmentRepository();
        var flow = new SegmentOrderFlow(
            new SegmentManager(repository, new TestTimeProvider(Now)),
            repository,
            new FixedOptions<SegmentOptions>(new SegmentOptions { Enabled = true }));
        return new LegSwitchStand(new TaskOrderStand(segmentFlow: flow), repository, flow);
    }

    /// <summary>Стенд заказа задачи с тремя участками стенда: 0..14, 14..24, 24..54.</summary>
    private sealed record LegSwitchStand(
        TaskOrderStand Stand,
        InMemoryRouteSegmentRepository Repository,
        SegmentOrderFlow Flow)
    {
        /// <summary>
        /// Первое плечо задачи плюс три участка; публикация узлов заказа подменяется, чтобы
        /// последним опубликованным узлом был <paramref name="publishedThrough"/>.
        /// </summary>
        public async Task<RobotOrder> ArrangeAsync(int publishedThrough)
        {
            var order = await Stand.CreateFirstLegAsync();
            Stand.Orders.Orders[order.OrderId] = order with
            {
                Nodes = new[]
                {
                    new RobotOrderNode(order.OrderId, 0, Stand.Start.NodeId, true, false, 0),
                    new RobotOrderNode(order.OrderId, 14, Stand.Pick.NodeId, true, false, 0),
                    new RobotOrderNode(order.OrderId, 24, Stand.Middle.NodeId, 24 <= publishedThrough, false, 0),
                    new RobotOrderNode(order.OrderId, 54, Stand.Drop.NodeId, 54 <= publishedThrough, false, 0),
                },
            };

            await Flow.CreateAsync(
                [
                    new RouteSegmentDraft(order.OrderId, OrderTestData.Serial, 1, 0, 14, $"{order.OrderId}:1"),
                    new RouteSegmentDraft(order.OrderId, OrderTestData.Serial, 2, 14, 24, $"{order.OrderId}:2"),
                    new RouteSegmentDraft(order.OrderId, OrderTestData.Serial, 3, 24, 54, $"{order.OrderId}:3"),
                ],
                CancellationToken.None);

            return order;
        }
    }

    /// <summary>
    /// Хранилище участков в памяти: ключ идемпотентности и смена статуса только из ожидаемого,
    /// как в PostgreSQL-реализации.
    /// </summary>
    private sealed class InMemoryRouteSegmentRepository : IRouteSegmentRepository
    {
        public List<RouteSegmentEntry> Rows { get; } = [];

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
