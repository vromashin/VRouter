using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 3: таблицы резервов <c>vrt_Reservation</c> и истории <c>vrt_ReservationHistory</c>,
/// расширение <c>btree_gist</c> и ограничение <c>EX_vrt_Reservation_Resource_Time</c>,
/// запрещающее пересечение интервалов одного ресурса для статусов <c>RESERVED</c> и <c>OCCUPIED</c>.
/// Скрипт идемпотентный: объекты создаются с <c>IF NOT EXISTS</c>, ограничение - защищенно.
/// </summary>
[DbContext(typeof(Persistence.RoutePlannerDbContext))]
[Migration(MigrationId)]
public sealed class Stage3_Reservation : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261201120000_Stage3_Reservation";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var statement in UpStatements)
        {
            migrationBuilder.Sql(statement);
        }
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var statement in DownStatements)
        {
            migrationBuilder.Sql(statement);
        }
    }

    private static readonly string[] UpStatements =
    {
        // btree_gist нужен для сравнения uuid обычным равенством внутри gist-индекса.
        // Расширение общебазовое: удалять его в Down нельзя, им могут пользоваться другие схемы.
        """CREATE EXTENSION IF NOT EXISTS btree_gist;""",
        """
        CREATE TABLE IF NOT EXISTS public."vrt_Reservation" (
            "Id" uuid NOT NULL,
            "RobotId" character varying(64) NOT NULL,
            "OrderId" character varying(64) NOT NULL,
            "MapVersionId" uuid NOT NULL,
            "ResourceId" uuid NOT NULL,
            "SegmentId" uuid,
            "StartTime" timestamp with time zone NOT NULL,
            "EndTime" timestamp with time zone NOT NULL,
            "Direction" smallint,
            "Status" smallint NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "UpdatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_vrt_Reservation" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_Reservation_Robot_Status"
            ON public."vrt_Reservation" ("RobotId", "Status");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_Reservation_OrderId"
            ON public."vrt_Reservation" ("OrderId");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_Reservation_EndTime"
            ON public."vrt_Reservation" ("EndTime");
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_ReservationHistory" (
            "Id" uuid NOT NULL,
            "ReservationId" uuid NOT NULL,
            "RobotId" character varying(64) NOT NULL,
            "ResourceId" uuid NOT NULL,
            "FromStatus" smallint,
            "ToStatus" smallint NOT NULL,
            "Reason" character varying(128) NOT NULL,
            "ChangedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_vrt_ReservationHistory" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_ReservationHistory_ReservationId"
            ON public."vrt_ReservationHistory" ("ReservationId");
        """,
        """
        DO $$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint WHERE conname = 'EX_vrt_Reservation_Resource_Time'
            ) THEN
                ALTER TABLE public."vrt_Reservation"
                ADD CONSTRAINT "EX_vrt_Reservation_Resource_Time"
                EXCLUDE USING gist (
                    "ResourceId" WITH =,
                    tstzrange("StartTime", "EndTime", '[)') WITH &&
                ) WHERE ("Status" IN (1, 2));
            END IF;
        END $$;
        """,
    };

    private static readonly string[] DownStatements =
    {
        """DROP TABLE IF EXISTS public."vrt_ReservationHistory";""",
        """DROP TABLE IF EXISTS public."vrt_Reservation";""",
    };
}
