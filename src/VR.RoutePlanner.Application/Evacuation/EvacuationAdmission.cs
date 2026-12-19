using VR.RoutePlanner.Application.Robots;

namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Допуск робота к автоматической эвакуации: только свободный онлайн-робот без груза,
/// активного заказа и карантина, со свежим снимком состояния.
/// </summary>
/// <param name="Admitted">Робот допущен.</param>
/// <param name="Reason">Код отказа из <see cref="EvacuationReasonCodes"/>.</param>
public sealed record EvacuationAdmissionDecision(bool Admitted, string? Reason = null)
{
    /// <summary>Допуск получен.</summary>
    public static EvacuationAdmissionDecision Allow() => new(true);

    /// <summary>Отказ с кодом причины.</summary>
    public static EvacuationAdmissionDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// Чистые правила допуска кандидата к эвакуации.
/// </summary>
public static class EvacuationAdmission
{
    /// <summary>Проверяет кандидата.</summary>
    /// <param name="snapshot">Последний снимок состояния либо <c>null</c>.</param>
    /// <param name="hasActiveOrder">У робота есть активный заказ в базе.</param>
    /// <param name="hasLoad">На роботе груз.</param>
    /// <param name="quarantined">Робот на карантине после провала.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="stateFresh">Максимальный возраст снимка.</param>
    /// <param name="loadKnown">Признак груза достоверно известен; при <c>false</c> отказ (fail closed).</param>
    /// <param name="hasPendingTask">У робота есть неопубликованная задача в очереди.</param>
    /// <param name="safetyViolation">Есть ошибка безопасности либо <c>fieldViolation</c> либо признак неизвестен.</param>
    /// <param name="hasKnownPosition">Известны карта, узел и положение робота.</param>
    /// <param name="ignoreSnapshotOrderId">
    /// Не считать <c>snapshot.OrderId</c> активным заказом: заказ только что провален в базе,
    /// а прежний номер в <c>state</c> для публикации нового заказа норма (VDA перекрывает заказ).
    /// </param>
    /// <returns>Решение допуска.</returns>
    public static EvacuationAdmissionDecision Evaluate(
        RobotSnapshot? snapshot,
        bool hasActiveOrder,
        bool hasLoad,
        bool quarantined,
        DateTimeOffset now,
        TimeSpan stateFresh,
        bool loadKnown = true,
        bool hasPendingTask = false,
        bool safetyViolation = false,
        bool hasKnownPosition = true,
        bool ignoreSnapshotOrderId = false,
        bool allowStaleStopped = false)
    {
        if (snapshot is null)
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotOffline);
        }

        if (!string.Equals(snapshot.ConnectionState, "ONLINE", StringComparison.OrdinalIgnoreCase))
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotOffline);
        }

        // Стоящий робот без новых state не должен считаться офлайн только по возрасту снимка:
        // контроллеры и симулятор публикуют state по изменениям, а не как heartbeat. Если же
        // снимок устарел, а робот числится движущимся, его положение неизвестно.
        if (now - snapshot.ReceivedAt > stateFresh && (!allowStaleStopped || snapshot.Driving))
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotOffline);
        }

        if (quarantined)
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotQuarantined);
        }

        if (!loadKnown)
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.LoadUnknown);
        }

        if (hasLoad)
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotHasLoad);
        }

        if (safetyViolation)
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotSafetyViolation);
        }

        if (!hasKnownPosition
            || string.IsNullOrWhiteSpace(snapshot.MapId)
            || string.IsNullOrWhiteSpace(snapshot.LastNodeId))
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.PositionUnknown);
        }

        if (hasActiveOrder || (!ignoreSnapshotOrderId && !string.IsNullOrWhiteSpace(snapshot.OrderId)))
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotHasOrder);
        }

        if (hasPendingTask
            || snapshot.Driving
            || snapshot.Errors.Count > 0
            || (snapshot.ActionStates?.Any(action =>
                string.Equals(action.ActionStatus, "PENDING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.ActionStatus, "WAITING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.ActionStatus, "INITIALIZING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.ActionStatus, "RUNNING", StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return EvacuationAdmissionDecision.Deny(EvacuationReasonCodes.RobotBusy);
        }

        return EvacuationAdmissionDecision.Allow();
    }
}
