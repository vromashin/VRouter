using System.Collections.Concurrent;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Снимок метрик трафика за окно наблюдения.
/// </summary>
/// <param name="Reserved">Сколько раз резерв выдан.</param>
/// <param name="Refused">Сколько раз резерв не выдан.</param>
/// <param name="RefusedBlocked">Отказы по занятому ресурсу.</param>
/// <param name="RefusedQueue">Отказы по очереди направления.</param>
/// <param name="RefusedNoResource">Отказы без свободного ресурса в плане.</param>
/// <param name="Waits">Сколько ожиданий закончилось выдачей резерва.</param>
/// <param name="MaxWaitSeconds">Наибольшее ожидание за окно, секунды.</param>
/// <param name="StarvedWaits">Ожидания не короче <c>Routing:Traffic:MaxWaitSeconds</c>.</param>
/// <param name="Deadlocks">Сколько взаимных блокировок разобрано провалом заказа.</param>
/// <param name="DeadlockEscalated">Сколько блокировок передано оператору.</param>
/// <param name="OfflineReleased">Сколько раз резервы сняты сторожем офлайна.</param>
/// <param name="OfflineAlarmed">Сколько раз сторож офлайна выдал тревогу.</param>
public sealed record TrafficMetricsSnapshot(
    long Reserved,
    long Refused,
    long RefusedBlocked,
    long RefusedQueue,
    long RefusedNoResource,
    long Waits,
    double MaxWaitSeconds,
    long StarvedWaits,
    long Deadlocks,
    long DeadlockEscalated,
    long OfflineReleased,
    long OfflineAlarmed)
{
    /// <summary>Пустой снимок: за окно событий не было.</summary>
    public static TrafficMetricsSnapshot Empty { get; } =
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>Есть ли что показывать оператору.</summary>
    public bool HasActivity => Reserved + Refused + Waits + Deadlocks + DeadlockEscalated
        + OfflineReleased + OfflineAlarmed > 0;
}

/// <summary>
/// Метрики трафика в памяти процесса: отказы резервов, ожидания, взаимные блокировки и работа
/// сторожа офлайна.
///
/// Нужны для пункта 6 спеки этапа 6: без них нельзя сказать, соблюдается ли предел ожидания
/// <c>Routing:Traffic:MaxWaitSeconds</c> и сколько раз роботу отказано в проезде. Метрики
/// живут в памяти Workers: рестарт обнуляет окно, история остается в журнале и телеметрии.
/// </summary>
public sealed class TrafficMetrics
{
    private readonly ConcurrentDictionary<string, long> _counters = new(StringComparer.Ordinal);

    /// <summary>Наибольшее ожидание за окно: обновляется по одному значению за раз.</summary>
    private double _maxWaitSeconds;

    /// <summary>Отмечает отказ в резерве с кодом причины.</summary>
    /// <param name="reasonCode">Код из <see cref="TrafficReservationResult"/>.</param>
    public void Refused(string? reasonCode)
    {
        Increment("refused");

        switch (reasonCode)
        {
            case TrafficReservationResult.ReasonBlocked:
                Increment("refused-blocked");
                break;
            case TrafficReservationResult.ReasonDirectionQueue:
                Increment("refused-queue");
                break;
            case TrafficReservationResult.ReasonNoResource:
                Increment("refused-no-resource");
                break;
        }
    }

    /// <summary>Отмечает выданный резерв.</summary>
    public void Reserved() => Increment("reserved");

    /// <summary>Отмечает закрытое ожидание: сколько робот стоял в очереди до выдачи.</summary>
    /// <param name="waitSeconds">Сколько секунд заняло ожидание.</param>
    /// <param name="starved">Превышен ли предел <c>MaxWaitSeconds</c>.</param>
    public void WaitFinished(double waitSeconds, bool starved)
    {
        Increment("waits");

        if (starved)
        {
            Increment("starved");
        }

        if (waitSeconds <= 0)
        {
            return;
        }

        lock (_counters)
        {
            if (waitSeconds > _maxWaitSeconds)
            {
                _maxWaitSeconds = waitSeconds;
            }
        }
    }

    /// <summary>Отмечает разобранную взаимную блокировку.</summary>
    /// <param name="escalated">Передана ли она оператору вместо автоматического разбора.</param>
    public void Deadlock(bool escalated)
    {
        Increment(escalated ? "deadlock-escalated" : "deadlock");
    }

    /// <summary>Отмечает снятие резервов сторожем офлайна.</summary>
    /// <param name="alarm">Была ли перед этим только тревога без снятия.</param>
    public void Offline(bool alarm) => Increment(alarm ? "offline-alarm" : "offline-release");

    /// <summary>
    /// Забирает накопленные значения и обнуляет окно: следующий снимок считается заново.
    /// </summary>
    /// <returns>Значения за прошедшее окно.</returns>
    public TrafficMetricsSnapshot Collect()
    {
        lock (_counters)
        {
            var snapshot = new TrafficMetricsSnapshot(
                Take("reserved"),
                Take("refused"),
                Take("refused-blocked"),
                Take("refused-queue"),
                Take("refused-no-resource"),
                Take("waits"),
                _maxWaitSeconds,
                Take("starved"),
                Take("deadlock"),
                Take("deadlock-escalated"),
                Take("offline-release"),
                Take("offline-alarm"));

            _maxWaitSeconds = 0;
            return snapshot;
        }
    }

    /// <summary>Увеличивает счетчик на единицу.</summary>
    /// <param name="name">Имя счетчика.</param>
    private void Increment(string name) =>
        _counters.AddOrUpdate(name, 1, (_, value) => value + 1);

    /// <summary>Забирает значение счетчика и удаляет его.</summary>
    /// <param name="name">Имя счетчика.</param>
    /// <returns>Накопленное значение либо 0.</returns>
    private long Take(string name) =>
        _counters.TryRemove(name, out var value) ? value : 0;
}
