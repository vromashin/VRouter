using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Traffic;
using VR.RoutePlanner.Tests.Unit.Planning;
using VR.RoutePlanner.Tests.Unit.Robots;
using VR.RoutePlanner.Tests.Unit.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Логика движка резервов на SQLite: вставка, освобождение, свип и запись истории.
/// Конфликт по ограничению PostgreSQL проверяется интеграционным тестом: в SQLite ограничения
/// <c>tstzrange</c> нет.
/// </summary>
public sealed class ReservationEngineTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Robot = "AGV-01";
    private const string Order = "ORD_1";

    [Fact]
    public async Task TryReserveAsync_WritesReservationsAndHistory()
    {
        using var fixture = Fixture.Create();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(second, Start.AddSeconds(20), Start.AddSeconds(30)),
                new ReservationWindow(first, Start, Start.AddSeconds(10)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);

        var reservations = await fixture.ReadReservationsAsync();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, row => Assert.Equal((short)ReservationStatus.Reserved, row.Status));
        Assert.All(reservations, row => Assert.Equal(Robot, row.RobotId));
        Assert.All(reservations, row => Assert.Equal(Order, row.OrderId));

        var history = await fixture.ReadHistoryAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, row => Assert.Null(row.FromStatus));
        Assert.All(history, row => Assert.Equal((short)ReservationStatus.Reserved, row.ToStatus));
        Assert.All(history, row => Assert.Equal(ReservationReasons.Reserved, row.Reason));
    }

    [Fact]
    public async Task TryReserveAsync_SecondCalculationSameOrder_ReplacesOwnReservations()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();
        var map = Guid.NewGuid();
        var first = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, map, [
                new ReservationWindow(resource, Start, Start.AddSeconds(20)),
            ]),
            CancellationToken.None);
        Assert.True(first.Accepted);

        var second = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, map, [
                new ReservationWindow(resource, Start.AddSeconds(10), Start.AddSeconds(30)),
            ]),
            CancellationToken.None);

        Assert.True(second.Accepted);
        var rows = (await fixture.ReadReservationsAsync()).OrderBy(row => row.CreatedAt).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal((short)ReservationStatus.Released, rows[0].Status);
        Assert.Equal((short)ReservationStatus.Reserved, rows[1].Status);
        Assert.Contains(await fixture.ReadHistoryAsync(), row =>
            row.Reason == "резерв заменен новым расчетом заказа"
            && row.FromStatus == (short)ReservationStatus.Reserved
            && row.ToStatus == (short)ReservationStatus.Released);
    }

    [Fact]
    public async Task TryReserveAsync_OwnOccupied_IsKeptAndOverlappingPartIsNotReplaced()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();
        await fixture.SeedReservationAsync(
            Robot, Order, resource, ReservationStatus.Occupied, Start, Start.AddMinutes(1));

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(resource, Start, Start.AddMinutes(1)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var row = Assert.Single(await fixture.ReadReservationsAsync());
        Assert.Equal((short)ReservationStatus.Occupied, row.Status);
        Assert.Empty(await fixture.ReadHistoryAsync());
    }

    [Fact]
    public async Task TryReserveAsync_OwnOccupied_InsertsOnlyTailAfterOccupiedInterval()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();
        await fixture.SeedReservationAsync(
            Robot, Order, resource, ReservationStatus.Occupied, Start, Start.AddMinutes(1));

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(resource, Start.AddSeconds(10), Start.AddSeconds(90)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var rows = (await fixture.ReadReservationsAsync()).OrderBy(row => row.StartTime).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal((short)ReservationStatus.Occupied, rows[0].Status);
        Assert.Equal(Start, rows[0].StartTime);
        Assert.Equal(Start.AddMinutes(1), rows[0].EndTime);
        Assert.Equal((short)ReservationStatus.Reserved, rows[1].Status);
        Assert.Equal(Start.AddMinutes(1), rows[1].StartTime);
        Assert.Equal(Start.AddSeconds(90), rows[1].EndTime);
    }

    [Fact]
    public async Task TryReserveAsync_WhenHistoryDisabled_WritesNoHistory()
    {
        using var fixture = Fixture.Create(options => options.HistoryEnabled = false);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(Guid.NewGuid(), Start, Start.AddSeconds(10)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.Single(await fixture.ReadReservationsAsync());
        Assert.Empty(await fixture.ReadHistoryAsync());
    }

    [Fact]
    public async Task MarkOccupiedAsync_ReleasesPassedNodesAndOccupiesCurrent()
    {
        using var fixture = Fixture.Create();
        var resources = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await fixture.SeedOrderAsync(Robot, Order, resources);

        foreach (var resource in resources)
        {
            await fixture.SeedReservationAsync(Robot, Order, resource, ReservationStatus.Reserved, Start, Start.AddMinutes(5));
        }

        var changed = await fixture.Engine.MarkOccupiedAsync(Robot, lastNodeSequenceId: 2, CancellationToken.None);

        Assert.Equal(2, changed);

        var byResource = (await fixture.ReadReservationsAsync()).ToDictionary(row => row.ResourceId);
        Assert.Equal((short)ReservationStatus.Released, byResource[resources[0]].Status);
        Assert.Equal((short)ReservationStatus.Occupied, byResource[resources[1]].Status);
        Assert.Equal((short)ReservationStatus.Reserved, byResource[resources[2]].Status);

        var history = await fixture.ReadHistoryAsync();
        Assert.Equal(2, history.Count);
        Assert.Contains(history, row => row.Reason == ReservationProgress.ReasonPassed);
        Assert.Contains(history, row => row.Reason == ReservationProgress.ReasonOccupied);
    }

    [Fact]
    public async Task MarkOccupiedAsync_EdgeBuffer_ReleasesOnlyAfterPassing()
    {
        using var fixture = Fixture.Create();
        var baseResource = Guid.NewGuid();
        var bufferResource = Guid.NewGuid();
        var edgeOrder = "ORD_EDGE";

        await fixture.SeedEdgeOrderAsync(Robot, edgeOrder, [
            (baseResource, Guid.NewGuid(), "E1", 1),
            (bufferResource, Guid.NewGuid(), "E2", 2),
        ]);

        var reserved = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, edgeOrder, Guid.NewGuid(), [
                new ReservationWindow(baseResource, Start.AddSeconds(10), Start.AddSeconds(40), TrafficResourceKind.DIRECTIONAL, 1, ReservationDirections.AlongAxis),
                new ReservationWindow(bufferResource, Start.AddSeconds(20), Start.AddSeconds(50), TrafficResourceKind.DIRECTIONAL, 1, ReservationDirections.AlongAxis),
            ]),
            CancellationToken.None);
        Assert.True(reserved.Accepted, $"Резерв ребер не выдан: {reserved.BlockedResourceId}.");

        // Достигнут узел после базового ребра (sequence 2): базовое ребро пройдено,
        // буферное (sequence 2) еще нет, поэтому оно остается активным.
        await fixture.Engine.MarkOccupiedAsync(Robot, lastNodeSequenceId: 2, CancellationToken.None);

        var afterBase = (await fixture.ReadReservationsAsync()).ToDictionary(row => row.ResourceId);
        Assert.Equal((short)ReservationStatus.Released, afterBase[baseResource].Status);
        Assert.Equal((short)ReservationStatus.Reserved, afterBase[bufferResource].Status);

        // Достигнут узел после буферного ребра (sequence 3): буферное ребро освобождается.
        await fixture.Engine.MarkOccupiedAsync(Robot, lastNodeSequenceId: 3, CancellationToken.None);

        var afterBuffer = (await fixture.ReadReservationsAsync()).ToDictionary(row => row.ResourceId);
        Assert.Equal((short)ReservationStatus.Released, afterBuffer[bufferResource].Status);

        var history = await fixture.ReadHistoryAsync();
        Assert.Contains(history, row => row.ResourceId == bufferResource
            && row.ToStatus == (short)ReservationStatus.Released
            && row.Reason == ReservationProgress.ReasonPassed);
    }

    [Fact]
    public async Task ReleaseAsync_ReleasesActiveReservationsOnly()
    {
        using var fixture = Fixture.Create();
        var active = Guid.NewGuid();
        var occupied = Guid.NewGuid();
        var done = Guid.NewGuid();

        await fixture.SeedReservationAsync(Robot, Order, active, ReservationStatus.Reserved, Start, Start.AddMinutes(1));
        await fixture.SeedReservationAsync(Robot, Order, occupied, ReservationStatus.Occupied, Start, Start.AddMinutes(1));
        await fixture.SeedReservationAsync(Robot, Order, done, ReservationStatus.Released, Start, Start.AddMinutes(1));

        var released = await fixture.Engine.ReleaseAsync(Robot, ReservationReleaseReason.Completed, CancellationToken.None);

        Assert.Equal(2, released);

        var rows = (await fixture.ReadReservationsAsync()).ToDictionary(row => row.ResourceId);
        Assert.Equal((short)ReservationStatus.Released, rows[active].Status);
        Assert.Equal((short)ReservationStatus.Released, rows[occupied].Status);
        Assert.Equal((short)ReservationStatus.Released, rows[done].Status);

        var history = await fixture.ReadHistoryAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, row => Assert.Equal(ReservationReasons.Describe(ReservationReleaseReason.Completed), row.Reason));
    }

    [Fact]
    public async Task ReleaseAsync_UnknownRobot_ReturnsZero()
    {
        using var fixture = Fixture.Create();

        var released = await fixture.Engine.ReleaseAsync("AGV-99", ReservationReleaseReason.Cancelled, CancellationToken.None);

        Assert.Equal(0, released);
    }

    [Fact]
    public async Task SweepExpiredAsync_DoesNotExpireEdgeReservations()
    {
        using var fixture = Fixture.Create();
        var edge = Guid.NewGuid();
        var node = Guid.NewGuid();

        // Рёберный резерв старый, но робот может стоять в коридоре долго: по времени не снимаем.
        await fixture.SeedReservationAsync(
            Robot, Order, edge, ReservationStatus.Occupied,
            Start, Start.AddMinutes(10), updatedAt: Start,
            kind: TrafficResourceKind.PARALLEL);

        // Узловой резерв с тем же возрастом истекает как раньше.
        await fixture.SeedReservationAsync(
            Robot, Order, node, ReservationStatus.Occupied,
            Start, Start.AddMinutes(10), updatedAt: Start,
            kind: TrafficResourceKind.EXCLUSIVE);

        var expired = await fixture.Engine.SweepExpiredAsync(Start.AddSeconds(700), CancellationToken.None);

        Assert.Equal(1, expired);

        var rows = (await fixture.ReadReservationsAsync()).ToDictionary(row => row.ResourceId);
        Assert.Equal((short)ReservationStatus.Occupied, rows[edge].Status);
        Assert.Equal((short)ReservationStatus.Expired, rows[node].Status);
    }

    [Fact]
    public async Task SweepExpiredAsync_ExpiresOverdueAndWarns()
    {
        using var fixture = Fixture.Create();
        var staleReserved = Guid.NewGuid();
        var staleOccupied = Guid.NewGuid();
        var fresh = Guid.NewGuid();

        // Сроки из умолчаний: RESERVED 300 с, OCCUPIED 600 с.
        await fixture.SeedReservationAsync(
            Robot, Order, staleReserved, ReservationStatus.Reserved,
            Start, Start.AddMinutes(10), updatedAt: Start);
        await fixture.SeedReservationAsync(
            Robot, Order, staleOccupied, ReservationStatus.Occupied,
            Start, Start.AddMinutes(10), updatedAt: Start);
        await fixture.SeedReservationAsync(
            Robot, Order, fresh, ReservationStatus.Reserved,
            Start, Start.AddMinutes(10), updatedAt: Start.AddSeconds(650));

        var expired = await fixture.Engine.SweepExpiredAsync(Start.AddSeconds(700), CancellationToken.None);

        Assert.Equal(2, expired);

        var rows = (await fixture.ReadReservationsAsync()).ToDictionary(row => row.ResourceId);
        Assert.Equal((short)ReservationStatus.Expired, rows[staleReserved].Status);
        Assert.Equal((short)ReservationStatus.Expired, rows[staleOccupied].Status);
        Assert.Equal((short)ReservationStatus.Reserved, rows[fresh].Status);

        var warnings = fixture.Logger.Warnings;
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, warning => Assert.Contains("требуется разбор", warning, StringComparison.Ordinal));

        var history = await fixture.ReadHistoryAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, row => Assert.Equal(ReservationReasons.Expired, row.Reason));
        Assert.All(history, row => Assert.Equal((short)ReservationStatus.Expired, row.ToStatus));
    }

    [Fact]
    public async Task TryReserveAsync_DeadlockThenResourceReleased_RetriesAndReserves()
    {
        // Первая вставка прерывается взаимной блокировкой, к моменту повтора конкурент ушел.
        var injector = new ReservationConflictInjector(failures: 1);
        using var fixture = Fixture.Create(options => options.DeadlockRetryDelayMs = 0, injector);
        var resource = Guid.NewGuid();

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(resource, Start, Start.AddSeconds(10)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.Null(result.Reason);
        Assert.Equal(2, injector.InsertAttempts);
        Assert.Equal(1, injector.InjectedConflicts);
        Assert.Single(await fixture.ReadReservationsAsync());
        Assert.Single(await fixture.ReadHistoryAsync());
    }

    [Fact]
    public async Task TryReserveAsync_DeadlockExhausted_ReturnsBlockedWithDeadlockReason()
    {
        var injector = new ReservationConflictInjector(failures: int.MaxValue);
        using var fixture = Fixture.Create(
            options =>
            {
                options.DeadlockRetryCount = 3;
                options.DeadlockRetryDelayMs = 0;
            },
            injector);
        var resource = Guid.NewGuid();

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(resource, Start, Start.AddSeconds(10)),
            ]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(ReservationResult.ReasonDeadlock, result.Reason);
        Assert.Equal(resource, result.BlockedResourceId);
        Assert.Equal(3, injector.InsertAttempts);
        Assert.Empty(await fixture.ReadReservationsAsync());
        Assert.Empty(await fixture.ReadHistoryAsync());
    }

    [Fact]
    public async Task TryReserveAsync_ScheduleConflict_IsNotRetried()
    {
        // Нарушение ограничения расписания осталось конфликтом, а не поводом для повтора.
        var injector = new ReservationConflictInjector(
            failures: int.MaxValue,
            sqlState: ReservationConflictDetector.ExclusionViolationSqlState);
        using var fixture = Fixture.Create(options => options.DeadlockRetryDelayMs = 0, injector);

        var thrown = await Record.ExceptionAsync(() => fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(Guid.NewGuid(), Start, Start.AddSeconds(10)),
            ]),
            CancellationToken.None));

        Assert.NotNull(thrown);
        Assert.Equal(1, injector.InsertAttempts);
        Assert.Empty(await fixture.ReadReservationsAsync());
    }

    [Fact]
    public async Task TryReserveAsync_DirectionalSameDirection_BlockedByCorridorRule()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();
        var robot = "AGV-D1";

        await fixture.SeedReservationAsync(
            "AGV-D0", "ORD_D0", resource, ReservationStatus.Reserved, Start, Start.AddMinutes(1),
            kind: TrafficResourceKind.DIRECTIONAL, direction: ReservationDirections.AlongAxis);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(robot, "ORD_D1", Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start.AddSeconds(10),
                    Start.AddSeconds(40),
                    TrafficResourceKind.DIRECTIONAL,
                    Capacity: 1,
                    ReservationDirections.AlongAxis),
            ]),
            CancellationToken.None);

        // Коридор занимает один робот за раз: попутное движение тоже ждет освобождения.
        Assert.False(result.Accepted, "Попутное движение по занятому коридору блокируется.");
    }

    [Fact]
    public async Task TryReserveAsync_DirectionalOppositeDirection_BlockedWithOwner()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();
        var robot = "AGV-D2";

        await fixture.SeedReservationAsync(
            "AGV-D3", "ORD_D3", resource, ReservationStatus.Occupied, Start, Start.AddMinutes(1),
            kind: TrafficResourceKind.DIRECTIONAL, direction: ReservationDirections.AgainstAxis);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(robot, "ORD_D2", Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start.AddSeconds(10),
                    Start.AddSeconds(40),
                    TrafficResourceKind.DIRECTIONAL,
                    Capacity: 1,
                    ReservationDirections.AlongAxis),
            ]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(resource, result.BlockedResourceId);
        Assert.Equal("AGV-D3", result.BlockedRobotId);
        Assert.Equal("ORD_D3", result.BlockedOrderId);
        // Владелец встречного резерва: чужие резервы не выданы, новых строк нет.
        Assert.Single(await fixture.ReadReservationsAsync());
        Assert.Single(fixture.Logger.Warnings);
    }

    [Fact]
    public async Task TryReserveAsync_ParallelCapacity_DoesNotAllowSecondRobot()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();

        await fixture.SeedReservationAsync(
            "AGV-P1", "ORD_P1", resource, ReservationStatus.Reserved, Start, Start.AddMinutes(1),
            kind: TrafficResourceKind.PARALLEL, direction: ReservationDirections.AlongAxis);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-P2", "ORD_P2", Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start.AddSeconds(10),
                    Start.AddSeconds(40),
                    TrafficResourceKind.PARALLEL,
                    Capacity: 2,
                    ReservationDirections.AlongAxis),
            ]),
            CancellationToken.None);

        // Вместимость больше единицы больше не используется: коридор занимает один робот.
        Assert.False(result.Accepted, "Вместимость не разрешает второму роботу войти в занятый коридор.");
    }

    [Fact]
    public async Task TryReserveAsync_ParallelOppositeDirection_BlockedDespiteCapacity()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();

        // Вместимость больше единицы разрешает только попутное движение: встречный резерв блокирует.
        await fixture.SeedReservationAsync(
            "AGV-P6", "ORD_P6", resource, ReservationStatus.Reserved, Start, Start.AddMinutes(1),
            kind: TrafficResourceKind.PARALLEL, direction: ReservationDirections.AlongAxis);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-P7", "ORD_P7", Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start.AddSeconds(10),
                    Start.AddSeconds(40),
                    TrafficResourceKind.PARALLEL,
                    Capacity: 3,
                    ReservationDirections.AgainstAxis),
            ]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(resource, result.BlockedResourceId);
        Assert.Equal("AGV-P6", result.BlockedRobotId);
        Assert.Equal("ORD_P6", result.BlockedOrderId);
        Assert.Single(await fixture.ReadReservationsAsync());
    }

    [Fact]
    public async Task TryReserveAsync_ParallelAtCapacity_BlockedWithOwner()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();

        await fixture.SeedReservationAsync(
            "AGV-P3", "ORD_P3", resource, ReservationStatus.Reserved, Start, Start.AddMinutes(1),
            kind: TrafficResourceKind.PARALLEL, direction: ReservationDirections.AlongAxis);
        await fixture.SeedReservationAsync(
            "AGV-P4", "ORD_P4", resource, ReservationStatus.Reserved, Start.AddSeconds(5), Start.AddMinutes(1),
            kind: TrafficResourceKind.PARALLEL, direction: ReservationDirections.AlongAxis);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-P5", "ORD_P5", Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start.AddSeconds(10),
                    Start.AddSeconds(40),
                    TrafficResourceKind.PARALLEL,
                    Capacity: 2,
                    ReservationDirections.AlongAxis),
            ]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(resource, result.BlockedResourceId);
        Assert.Equal("AGV-P3", result.BlockedRobotId);
        Assert.Equal("ORD_P3", result.BlockedOrderId);
    }

    [Fact]
    public async Task TryReserveAsync_ConflictMatrix_BlocksNeighbourResource()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();
        var neighbour = Guid.NewGuid();

        await fixture.SeedConflictAsync(resource, neighbour, TrafficConflictKind.Intersection);
        await fixture.SeedReservationAsync(
            "AGV-N1", "ORD_N1", neighbour, ReservationStatus.Reserved, Start, Start.AddMinutes(1),
            kind: TrafficResourceKind.DIRECTIONAL, direction: ReservationDirections.AlongAxis);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-N2", "ORD_N2", Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start.AddSeconds(10),
                    Start.AddSeconds(40),
                    TrafficResourceKind.DIRECTIONAL,
                    Capacity: 1,
                    ReservationDirections.AlongAxis),
            ]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(neighbour, result.BlockedResourceId);
        Assert.Equal("AGV-N1", result.BlockedRobotId);
    }

    [Fact]
    public async Task TryReserveAsync_ExclusiveNode_BlockedByRotationZoneNeighbour()
    {
        using var fixture = Fixture.Create();
        var node = Guid.NewGuid();
        var nearNode = Guid.NewGuid();

        // Соседний узел ближе радиуса разворота: стоянка на нем мешает вращению на месте.
        await fixture.SeedConflictAsync(node, nearNode, TrafficConflictKind.RotationZone);
        await fixture.SeedReservationAsync(
            "AGV-R1", "ORD_R1", nearNode, ReservationStatus.Occupied, Start, Start.AddMinutes(1));

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-R2", "ORD_R2", Guid.NewGuid(), [
                new ReservationWindow(node, Start.AddSeconds(10), Start.AddSeconds(40)),
            ]),
            CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(nearNode, result.BlockedResourceId);
        Assert.Equal("AGV-R1", result.BlockedRobotId);
    }

    [Fact]
    public async Task TryReserveAsync_Exclusive_LeavesConflictToDatabase()
    {
        // Эксклюзивные строки по-прежнему разделяет ограничение PostgreSQL: в SQLite его нет,
        // поэтому движок выдает окно, не проверяя правила видов ресурса.
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();

        await fixture.SeedReservationAsync(
            "AGV-E1", "ORD_E1", resource, ReservationStatus.Reserved, Start, Start.AddMinutes(1));

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-E2", "ORD_E2", Guid.NewGuid(), [
                new ReservationWindow(resource, Start.AddSeconds(10), Start.AddSeconds(40)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);
    }

    [Fact]
    public async Task TryReserveAsync_WritesKindAndDirection()
    {
        using var fixture = Fixture.Create();
        var resource = Guid.NewGuid();

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, Guid.NewGuid(), [
                new ReservationWindow(
                    resource,
                    Start,
                    Start.AddSeconds(30),
                    TrafficResourceKind.DIRECTIONAL,
                    Capacity: 1,
                    ReservationDirections.AgainstAxis),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);

        var row = Assert.Single(await fixture.ReadReservationsAsync());
        Assert.Equal((short)TrafficResourceKind.DIRECTIONAL, row.Kind);
        Assert.Equal(ReservationDirections.AgainstAxis, row.Direction);
    }

    [Fact]
    public async Task TryReserveAsync_PathThroughCorridor_InsertsCorridorWindow()
    {
        var mapVersion = TrafficFixtures.MapVersionId;
        var edgeResource = Guid.NewGuid();
        var nodeResource = Guid.NewGuid();
        var corridorResource = Guid.NewGuid();
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(
            mapVersion,
            TrafficFixtures.Profile,
            "CORRIDOR:wa104",
            corridorResource,
            [edgeResource, nodeResource]);
        using var fixture = Fixture.CreateWithCorridors(catalog);

        var result = await fixture.Engine.TryReserveAsync(
            new ReservationRequest(Robot, Order, mapVersion, [
                new ReservationWindow(edgeResource, Start.AddSeconds(10), Start.AddSeconds(40)),
                new ReservationWindow(nodeResource, Start.AddSeconds(40), Start.AddSeconds(45)),
            ]),
            CancellationToken.None);

        Assert.True(result.Accepted);
        var rows = await fixture.ReadReservationsAsync();
        Assert.Contains(rows, row => row.ResourceId == edgeResource);
        Assert.Contains(rows, row => row.ResourceId == nodeResource);
        var corridor = Assert.Single(rows, row => row.ResourceId == corridorResource);
        Assert.Equal((short)TrafficResourceKind.NARROW_CORRIDOR, corridor.Kind);
        Assert.Equal(Start.AddSeconds(-5), corridor.StartTime);
        Assert.Equal(Start.AddSeconds(60), corridor.EndTime);
        Assert.Equal((short)ReservationStatus.Reserved, corridor.Status);
    }

    [Fact]
    public async Task TryReserveAsync_SecondRobotThroughCorridor_GetsCorridorQueueWithOwner()
    {
        var mapVersion = TrafficFixtures.MapVersionId;
        var edgeResource = Guid.NewGuid();
        var corridorResource = Guid.NewGuid();
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(mapVersion, TrafficFixtures.Profile, "CORRIDOR:wa104", corridorResource, [edgeResource]);
        using var fixture = Fixture.CreateWithCorridors(catalog);

        var first = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-A", "ORD_A", mapVersion, [
                new ReservationWindow(edgeResource, Start, Start.AddSeconds(30)),
            ]),
            CancellationToken.None);
        Assert.True(first.Accepted);

        var second = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-B", "ORD_B", mapVersion, [
                new ReservationWindow(edgeResource, Start.AddSeconds(5), Start.AddSeconds(30)),
            ]),
            CancellationToken.None);

        Assert.False(second.Accepted);
        Assert.Equal(ReservationResult.ReasonCorridorQueue, second.Reason);
        Assert.Equal(corridorResource, second.BlockedResourceId);
        Assert.Equal("AGV-A", second.BlockedRobotId);
        Assert.DoesNotContain(await fixture.ReadReservationsAsync(), row => row.RobotId == "AGV-B");
    }

    [Fact]
    public async Task TryReserveAsync_AfterReleaseAndCompletion_SecondRobotPassesCorridor()
    {
        var mapVersion = TrafficFixtures.MapVersionId;
        var edgeResource = Guid.NewGuid();
        var corridorResource = Guid.NewGuid();
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(mapVersion, TrafficFixtures.Profile, "CORRIDOR:wa104", corridorResource, [edgeResource]);
        using var fixture = Fixture.CreateWithCorridors(catalog);

        Assert.True((await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-A", "ORD_A", mapVersion, [
                new ReservationWindow(edgeResource, Start, Start.AddSeconds(30)),
            ]),
            CancellationToken.None)).Accepted);

        var blocked = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-B", "ORD_B", mapVersion, [
                new ReservationWindow(edgeResource, Start, Start.AddSeconds(30)),
            ]),
            CancellationToken.None);
        Assert.False(blocked.Accepted);
        Assert.Equal(ReservationResult.ReasonCorridorQueue, blocked.Reason);

        var released = await fixture.Engine.ReleaseAsync(
            "AGV-A",
            ReservationReleaseReason.Completed,
            CancellationToken.None);
        Assert.Equal(2, released);
        Assert.Equal(
            (short)ReservationStatus.Released,
            Assert.Single(await fixture.ReadReservationsAsync(),
                row => row.RobotId == "AGV-A" && row.ResourceId == corridorResource).Status);

        var second = await fixture.Engine.TryReserveAsync(
            new ReservationRequest("AGV-B", "ORD_B", mapVersion, [
                new ReservationWindow(edgeResource, Start, Start.AddSeconds(30)),
            ]),
            CancellationToken.None);
        Assert.True(second.Accepted);
        Assert.Contains(
            await fixture.ReadReservationsAsync(),
            row => row.RobotId == "AGV-B"
                && row.ResourceId == corridorResource
                && row.Kind == (short)TrafficResourceKind.NARROW_CORRIDOR);
    }

    [Fact]
    public async Task MarkOccupiedAsync_CorridorReleasedAfterExitingGroupByProgress()
    {
        var mapVersion = TrafficFixtures.MapVersionId;
        var edgeResource = Guid.NewGuid();
        var corridorResource = Guid.NewGuid();
        var edgeId = Guid.NewGuid();
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(mapVersion, TrafficFixtures.Profile, "CORRIDOR:wa0", corridorResource, [edgeResource]);
        using var fixture = Fixture.CreateWithCorridors(catalog);

        await fixture.SeedEdgeOrderAsync(
            "AGV-A",
            "ORD_A",
            [(edgeResource, edgeId, "801-e0", 1)],
            status: "Executing");
        await fixture.SeedReservationAsync(
            "AGV-A",
            "ORD_A",
            corridorResource,
            ReservationStatus.Reserved,
            Start.AddSeconds(-5),
            Start.AddSeconds(20),
            kind: TrafficResourceKind.NARROW_CORRIDOR,
            mapVersionId: mapVersion);

        var changed = await fixture.Engine.MarkOccupiedAsync("AGV-A", 3, CancellationToken.None);

        Assert.Equal(1, changed);
        var row = Assert.Single(
            await fixture.ReadReservationsAsync(),
            item => item.ResourceId == corridorResource);
        Assert.Equal((short)ReservationStatus.Released, row.Status);
        Assert.Equal(ReservationProgress.ReasonPassed, Assert.Single(await fixture.ReadHistoryAsync()).Reason);
    }

    [Fact]
    public async Task SweepExpiredAsync_CorridorReleasedForTerminalOrder()
    {
        var mapVersion = TrafficFixtures.MapVersionId;
        var edgeResource = Guid.NewGuid();
        var corridorResource = Guid.NewGuid();
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(mapVersion, TrafficFixtures.Profile, "CORRIDOR:wa104", corridorResource, [edgeResource]);
        using var fixture = Fixture.CreateWithCorridors(catalog);

        await fixture.SeedOrderAsync("AGV-A", "ORD_A", [], status: "Completed");
        await fixture.SeedReservationAsync(
            "AGV-A",
            "ORD_A",
            corridorResource,
            ReservationStatus.Reserved,
            Start,
            Start.AddSeconds(30),
            kind: TrafficResourceKind.NARROW_CORRIDOR,
            mapVersionId: mapVersion);

        var swept = await fixture.Engine.SweepExpiredAsync(Start.AddHours(1), CancellationToken.None);

        Assert.Equal(1, swept);
        var row = Assert.Single(await fixture.ReadReservationsAsync(), item => item.ResourceId == corridorResource);
        Assert.Equal((short)ReservationStatus.Released, row.Status);
    }

    [Fact]
    public async Task SweepExpiredAsync_CorridorKeptForActiveOrder()
    {
        var mapVersion = TrafficFixtures.MapVersionId;
        var edgeResource = Guid.NewGuid();
        var corridorResource = Guid.NewGuid();
        var catalog = new NarrowCorridorCatalog();
        catalog.Register(mapVersion, TrafficFixtures.Profile, "CORRIDOR:wa104", corridorResource, [edgeResource]);
        using var fixture = Fixture.CreateWithCorridors(catalog);

        await fixture.SeedOrderAsync("AGV-A", "ORD_A", [], status: "Executing");
        await fixture.SeedReservationAsync(
            "AGV-A",
            "ORD_A",
            corridorResource,
            ReservationStatus.Occupied,
            Start,
            Start.AddSeconds(30),
            kind: TrafficResourceKind.NARROW_CORRIDOR,
            mapVersionId: mapVersion);

        var swept = await fixture.Engine.SweepExpiredAsync(Start.AddHours(1), CancellationToken.None);

        Assert.Equal(0, swept);
        var row = Assert.Single(await fixture.ReadReservationsAsync(), item => item.ResourceId == corridorResource);
        Assert.Equal((short)ReservationStatus.Occupied, row.Status);
    }

    /// <summary>
    /// Подмена ошибки сервера при вставке окон: <c>40P01</c> для проверки повторов
    /// и <c>23P01</c> для проверки прежнего поведения на конфликте расписания.
    /// </summary>
    private sealed class ReservationConflictInjector : DbCommandInterceptor
    {
        private readonly string _sqlState;
        private int _remaining;

        public ReservationConflictInjector(
            int failures,
            string sqlState = ReservationConflictDetector.DeadlockDetectedSqlState)
        {
            _remaining = failures;
            _sqlState = sqlState;
        }

        public int InsertAttempts { get; private set; }

        public int InjectedConflicts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            FailIfNeeded(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            FailIfNeeded(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void FailIfNeeded(DbCommand command)
        {
            // Отбор именно вставки окон: история пишется в vrt_ReservationHistory,
            // а чтение владельца после отката - запрос SELECT.
            if (!command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                || !command.CommandText.Contains("vrt_Reservation\"", StringComparison.Ordinal))
            {
                return;
            }

            InsertAttempts++;

            if (_remaining <= 0)
            {
                return;
            }

            _remaining--;
            InjectedConflicts++;

            throw new PostgresException("deadlock detected", "ERROR", "ERROR", _sqlState);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(
            SqliteContextFactory factory,
            ReservationEngine engine,
            RecordingLogger<ReservationEngine> logger,
            TestTimeProvider time)
        {
            Factory = factory;
            Engine = engine;
            Logger = logger;
            Time = time;
        }

        public SqliteContextFactory Factory { get; }

        public ReservationEngine Engine { get; }

        public RecordingLogger<ReservationEngine> Logger { get; }

        public TestTimeProvider Time { get; }

        public static Fixture Create(
            Action<ReservationOptions>? configure = null,
            params IInterceptor[] interceptors)
        {
            return CreateCore(configure, null, null, interceptors);
        }

        public static Fixture CreateWithCorridors(
            INarrowCorridorCatalog catalog,
            Action<RoutePlannerOptions>? configureTraffic = null)
        {
            return CreateCore(null, catalog, configureTraffic, []);
        }

        private static Fixture CreateCore(
            Action<ReservationOptions>? configure,
            INarrowCorridorCatalog? corridors,
            Action<RoutePlannerOptions>? configureTraffic,
            params IInterceptor[] interceptors)
        {
            var factory = SqliteContextFactory.Create(interceptors);
            var options = new ReservationOptions();
            configure?.Invoke(options);
            var routing = TrafficFixtures.Options();
            configureTraffic?.Invoke(routing);

            var logger = new RecordingLogger<ReservationEngine>();
            var time = new TestTimeProvider(Start);
            var engine = new ReservationEngine(
                factory,
                Options.Create(options),
                time,
                logger,
                new FixedOptions<TrafficOptions>(routing.Traffic),
                corridors);

            return new Fixture(factory, engine, logger, time);
        }

        /// <summary>
        /// Заводит заказ робота и ресурсы-узлы: узел плана <c>N1..Nn</c> связан с ресурсом.
        /// </summary>
        public async Task SeedOrderAsync(
            string robotId,
            string orderId,
            IReadOnlyList<Guid> resources,
            string status = "ASSIGNED")
        {
            await using var context = Factory.CreateDbContext();

            // Таблицы склада исключены из миграций EF, поэтому EnsureCreated их не создает.
            await context.Database.ExecuteSqlRawAsync(
                """CREATE TABLE IF NOT EXISTS "Nodes" ("Id" TEXT NOT NULL PRIMARY KEY, "NodeId" TEXT NOT NULL);""");

            context.RobotOrders.Add(new RobotOrderRecord
            {
                OrderId = orderId,
                AgvSerialNumber = robotId,
                OrderUpdateId = 1,
                Status = status,
                ReleasedNodeCount = 0,
                CreatedAt = Start,
            });

            for (var index = 0; index < resources.Count; index++)
            {
                var nodeCode = $"N{index + 1}";
                var nodeId = Guid.NewGuid();

                await context.Database.ExecuteSqlRawAsync(
                    """INSERT INTO "Nodes" ("Id", "NodeId") VALUES ({0}, {1});""",
                    nodeId,
                    nodeCode);

                context.TrafficResourceNodes.Add(new TrafficResourceNodeRecord
                {
                    TrafficResourceId = resources[index],
                    NodeId = nodeId,
                    AgvProfile = "test",
                });

                context.RobotOrderNodes.Add(new RobotOrderNodeRecord
                {
                    OrderId = orderId,
                    SequenceId = index + 1,
                    NodeId = nodeCode,
                    Released = true,
                    Reached = false,
                    ActionCount = 0,
                });
            }

            await context.SaveChangesAsync();
        }

        /// <summary>
        /// Заводит заказ с планом из последовательных ребер: таблица <c>Edges</c> и связи
        /// ресурсов с ребрами, без узловых ресурсов.
        /// </summary>
        public async Task SeedEdgeOrderAsync(
            string robotId,
            string orderId,
            IReadOnlyList<(Guid ResourceId, Guid EdgeId, string EdgeCode, int Sequence)> edges,
            string status = "ASSIGNED")
        {
            await using var context = Factory.CreateDbContext();

            // Таблица склада исключена из миграций EF, поэтому EnsureCreated ее не создает.
            await context.Database.ExecuteSqlRawAsync(
                """CREATE TABLE IF NOT EXISTS "Nodes" ("Id" TEXT NOT NULL PRIMARY KEY, "NodeId" TEXT NOT NULL);""");
            await context.Database.ExecuteSqlRawAsync(
                """CREATE TABLE IF NOT EXISTS "Edges" ("Id" TEXT NOT NULL PRIMARY KEY, "EdgeId" TEXT NOT NULL);""");

            var planEdges = string.Join(",", edges.Select(edge =>
                $$"""{"edgeId":"{{edge.EdgeCode}}","sequenceId":{{edge.Sequence}}}"""));

            context.RobotOrders.Add(new RobotOrderRecord
            {
                OrderId = orderId,
                AgvSerialNumber = robotId,
                OrderUpdateId = 1,
                Status = status,
                ReleasedNodeCount = 0,
                CreatedAt = Start,
                PlanJson = $$"""{"edges":[{{planEdges}}]}""",
            });

            foreach (var edge in edges)
            {
                await context.Database.ExecuteSqlRawAsync(
                    """INSERT INTO "Edges" ("Id", "EdgeId") VALUES ({0}, {1});""",
                    edge.EdgeId,
                    edge.EdgeCode);

                context.TrafficResourceEdges.Add(new TrafficResourceEdgeRecord
                {
                    TrafficResourceId = edge.ResourceId,
                    EdgeId = edge.EdgeId,
                    Direction = "Forward",
                    Sequence = edge.Sequence,
                    AgvProfile = "test",
                });
            }

            await context.SaveChangesAsync();
        }

        public async Task SeedReservationAsync(
            string robotId,
            string orderId,
            Guid resourceId,
            ReservationStatus status,
            DateTimeOffset start,
            DateTimeOffset end,
            DateTimeOffset? updatedAt = null,
            TrafficResourceKind kind = TrafficResourceKind.EXCLUSIVE,
            short? direction = null,
            Guid? mapVersionId = null)
        {
            await using var context = Factory.CreateDbContext();

            context.Reservations.Add(new ReservationRecord
            {
                Id = Guid.NewGuid(),
                RobotId = robotId,
                OrderId = orderId,
                MapVersionId = mapVersionId ?? Guid.Empty,
                ResourceId = resourceId,
                StartTime = start,
                EndTime = end,
                Direction = direction,
                Kind = (short)kind,
                Status = (short)status,
                CreatedAt = updatedAt ?? Start,
                UpdatedAt = updatedAt ?? Start,
            });

            await context.SaveChangesAsync();
        }

        /// <summary>Строка матрицы конфликтов: пары ресурсов, которые мешают друг другу.</summary>
        public async Task SeedConflictAsync(Guid first, Guid second, TrafficConflictKind kind)
        {
            await using var context = Factory.CreateDbContext();

            context.TrafficConflicts.Add(new TrafficConflictRecord
            {
                Id = Guid.NewGuid(),
                FirstResourceId = first,
                SecondResourceId = second,
                Kind = (short)kind,
                CreatedAt = Start,
            });

            await context.SaveChangesAsync();
        }

        public async Task<List<ReservationRecord>> ReadReservationsAsync()
        {
            await using var context = Factory.CreateDbContext();
            return await context.Reservations.AsNoTracking().ToListAsync();
        }

        public async Task<List<ReservationHistoryRecord>> ReadHistoryAsync()
        {
            await using var context = Factory.CreateDbContext();
            return await context.ReservationHistory.AsNoTracking().ToListAsync();
        }

        public void Dispose() => Factory.Dispose();
    }
}
