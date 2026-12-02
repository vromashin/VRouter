using VR.RoutePlanner.Infrastructure.Migrations;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Migrations;

/// <summary>
/// Этап 6, шаг 2: ограничение <c>EX_vrt_Reservation_Resource_Time</c> становится частичным
/// и действует только на эксклюзивные строки, иначе встречные и параллельные резервы
/// блокировались бы правилом БД. Поведение на PostgreSQL - в интеграционном тесте
/// <c>ReservationKindMigrationTests</c>.
/// </summary>
public sealed class Stage6ReservationKindsMigrationTests
{
    [Fact]
    public void UpSql_AddsKindColumnWithExclusiveDefault()
    {
        var sql = string.Join("\n", Stage6_ReservationKinds.UpSql);

        Assert.Contains("\"Kind\" smallint NOT NULL DEFAULT 1", sql, StringComparison.Ordinal);
        Assert.Contains("IF NOT EXISTS", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void UpSql_MakesExclusionConstraintPartial()
    {
        var sql = string.Join("\n", Stage6_ReservationKinds.UpSql);

        // Частичное ограничение: эксклюзивные строки (Kind = 1) в статусах RESERVED/OCCUPIED.
        Assert.Contains("""WHERE ("Status" IN (1, 2) AND "Kind" = 1)""", sql, StringComparison.Ordinal);
        Assert.Contains(
            $"DROP CONSTRAINT \"{Stage6_ReservationKinds.ExclusionConstraint}\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UpSql_CreatesResourceKindIndex()
    {
        var sql = string.Join("\n", Stage6_ReservationKinds.UpSql);

        Assert.Contains(
            $"CREATE INDEX IF NOT EXISTS \"{Stage6_ReservationKinds.ResourceKindIndex}\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DownSql_KeepsReservationRows()
    {
        var sql = string.Join("\n", Stage6_ReservationKinds.DownSql);

        Assert.DoesNotContain("DELETE FROM", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RAISE NOTICE", sql, StringComparison.Ordinal);
        Assert.Contains("EXCEPTION WHEN exclusion_violation", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void DownSql_DropsKindColumnOnlyForEmptyTable()
    {
        var sql = string.Join("\n", Stage6_ReservationKinds.DownSql);
        var guard = sql.IndexOf("IF has_rows THEN", StringComparison.Ordinal);
        var drop = sql.IndexOf("DROP COLUMN IF EXISTS", StringComparison.Ordinal);

        Assert.True(guard >= 0, "в откате нет проверки на строки vrt_Reservation");
        Assert.True(drop > guard, "колонка Kind удаляется раньше проверки на строки");
        Assert.Contains("\"Kind\"", sql, StringComparison.Ordinal);
    }
}
