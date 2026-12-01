-- Этап 4, шаг 3: таблица участков маршрута. Источник: src/VR.RoutePlanner.Infrastructure/Migrations/2026-12-01_Stage4_RouteSegment.cs
-- Миграция идемпотентная: повторный прогон не ломает базу.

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

CREATE UNIQUE INDEX IF NOT EXISTS "UQ_vrt_RouteSegment_IdempotencyKey"
    ON public."vrt_RouteSegment" ("IdempotencyKey");

CREATE INDEX IF NOT EXISTS "IX_vrt_RouteSegment_Robot_Status"
    ON public."vrt_RouteSegment" ("RobotId", "Status");

CREATE INDEX IF NOT EXISTS "IX_vrt_RouteSegment_Order_Sequence"
    ON public."vrt_RouteSegment" ("OrderId", "Sequence");

-- Статусы: 1 PLANNED, 2 RESERVED, 3 RELEASED, 4 IN_PROGRESS, 5 COMPLETED, 6 CANCELLED, 7 FAILED.
-- Откат:
-- DROP TABLE IF EXISTS public."vrt_RouteSegment";
