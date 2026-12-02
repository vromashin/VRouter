using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VR.RoutePlanner.Infrastructure.Telemetry;

namespace VR.RoutePlanner.Tests.Integration.Support;

/// <summary>
/// Доступ к базе телеметрии <c>vrp_telemetry</c>. Строка подключения берется из переменной
/// <c>VRP_TELEMETRY_CONNECTION</c>, а если ее нет - из стендовой строки <c>VRP_RMS_CONNECTION</c>
/// с заменой базы на <c>vrp_telemetry</c>: сервер и учетные данные те же.
/// </summary>
internal static class TelemetryTestDatabase
{
    /// <summary>Имя переменной окружения со строкой подключения к базе телеметрии.</summary>
    public const string ConnectionVariable = "VRP_TELEMETRY_CONNECTION";

    /// <summary>Имя базы телеметрии.</summary>
    public const string DatabaseName = "vrp_telemetry";

    /// <summary>
    /// Строка подключения к <c>vrp_telemetry</c> либо пропуск теста, если стенд не задан.
    /// </summary>
    /// <returns>Строка подключения к базе телеметрии.</returns>
    public static string RequireConnection()
    {
        var explicitValue = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (!string.IsNullOrWhiteSpace(explicitValue))
        {
            return explicitValue;
        }

        var rms = TestDatabase.ConnectionString;
        if (string.IsNullOrWhiteSpace(rms))
        {
            Skip.If(
                true,
                $"Переменные {ConnectionVariable} и {TestDatabase.ConnectionVariable} не заданы, "
                + $"тест требует базу {DatabaseName}.");
        }

        var builder = new NpgsqlConnectionStringBuilder(rms) { Database = DatabaseName };
        return builder.ConnectionString;
    }

    /// <summary>Создает параметры контекста телеметрии с ее собственной историей миграций.</summary>
    /// <param name="connectionString">Строка подключения к базе телеметрии.</param>
    /// <returns>Параметры контекста.</returns>
    public static DbContextOptions<TelemetryDbContext> BuildOptions(string connectionString)
    {
        return new DbContextOptionsBuilder<TelemetryDbContext>()
            .UseNpgsql(
                connectionString,
                npgsql => npgsql.MigrationsHistoryTable(TelemetryMigrationRunner.HistoryTable))
            .Options;
    }
}
