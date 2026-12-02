using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;
using VR.RoutePlanner.Tests.Integration.Support;
using Xunit;

namespace VR.RoutePlanner.Tests.Integration.Persistence;

/// <summary>
/// Таблица <c>vrt_RouteSegment</c> этапа 4 на реальной базе <c>rms</c>: миграция создает таблицу
/// и индексы, повторная вставка с тем же ключом идемпотентности отклоняется базой (23505),
/// а хранилище в этом случае возвращает уже созданный участок.
/// Без переменной окружения <c>VRP_RMS_CONNECTION</c> тесты пропускаются.
/// </summary>
[Collection(VrtWriteCollection.Name)]
public sealed class RouteSegmentMigrationTests
{
    private const string OrderId = "ORD_SEG_TEST";

    [SkippableFact]
    public async Task Migrate_CreatesTableWithIndexes()
    {
        var options = TestDatabase.BuildOptions(TestDatabase.RequireConnection());
        await using var context = new RoutePlannerDbContext(options);
        await MigrateAsync(context);

        var indexes = await context.Database
            .SqlQuery<string>(
                $"""
                 SELECT indexname AS "Value" FROM pg_indexes
                 WHERE schemaname = 'public' AND tablename = 'vrt_RouteSegment'
                 """)
            .ToListAsync();

        Assert.Contains("UQ_vrt_RouteSegment_IdempotencyKey", indexes);
        Assert.Contains("IX_vrt_RouteSegment_Robot_Status", indexes);
        Assert.Contains("IX_vrt_RouteSegment_Order_Sequence", indexes);
    }

    [SkippableFact]
    public async Task DuplicateIdempotencyKey_IsRejectedByDatabase()
    {
        var options = TestDatabase.BuildOptions(TestDatabase.RequireConnection());
        await using var context = new RoutePlannerDbContext(options);
        await MigrateAsync(context);

        var key = $"test:{Guid.NewGuid():N}";
        var segment = RouteSegmentEntry.Planned(
            Guid.NewGuid(),
            OrderId,
            "98001",
            1,
            0,
            8,
            key,
            DateTimeOffset.UtcNow);

        try
        {
            await InsertAsync(context, segment);

            // Второй INSERT с тем же ключом: ограничение БД не дает создать второй участок.
            var duplicate = segment with { Id = Guid.NewGuid() };
            var error = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(context, duplicate));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);

            // Хранилище идемпотентно: повторная выдача возвращает существующий участок без ошибки.
            var repository = new RouteSegmentRepository(new TestDbContextFactory(options));
            var existing = await repository.AddAsync(duplicate, CancellationToken.None);

            Assert.NotNull(existing);
            Assert.Equal(segment.Id, existing.Id);
            Assert.Equal(key, existing.IdempotencyKey);
        }
        finally
        {
            await context.Database.ExecuteSqlAsync(
                $"""DELETE FROM public."vrt_RouteSegment" WHERE "IdempotencyKey" = {key}""");
        }
    }

    private static Task MigrateAsync(RoutePlannerDbContext context) =>
        MigrationRunner.MigrateAsync(
            context,
            MigrationRunner.HistoryTable,
            MigrationRunner.LockKey,
            NullLogger.Instance,
            CancellationToken.None);

    /// <summary>Прямая вставка строки: так проверяется ограничение базы, а не код хранилища.</summary>
    private static Task<int> InsertAsync(RoutePlannerDbContext context, RouteSegmentEntry segment) =>
        context.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO public."vrt_RouteSegment" (
                 "Id", "OrderId", "RobotId", "Sequence", "FirstNodeSequenceId", "LastNodeSequenceId",
                 "Status", "IdempotencyKey", "PlannedAt", "StartedAt", "CompletedAt", "CreatedAt", "UpdatedAt")
             VALUES (
                 {segment.Id}, {segment.OrderId}, {segment.RobotId}, {segment.Sequence},
                 {segment.FirstNodeSequenceId}, {segment.LastNodeSequenceId}, {(short)segment.Status},
                 {segment.IdempotencyKey}, {segment.PlannedAt}, {segment.StartedAt},
                 {segment.CompletedAt}, {segment.CreatedAt}, {segment.UpdatedAt})
             """);
}
