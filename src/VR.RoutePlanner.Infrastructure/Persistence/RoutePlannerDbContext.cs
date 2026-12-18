using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Контекст базы <c>rms</c>. Свои таблицы (префикс <c>vrt_</c>) доступны на запись,
/// существующие таблицы склада (Maps, Nodes, Edges) только на чтение.
/// </summary>
public sealed class RoutePlannerDbContext : DbContext
{
    /// <summary>Создает контекст с заданными параметрами подключения.</summary>
    /// <param name="options">Параметры контекста.</param>
    public RoutePlannerDbContext(DbContextOptions<RoutePlannerDbContext> options)
        : base(options)
    {
    }

    /// <summary>Версии карт, по которым строился граф.</summary>
    public DbSet<MapVersionRecord> MapVersions => Set<MapVersionRecord>();

    /// <summary>Транспортные ресурсы.</summary>
    public DbSet<TrafficResourceRecord> TrafficResources => Set<TrafficResourceRecord>();

    /// <summary>Связи ресурсов с ребрами.</summary>
    public DbSet<TrafficResourceEdgeRecord> TrafficResourceEdges => Set<TrafficResourceEdgeRecord>();

    /// <summary>Связи ресурсов с узлами.</summary>
    public DbSet<TrafficResourceNodeRecord> TrafficResourceNodes => Set<TrafficResourceNodeRecord>();

    /// <summary>Конфликты ресурсов.</summary>
    public DbSet<ResourceConflictRecord> ResourceConflicts => Set<ResourceConflictRecord>();

    /// <summary>Матрица конфликтов с направлениями и видами.</summary>
    public DbSet<TrafficConflictRecord> TrafficConflicts => Set<TrafficConflictRecord>();

    /// <summary>Ширины ребер по версиям карт.</summary>
    public DbSet<EdgeWidthRecord> EdgeWidths => Set<EdgeWidthRecord>();

    /// <summary>Проходимость ребер по профилям роботов.</summary>
    public DbSet<EdgePassabilityRecord> EdgePassabilities => Set<EdgePassabilityRecord>();

    /// <summary>Итог последнего прогрева по картам.</summary>
    public DbSet<WarmupStateRecord> WarmupStates => Set<WarmupStateRecord>();

    /// <summary>Последнее состояние роботов по MQTT.</summary>
    public DbSet<RobotSessionRecord> RobotSessions => Set<RobotSessionRecord>();

    /// <summary>Отправленные роботам заказы.</summary>
    public DbSet<RobotOrderRecord> RobotOrders => Set<RobotOrderRecord>();

    /// <summary>Узлы заказов роботам.</summary>
    public DbSet<RobotOrderNodeRecord> RobotOrderNodes => Set<RobotOrderNodeRecord>();

    /// <summary>Устойчивые инциденты эвакуации и лимиты попыток.</summary>
    public DbSet<EvacuationIncidentRecord> EvacuationIncidents => Set<EvacuationIncidentRecord>();

    /// <summary>Резервы ресурсов на интервалы времени.</summary>
    public DbSet<ReservationRecord> Reservations => Set<ReservationRecord>();

    /// <summary>История переходов статусов резервов.</summary>
    public DbSet<ReservationHistoryRecord> ReservationHistory => Set<ReservationHistoryRecord>();

    /// <summary>Участки маршрута в выдаче движения участками.</summary>
    public DbSet<RouteSegmentRecord> RouteSegments => Set<RouteSegmentRecord>();

    /// <summary>Строки карт склада (только чтение).</summary>
    public DbSet<RmsMapRecord> Maps => Set<RmsMapRecord>();

    /// <summary>Строки узлов склада (только чтение).</summary>
    public DbSet<RmsNodeRecord> Nodes => Set<RmsNodeRecord>();

    /// <summary>Строки ребер склада (только чтение).</summary>
    public DbSet<RmsEdgeRecord> Edges => Set<RmsEdgeRecord>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MapVersionRecord>(builder =>
        {
            builder.ToTable("vrt_MapVersion", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.MapId).HasMaxLength(128).IsRequired();
            builder.Property(record => record.MapVersion).HasMaxLength(128).IsRequired();
            builder.Property(record => record.GraphVersion).HasMaxLength(128).IsRequired();
            builder.Property(record => record.CreatedAt).HasColumnName("CreatedAt");
            builder.HasIndex(record => new { record.MapId, record.GraphVersion }).IsUnique().HasDatabaseName("UQ_vrt_MapVersion_MapId_GraphVersion");
        });

        modelBuilder.Entity<TrafficResourceRecord>(builder =>
        {
            builder.ToTable("vrt_TrafficResource", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.MapVersionId).HasColumnName("MapVersionId");
            builder.Property(record => record.Code).HasMaxLength(256).IsRequired();
            builder.Property(record => record.AgvProfile).HasMaxLength(128).IsRequired();
            builder.Property(record => record.ResourceType).HasMaxLength(32).HasConversion<string>().IsRequired();
            builder.HasIndex(record => new { record.MapVersionId, record.AgvProfile, record.Code }).IsUnique().HasDatabaseName("UQ_vrt_TrafficResource_MapVersion_Profile_Code");
        });

        modelBuilder.Entity<TrafficResourceEdgeRecord>(builder =>
        {
            builder.ToTable("vrt_TrafficResourceEdge", "public");
            builder.HasKey(record => new { record.TrafficResourceId, record.EdgeId, record.Direction });
            builder.Property(record => record.Direction).HasMaxLength(16).IsRequired();
            builder.Property(record => record.AgvProfile).HasMaxLength(128).IsRequired();
            builder.Property(record => record.Kind).HasColumnType("smallint");
            builder.Property(record => record.Capacity).IsRequired();
            builder.Property(record => record.AxisDirection).HasColumnType("double precision");
            builder.Property(record => record.ClearanceMeters).HasColumnType("double precision");
            builder.Property(record => record.WaitPointNodeId).HasMaxLength(64);
            builder.HasIndex(record => new { record.EdgeId, record.Direction, record.AgvProfile }).IsUnique().HasDatabaseName("UQ_vrt_TrafficResourceEdge_Edge_Direction_Profile");
        });

        modelBuilder.Entity<RobotSessionRecord>(builder =>
        {
            builder.ToTable("vrt_RobotSession", "public");
            builder.HasKey(record => record.AgvSerialNumber);
            builder.Property(record => record.AgvSerialNumber).HasMaxLength(64).IsRequired();
            builder.Property(record => record.Manufacturer).HasMaxLength(64);
            builder.Property(record => record.ProtocolVersion).HasMaxLength(16);
            builder.Property(record => record.ConnectionState).HasMaxLength(32);
            builder.Property(record => record.StateJson);
        });

        modelBuilder.Entity<RobotOrderRecord>(builder =>
        {
            builder.ToTable("vrt_RobotOrder", "public");
            builder.HasKey(record => record.OrderId);
            builder.Property(record => record.OrderId).HasMaxLength(32).IsRequired();
            builder.Property(record => record.AgvSerialNumber).HasMaxLength(64).IsRequired();
            builder.Property(record => record.Status).HasMaxLength(32).IsRequired();
            builder.Property(record => record.PlanJson);
            builder.Property(record => record.TargetNodeId).HasMaxLength(64);
            builder.Property(record => record.ApproachNodeId).HasMaxLength(64);
            builder.Property(record => record.FailureReason).HasMaxLength(256);
            builder.HasIndex(record => record.AgvSerialNumber)
                .HasDatabaseName("IX_vrt_RobotOrder_AgvSerialNumber");
        });

        modelBuilder.Entity<RobotOrderNodeRecord>(builder =>
        {
            builder.ToTable("vrt_RobotOrderNode", "public");
            builder.HasKey(record => new { record.OrderId, record.SequenceId });
            builder.Property(record => record.OrderId).HasMaxLength(32).IsRequired();
            builder.Property(record => record.NodeId).HasMaxLength(64).IsRequired();
            builder.HasOne<RobotOrderRecord>()
                .WithMany()
                .HasForeignKey(record => record.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReservationRecord>(builder =>
        {
            builder.ToTable("vrt_Reservation", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.OrderId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.MapVersionId).HasColumnType("uuid");
            builder.Property(record => record.ResourceId).HasColumnType("uuid");
            builder.Property(record => record.SegmentId).HasColumnType("uuid");
            builder.Property(record => record.StartTime).HasColumnType("timestamp with time zone");
            builder.Property(record => record.EndTime).HasColumnType("timestamp with time zone");
            builder.Property(record => record.Direction).HasColumnType("smallint");
            builder.Property(record => record.Kind).HasColumnType("smallint");
            builder.Property(record => record.Status).HasColumnType("smallint");
            builder.Property(record => record.CreatedAt).HasColumnType("timestamp with time zone");
            builder.Property(record => record.UpdatedAt).HasColumnType("timestamp with time zone");

            // Имена индексов совпадают с миграцией этапа 3: их сверяет ModelSchemaTests.
            builder.HasIndex(record => new { record.RobotId, record.Status })
                .HasDatabaseName("IX_vrt_Reservation_Robot_Status");
            builder.HasIndex(record => record.OrderId)
                .HasDatabaseName("IX_vrt_Reservation_OrderId");
            builder.HasIndex(record => record.EndTime)
                .HasDatabaseName("IX_vrt_Reservation_EndTime");

            // Этап 6: правила вида ресурса применяются в транзакции по паре (ресурс, вид).
            builder.HasIndex(record => new { record.ResourceId, record.Kind })
                .HasDatabaseName("IX_vrt_Reservation_Resource_Kind");
        });

        modelBuilder.Entity<RouteSegmentRecord>(builder =>
        {
            builder.ToTable("vrt_RouteSegment", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.OrderId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.IdempotencyKey).HasMaxLength(128).IsRequired();
            builder.Property(record => record.Status).HasColumnType("smallint");
            builder.Property(record => record.PlannedAt).HasColumnType("timestamp with time zone");
            builder.Property(record => record.StartedAt).HasColumnType("timestamp with time zone");
            builder.Property(record => record.CompletedAt).HasColumnType("timestamp with time zone");
            builder.Property(record => record.CreatedAt).HasColumnType("timestamp with time zone");
            builder.Property(record => record.UpdatedAt).HasColumnType("timestamp with time zone");

            // Имена индексов совпадают с миграцией этапа 4: их сверяет ModelSchemaTests.
            builder.HasIndex(record => record.IdempotencyKey)
                .IsUnique()
                .HasDatabaseName("UQ_vrt_RouteSegment_IdempotencyKey");
            builder.HasIndex(record => new { record.RobotId, record.Status })
                .HasDatabaseName("IX_vrt_RouteSegment_Robot_Status");
            builder.HasIndex(record => new { record.OrderId, record.Sequence })
                .HasDatabaseName("IX_vrt_RouteSegment_Order_Sequence");
        });

        modelBuilder.Entity<ReservationHistoryRecord>(builder =>
        {
            builder.ToTable("vrt_ReservationHistory", "public");            builder.HasKey(record => record.Id);
            builder.Property(record => record.ReservationId).HasColumnType("uuid");
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.ResourceId).HasColumnType("uuid");
            builder.Property(record => record.FromStatus).HasColumnType("smallint");
            builder.Property(record => record.ToStatus).HasColumnType("smallint");
            builder.Property(record => record.Reason).HasMaxLength(128).IsRequired();
            builder.Property(record => record.ChangedAt).HasColumnType("timestamp with time zone");
            builder.HasIndex(record => record.ReservationId)
                .HasDatabaseName("IX_vrt_ReservationHistory_ReservationId");
        });

        modelBuilder.Entity<EdgePassabilityRecord>(builder =>
        {
            builder.ToTable("vrt_EdgePassability", "public");
            builder.HasKey(record => new { record.MapVersionId, record.AgvProfile, record.EdgeId });
            builder.Property(record => record.AgvProfile).HasMaxLength(128).IsRequired();
            builder.Property(record => record.CorridorClass).HasColumnName("CorridorClass").HasMaxLength(8).IsRequired();
            builder.Property(record => record.Reason).HasMaxLength(64);
            builder.HasIndex(record => new { record.EdgeId, record.AgvProfile })
                .HasDatabaseName("IX_vrt_EdgePassability_Edge_Profile");
        });

        modelBuilder.Entity<TrafficResourceNodeRecord>(builder =>
        {
            builder.ToTable("vrt_TrafficResourceNode", "public");
            builder.HasKey(record => new { record.TrafficResourceId, record.NodeId });
            builder.Property(record => record.AgvProfile).HasMaxLength(128).IsRequired();
            builder.Property(record => record.Kind).HasColumnType("smallint");
            builder.Property(record => record.Capacity).IsRequired();
            builder.Property(record => record.WaitPointNodeId).HasMaxLength(64);
            builder.HasIndex(record => new { record.NodeId, record.AgvProfile }).IsUnique().HasDatabaseName("UQ_vrt_TrafficResourceNode_Node_Profile");
        });

        modelBuilder.Entity<TrafficConflictRecord>(builder =>
        {
            builder.ToTable("vrt_TrafficConflict", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.FirstResourceId).HasColumnType("uuid");
            builder.Property(record => record.SecondResourceId).HasColumnType("uuid");
            builder.Property(record => record.Kind).HasColumnType("smallint");
            builder.Property(record => record.CreatedAt).HasColumnType("timestamp with time zone");
            builder.HasIndex(record => new { record.FirstResourceId, record.SecondResourceId, record.Kind })
                .IsUnique()
                .HasDatabaseName("UQ_vrt_TrafficConflict_Pair_Kind");
            builder.HasIndex(record => record.SecondResourceId).HasDatabaseName("IX_vrt_TrafficConflict_Second");
        });

        modelBuilder.Entity<ResourceConflictRecord>(builder =>
        {
            builder.ToTable("vrt_ResourceConflict", "public");
            builder.HasKey(record => new { record.ResourceId, record.ConflictingResourceId });
            builder.Property(record => record.ConflictType).HasMaxLength(64).IsRequired();
            builder.HasIndex(record => record.ResourceId);
        });

        modelBuilder.Entity<EdgeWidthRecord>(builder =>
        {
            builder.ToTable("vrt_EdgeWidth", "public");
            builder.HasKey(record => new { record.MapVersionId, record.EdgeId });
            builder.Property(record => record.WidthSource).HasMaxLength(16).IsRequired();
            builder.Property(record => record.WidthSourceDetail).HasMaxLength(256).IsRequired();
            builder.HasIndex(record => record.EdgeId);
        });

        modelBuilder.Entity<WarmupStateRecord>(builder =>
        {
            builder.ToTable("vrt_WarmupState", "public");
            builder.HasKey(record => record.MapId);
            builder.Property(record => record.MapId).HasMaxLength(128).IsRequired();
            builder.Property(record => record.GraphVersion).HasMaxLength(128).IsRequired();
            builder.Property(record => record.WidthSource).HasMaxLength(16).IsRequired();
            builder.Property(record => record.ResourceCount).IsRequired();
            builder.Property(record => record.ImpassableCount).IsRequired();
        });

        modelBuilder.Entity<EvacuationIncidentRecord>(builder =>
        {
            builder.ToTable("vrt_EvacuationIncident", "public");
            builder.HasKey(record => record.Id);
            builder.Property(record => record.IncidentKey).HasMaxLength(128).IsRequired();
            builder.Property(record => record.MapId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.RobotId).HasMaxLength(64).IsRequired();
            builder.Property(record => record.IncidentCycleKey).HasMaxLength(512);
            builder.Property(record => record.Participants).HasMaxLength(512);
            builder.Property(record => record.Resources).HasMaxLength(512);
            builder.Property(record => record.FromNodeId).HasMaxLength(64);
            builder.Property(record => record.TargetNodeId).HasMaxLength(64);
            builder.Property(record => record.OrderId).HasMaxLength(64);
            builder.Property(record => record.Status).HasMaxLength(32).IsRequired();
            builder.Property(record => record.Reason).HasMaxLength(256);
            builder.Property(record => record.Attempts).IsRequired();
            builder.Property(record => record.ForbiddenTargets).HasMaxLength(512);
            builder.Property(record => record.OperatorResolution).HasMaxLength(256);
            builder.HasIndex(record => record.IncidentKey)
                .IsUnique()
                .HasDatabaseName("UQ_vrt_EvacuationIncident_Key");
            builder.HasIndex(record => new { record.RobotId, record.Status })
                .HasDatabaseName("IX_vrt_EvacuationIncident_Robot");
            builder.HasIndex(record => new { record.MapId, record.Status })
                .HasDatabaseName("IX_vrt_EvacuationIncident_Map");
        });

        modelBuilder.Entity<RmsMapRecord>(builder =>
        {
            builder.ToTable("Maps", "public", table => table.ExcludeFromMigrations());
            builder.HasKey(record => record.Id);
        });

        modelBuilder.Entity<RmsNodeRecord>(builder =>
        {
            builder.ToTable("Nodes", "public", table => table.ExcludeFromMigrations());
            builder.HasKey(record => record.Id);
        });

        modelBuilder.Entity<RmsEdgeRecord>(builder =>
        {
            builder.ToTable("Edges", "public", table => table.ExcludeFromMigrations());
            builder.HasKey(record => record.Id);
            builder.Property(record => record.Trajectory).HasColumnType("jsonb");
        });
    }
}

/// <summary>Строка таблицы <c>public."Maps"</c>.</summary>
public sealed class RmsMapRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Идентификатор карты, например 801.</summary>
    public string MapId { get; set; } = string.Empty;

    /// <summary>Версия карты.</summary>
    public string MapVersion { get; set; } = string.Empty;

    /// <summary>Имя объекта.</summary>
    public string? FacilityName { get; set; }

    /// <summary>Ширина карты, метры.</summary>
    public double Width { get; set; }

    /// <summary>Высота карты, метры.</summary>
    public double Height { get; set; }

    /// <summary>Смещение начала координат по X, метры.</summary>
    public double OriginX { get; set; }

    /// <summary>Смещение начала координат по Y, метры.</summary>
    public double OriginY { get; set; }

    /// <summary>Разрешение растра, метры на пиксель.</summary>
    public double Resolution { get; set; }

    /// <summary>Ссылка на изображение карты.</summary>
    public string? ImageUrl { get; set; }

    /// <summary>Ссылка на скачивание карты.</summary>
    public string? MapDownloadLink { get; set; }

    /// <summary>Признак активности карты.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Строка таблицы <c>public."Nodes"</c>.</summary>
public sealed class RmsNodeRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Идентификатор узла в карте.</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Идентификатор карты.</summary>
    public Guid MapId { get; set; }

    /// <summary>Координата X, метры.</summary>
    public double PositionX { get; set; }

    /// <summary>Координата Y, метры.</summary>
    public double PositionY { get; set; }

    /// <summary>Угол, радианы.</summary>
    public double Theta { get; set; }

    /// <summary>Допустимое отклонение по XY, метры.</summary>
    public double? AllowedDeviationXY { get; set; }

    /// <summary>Допустимое отклонение по углу, радианы.</summary>
    public double? AllowedDeviationTheta { get; set; }

    /// <summary>Тип узла.</summary>
    public string? NodeType { get; set; }

    /// <summary>Идентификатор стеллажа.</summary>
    public Guid? RackId { get; set; }

    /// <summary>Высота узла, метры.</summary>
    public double? Z { get; set; }

    /// <summary>Признак активности узла.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Строка таблицы <c>public."Edges"</c>.</summary>
public sealed class RmsEdgeRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Идентификатор ребра в карте.</summary>
    public string EdgeId { get; set; } = string.Empty;

    /// <summary>Идентификатор начального узла.</summary>
    public Guid FromNodeId { get; set; }

    /// <summary>Идентификатор конечного узла.</summary>
    public Guid ToNodeId { get; set; }

    /// <summary>Идентификатор карты.</summary>
    public Guid MapId { get; set; }

    /// <summary>Объявленная длина ребра.</summary>
    public double Length { get; set; }

    /// <summary>Максимальная скорость, метры в секунду.</summary>
    public double? MaxSpeed { get; set; }

    /// <summary>Признак двустороннего движения.</summary>
    public bool Bidirectional { get; set; }

    /// <summary>Коридор, к которому относится ребро.</summary>
    public string? Corridor { get; set; }

    /// <summary>Максимальная скорость вращения.</summary>
    public double? MaxRotationSpeed { get; set; }

    /// <summary>Ориентация ребра.</summary>
    public double? Orientation { get; set; }

    /// <summary>Тип ориентации.</summary>
    public string? OrientationType { get; set; }

    /// <summary>Разрешено ли вращение.</summary>
    public bool? RotationAllowed { get; set; }

    /// <summary>Траектория ребра в формате NURBS (jsonb).</summary>
    public string? Trajectory { get; set; }

    /// <summary>Признак активности ребра.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_MapVersion"</c>.</summary>
public sealed class MapVersionRecord
{
    /// <summary>Идентификатор записи.</summary>
    public Guid Id { get; set; }

    /// <summary>Идентификатор карты.</summary>
    public string MapId { get; set; } = string.Empty;

    /// <summary>Версия карты.</summary>
    public string MapVersion { get; set; } = string.Empty;

    /// <summary>Версия графа с хэшем состава.</summary>
    public string GraphVersion { get; set; } = string.Empty;

    /// <summary>Момент создания записи, UTC.</summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_TrafficResource"</c>.</summary>
public sealed class TrafficResourceRecord
{
    /// <summary>Идентификатор ресурса.</summary>
    public Guid Id { get; set; }

    /// <summary>Идентификатор версии карты.</summary>
    public Guid MapVersionId { get; set; }

    /// <summary>Код ресурса.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Профиль робота.</summary>
    public string AgvProfile { get; set; } = string.Empty;

    /// <summary>Тип ресурса.</summary>
    public TrafficResourceType ResourceType { get; set; }

    /// <summary>Емкость ресурса.</summary>
    public int Capacity { get; set; }

    /// <summary>Минимальный интервал входа, секунды.</summary>
    public double MinEntryInterval { get; set; }

    /// <summary>Максимальное время занятия, секунды.</summary>
    public double MaxOccupancyTime { get; set; }

    /// <summary>Признак активности ресурса.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_TrafficResourceEdge"</c>.</summary>
public sealed class TrafficResourceEdgeRecord
{
    /// <summary>Идентификатор ресурса.</summary>
    public Guid TrafficResourceId { get; set; }

    /// <summary>Идентификатор ребра.</summary>
    public Guid EdgeId { get; set; }

    /// <summary>Направление обхода.</summary>
    public string Direction { get; set; } = string.Empty;

    /// <summary>Порядок ребра внутри ресурса.</summary>
    public int Sequence { get; set; }

    /// <summary>Профиль робота.</summary>
    public string AgvProfile { get; set; } = string.Empty;

    /// <summary>Вид ресурса: 1 <c>EXCLUSIVE</c>, 2 <c>DIRECTIONAL</c>, 3 <c>PARALLEL</c>.</summary>
    public short Kind { get; set; } = 1;

    /// <summary>Сколько роботов одновременно допускает ребро.</summary>
    public int Capacity { get; set; } = 1;

    /// <summary>Направление оси ребра в градусах.</summary>
    public double? AxisDirection { get; set; }

    /// <summary>Фактическая ширина проезда по траектории ребра, метры.</summary>
    public double? ClearanceMeters { get; set; }

    /// <summary>Узел, в котором робот ждёт перед входом на ребро.</summary>
    public string? WaitPointNodeId { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_EdgePassability"</c>.</summary>
public sealed class EdgePassabilityRecord
{
    /// <summary>Идентификатор версии карты.</summary>
    public Guid MapVersionId { get; set; }

    /// <summary>Идентификатор ребра.</summary>
    public Guid EdgeId { get; set; }

    /// <summary>Профиль робота.</summary>
    public string AgvProfile { get; set; } = string.Empty;

    /// <summary>Признак проходимости ребра для профиля.</summary>
    public bool IsPassable { get; set; }

    /// <summary>Класс коридора, например <c>C3</c>.</summary>
    public string CorridorClass { get; set; } = string.Empty;

    /// <summary>Причина непроходимости.</summary>
    public string? Reason { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_TrafficResourceNode"</c>.</summary>
public sealed class TrafficResourceNodeRecord
{
    /// <summary>Идентификатор ресурса.</summary>
    public Guid TrafficResourceId { get; set; }

    /// <summary>Идентификатор узла.</summary>
    public Guid NodeId { get; set; }

    /// <summary>Профиль робота.</summary>
    public string AgvProfile { get; set; } = string.Empty;

    /// <summary>Вид ресурса: для узлов всегда 1 (<c>EXCLUSIVE</c>).</summary>
    public short Kind { get; set; } = 1;

    /// <summary>Вместимость: для узлов всегда 1.</summary>
    public int Capacity { get; set; } = 1;

    /// <summary>Узел ожидания перед входом на ресурс.</summary>
    public string? WaitPointNodeId { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_TrafficConflict"</c>: пара ресурсов и вид конфликта.</summary>
public sealed class TrafficConflictRecord
{
    /// <summary>Идентификатор строки.</summary>
    public Guid Id { get; set; }

    /// <summary>Первый ресурс пары.</summary>
    public Guid FirstResourceId { get; set; }

    /// <summary>Второй ресурс пары.</summary>
    public Guid SecondResourceId { get; set; }

    /// <summary>Вид конфликта: 1 встречные потоки, 2 пересечение, 3 узкое место.</summary>
    public short Kind { get; set; }

    /// <summary>Момент записи.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_EdgeWidth"</c>.</summary>
public sealed class EdgeWidthRecord
{
    /// <summary>Идентификатор версии карты.</summary>
    public Guid MapVersionId { get; set; }

    /// <summary>Идентификатор ребра.</summary>
    public Guid EdgeId { get; set; }

    /// <summary>Ширина коридора, метры.</summary>
    public double Width { get; set; }

    /// <summary>Источник значения ширины.</summary>
    public string WidthSource { get; set; } = string.Empty;

    /// <summary>Уточнение источника.</summary>
    public string? WidthSourceDetail { get; set; }
}

/// <summary>Строка таблицы <c>public."vrt_ResourceConflict"</c>.</summary>
public sealed class ResourceConflictRecord
{
    /// <summary>Идентификатор первого ресурса.</summary>
    public Guid ResourceId { get; set; }

    /// <summary>Идентификатор второго ресурса.</summary>
    public Guid ConflictingResourceId { get; set; }

    /// <summary>Тип конфликта.</summary>
    public string ConflictType { get; set; } = string.Empty;
}

/// <summary>
/// Строка таблицы <c>public."vrt_WarmupState"</c>: последний завершенный прогрев карты,
/// общий для Api и Workers.
/// </summary>
public sealed class WarmupStateRecord
{
    /// <summary>Идентификатор карты, одна строка на карту.</summary>
    public string MapId { get; set; } = string.Empty;

    /// <summary>Идентификатор версии карты.</summary>
    public Guid MapVersionId { get; set; }

    /// <summary>Версия графа, для которой считались ресурсы.</summary>
    public string GraphVersion { get; set; } = string.Empty;

    /// <summary>Число активных ребер карты.</summary>
    public int EdgeCount { get; set; }

    /// <summary>Источник ширин коридоров.</summary>
    public string WidthSource { get; set; } = string.Empty;

    /// <summary>Число ресурсов по профилям роботов, JSON объект.</summary>
    public string ResourceCount { get; set; } = "{}";

    /// <summary>Число непроходимых ребер по профилям роботов, JSON объект.</summary>
    public string ImpassableCount { get; set; } = "{}";

    /// <summary>Длительность прогрева в миллисекундах.</summary>
    public long DurationMs { get; set; }

    /// <summary>Ширины взяты из <c>vrt_EdgeWidth</c> без пересчета по растру.</summary>
    public bool ReusedWidths { get; set; }

    /// <summary>Момент завершения прогрева, UTC.</summary>
    public DateTimeOffset CompletedAt { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_RobotSession"</c>: последнее состояние робота из MQTT.
/// </summary>
public sealed class RobotSessionRecord
{
    /// <summary>Серийный номер робота, он же ключ.</summary>
    public string AgvSerialNumber { get; set; } = string.Empty;

    /// <summary>Производитель из сообщения.</summary>
    public string? Manufacturer { get; set; }

    /// <summary>Версия протокола из сообщения.</summary>
    public string? ProtocolVersion { get; set; }

    /// <summary>Состояние связи по последнему сообщению.</summary>
    public string? ConnectionState { get; set; }

    /// <summary>Момент последнего сообщения, UTC.</summary>
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>Тело последнего сообщения <c>state</c>.</summary>
    public string? StateJson { get; set; }

    /// <summary>Момент записи строки, UTC.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_RobotOrder"</c>: заказ, отправленный роботу.
/// </summary>
public sealed class RobotOrderRecord
{
    /// <summary>Идентификатор заказа вида <c>ORD_04330</c>, он же ключ.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Серийный номер робота.</summary>
    public string AgvSerialNumber { get; set; } = string.Empty;

    /// <summary>Версия заказа для робота.</summary>
    public int OrderUpdateId { get; set; }

    /// <summary>Статус заказа.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>План маршрута или готовый заказ в JSON.</summary>
    public string? PlanJson { get; set; }

    /// <summary>Сколько узлов заказа отмечено выпущенными.</summary>
    public int ReleasedNodeCount { get; set; }

    /// <summary>Целевой узел маршрута.</summary>
    public string? TargetNodeId { get; set; }

    /// <summary>Узел подхода к цели.</summary>
    public string? ApproachNodeId { get; set; }

    /// <summary>Момент создания заказа, UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Момент отправки заказа, UTC.</summary>
    public DateTimeOffset? SentAt { get; set; }

    /// <summary>Момент подтверждения заказа роботом, UTC.</summary>
    public DateTimeOffset? AcceptedAt { get; set; }

    /// <summary>Момент завершения заказа, UTC.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Причина отказа или провала.</summary>
    public string? FailureReason { get; set; }
}

/// <summary>
/// Строка таблицы <c>public."vrt_RobotOrderNode"</c>: узел заказа и его состояние.
/// </summary>
public sealed class RobotOrderNodeRecord
{
    /// <summary>Идентификатор заказа.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Порядковый номер узла в заказе.</summary>
    public int SequenceId { get; set; }

    /// <summary>Идентификатор узла карты.</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Узел выпущен роботу.</summary>
    public bool Released { get; set; }

    /// <summary>Узел достигнут роботом.</summary>
    public bool Reached { get; set; }

    /// <summary>Число действий в узле.</summary>
    public int ActionCount { get; set; }
}