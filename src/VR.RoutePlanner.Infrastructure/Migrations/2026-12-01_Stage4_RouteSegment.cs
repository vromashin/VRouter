using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 4: таблица <c>vrt_RouteSegment</c> с уникальным ключом идемпотентности выдачи участков
/// и индексами по роботу/статусу и заказу/номеру участка.
/// Скрипт идемпотентный: объекты создаются с <c>IF NOT EXISTS</c>.
/// </summary>
[DbContext(typeof(Persistence.RoutePlannerDbContext))]
[Migration(MigrationId)]
public sealed class Stage4_RouteSegment : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261201130000_Stage4_RouteSegment";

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
        CREATE TABLE IF NOT EXISTS public."vrt_RouteSegment" (
            "Id" uuid NOT NULL,
            "OrderId" character varying(64) NOT NULL,
            "RobotId" character varying(64) NOT NULL,
            "Sequence" integer NOT NULL,
            "FirstNodeSequenceId" integer NOT NULL,
            "LastNodeSequenceId" integer NOT NULL,
            "Status" smallint NOT NULL,
            "IdempotencyKey" character varying(128) NOT NULL,
            "PlannedAt" timestamp with time zone NOT NULL,
            "StartedAt" timestamp with time zone NULL,
            "CompletedAt" timestamp with time zone NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "UpdatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_vrt_RouteSegment" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "UQ_vrt_RouteSegment_IdempotencyKey"
            ON public."vrt_RouteSegment" ("IdempotencyKey");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_RouteSegment_Robot_Status"
            ON public."vrt_RouteSegment" ("RobotId", "Status");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_RouteSegment_Order_Sequence"
            ON public."vrt_RouteSegment" ("OrderId", "Sequence");
        """,
    };

    /// <summary>SQL наката: объекты создаются идемпотентно, повтор не ломает схему.</summary>
    public static IReadOnlyList<string> UpSql => UpStatements;

    /// <summary>
    /// SQL отката: таблица удаляется только пустой. Если в <c>vrt_RouteSegment</c> есть строки,
    /// откат прерывается исключением, потому что история выдачи участков не восстанавливается.
    /// </summary>
    public static IReadOnlyList<string> DownSql => DownStatements;

    private static readonly string[] DownStatements =
    {
        """
        DO $$
        BEGIN
            IF to_regclass('public."vrt_RouteSegment"') IS NULL THEN
                RETURN;
            END IF;

            IF EXISTS (SELECT 1 FROM public."vrt_RouteSegment") THEN
                RAISE EXCEPTION 'Откат 20261201130000_Stage4_RouteSegment отменен: в таблице vrt_RouteSegment есть данные, история участков не удаляется';
            END IF;

            DROP TABLE public."vrt_RouteSegment";
        END
        $$;
        """,
    };
}
