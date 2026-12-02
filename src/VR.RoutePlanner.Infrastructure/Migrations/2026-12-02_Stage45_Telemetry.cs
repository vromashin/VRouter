using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 4.5: таблицы телеметрии в отдельной базе <c>vrp_telemetry</c> - заказы, участки,
/// альтернативы, снимки склада, сценарии и суточные агрегаты, с индексами по
/// <c>OrderId</c>, <c>RobotId</c>, <c>CreatedAt</c> и <c>ScenarioId</c>.
/// Базу <c>rms</c> миграция не касается. Скрипт идемпотентный: объекты создаются с <c>IF NOT EXISTS</c>.
/// </summary>
[DbContext(typeof(Telemetry.TelemetryDbContext))]
[Migration(MigrationId)]
public sealed class Stage45_Telemetry : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261202100000_Stage45_Telemetry";

    /// <summary>Все таблицы наката: откат удаляет их только пустыми.</summary>
    public static IReadOnlyList<string> Tables { get; } = new[]
    {
        "vrt_TelemetryOrder",
        "vrt_TelemetrySegment",
        "vrt_TelemetryAlternative",
        "vrt_TelemetrySnapshot",
        "vrt_TelemetryScenario",
        "vrt_TelemetryDaily",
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
        CREATE TABLE IF NOT EXISTS public."vrt_TelemetryOrder" (
            "Id" uuid NOT NULL,
            "OrderId" character varying(64) NOT NULL,
            "TaskId" character varying(64) NULL,
            "RobotId" character varying(64) NOT NULL,
            "ScenarioId" uuid NULL,
            "MapVersionId" uuid NOT NULL,
            "StartNodeId" character varying(64) NOT NULL,
            "TargetNodeId" character varying(64) NOT NULL,
            "PlannedDistanceMeters" double precision NOT NULL,
            "PlannedDurationSeconds" double precision NOT NULL,
            "PlannedWaitingSeconds" double precision NOT NULL,
            "CalculationTimeMs" integer NOT NULL,
            "ActualDurationSeconds" double precision NULL,
            "ActualWaitingSeconds" double precision NULL,
            "ActualDistanceMeters" double precision NULL,
            "Stops" integer NULL,
            "Replans" integer NOT NULL,
            "Conflicts" integer NOT NULL,
            "Status" character varying(16) NOT NULL,
            "FailureReason" character varying(64) NULL,
            "AlgorithmVersion" character varying(32) NOT NULL,
            "ParametersHash" character varying(64) NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "CompletedAt" timestamp with time zone NULL,
            CONSTRAINT "PK_vrt_TelemetryOrder" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryOrder_OrderId"
            ON public."vrt_TelemetryOrder" ("OrderId");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryOrder_RobotId"
            ON public."vrt_TelemetryOrder" ("RobotId");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryOrder_CreatedAt"
            ON public."vrt_TelemetryOrder" ("CreatedAt");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryOrder_ScenarioId"
            ON public."vrt_TelemetryOrder" ("ScenarioId");
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_TelemetrySegment" (
            "Id" uuid NOT NULL,
            "OrderId" character varying(64) NOT NULL,
            "RobotId" character varying(64) NOT NULL,
            "Sequence" integer NOT NULL,
            "FirstNodeSequenceId" integer NOT NULL,
            "LastNodeSequenceId" integer NOT NULL,
            "PlannedStart" timestamp with time zone NOT NULL,
            "PlannedEnd" timestamp with time zone NOT NULL,
            "ActualStart" timestamp with time zone NULL,
            "ActualEnd" timestamp with time zone NULL,
            "WaitSeconds" double precision NOT NULL,
            "ResourceCount" integer NOT NULL,
            "Status" character varying(16) NOT NULL,
            "Reason" character varying(64) NULL,
            CONSTRAINT "PK_vrt_TelemetrySegment" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetrySegment_Order_Sequence"
            ON public."vrt_TelemetrySegment" ("OrderId", "Sequence");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetrySegment_RobotId"
            ON public."vrt_TelemetrySegment" ("RobotId");
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_TelemetryAlternative" (
            "Id" uuid NOT NULL,
            "OrderId" character varying(64) NOT NULL,
            "Rank" smallint NOT NULL,
            "DistanceMeters" double precision NOT NULL,
            "DurationSeconds" double precision NOT NULL,
            "WaitingSeconds" double precision NOT NULL,
            "Score" double precision NOT NULL,
            "Chosen" boolean NOT NULL,
            "Reason" character varying(64) NULL,
            CONSTRAINT "PK_vrt_TelemetryAlternative" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "UQ_vrt_TelemetryAlternative_Order_Rank"
            ON public."vrt_TelemetryAlternative" ("OrderId", "Rank");
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_TelemetrySnapshot" (
            "Id" uuid NOT NULL,
            "OrderId" character varying(64) NOT NULL,
            "RobotId" character varying(64) NOT NULL,
            "TakenAt" timestamp with time zone NOT NULL,
            "ActiveRobots" integer NOT NULL,
            "OccupiedResources" integer NOT NULL,
            "ReservedResources" integer NOT NULL,
            "QueuedTasks" integer NOT NULL,
            "NarrowSections" integer NOT NULL,
            "OppositeFlows" integer NOT NULL,
            "TaskRate" double precision NOT NULL,
            CONSTRAINT "PK_vrt_TelemetrySnapshot" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetrySnapshot_Order_TakenAt"
            ON public."vrt_TelemetrySnapshot" ("OrderId", "TakenAt");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetrySnapshot_RobotId"
            ON public."vrt_TelemetrySnapshot" ("RobotId");
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_TelemetryScenario" (
            "Id" uuid NOT NULL,
            "Name" character varying(128) NOT NULL,
            "MapId" character varying(128) NOT NULL,
            "RobotCount" integer NOT NULL,
            "StartPoses" jsonb NOT NULL,
            "Parameters" jsonb NOT NULL,
            "ParametersHash" character varying(64) NOT NULL,
            "AlgorithmVersion" character varying(32) NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "Notes" character varying(1024) NULL,
            CONSTRAINT "PK_vrt_TelemetryScenario" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryScenario_CreatedAt"
            ON public."vrt_TelemetryScenario" ("CreatedAt");
        """,
        """
        CREATE TABLE IF NOT EXISTS public."vrt_TelemetryDaily" (
            "Id" uuid NOT NULL,
            "Day" date NOT NULL,
            "ScenarioId" uuid NULL,
            "OrdersCompleted" integer NOT NULL,
            "OrdersFailed" integer NOT NULL,
            "AverageDurationSeconds" double precision NOT NULL,
            "MedianDurationSeconds" double precision NOT NULL,
            "P95DurationSeconds" double precision NOT NULL,
            "P99DurationSeconds" double precision NOT NULL,
            "AverageWaitingSeconds" double precision NOT NULL,
            "MedianWaitingSeconds" double precision NOT NULL,
            "P95WaitingSeconds" double precision NOT NULL,
            "P99WaitingSeconds" double precision NOT NULL,
            "DistanceMeters" double precision NOT NULL,
            "Replans" integer NOT NULL,
            "Conflicts" integer NOT NULL,
            "ThroughputPerHour" double precision NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_vrt_TelemetryDaily" PRIMARY KEY ("Id")
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryDaily_Day"
            ON public."vrt_TelemetryDaily" ("Day");
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_TelemetryDaily_ScenarioId"
            ON public."vrt_TelemetryDaily" ("ScenarioId");
        """,
    };

    /// <summary>SQL наката: объекты создаются идемпотентно, повтор не ломает схему.</summary>
    public static IReadOnlyList<string> UpSql => UpStatements;

    /// <summary>
    /// SQL отката: данные не удаляются. Если хотя бы в одной таблице есть строки, таблицы
    /// остаются, пишется предупреждение <c>RAISE NOTICE</c>, и миграция считается откатанной.
    /// Удаление выполняется только для пустых таблиц.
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
                'vrt_TelemetryOrder',
                'vrt_TelemetrySegment',
                'vrt_TelemetryAlternative',
                'vrt_TelemetrySnapshot',
                'vrt_TelemetryScenario',
                'vrt_TelemetryDaily']::text[]
            LOOP
                IF to_regclass(format('public.%I', target_table)) IS NULL THEN
                    CONTINUE;
                END IF;

                EXECUTE format('SELECT EXISTS (SELECT 1 FROM public.%I)', target_table) INTO has_rows;
                IF has_rows THEN
                    kept_tables := kept_tables || target_table;
                END IF;
            END LOOP;

            -- Есть данные: откат не удаляет их и не прерывается, история телеметрии сохраняется.
            IF array_length(kept_tables, 1) > 0 THEN
                RAISE NOTICE 'Откат 20261202100000_Stage45_Telemetry: в таблицах % есть данные, таблицы остаются, миграция считается откатанной', array_to_string(kept_tables, ', ');
                RETURN;
            END IF;

            -- Представления выгрузки зависят от таблиц и снимаются вместе с ними.
            -- Проверка на данные идет выше: непустые таблицы не трогаются.
            DROP VIEW IF EXISTS public."vw_TelemetryMetric";
            DROP VIEW IF EXISTS public."vw_TelemetryScenarioSummary";
            DROP VIEW IF EXISTS public."vw_TelemetrySegment";
            DROP VIEW IF EXISTS public."vw_TelemetryOrder";
            DROP TABLE IF EXISTS public."vrt_TelemetryDaily";
            DROP TABLE IF EXISTS public."vrt_TelemetryScenario";
            DROP TABLE IF EXISTS public."vrt_TelemetrySnapshot";
            DROP TABLE IF EXISTS public."vrt_TelemetryAlternative";
            DROP TABLE IF EXISTS public."vrt_TelemetrySegment";
            DROP TABLE IF EXISTS public."vrt_TelemetryOrder";
        END
        $$;
        """,
    };
}
