using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 6, шаг 1: классификация ресурсов и матрица конфликтов. Добавляет колонки <c>Kind</c>,
/// <c>Capacity</c>, <c>AxisDirection</c>, <c>ClearanceMeters</c>, <c>WaitPointNodeId</c> в
/// <c>vrt_TrafficResourceNode</c> и <c>vrt_TrafficResourceEdge</c> и создает таблицу
/// <c>vrt_TrafficConflict</c>. Скрипт идемпотентный: объекты создаются с <c>IF NOT EXISTS</c>.
/// </summary>
[DbContext(typeof(Persistence.RoutePlannerDbContext))]
[Migration(MigrationId)]
public sealed class Stage6_Traffic : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261202120000_Stage6_Traffic";

    /// <summary>Таблицы этапа: откат не удаляет их данные.</summary>
    public static IReadOnlyList<string> Tables { get; } = new[]
    {
        "vrt_TrafficResourceNode",
        "vrt_TrafficResourceEdge",
        "vrt_TrafficConflict",
    };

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
        ALTER TABLE public."vrt_TrafficResourceNode"
            ADD COLUMN IF NOT EXISTS "Kind" smallint NOT NULL DEFAULT 1,
            ADD COLUMN IF NOT EXISTS "Capacity" integer NOT NULL DEFAULT 1,
            ADD COLUMN IF NOT EXISTS "WaitPointNodeId" character varying(64) NULL;
        """,
        """
        ALTER TABLE public."vrt_TrafficResourceEdge"
            ADD COLUMN IF NOT EXISTS "Kind" smallint NOT NULL DEFAULT 1,
            ADD COLUMN IF NOT EXISTS "Capacity" integer NOT NULL DEFAULT 1,
            ADD COLUMN IF NOT EXISTS "AxisDirection" double precision NULL,
            ADD COLUMN IF NOT EXISTS "ClearanceMeters" double precision NULL,
            ADD COLUMN IF NOT EXISTS "WaitPointNodeId" character varying(64) NULL;
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_TrafficConflict" (
            "Id" uuid NOT NULL,
            "FirstResourceId" uuid NOT NULL,
            "SecondResourceId" uuid NOT NULL,
            "Kind" smallint NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_vrt_TrafficConflict" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "UQ_vrt_TrafficConflict_Pair_Kind"
            ON public."vrt_TrafficConflict" ("FirstResourceId", "SecondResourceId", "Kind");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TrafficConflict_Second"
            ON public."vrt_TrafficConflict" ("SecondResourceId");
        """,
    };

    /// <summary>SQL наката: объекты создаются идемпотентно, повтор не ломает схему.</summary>
    public static IReadOnlyList<string> UpSql => UpStatements;

    /// <summary>
    /// SQL отката: данные не удаляются. Если хотя бы в одной таблице этапа есть строки, колонки
    /// и <c>vrt_TrafficConflict</c> остаются, пишется предупреждение <c>RAISE NOTICE</c>,
    /// и миграция считается откатанной. Удаление выполняется только для пустых таблиц.
    /// </summary>
    public static IReadOnlyList<string> DownSql => DownStatements;

    private static readonly string[] DownStatements =
    {
        """
        DO $$
        DECLARE
            target_table text;
            has_rows boolean;
            kept_tables text[] := ARRAY[]::text[];
        BEGIN
            FOREACH target_table IN ARRAY ARRAY[
                'vrt_TrafficResourceNode',
                'vrt_TrafficResourceEdge',
                'vrt_TrafficConflict']::text[]
            LOOP
                IF to_regclass(format('public.%I', target_table)) IS NULL THEN
                    CONTINUE;
                END IF;

                EXECUTE format('SELECT EXISTS (SELECT 1 FROM public.%I)', target_table) INTO has_rows;
                IF has_rows THEN
                    kept_tables := kept_tables || target_table;
                END IF;
            END LOOP;

            -- Есть данные: откат не удаляет их и не прерывается, классификация сохраняется.
            IF array_length(kept_tables, 1) > 0 THEN
                RAISE NOTICE 'Откат 20261202120000_Stage6_Traffic: в таблицах % есть данные, колонки и матрица конфликтов остаются, миграция считается откатанной', array_to_string(kept_tables, ', ');
                RETURN;
            END IF;

            DROP TABLE IF EXISTS public."vrt_TrafficConflict";

            ALTER TABLE IF EXISTS public."vrt_TrafficResourceEdge"
                DROP COLUMN IF EXISTS "Kind",
                DROP COLUMN IF EXISTS "Capacity",
                DROP COLUMN IF EXISTS "AxisDirection",
                DROP COLUMN IF EXISTS "ClearanceMeters",
                DROP COLUMN IF EXISTS "WaitPointNodeId";

            ALTER TABLE IF EXISTS public."vrt_TrafficResourceNode"
                DROP COLUMN IF EXISTS "Kind",
                DROP COLUMN IF EXISTS "Capacity",
                DROP COLUMN IF EXISTS "WaitPointNodeId";
        END
        $$;
        """,
    };
}
