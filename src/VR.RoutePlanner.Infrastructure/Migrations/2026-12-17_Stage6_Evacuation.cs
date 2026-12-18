using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 6, эвакуация: таблица устойчивых инцидентов <c>public."vrt_EvacuationIncident"</c>
/// с лимитами попыток, паузами, запретами целей и решением оператора. Миграция идемпотентна:
/// таблица и индексы создаются с <c>IF NOT EXISTS</c>. Уникальность ключа инцидента
/// обеспечивает <c>UQ_vrt_EvacuationIncident_Key</c>.
/// </summary>
[DbContext(typeof(Persistence.RoutePlannerDbContext))]
[Migration(MigrationId)]
public sealed class Stage6_Evacuation : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261217120000_Stage6_Evacuation";

    /// <summary>Таблицы этапа: создаются и удаляются.</summary>
    public static IReadOnlyList<string> Tables { get; } = new[] { "vrt_EvacuationIncident" };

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
        """
        CREATE TABLE IF NOT EXISTS public."vrt_EvacuationIncident" (
            "Id" uuid NOT NULL,
            "IncidentKey" character varying(128) NOT NULL,
            "MapId" character varying(64) NOT NULL,
            "RobotId" character varying(64) NOT NULL,
            "IncidentCycleKey" character varying(512) NULL,
            "Participants" character varying(512) NULL,
            "Resources" character varying(512) NULL,
            "FromNodeId" character varying(64) NULL,
            "TargetNodeId" character varying(64) NULL,
            "OrderId" character varying(64) NULL,
            "Status" character varying(32) NOT NULL,
            "Reason" character varying(256) NULL,
            "Attempts" integer NOT NULL DEFAULT 0,
            "WindowStartedAt" timestamp with time zone NOT NULL,
            "LastAttemptAt" timestamp with time zone NULL,
            "PauseUntil" timestamp with time zone NULL,
            "TargetBannedUntil" timestamp with time zone NULL,
            "OrderedAt" timestamp with time zone NULL,
            "ArrivedAt" timestamp with time zone NULL,
            "ForbiddenTargets" character varying(512) NULL,
            "OperatorResolution" character varying(256) NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "UpdatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_vrt_EvacuationIncident" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "UQ_vrt_EvacuationIncident_Key"
            ON public."vrt_EvacuationIncident" ("IncidentKey");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_EvacuationIncident_Robot"
            ON public."vrt_EvacuationIncident" ("RobotId", "Status");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_EvacuationIncident_Map"
            ON public."vrt_EvacuationIncident" ("MapId", "Status");
        """,
    };

    /// <summary>SQL отката.</summary>
    public static IReadOnlyList<string> UpSql => UpStatements;

    /// <summary>
    /// SQL отката: таблица не удаляется, если в ней есть строки, иначе удаляется.
    /// Таблица истории миграций чистится штатным механизмом EF при откате.
    /// </summary>
    public static IReadOnlyList<string> DownSql => DownStatements;

    private static readonly string[] DownStatements =
    {
        """
        DO $$
        DECLARE
            has_rows boolean;
        BEGIN
            IF to_regclass('public."vrt_EvacuationIncident"') IS NULL THEN
                RETURN;
            END IF;

            EXECUTE 'SELECT EXISTS (SELECT 1 FROM public."vrt_EvacuationIncident")' INTO has_rows;
            IF has_rows THEN
                RAISE NOTICE '%: таблица vrt_EvacuationIncident не пуста, откат отменен', '20261217120000_Stage6_Evacuation';
                RETURN;
            END IF;

            DROP TABLE public."vrt_EvacuationIncident";
        END
        $$;
        """,
    };
}
