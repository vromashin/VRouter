using VR.RoutePlanner.Infrastructure.Migrations;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Migrations;

/// <summary>
/// Откат этапа 4: <c>Down</c> миграции <c>vrt_RouteSegment</c> не должен удалять историю участков.
/// Проверяется текст SQL, поведение на PostgreSQL - в интеграционном тесте
/// <c>RouteSegmentMigrationDownTests</c>.
/// </summary>
public sealed class Stage4RouteSegmentMigrationTests
{
    [Fact]
    public void DownSql_DoesNotDropTableUnconditionally()
    {
        var sql = string.Join("\n", Stage4_RouteSegment.DownSql);

        Assert.DoesNotContain("DROP TABLE IF EXISTS", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RAISE EXCEPTION", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void DownSql_DropsTableOnlyWhenEmpty()
    {
        var sql = string.Join("\n", Stage4_RouteSegment.DownSql);

        // Удаление стоит под проверкой на отсутствие строк: сначала EXISTS по таблице, потом DROP.
        var guard = sql.IndexOf("IF EXISTS (SELECT 1 FROM", StringComparison.Ordinal);
        var drop = sql.IndexOf("DROP TABLE", StringComparison.Ordinal);

        Assert.True(guard >= 0, "в откате нет проверки на строки таблицы");
        Assert.True(drop > guard, "DROP TABLE стоит раньше проверки на строки таблицы");
        Assert.Contains("IF to_regclass", sql, StringComparison.Ordinal);
    }
}
