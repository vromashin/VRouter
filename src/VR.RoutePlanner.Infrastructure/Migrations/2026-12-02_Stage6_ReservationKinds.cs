using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace VR.RoutePlanner.Infrastructure.Migrations;

/// <summary>
/// Этап 6, шаг 2: правила вида ресурса в резервах. Добавляет колонку <c>Kind</c> в
/// <c>vrt_Reservation</c>, делает ограничение <c>EX_vrt_Reservation_Resource_Time</c> частичным
/// (только эксклюзивные строки) и создает индекс <c>(ResourceId, Kind)</c> для проверки правил
/// направленных и параллельных ресурсов в транзакции. Скрипт идемпотентный, откат не теряет данные.
/// </summary>
[DbContext(typeof(Persistence.RoutePlannerDbContext))]
[Migration(MigrationId)]
public sealed class Stage6_ReservationKinds : Migration
{
    /// <summary>Идентификатор миграции.</summary>
    public const string MigrationId = "20261202180000_Stage6_ReservationKinds";

    /// <summary>Имя ограничения расписания.</summary>
    public const string ExclusionConstraint = "EX_vrt_Reservation_Resource_Time";

    /// <summary>Имя индекса правил вида ресурса.</summary>
    public const string ResourceKindIndex = "IX_vrt_Reservation_Resource_Kind";

    /// <summary>Таблица этапа: откат не удаляет ее данные.</summary>
    public static IReadOnlyList<string> Tables { get; } = new[] { "vrt_Reservation" };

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
        ALTER TABLE public."vrt_Reservation"
            ADD COLUMN IF NOT EXISTS "Kind" smallint NOT NULL DEFAULT 1;
        """,
        """
        DO $$
        BEGIN
            -- Прежнее ограничение запрещает пересечения всем строкам: у направленных и
            -- параллельных ресурсов интервалы пересекаются, их проверяет движок в транзакции.
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conname = 'EX_vrt_Reservation_Resource_Time'
                  AND pg_get_constraintdef(oid) NOT LIKE '%"Kind" = 1%'
            ) THEN
                ALTER TABLE public."vrt_Reservation"
                    DROP CONSTRAINT "EX_vrt_Reservation_Resource_Time";
            END IF;

            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint WHERE conname = 'EX_vrt_Reservation_Resource_Time'
            ) THEN
                ALTER TABLE public."vrt_Reservation"
                ADD CONSTRAINT "EX_vrt_Reservation_Resource_Time"
                EXCLUDE USING gist (
                    "ResourceId" WITH =,
                    tstzrange("StartTime", "EndTime", '[)') WITH &&
                ) WHERE ("Status" IN (1, 2) AND "Kind" = 1);
            END IF;
        END $$;
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_vrt_Reservation_Resource_Kind"
            ON public."vrt_Reservation" ("ResourceId", "Kind");
        """,
    };

    /// <summary>SQL наката: объекты создаются идемпотентно, повтор не ломает схему.</summary>
    public static IReadOnlyList<string> UpSql => UpStatements;

    /// <summary>
    /// SQL отката: резервы не удаляются. Ограничение возвращается ко прежнему виду, если в данных
    /// нет пересечений направленных строк; иначе частичное ограничение остается и пишется
    /// предупреждение <c>RAISE NOTICE</c>. Колонка <c>Kind</c> удаляется только у пустой таблицы.
    /// </summary>
    public static IReadOnlyList<string> DownSql => DownStatements;

    private static readonly string[] DownStatements =
    {
        """
        DO $$
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conname = 'EX_vrt_Reservation_Resource_Time'
                  AND pg_get_constraintdef(oid) LIKE '%"Kind" = 1%'
            ) THEN
                BEGIN
                    ALTER TABLE public."vrt_Reservation"
                        DROP CONSTRAINT "EX_vrt_Reservation_Resource_Time";

                    ALTER TABLE public."vrt_Reservation"
                    ADD CONSTRAINT "EX_vrt_Reservation_Resource_Time"
                    EXCLUDE USING gist (
                        "ResourceId" WITH =,
                        tstzrange("StartTime", "EndTime", '[)') WITH &&
                    ) WHERE ("Status" IN (1, 2));
                EXCEPTION WHEN exclusion_violation THEN
                    -- Пересечения направленных строк: блок выше откачен целиком вместе с DROP,
                    -- частичное ограничение остается на месте.
                    RAISE NOTICE 'Откат 20261202180000_Stage6_ReservationKinds: в vrt_Reservation есть пересечения видов ресурсов, ограничение остается частичным';
                END;
            END IF;
        END $$;
        """,
        """
        DROP INDEX IF EXISTS public."IX_vrt_Reservation_Resource_Kind";
        """,
        """
        DO $$
        DECLARE
            has_rows boolean;
        BEGIN
            IF to_regclass('public."vrt_Reservation"') IS NULL THEN
                RETURN;
            END IF;

            EXECUTE 'SELECT EXISTS (SELECT 1 FROM public."vrt_Reservation")' INTO has_rows;

            IF has_rows THEN
                RAISE NOTICE 'Откат 20261202180000_Stage6_ReservationKinds: в vrt_Reservation есть данные, колонка "Kind" остается';
                RETURN;
            END IF;

            ALTER TABLE public."vrt_Reservation" DROP COLUMN IF EXISTS "Kind";
        END $$;
        """,
    };
}
