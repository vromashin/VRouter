using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Перевод резервов по пройденному узлу: порядок из плана заказа и запасной вариант по времени.
/// </summary>
public sealed class ReservationProgressTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Resolve_ReleasesPassedNodes_AndOccupiesCurrent()
    {
        var passed = Guid.NewGuid();
        var current = Guid.NewGuid();
        var ahead = Guid.NewGuid();

        var decisions = ReservationProgress.Resolve(
            [
                new ReservationProgressItem(passed, 1, Start, Start.AddSeconds(10)),
                new ReservationProgressItem(current, 2, Start.AddSeconds(10), Start.AddSeconds(20)),
                new ReservationProgressItem(ahead, 3, Start.AddSeconds(20), Start.AddSeconds(30)),
            ],
            lastNodeSequenceId: 2,
            now: Start.AddSeconds(12));

        Assert.Equal(2, decisions.Count);
        Assert.Equal(passed, decisions[0].ReservationId);
        Assert.Equal(ReservationStatus.Released, decisions[0].Status);
        Assert.Equal(current, decisions[1].ReservationId);
        Assert.Equal(ReservationStatus.Occupied, decisions[1].Status);
    }

    [Fact]
    public void Resolve_WhenWholePlanPassed_OccupiesLastReservation()
    {
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();

        var decisions = ReservationProgress.Resolve(
            [
                new ReservationProgressItem(first, 1, Start, Start.AddSeconds(10)),
                new ReservationProgressItem(last, 2, Start.AddSeconds(10), Start.AddSeconds(20)),
            ],
            lastNodeSequenceId: 7,
            now: Start.AddSeconds(30));

        Assert.Equal(ReservationStatus.Released, decisions[0].Status);
        Assert.Equal(ReservationStatus.Occupied, decisions[1].Status);
    }

    [Fact]
    public void Resolve_WithoutOrder_FallsBackToTime()
    {
        var finished = Guid.NewGuid();
        var running = Guid.NewGuid();
        var planned = Guid.NewGuid();

        var decisions = ReservationProgress.Resolve(
            [
                new ReservationProgressItem(finished, null, Start, Start.AddSeconds(10)),
                new ReservationProgressItem(running, null, Start.AddSeconds(10), Start.AddSeconds(40)),
                new ReservationProgressItem(planned, null, Start.AddSeconds(40), Start.AddSeconds(60)),
            ],
            lastNodeSequenceId: 0,
            now: Start.AddSeconds(20));

        Assert.Equal(2, decisions.Count);
        Assert.Equal(ReservationStatus.Released, decisions[0].Status);
        Assert.Equal(running, decisions[1].ReservationId);
        Assert.Equal(ReservationStatus.Occupied, decisions[1].Status);
    }

    [Fact]
    public void Resolve_WithoutItems_ReturnsNothing()
    {
        Assert.Empty(ReservationProgress.Resolve([], lastNodeSequenceId: 1, now: Start));
    }

    [Fact]
    public void Resolve_EdgeRemainsReservedUntilRobotPassesItsSequence()
    {
        var edge = Guid.NewGuid();
        var items = new[] { new ReservationProgressItem(edge, 3, Start, Start.AddSeconds(1), IsEdge: true) };

        var before = ReservationProgress.Resolve(items, lastNodeSequenceId: 3, now: Start.AddDays(1));
        Assert.Empty(before);

        var after = ReservationProgress.Resolve(items, lastNodeSequenceId: 4, now: Start.AddDays(1));
        Assert.Single(after);
        Assert.Equal(ReservationStatus.Released, after[0].Status);
    }

    [Fact]
    public void Resolve_EdgeWithoutPosition_FailClosed_DoesNotRelease()
    {
        var edge = Guid.NewGuid();
        var decisions = ReservationProgress.Resolve(
            [new ReservationProgressItem(edge, null, Start, Start.AddSeconds(1), IsEdge: true)],
            lastNodeSequenceId: 100,
            now: Start.AddDays(1));

        // Позиция ребра в плане не найдена: резерв не освобождается ни по времени, ни по lastNode.
        Assert.Empty(decisions);
    }

    [Fact]
    public void Resolve_KnownPassedEdge_Released_AndNextEdgeNotReleased()
    {
        var passed = Guid.NewGuid();
        var next = Guid.NewGuid();
        var expiredFuture = Guid.NewGuid();
        var items = new[]
        {
            new ReservationProgressItem(passed, 3, Start, Start.AddSeconds(1), IsEdge: true),
            new ReservationProgressItem(next, 5, Start, Start.AddSeconds(1), IsEdge: true),
            new ReservationProgressItem(expiredFuture, 9, Start, Start.AddSeconds(1), IsEdge: true),
        };

        var decisions = ReservationProgress.Resolve(items, lastNodeSequenceId: 4, now: Start.AddDays(1));

        // Пройденное ребро (3 < 4) освобождено, следующее (5 = lastNode + 1) удерживается,
        // просроченное будущее (9 > lastNode + 1) освобождено.
        Assert.Equal(2, decisions.Count);
        Assert.Equal(passed, decisions[0].ReservationId);
        Assert.Equal(ReservationStatus.Released, decisions[0].Status);
        Assert.Equal(expiredFuture, decisions[1].ReservationId);
        Assert.Equal(ReservationStatus.Released, decisions[1].Status);
        Assert.DoesNotContain(decisions, decision => decision.ReservationId == next);
    }

    [Fact]
    public void Resolve_EdgePositionsAreOrderSpecific()
    {
        var sharedResource = Guid.NewGuid();
        var firstOrderEdge = new ReservationProgressItem(sharedResource, 7, Start, Start.AddSeconds(1), IsEdge: true);
        var secondOrderEdge = new ReservationProgressItem(sharedResource, 21, Start, Start.AddSeconds(1), IsEdge: true);

        // Текущее следующее ребро (lastNode + 1) не освобождается по времени: робот мог в него войти.
        Assert.Empty(ReservationProgress.Resolve([firstOrderEdge], lastNodeSequenceId: 6, now: Start.AddDays(1)));
        Assert.Empty(ReservationProgress.Resolve([secondOrderEdge], lastNodeSequenceId: 20, now: Start.AddDays(1)));

        // Пройденное ребро и просроченное будущее дальше следующего освобождаются.
        Assert.Equal(ReservationStatus.Released,
            Assert.Single(ReservationProgress.Resolve([firstOrderEdge], lastNodeSequenceId: 8, now: Start.AddDays(1))).Status);
        Assert.Equal(ReservationStatus.Released,
            Assert.Single(ReservationProgress.Resolve([secondOrderEdge], lastNodeSequenceId: 8, now: Start.AddDays(1))).Status);
        Assert.Empty(ReservationProgress.Resolve([secondOrderEdge], lastNodeSequenceId: 20, now: Start));
    }
}
