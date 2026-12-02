using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Infrastructure.Telemetry;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Telemetry;

/// <summary>
/// Маппинг сущностей телеметрии: имена таблиц и колонок модели совпадают со спекой и с SQL
/// миграции <see cref="Stage45_Telemetry"/>. Миграция принадлежит только
/// <see cref="TelemetryDbContext"/> и не попадает в базу <c>rms</c>.
/// </summary>
public sealed class TelemetryModelMappingTests
{
    private const string OfflineConnection =
        "Host=127.0.0.1;Port=5432;Database=vrp_telemetry;Username=placeholder;Password=placeholder";

    public static TheoryData<Type, string> Entities => new()
    {
        { typeof(TelemetryOrderRecord), "vrt_TelemetryOrder" },
        { typeof(TelemetrySegmentRecord), "vrt_TelemetrySegment" },
        { typeof(TelemetryAlternativeRecord), "vrt_TelemetryAlternative" },
        { typeof(TelemetrySnapshotRecord), "vrt_TelemetrySnapshot" },
        { typeof(TelemetryScenarioRecord), "vrt_TelemetryScenario" },
        { typeof(TelemetryDailyRecord), "vrt_TelemetryDaily" },
    };

    [Theory]
    [MemberData(nameof(Entities))]
    public void Entity_MapsToSpecifiedTable(Type entityType, string tableName)
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(entityType);

        Assert.NotNull(entity);
        Assert.Equal("public", entity.GetSchema());
        Assert.Equal(tableName, entity.GetTableName());
        Assert.NotEmpty(entity.GetProperties());
    }

    [Theory]
    [MemberData(nameof(Entities))]
    public void EntityColumns_MatchMigrationScript(Type entityType, string tableName)
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(entityType);
        var createTable = Stage45_Telemetry.UpSql.Single(statement =>
            statement.Contains($"CREATE TABLE IF NOT EXISTS public.\"{tableName}\"", StringComparison.Ordinal));

        foreach (var property in entity!.GetProperties())
        {
            var column = property.GetColumnName();
            Assert.Contains($"\"{column}\"", createTable, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Entities))]
    public void EntityColumns_AreCoveredByMigrationWithoutExtraColumns(Type entityType, string tableName)
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(entityType);
        var createTable = Stage45_Telemetry.UpSql.Single(statement =>
            statement.Contains($"CREATE TABLE IF NOT EXISTS public.\"{tableName}\"", StringComparison.Ordinal));

        var modelColumns = entity!.GetProperties()
            .Select(property => $"\"{property.GetColumnName()}\"")
            .ToHashSet(StringComparer.Ordinal);

        // Колонки CREATE TABLE: строки вида "Имя" тип ...; имена в кавычках без CONSTRAINT.
        var scriptColumns = createTable
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith('"'))
            .Select(line => line[..(line.IndexOf('"', 1) + 1)])
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(modelColumns.SetEquals(scriptColumns), "колонки модели и SQL миграции расходятся");
    }

    [Fact]
    public void OrderTable_HasIndexesOnOrderRobotCreatedAtAndScenario()
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(typeof(TelemetryOrderRecord))!;
        var indexes = entity.GetIndexes().ToList();

        foreach (var column in new[] { "OrderId", "RobotId", "CreatedAt", "ScenarioId" })
        {
            Assert.Contains(indexes, index => index.Properties.Count == 1
                && index.Properties[0].Name == column
                && index.GetDatabaseName() == $"IX_vrt_TelemetryOrder_{column}");
        }
    }

    [Theory]
    [MemberData(nameof(Entities))]
    public void IndexNames_MatchMigrationScript(Type entityType, string tableName)
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(entityType);
        var names = entity!.GetIndexes().Select(index => index.GetDatabaseName()).ToList();

        Assert.NotEmpty(names);
        foreach (var name in names)
        {
            Assert.True(
                Stage45_Telemetry.UpSql.Any(statement => statement.Contains($"\"{name}\"", StringComparison.Ordinal)),
                $"индекс {name} таблицы {tableName} не найден в SQL миграции");
        }
    }

    [Fact]
    public void Migration_IsKnownToTelemetryContextOnly()
    {
        using var telemetry = CreateContext();
        using var rms = new RoutePlannerDbContext(new DbContextOptionsBuilder<RoutePlannerDbContext>()
            .UseNpgsql(
                "Host=127.0.0.1;Port=5432;Database=rms;Username=placeholder;Password=placeholder",
                npgsql => npgsql.MigrationsHistoryTable(MigrationRunner.HistoryTable))
            .Options);

        Assert.Contains(Stage45_Telemetry.MigrationId, telemetry.Database.GetMigrations(), StringComparer.Ordinal);
        Assert.DoesNotContain(Stage45_Telemetry.MigrationId, rms.Database.GetMigrations(), StringComparer.Ordinal);
    }

    [Fact]
    public void DownScript_DropsOnlyTelemetryTablesAndGuardsData()
    {
        var down = string.Join('\n', Stage45_Telemetry.DownSql);

        foreach (var table in Stage45_Telemetry.Tables)
        {
            Assert.Contains($"DROP TABLE IF EXISTS public.\"{table}\"", down, StringComparison.Ordinal);
        }

        // Откат не падает и не удаляет данные: при строках в таблицах пишется предупреждение.
        Assert.Contains("RAISE NOTICE", down, StringComparison.Ordinal);
        Assert.DoesNotContain("RAISE EXCEPTION", down, StringComparison.Ordinal);

        foreach (var foreign in new[] { "Maps", "Nodes", "Edges", "vrt_Reservation", "vrt_RouteSegment" })
        {
            Assert.DoesNotContain($"public.\"{foreign}\"", down, StringComparison.Ordinal);
        }
    }

    private static TelemetryDbContext CreateContext() => new(
        new DbContextOptionsBuilder<TelemetryDbContext>()
            .UseNpgsql(OfflineConnection)
            .Options);
}
