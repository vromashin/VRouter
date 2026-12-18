using VR.RoutePlanner.Infrastructure.Migrations;
using VR.RoutePlanner.Infrastructure.Persistence;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Migrations;

/// <summary>
/// Этап 6, эвакуация: SQL идемпотентен, таблица инцидентов и индексы создаются
/// с <c>IF NOT EXISTS</c>, откат не удаляет непустую таблицу. Поведение на
/// PostgreSQL проверяет интеграционный тест <c>EvacuationMigrationTests</c>.
/// </summary>
public sealed class Stage6EvacuationMigrationTests
{
    [Fact]
    public void UpSql_CreatesTableAndIndexesIdempotently()
    {
        var sql = string.Join("\n", Stage6_Evacuation.UpSql);

        Assert.Contains("CREATE TABLE IF NOT EXISTS public.\"vrt_EvacuationIncident\"", sql, StringComparison.Ordinal);
        Assert.Contains("UQ_vrt_EvacuationIncident_Key", sql, StringComparison.Ordinal);
        Assert.Contains("IX_vrt_EvacuationIncident_Robot", sql, StringComparison.Ordinal);
        Assert.Contains("IX_vrt_EvacuationIncident_Map", sql, StringComparison.Ordinal);
        Assert.Contains("\"IncidentKey\" character varying(128) NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("\"Attempts\" integer NOT NULL DEFAULT 0", sql, StringComparison.Ordinal);
        Assert.Contains("\"PauseUntil\" timestamp with time zone NULL", sql, StringComparison.Ordinal);
        Assert.Contains("\"TargetBannedUntil\" timestamp with time zone NULL", sql, StringComparison.Ordinal);
        Assert.Contains("\"OperatorResolution\" character varying(256) NULL", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void DownSql_KeepsNonEmptyTable()
    {
        var sql = string.Join("\n", Stage6_Evacuation.DownSql);

        Assert.DoesNotContain("DELETE FROM", sql, StringComparison.OrdinalIgnoreCase);
        var guard = sql.IndexOf("IF has_rows THEN", StringComparison.Ordinal);
        var drop = sql.IndexOf("DROP TABLE public.\"vrt_EvacuationIncident\"", StringComparison.Ordinal);
        Assert.True(guard >= 0, "в откате нет проверки на строки инцидентов");
        Assert.True(drop > guard, "таблица удаляется раньше проверки на строки");
        Assert.Contains("RETURN", sql, StringComparison.Ordinal);
        Assert.Contains("RAISE NOTICE", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void MigrationConstants_MatchStage6Naming()
    {
        Assert.Equal("20261217120000_Stage6_Evacuation", Stage6_Evacuation.MigrationId);
        Assert.Equal(new[] { "vrt_EvacuationIncident" }, Stage6_Evacuation.Tables);
    }
}
