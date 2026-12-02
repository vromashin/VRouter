using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 4.5, представления выгрузки базы <c>vrp_telemetry</c>: <c>vw_TelemetryOrder</c>,
/// <c>vw_TelemetrySegment</c>, <c>vw_TelemetryScenarioSummary</c> и <c>vw_TelemetryMetric</c>.
/// Таблицы не меняются: представления только читают <c>vrt_TelemetryOrder</c>,
/// <c>vrt_TelemetrySegment</c> и <c>vrt_TelemetryScenario</c>. Скрипт идемпотентный:
/// <c>CREATE OR REPLACE VIEW</c> накатывается повторно без ошибок.
/// </summary>
[DbContext(typeof(Telemetry.TelemetryDbContext))]
[Migration(MigrationId)]
public sealed class Stage45_TelemetryViews : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261202110000_Stage45_TelemetryViews";

    /// <summary>Представления наката в порядке создания.</summary>
    public static IReadOnlyList<string> Views { get; } = new[]
    {
        "vw_TelemetryOrder",
        "vw_TelemetrySegment",
        "vw_TelemetryScenarioSummary",
        "vw_TelemetryMetric",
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

    /// <summary>
    /// SQL наката. <c>Day</c> это день <c>CreatedAt</c> в UTC; <c>Completed</c>, <c>Incomplete</c>
    /// и <c>Blocked</c> это признаки заказа: завершен, не завершен, имел конфликты резервов.
    /// <c>ThroughputPerHour</c> считается по фактической длительности периода: от создания первого
    /// завершенного заказа до завершения последнего в границах суток, минимум одна минута.
    /// Веса <c>J</c> в <c>vw_TelemetryMetric</c> берутся из <c>vrt_TelemetryScenario.Parameters</c>
    /// по ключу <c>MetricWeights</c>, а без сценария или без этого ключа равны единице, как
    /// значение по умолчанию <c>Telemetry:MetricWeights</c>.
    /// </summary>
    public static IReadOnlyList<string> UpSql => UpStatements;

    /// <summary>SQL отката: представления удаляются, таблицы остаются как есть.</summary>
    public static IReadOnlyList<string> DownSql => DownStatements;

    private static readonly string[] UpStatements =
    {
        """
        CREATE OR REPLACE VIEW public."vw_TelemetryOrder" AS
        SELECT
            o."Id",
            o."OrderId",
            o."TaskId",
            o."RobotId",
            o."ScenarioId",
            o."MapVersionId",
            o."StartNodeId",
            o."TargetNodeId",
            o."PlannedDistanceMeters",
            o."PlannedDurationSeconds",
            o."PlannedWaitingSeconds",
            o."CalculationTimeMs",
            o."ActualDurationSeconds",
            o."ActualWaitingSeconds",
            o."ActualDistanceMeters",
            o."Stops",
            o."Replans",
            o."Conflicts",
            o."Status",
            o."FailureReason",
            o."AlgorithmVersion",
            o."ParametersHash",
            o."CreatedAt",
            o."CompletedAt",
            (o."CreatedAt" AT TIME ZONE 'UTC')::date AS "Day",
            (o."Status" = 'Completed') AS "Completed",
            (o."CompletedAt" IS NULL) AS "Incomplete",
            (o."Conflicts" > 0) AS "Blocked",
            COALESCE(o."ActualDurationSeconds", o."PlannedDurationSeconds") AS "DurationSeconds",
            COALESCE(o."ActualWaitingSeconds", o."PlannedWaitingSeconds") AS "WaitingSeconds",
            COALESCE(o."ActualDistanceMeters", o."PlannedDistanceMeters") AS "TravelMeters"
        FROM public."vrt_TelemetryOrder" AS o;
        """,
        """
        CREATE OR REPLACE VIEW public."vw_TelemetrySegment" AS
        SELECT
            s."Id",
            s."OrderId",
            s."RobotId",
            s."Sequence",
            s."FirstNodeSequenceId",
            s."LastNodeSequenceId",
            s."PlannedStart",
            s."PlannedEnd",
            s."ActualStart",
            s."ActualEnd",
            s."WaitSeconds",
            s."ResourceCount",
            s."Status",
            s."Reason",
            o."ScenarioId",
            (o."CreatedAt" AT TIME ZONE 'UTC')::date AS "Day",
            EXTRACT(EPOCH FROM (s."ActualStart" - s."PlannedStart")) AS "StartDelaySeconds",
            EXTRACT(EPOCH FROM (s."ActualEnd" - s."PlannedEnd")) AS "EndDelaySeconds",
            EXTRACT(EPOCH FROM (s."ActualEnd" - s."ActualStart")) AS "ActualSeconds"
        FROM public."vrt_TelemetrySegment" AS s
        LEFT JOIN public."vrt_TelemetryOrder" AS o ON o."OrderId" = s."OrderId";
        """,
        """
        CREATE OR REPLACE VIEW public."vw_TelemetryScenarioSummary" AS
        SELECT
            (o."CreatedAt" AT TIME ZONE 'UTC')::date AS "Day",
            o."ScenarioId",
            count(*)::integer AS "Orders",
            count(*) FILTER (WHERE o."Status" = 'Completed')::integer AS "OrdersCompleted",
            count(*) FILTER (WHERE o."Status" = 'Failed')::integer AS "OrdersFailed",
            count(*) FILTER (WHERE o."Status" = 'Cancelled')::integer AS "OrdersCancelled",
            count(*) FILTER (WHERE o."CompletedAt" IS NULL)::integer AS "OrdersIncomplete",
            count(*) FILTER (WHERE o."Conflicts" > 0)::integer AS "OrdersBlocked",
            COALESCE(avg(o."ActualDurationSeconds"), 0) AS "AverageDurationSeconds",
            COALESCE(percentile_cont(0.5) WITHIN GROUP (ORDER BY o."ActualDurationSeconds"), 0) AS "MedianDurationSeconds",
            COALESCE(percentile_cont(0.95) WITHIN GROUP (ORDER BY o."ActualDurationSeconds"), 0) AS "P95DurationSeconds",
            COALESCE(percentile_cont(0.99) WITHIN GROUP (ORDER BY o."ActualDurationSeconds"), 0) AS "P99DurationSeconds",
            COALESCE(avg(o."ActualWaitingSeconds"), 0) AS "AverageWaitingSeconds",
            COALESCE(percentile_cont(0.5) WITHIN GROUP (ORDER BY o."ActualWaitingSeconds"), 0) AS "MedianWaitingSeconds",
            COALESCE(percentile_cont(0.95) WITHIN GROUP (ORDER BY o."ActualWaitingSeconds"), 0) AS "P95WaitingSeconds",
            COALESCE(percentile_cont(0.99) WITHIN GROUP (ORDER BY o."ActualWaitingSeconds"), 0) AS "P99WaitingSeconds",
            COALESCE(sum(COALESCE(o."ActualDistanceMeters", 0)), 0) AS "DistanceMeters",
            COALESCE(sum(o."Replans"), 0)::integer AS "Replans",
            COALESCE(sum(o."Conflicts"), 0)::integer AS "Conflicts",
            (count(*) FILTER (WHERE o."Status" = 'Completed')::double precision
                / (GREATEST(
                    EXTRACT(EPOCH FROM (
                        LEAST(
                            max(o."CompletedAt") FILTER (WHERE o."Status" = 'Completed'),
                            ((((o."CreatedAt" AT TIME ZONE 'UTC')::date) + 1)::timestamp AT TIME ZONE 'UTC')
                        )
                        - GREATEST(
                            min(o."CreatedAt") FILTER (WHERE o."Status" = 'Completed'),
                            (((o."CreatedAt" AT TIME ZONE 'UTC')::date)::timestamp AT TIME ZONE 'UTC')
                        )
                    )),
                    60) / 3600.0)) AS "ThroughputPerHour",
            (count(*) FILTER (WHERE o."CompletedAt" IS NULL)::double precision / count(*)::double precision) AS "IncompleteShare",
            (count(*) FILTER (WHERE o."Conflicts" > 0)::double precision / count(*)::double precision) AS "BlockedShare"
        FROM public."vrt_TelemetryOrder" AS o
        GROUP BY (o."CreatedAt" AT TIME ZONE 'UTC')::date, o."ScenarioId";
        """,
        """
        CREATE OR REPLACE VIEW public."vw_TelemetryMetric" AS
        SELECT
            summary."Day",
            summary."ScenarioId",
            scenario."Name" AS "ScenarioName",
            summary."Orders",
            summary."OrdersCompleted",
            summary."OrdersFailed",
            summary."OrdersCancelled",
            summary."IncompleteShare",
            summary."BlockedShare",
            summary."ThroughputPerHour",
            summary."AverageDurationSeconds" AS "T",
            (summary."DistanceMeters" / NULLIF(summary."Orders", 0)) AS "D",
            summary."AverageWaitingSeconds" AS "W",
            (summary."Replans"::double precision / NULLIF(summary."Orders", 0)) AS "R",
            (summary."Conflicts"::double precision / NULLIF(summary."Orders", 0)) AS "C",
            weights."W1" AS "W1",
            weights."W2" AS "W2",
            weights."W3" AS "W3",
            weights."W4" AS "W4",
            weights."W5" AS "W5",
            COALESCE(
                (weights."W1" * summary."AverageDurationSeconds")
                + (weights."W2" * (summary."DistanceMeters" / NULLIF(summary."Orders", 0)))
                + (weights."W3" * summary."AverageWaitingSeconds")
                + (weights."W4" * (summary."Replans"::double precision / NULLIF(summary."Orders", 0)))
                + (weights."W5" * (summary."Conflicts"::double precision / NULLIF(summary."Orders", 0))),
                0) AS "Score"
        FROM public."vw_TelemetryScenarioSummary" AS summary
        LEFT JOIN public."vrt_TelemetryScenario" AS scenario ON scenario."Id" = summary."ScenarioId"
        CROSS JOIN LATERAL (
            SELECT
                CASE
                    WHEN jsonb_typeof(scenario."Parameters" -> 'MetricWeights') = 'array'
                        AND jsonb_array_length(scenario."Parameters" -> 'MetricWeights') = 5
                        AND jsonb_typeof(scenario."Parameters" -> 'MetricWeights' -> 0) = 'number'
                    THEN (scenario."Parameters" -> 'MetricWeights' ->> 0)::double precision
                    ELSE 1
                END AS "W1",
                CASE
                    WHEN jsonb_typeof(scenario."Parameters" -> 'MetricWeights') = 'array'
                        AND jsonb_array_length(scenario."Parameters" -> 'MetricWeights') = 5
                        AND jsonb_typeof(scenario."Parameters" -> 'MetricWeights' -> 1) = 'number'
                    THEN (scenario."Parameters" -> 'MetricWeights' ->> 1)::double precision
                    ELSE 1
                END AS "W2",
                CASE
                    WHEN jsonb_typeof(scenario."Parameters" -> 'MetricWeights') = 'array'
                        AND jsonb_array_length(scenario."Parameters" -> 'MetricWeights') = 5
                        AND jsonb_typeof(scenario."Parameters" -> 'MetricWeights' -> 2) = 'number'
                    THEN (scenario."Parameters" -> 'MetricWeights' ->> 2)::double precision
                    ELSE 1
                END AS "W3",
                CASE
                    WHEN jsonb_typeof(scenario."Parameters" -> 'MetricWeights') = 'array'
                        AND jsonb_array_length(scenario."Parameters" -> 'MetricWeights') = 5
                        AND jsonb_typeof(scenario."Parameters" -> 'MetricWeights' -> 3) = 'number'
                    THEN (scenario."Parameters" -> 'MetricWeights' ->> 3)::double precision
                    ELSE 1
                END AS "W4",
                CASE
                    WHEN jsonb_typeof(scenario."Parameters" -> 'MetricWeights') = 'array'
                        AND jsonb_array_length(scenario."Parameters" -> 'MetricWeights') = 5
                        AND jsonb_typeof(scenario."Parameters" -> 'MetricWeights' -> 4) = 'number'
                    THEN (scenario."Parameters" -> 'MetricWeights' ->> 4)::double precision
                    ELSE 1
                END AS "W5"
        ) AS weights;
        """,
    };

    private static readonly string[] DownStatements =
    {
        """
        DROP VIEW IF EXISTS public."vw_TelemetryMetric";
        """,
        """
        DROP VIEW IF EXISTS public."vw_TelemetryScenarioSummary";
        """,
        """
        DROP VIEW IF EXISTS public."vw_TelemetrySegment";
        """,
        """
        DROP VIEW IF EXISTS public."vw_TelemetryOrder";
        """,
    };
}
