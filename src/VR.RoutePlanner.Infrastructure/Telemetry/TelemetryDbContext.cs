using VR.RoutePlanner.Application.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace VR.RoutePlanner.Infrastructure.Telemetry;

/// <summary>
/// Контекст базы <c>vrp_telemetry</c>: своя база и своя история миграций
/// <c>public."__EFMigrationsHistory_Telemetry"</c>. Боевая база <c>rms</c> этим контекстом
/// не читается и не меняется, связь с ней только по идентификаторам.
/// </summary>
public sealed class TelemetryDbContext : DbContext
{
    /// <summary>Создает контекст с заданными параметрами подключения.</summary>
    /// <param name="options">Параметры контекста.</param>
    public TelemetryDbContext(DbContextOptions<TelemetryDbContext> options)
        : base(options)
    {
    }

    /// <summary>Заказы с плановыми и фактическими показателями.</summary>
    public DbSet<TelemetryOrderRecord> Orders => Set<TelemetryOrderRecord>();

    /// <summary>Участки заказов.</summary>
    public DbSet<TelemetrySegmentRecord> Segments => Set<TelemetrySegmentRecord>();

    /// <summary>Рассмотренные варианты маршрута.</summary>
    public DbSet<TelemetryAlternativeRecord> Alternatives => Set<TelemetryAlternativeRecord>();

    /// <summary>Снимки состояния склада на расчет маршрута.</summary>
    public DbSet<TelemetrySnapshotRecord> Snapshots => Set<TelemetrySnapshotRecord>();

    /// <summary>Справочник сценариев прогона.</summary>
    public DbSet<TelemetryScenarioRecord> Scenarios => Set<TelemetryScenarioRecord>();

    /// <summary>Агрегаты по дням и сценариям.</summary>
    public DbSet<TelemetryDailyRecord> Daily => Set<TelemetryDailyRecord>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<TelemetryOrderRecord>(builder =>
        {
            builder.ToTable("vrt_TelemetryOrder", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.OrderId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.TaskId).HasMaxLength(64);
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.StartNodeId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.TargetNodeId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.Status).HasMaxLength(16).IsRequired();
            builder.Property(record => record.FailureReason).HasMaxLength(64);
            builder.Property(record => record.AlgorithmVersion).HasMaxLength(32).IsRequired();
            builder.Property(record => record.ParametersHash).HasMaxLength(64).IsRequired();

            // Имена индексов совпадают с миграцией этапа 4.5: их сверяет TelemetryModelMappingTests.
            builder.HasIndex(record => record.OrderId)
                .HasDatabaseName("IX_vrt_TelemetryOrder_OrderId");
            builder.HasIndex(record => record.RobotId)
                .HasDatabaseName("IX_vrt_TelemetryOrder_RobotId");
            builder.HasIndex(record => record.CreatedAt)
                .HasDatabaseName("IX_vrt_TelemetryOrder_CreatedAt");
            builder.HasIndex(record => record.ScenarioId)
                .HasDatabaseName("IX_vrt_TelemetryOrder_ScenarioId");
        });

        modelBuilder.Entity<TelemetrySegmentRecord>(builder =>
        {
            builder.ToTable("vrt_TelemetrySegment", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.OrderId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.Status).HasMaxLength(16).IsRequired();
            builder.Property(record => record.Reason).HasMaxLength(64);

            builder.HasIndex(record => new { record.OrderId, record.Sequence })
                .HasDatabaseName("IX_vrt_TelemetrySegment_Order_Sequence");
            builder.HasIndex(record => record.RobotId)
                .HasDatabaseName("IX_vrt_TelemetrySegment_RobotId");
        });

        modelBuilder.Entity<TelemetryAlternativeRecord>(builder =>
        {
            builder.ToTable("vrt_TelemetryAlternative", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.OrderId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.Rank).HasColumnType("smallint");
            builder.Property(record => record.Reason).HasMaxLength(64);

            builder.HasIndex(record => new { record.OrderId, record.Rank })
                .IsUnique()
                .HasDatabaseName("UQ_vrt_TelemetryAlternative_Order_Rank");
        });

        modelBuilder.Entity<TelemetrySnapshotRecord>(builder =>
        {
            builder.ToTable("vrt_TelemetrySnapshot", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.OrderId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();

            builder.HasIndex(record => new { record.OrderId, record.TakenAt })
                .HasDatabaseName("IX_vrt_TelemetrySnapshot_Order_TakenAt");
            builder.HasIndex(record => record.RobotId)
                .HasDatabaseName("IX_vrt_TelemetrySnapshot_RobotId");
        });

        modelBuilder.Entity<TelemetryScenarioRecord>(builder =>
        {
            builder.ToTable("vrt_TelemetryScenario", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.Name).HasMaxLength(128).IsRequired();
            builder.Property(record => record.MapId).HasMaxLength(128).IsRequired();
            builder.Property(record => record.StartPoses).HasColumnType("jsonb").IsRequired();
            builder.Property(record => record.Parameters).HasColumnType("jsonb").IsRequired();
            builder.Property(record => record.ParametersHash).HasMaxLength(64).IsRequired();
            builder.Property(record => record.AlgorithmVersion).HasMaxLength(32).IsRequired();
            builder.Property(record => record.Notes).HasMaxLength(1024);

            builder.HasIndex(record => record.CreatedAt)
                .HasDatabaseName("IX_vrt_TelemetryScenario_CreatedAt");
        });

        modelBuilder.Entity<TelemetryDailyRecord>(builder =>
        {
            builder.ToTable("vrt_TelemetryDaily", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.Day).HasColumnType("date");

            builder.HasIndex(record => record.Day)
                .HasDatabaseName("IX_vrt_TelemetryDaily_Day");
            builder.HasIndex(record => record.ScenarioId)
                .HasDatabaseName("IX_vrt_TelemetryDaily_ScenarioId");
        });
    }
}
