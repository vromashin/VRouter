using VR.RoutePlanner.Application.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Эксклюзивная работа с роботом: диспетчер задач и планировщик автопереездов берут одну
/// блокировку на серийный номер. Без нее на стенде робот получал два заказа сразу:
/// переезд получал <c>NO_ACCEPT</c>, а плечо задачи приклеивалось к чужому заказу.
/// </summary>
public sealed class RobotOperationLockTests
{
    private const string Serial = "98001";
    private const string OtherSerial = "98002";

    [Fact]
    public async Task TwoComponents_OneOrderAtATime_SecondCreatesAfterRelease()
    {
        var robotLock = new RobotOperationLock();
        var orders = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Компонент 1 (диспетчер задач) держит блокировку, пока не создаст свой заказ.
        var dispatcher = await robotLock.TryEnterAsync(Serial, TimeSpan.FromSeconds(1), cts.Token);
        Assert.NotNull(dispatcher);
        orders.Add("TSK:T-1");

        // Компонент 2 (планировщик автопереездов) ждет: пока робот занят, заказ не создается.
        var relocation = robotLock.TryEnterAsync(Serial, TimeSpan.FromSeconds(5), cts.Token);
        Assert.False(relocation.IsCompleted);
        Assert.Single(orders);

        await dispatcher!.DisposeAsync();

        var held = await relocation;
        Assert.NotNull(held);
        Assert.Single(orders);

        // Освободился — переезд создает свой заказ: в хранилище ровно по одному заказу от компонента.
        orders.Add("VDA:98001:relocation");
        await held!.DisposeAsync();

        Assert.Equal(2, orders.Count);
    }

    [Fact]
    public async Task TryEnter_OccupiedRobot_ReturnsNullAfterWait()
    {
        var robotLock = new RobotOperationLock();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var held = await robotLock.TryEnterAsync(Serial, TimeSpan.FromSeconds(1), cts.Token);
        Assert.NotNull(held);

        var second = await robotLock.TryEnterAsync(Serial, TimeSpan.FromMilliseconds(50), cts.Token);
        Assert.Null(second);

        // Занятая попытка не сломала блокировку: после освобождения робот снова доступен.
        await held!.DisposeAsync();
        var third = await robotLock.TryEnterAsync(Serial, TimeSpan.FromSeconds(1), cts.Token);
        Assert.NotNull(third);
        await third!.DisposeAsync();
    }

    [Fact]
    public async Task TryEnter_OtherRobot_DoesNotWait()
    {
        var robotLock = new RobotOperationLock();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var first = await robotLock.TryEnterAsync(Serial, TimeSpan.FromSeconds(1), cts.Token);
        var other = await robotLock.TryEnterAsync(OtherSerial, TimeSpan.FromMilliseconds(1), cts.Token);

        Assert.NotNull(first);
        Assert.NotNull(other);

        await first!.DisposeAsync();
        await other!.DisposeAsync();
    }

    [Fact]
    public async Task ZeroWait_OccupiedRobot_ReturnsNullImmediately()
    {
        var robotLock = new RobotOperationLock();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var held = await robotLock.TryEnterAsync(Serial, TimeSpan.FromSeconds(1), cts.Token);
        Assert.NotNull(held);

        Assert.Null(await robotLock.TryEnterAsync(Serial, TimeSpan.Zero, cts.Token));
        await held!.DisposeAsync();
    }
}
