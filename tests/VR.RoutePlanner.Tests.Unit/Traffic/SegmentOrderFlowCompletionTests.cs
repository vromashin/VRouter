using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Завершение заказа и участки: начатый участок закрывается как <c>COMPLETED</c>, а не
/// <c>RELEASED</c> (стенд: задача WMS завершилась <c>Completed</c>, участок остался в статусе 3),
/// невыданный участок освобождается, отмена заказа по-прежнему освобождает и отменяет.
/// </summary>
public sealed class SegmentOrderFlowCompletionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Complete_StartedSegment_BecomesCompletedNotReleased()
    {
        var fixture = Create();
        var started = await fixture.StartedSegmentAsync();

        var closed = await fixture.Flow.CompleteAsync("ORD_00321", "Completed", CancellationToken.None);

        Assert.Equal(1, closed);
        Assert.Equal(RouteSegmentStatus.Completed, Assert.Single(fixture.Repository.Rows).Status);
        Assert.DoesNotContain(
            fixture.Repository.Rows,
            row => row.Status == RouteSegmentStatus.Released);
        Assert.Equal(Now, started.StartedAt);
        Assert.NotNull(Assert.Single(fixture.Repository.Rows).CompletedAt);
    }

    [Fact]
    public async Task Complete_UnissuedSegment_IsReleased()
    {
        var fixture = Create();
        await fixture.StartedSegmentAsync();
        var planned = await fixture.Flow.CreateAsync(
            [new RouteSegmentDraft("ORD_00321", "98001", 2, 4, 8, "ORD_00321:2")],
            CancellationToken.None);
        Assert.Equal(RouteSegmentStatus.Planned, planned[0].Status);

        var closed = await fixture.Flow.CompleteAsync("ORD_00321", "Completed", CancellationToken.None);

        Assert.Equal(2, closed);
        var statuses = fixture.Repository.Rows.OrderBy(row => row.Sequence).Select(row => row.Status).ToList();
        Assert.Equal([RouteSegmentStatus.Completed, RouteSegmentStatus.Released], statuses);
    }

    [Fact]
    public async Task Complete_TerminalSegment_IsNotTouched()
    {
        var fixture = Create();
        await fixture.StartedSegmentAsync();
        await fixture.Flow.CompleteAsync("ORD_00321", "Completed", CancellationToken.None);

        var closed = await fixture.Flow.CompleteAsync("ORD_00321", "Completed", CancellationToken.None);

        Assert.Equal(0, closed);
        Assert.Equal(RouteSegmentStatus.Completed, Assert.Single(fixture.Repository.Rows).Status);
    }

    [Fact]
    public async Task Complete_ReservedSegment_LastNodePassed_BecomesCompleted()
    {
        var fixture = Create();
        await fixture.ReservedSegmentAsync();

        // Заказ завершен по state: робот прошел последний узел участка (4), но статус не успел дойти.
        var closed = await fixture.Flow.CompleteAsync(
            "ORD_00321",
            "Completed",
            CancellationToken.None,
            reachedNodeSequenceId: 4);

        Assert.Equal(1, closed);
        var row = Assert.Single(fixture.Repository.Rows);
        Assert.Equal(RouteSegmentStatus.Completed, row.Status);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task Complete_ReservedSegment_LastNodeBehindBoundary_BecomesCompletedWithMarks()
    {
        var fixture = Create();
        var reserved = await fixture.ReservedSegmentAsync();

        // Стенд: state робота отдает номер последнего узла (0..2) меньше границы участка (4),
        // хотя заказ закрылся как Completed. Выданный участок все равно пройден.
        var closed = await fixture.Flow.CompleteAsync(
            "ORD_00321",
            "Completed",
            CancellationToken.None,
            reachedNodeSequenceId: 2);

        Assert.Equal(1, closed);
        var row = Assert.Single(fixture.Repository.Rows);
        Assert.Equal(RouteSegmentStatus.Completed, row.Status);
        Assert.Equal(reserved.UpdatedAt, row.StartedAt);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task Complete_WithoutLastNode_IssuedSegmentsCompleted_UnissuedReleased()
    {
        // Стенд: заказ TSK: закрылся Completed без lastNodeSequenceId, робот прошел маршрут,
        // а оба выданных участка остались RELEASED без StartedAt/CompletedAt.
        var fixture = Create();
        var reserved = await fixture.ReservedSegmentAsync();
        var created = await fixture.Flow.CreateAsync(
            [
                new RouteSegmentDraft("ORD_00321", "98001", 2, 4, 8, "ORD_00321:2"),
                new RouteSegmentDraft("ORD_00321", "98001", 3, 8, 12, "ORD_00321:3"),
            ],
            CancellationToken.None);
        var second = await fixture.Flow.ReserveAsync(created[0], CancellationToken.None);

        var closed = await fixture.Flow.CompleteAsync("ORD_00321", "Completed", CancellationToken.None);

        Assert.Equal(3, closed);
        var rows = fixture.Repository.Rows.OrderBy(row => row.Sequence).ToList();
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Completed, RouteSegmentStatus.Released],
            rows.Select(row => row.Status).ToList());

        // Время публикации участка и время завершения заказа заполнены у выданных участков.
        Assert.Equal(reserved.UpdatedAt, rows[0].StartedAt);
        Assert.Equal(second.UpdatedAt, rows[1].StartedAt);
        Assert.NotNull(rows[0].CompletedAt);
        Assert.NotNull(rows[1].CompletedAt);
        Assert.Null(rows[2].StartedAt);
        Assert.Null(rows[2].CompletedAt);
    }

    [Fact]
    public async Task Complete_AllSegmentsPublished_AllCompletedWithMarks()
    {
        // Стенд: заказ TSK:ZV8SWJAAZSNMNB5E8XHTQDA34G, маршрут 54 узла, робот проехал весь маршрут,
        // продолжения опубликованы, а строки участков 2 и 3 остались PLANNED без фактических меток.
        var fixture = Create();
        var created = await CreateThreeSegmentsAsync(fixture);

        // Опубликован последний узел плана: робот получил все три участка.
        var closed = await fixture.Flow.CompleteAsync(
            "ORD_00321",
            "Completed",
            CancellationToken.None,
            publishedThroughNodeSequenceId: 54);

        Assert.Equal(3, closed);
        var rows = fixture.Repository.Rows.OrderBy(row => row.Sequence).ToList();
        Assert.All(rows, row => Assert.Equal(RouteSegmentStatus.Completed, row.Status));
        Assert.All(rows, row => Assert.NotNull(row.StartedAt));
        Assert.All(rows, row => Assert.NotNull(row.CompletedAt));
        Assert.All(rows, row => Assert.Equal(Now, row.StartedAt));
        Assert.DoesNotContain(rows, row => row.Status == RouteSegmentStatus.Released);
        Assert.Equal(24, rows[2].FirstNodeSequenceId);
        Assert.Equal(created[2].Id, rows[2].Id);
    }

    [Fact]
    public async Task Complete_TwoSegmentsPublished_ThirdReleased()
    {
        // Опубликованы первый и второй участки: последний опубликованный узел - граница второго
        // участка (24). Третий участок (24..54) роботу не приходил, он освобождается.
        var fixture = Create();
        await CreateThreeSegmentsAsync(fixture);

        var closed = await fixture.Flow.CompleteAsync(
            "ORD_00321",
            "Completed",
            CancellationToken.None,
            publishedThroughNodeSequenceId: 24);

        Assert.Equal(3, closed);
        var rows = fixture.Repository.Rows.OrderBy(row => row.Sequence).ToList();
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Completed, RouteSegmentStatus.Released],
            rows.Select(row => row.Status).ToList());
        Assert.NotNull(rows[0].CompletedAt);
        Assert.NotNull(rows[1].CompletedAt);
        Assert.Null(rows[2].StartedAt);
        Assert.Null(rows[2].CompletedAt);
    }

    [Fact]
    public async Task Complete_PlannedNotPublished_IsReleased()
    {
        // Участок создан, но роботу не публиковался: последний опубликованный узел (14) меньше
        // последнего узла участка (54).
        var fixture = Create();
        await CreateThreeSegmentsAsync(fixture);

        var closed = await fixture.Flow.CompleteAsync(
            "ORD_00321",
            "Completed",
            CancellationToken.None,
            publishedThroughNodeSequenceId: 14);

        Assert.Equal(3, closed);
        var rows = fixture.Repository.Rows.OrderBy(row => row.Sequence).ToList();
        Assert.Equal(
            [RouteSegmentStatus.Completed, RouteSegmentStatus.Released, RouteSegmentStatus.Released],
            rows.Select(row => row.Status).ToList());
        Assert.Null(rows[1].StartedAt);
        Assert.Null(rows[2].StartedAt);
    }

    /// <summary>Три участка стенда: 0..14, 14..24, 24..54 (соседние делят граничный узел).</summary>
    private static async Task<IReadOnlyList<RouteSegmentEntry>> CreateThreeSegmentsAsync(Fixture fixture) =>
        await fixture.Flow.CreateAsync(
            [
                new RouteSegmentDraft("ORD_00321", "98001", 1, 0, 14, "ORD_00321:1"),
                new RouteSegmentDraft("ORD_00321", "98001", 2, 14, 24, "ORD_00321:2"),
                new RouteSegmentDraft("ORD_00321", "98001", 3, 24, 54, "ORD_00321:3"),
            ],
            CancellationToken.None);

    private static Fixture Create()
    {
        var repository = new InMemoryRouteSegmentRepository();
        var flow = new SegmentOrderFlow(
            new SegmentManager(repository, new TestTimeProvider(Now)),
            repository,
            new FixedOptions<SegmentOptions>(new SegmentOptions { Enabled = true }));
        return new Fixture(Flow: flow, Repository: repository);
    }

    private sealed record Fixture(SegmentOrderFlow Flow, InMemoryRouteSegmentRepository Repository)
    {
        /// <summary>Первый участок в статусе <c>RESERVED</c>: резерв выдан, движение не начато.</summary>
        public async Task<RouteSegmentEntry> ReservedSegmentAsync()
        {
            var created = await Flow.CreateAsync(
                [new RouteSegmentDraft("ORD_00321", "98001", 1, 0, 4, "ORD_00321:1")],
                CancellationToken.None);
            return await Flow.ReserveAsync(created[0], CancellationToken.None);
        }

        /// <summary>Первый участок в статусе <c>IN_PROGRESS</c>: робот начал движение.</summary>
        public async Task<RouteSegmentEntry> StartedSegmentAsync()
        {
            var created = await Flow.CreateAsync(
                [new RouteSegmentDraft("ORD_00321", "98001", 1, 0, 4, "ORD_00321:1")],
                CancellationToken.None);
            var reserved = await Flow.ReserveAsync(created[0], CancellationToken.None);

            // Робот прошел первый узел участка: IN_PROGRESS (последний узел не пройден).
            var tracked = await Flow.TrackAsync([reserved], reachedNodeSequenceId: 1, CancellationToken.None);
            return tracked[0];
        }
    }

    /// <summary>
    /// Хранилище участков в памяти: уникальность ключа и смена статуса только из ожидаемого,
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
