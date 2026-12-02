using Npgsql;

namespace VR.RoutePlanner.Infrastructure.Traffic;

/// <summary>
/// Распознавание конфликта резервов по коду ошибки PostgreSQL.
/// </summary>
public static class ReservationConflictDetector
{
    /// <summary>Код <c>exclusion_violation</c>: пересечение интервалов одного ресурса.</summary>
    public const string ExclusionViolationSqlState = "23P01";

    /// <summary>Код <c>deadlock_detected</c>: PostgreSQL выбрал транзакцию жертвой взаимной блокировки.</summary>
    public const string DeadlockDetectedSqlState = "40P01";

    /// <summary>Код <c>serialization_failure</c>: транзакцию нужно повторить.</summary>
    public const string SerializationFailureSqlState = "40001";

    /// <summary>
    /// Проверяет, является ли исключение нарушением ограничения
    /// <c>EX_vrt_Reservation_Resource_Time</c>.
    /// </summary>
    /// <param name="exception">Исключение сохранения или его внутренние исключения.</param>
    /// <returns><c>true</c> для <c>PostgresException</c> с кодом <c>23P01</c>.</returns>
    public static bool IsScheduleConflict(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres
                && string.Equals(postgres.SqlState, ExclusionViolationSqlState, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Проверяет, нужно ли повторить транзакцию: взаимная блокировка <c>40P01</c>
    /// или сбой сериализации <c>40001</c>. Оба кода означают, что транзакция прервана
    /// сервером и после отката ее можно выполнить заново.
    /// </summary>
    /// <param name="exception">Исключение сохранения или его внутренние исключения.</param>
    /// <returns><c>true</c> для <c>PostgresException</c> с кодом <c>40P01</c> или <c>40001</c>.</returns>
    public static bool IsRetryableConflict(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres
                && (string.Equals(postgres.SqlState, DeadlockDetectedSqlState, StringComparison.Ordinal)
                    || string.Equals(postgres.SqlState, SerializationFailureSqlState, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
