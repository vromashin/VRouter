using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Жизненный цикл участка маршрута этапа 4, шаг 3: создание в <c>PLANNED</c>, переходы только
/// по автомату статусов, запрет возврата из <c>COMPLETED</c> в <c>IN_PROGRESS</c> и повтор выдачи
/// с тем же ключом идемпотентности без второго участка.
/// </summary>
public sealed class SegmentManagerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Create_MakesPlannedSegmentWithKey()
    {
        var (manager, repository) = Create();

        var segment = await manager.CreateAsync(Draft(), CancellationToken.None);

        Assert.Equal(RouteSegmentStatus.Planned, segment.Status);
        Assert.Equal("ORD_04331", segment.OrderId);
        Assert.Equal("98001", segment.RobotId);
        Assert.Equal(1, segment.Sequence);
        Assert.Equal(0, segment.FirstNodeSequenceId);
        Assert.Equal(8, segment.LastNodeSequenceId);
        Assert.Equal("ORD_04331:1:0-8", segment.IdempotencyKey);
        Assert.Equal(Now, segment.PlannedAt);
        Assert.Null(segment.StartedAt);
        Assert.Null(segment.CompletedAt);
        Assert.Single(repository.Rows);
    }

    [Fact]
    public async Task Create_SameIdempotencyKey_ReturnsExistingSegment()
    {
        var (manager, repository) = Create();

        var first = await manager.CreateAsync(Draft(), CancellationToken.None);
        var second = await manager.CreateAsync(Draft(), CancellationToken.None);

        Assert.Equal(first.Id, second.Id);
        Assert.Single(repository.Rows);
    }

    [Fact]
    public async Task Create_SameIdempotencyKeyWithOtherSequence_DoesNotCreateSecondSegment()
    {
        var (manager, repository) = Create();

        var first = await manager.CreateAsync(Draft(), CancellationToken.None);
        var second = await manager.CreateAsync(Draft(sequence: 2), CancellationToken.None);

        // Ключ выдачи главнее номера участка: повтор не создает второй участок.
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, second.Sequence);
        Assert.Single(repository.Rows);
    }

    [Fact]
    public async Task Lifecycle_PlannedReservedInProgressCompleted()
    {
        var (manager, _) = Create();

        var planned = await manager.CreateAsync(Draft(), CancellationToken.None);
        var reserved = await manager.MarkReservedAsync(planned, CancellationToken.None);
        var started = await manager.MarkInProgressAsync(reserved, CancellationToken.None);
        var completed = await manager.MarkCompletedAsync(started, CancellationToken.None);

        Assert.Equal(RouteSegmentStatus.Reserved, reserved.Status);
        Assert.Equal(RouteSegmentStatus.InProgress, started.Status);
        Assert.Equal(Now, started.StartedAt);
        Assert.Equal(RouteSegmentStatus.Completed, completed.Status);
        Assert.Equal(Now, completed.CompletedAt);
    }

    [Fact]
    public async Task Completed_ToInProgress_IsRejected()
    {
        var (manager, repository) = Create();
        var completed = await manager.MarkCompletedAsync(
            await manager.MarkInProgressAsync(
                await manager.MarkReservedAsync(
                    await manager.CreateAsync(Draft(), CancellationToken.None),
                    CancellationToken.None),
                CancellationToken.None),
            CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.MarkInProgressAsync(completed, CancellationToken.None));

        Assert.Contains("Completed", error.Message, StringComparison.Ordinal);
        Assert.Equal(RouteSegmentStatus.Completed, Assert.Single(repository.Rows).Status);
    }

    [Fact]
    public async Task Release_FromReserved_IsTerminal()
    {
        var (manager, _) = Create();
        var reserved = await manager.MarkReservedAsync(
            await manager.CreateAsync(Draft(), CancellationToken.None),
            CancellationToken.None);

        var released = await manager.ReleaseAsync(reserved, "отмена заказа", CancellationToken.None);

        Assert.Equal(RouteSegmentStatus.Released, released.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.MarkInProgressAsync(released, CancellationToken.None));
    }

    [Fact]
    public async Task Cancel_FromPlanned_IsTerminal()
    {
        var (manager, _) = Create();
        var planned = await manager.CreateAsync(Draft(), CancellationToken.None);

        var cancelled = await manager.CancelAsync(planned, "отмена заказа", CancellationToken.None);

        Assert.Equal(RouteSegmentStatus.Cancelled, cancelled.Status);
        Assert.True(RouteSegmentTransitions.IsTerminal(cancelled.Status));
    }

    [Fact]
    public async Task StatusChangedInDatabase_RejectsStaleTransition()
    {
        var (manager, repository) = Create();
        var planned = await manager.CreateAsync(Draft(), CancellationToken.None);
        repository.Rows[0] = repository.Rows[0] with { Status = RouteSegmentStatus.Cancelled };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.MarkReservedAsync(planned, CancellationToken.None));
    }

    private static RouteSegmentDraft Draft(int sequence = 1) =>
        new("ORD_04331", "98001", sequence, 0, 8, "ORD_04331:1:0-8");

    private static (SegmentManager Manager, InMemoryRouteSegmentRepository Repository) Create()
    {
        var repository = new InMemoryRouteSegmentRepository();
        return (new SegmentManager(repository, new TestTimeProvider(Now)), repository);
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
            Task.FromResult<IReadOnlyList<RouteSegmentEntry>>(
                Rows.Where(row => string.Equals(row.OrderId, orderId, StringComparison.Ordinal))
                    .OrderBy(row => row.Sequence)
                    .ToList());
    }
}
