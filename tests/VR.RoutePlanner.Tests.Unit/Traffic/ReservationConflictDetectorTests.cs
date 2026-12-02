using Microsoft.EntityFrameworkCore;
using Npgsql;
using VR.RoutePlanner.Infrastructure.Traffic;

namespace VR.RoutePlanner.Tests.Unit.Traffic;

/// <summary>
/// Распознавание конфликта резервов по коду ошибки PostgreSQL: только <c>23P01</c>.
/// </summary>
public sealed class ReservationConflictDetectorTests
{
    [Fact]
    public void IsScheduleConflict_TrueForExclusionViolation()
    {
        var exception = new DbUpdateException(
            "INSERT INTO vrt_Reservation",
            new PostgresException(
                "conflicting key value violates exclusion constraint",
                "ERROR",
                "ERROR",
                ReservationConflictDetector.ExclusionViolationSqlState));

        Assert.True(ReservationConflictDetector.IsScheduleConflict(exception));
    }

    [Fact]
    public void IsScheduleConflict_FalseForUniqueViolation()
    {
        var exception = new DbUpdateException(
            "INSERT INTO vrt_Reservation",
            new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505"));

        Assert.False(ReservationConflictDetector.IsScheduleConflict(exception));
    }

    [Fact]
    public void IsScheduleConflict_FalseForOtherExceptions()
    {
        Assert.False(ReservationConflictDetector.IsScheduleConflict(null));
        Assert.False(ReservationConflictDetector.IsScheduleConflict(new InvalidOperationException("нет связи")));
    }
}
