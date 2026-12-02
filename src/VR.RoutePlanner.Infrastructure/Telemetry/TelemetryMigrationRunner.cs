using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Запуск миграций базы <c>vrp_telemetry</c>: свой advisory lock и своя таблица истории
/// <c>public."__EFMigrationsHistory_Telemetry"</c>. История базы <c>rms</c> не читается и не пишется,
/// поэтому телеметрия не пересекается с миграциями сервиса.
/// </summary>
public static class TelemetryMigrationRunner
{
    /// <summary>Имя таблицы истории миграций телеметрии.</summary>
    public const string HistoryTable = "__EFMigrationsHistory_Telemetry";

    /// <summary>Ключ advisory lock, сериализующего миграции телеметрии.</summary>
    public const string LockKey = "telemetry:migrations:routeplanner";

    /// <summary>Возвращает SQL создания таблицы истории миграций, если ее нет.</summary>
    /// <returns>Идемпотентный SQL.</returns>
    public static string CreateHistoryTableSql() => MigrationRunner.CreateHistoryTableSql(HistoryTable);

    /// <summary>
    /// Применяет ожидающие миграции телеметрии под собственным advisory lock.
    /// </summary>
    /// <param name="context">Контекст базы <c>vrp_telemetry</c>.</param>
    /// <param name="logger">Логгер.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Количество примененных миграций.</returns>
    public static async Task<int> ApplyAsync(
        TelemetryDbContext context,
        ILogger logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(logger);

        var applied = 0;
        await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var lockId = MigrationRunner.ComputeLockKey(LockKey);

        try
        {
            await ExecuteAsync(context, "SELECT pg_advisory_lock(@lock_id)", lockId, ct).ConfigureAwait(false);

            try
            {
                await ExecuteAsync(context, CreateHistoryTableSql(), null, ct).ConfigureAwait(false);

                var pending = context.Database.GetPendingMigrations().ToList();
                if (pending.Count == 0)
                {
                    logger.LogInformation("Ожидающих миграций телеметрии нет, схема vrp_telemetry актуальна.");
                    return 0;
                }

                logger.LogInformation(
                    "Применяются миграции телеметрии: {Migrations}.",
                    string.Join(", ", pending));

                await context.Database.MigrateAsync(ct).ConfigureAwait(false);
                applied = pending.Count;
                logger.LogInformation(
                    "Миграции телеметрии применены: {Count} шт., история в {HistoryTable}.",
                    applied,
                    HistoryTable);
            }
            finally
            {
                await ExecuteAsync(context, "SELECT pg_advisory_unlock(@lock_id)", lockId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }

        return applied;
    }

    private static async Task<int> ExecuteAsync(
        TelemetryDbContext context,
        string sql,
        long? lockId,
        CancellationToken ct)
    {
        var connection = context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        if (lockId is not null)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "lock_id";
            parameter.Value = lockId.Value;
            command.Parameters.Add(parameter);
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Идентификатор миграции схемы телеметрии.</summary>
    public const string MigrationId = Migrations.Stage45_Telemetry.MigrationId;
}
