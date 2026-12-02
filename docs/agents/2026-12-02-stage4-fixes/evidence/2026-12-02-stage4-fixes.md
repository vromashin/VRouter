# Этап 4: три замечания контролера — доказательства

Ветка `ai/stage4-fixes`, коммит `5559585` (HEAD до правки `6a7415f`).

## Что проверено в этой сессии

| Проверка | Команда | Результат |
| --- | --- | --- |
| Сборка решения | `dotnet build VR.RoutePlanner.sln -c Release` | успешно, предупреждений 0, ошибок 0 |
| Полный набор тестов, прогон 1 | `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1` | unit 676/676, integration 55/55, contracts 13/13, load 1/1, simulation 1/1, провалов 0 |
| Полный набор тестов, прогон 2 | то же | те же счетчики, провалов 0 |

## Что закрыто

1. `Down` миграции `2026-12-01_Stage4_RouteSegment.cs` удаляет `vrt_RouteSegment` только пустой,
   на непустой таблице поднимает исключение (`RAISE EXCEPTION`) и оставляет данные.
   Тесты: `Stage4RouteSegmentMigrationTests` (SQL отката), `RouteSegmentMigrationDownTests`
   (реальный PostgreSQL: непустая таблица -> исключение и таблица жива; пустая -> удаление),
   `MigrationScriptTests.GenerateScript_DropsRouteSegmentWhenReverting` (в скрипте отката нет
   безусловного `DROP TABLE IF EXISTS public."vrt_RouteSegment"`).
2. Отказ резерва следующего участка (`RobotOrderService.ExtendSegmentAsync`) переводит участок в
   `FAILED` (не остается в `PLANNED`), причина с ресурсом и владельцем уходит в журнал; выдаваемые
   участки пересобираются без `FAILED`, поэтому повтор на новом достигнутом узле создает новый
   участок (`OrderId:<N+1>`) от границы последнего доставленного. Тесты:
   `Enabled_NextSegmentReserveFails_NoContinuationAndRobotWaitsAtSegmentEnd`,
   `Enabled_NextSegmentReserveFails_RetryCreatesNewSegment`.
3. Завершение заказа закрывает прошедшие участки как `COMPLETED`, а не `RELEASED`
   (`SegmentOrderFlow.CompleteAsync` получает номер последнего пройденного узла). `RESERVED`
   проходит через `IN_PROGRESS`, потому что перехода `RESERVED -> COMPLETED` в автомате нет.
   Тесты: `Complete_ReservedSegment_LastNodePassed_BecomesCompleted`,
   `Complete_ReservedSegment_LastNodeNotPassed_IsReleased`,
   `Enabled_OrderCompleted_LastNodePassed_SegmentBecomesCompleted`,
   `Enabled_OrderCompleted_SegmentNotPassed_BecomesReleased`.

## Что проверяет владелец (в роли агента не проверить)

- Реальный откат миграции на рабочей БД `rms`: `dotnet ef database update <предыдущая миграция>`
  на непустой `vrt_RouteSegment` должен упасть с сообщением `Откат 20261201130000_Stage4_RouteSegment
  отменен...`, а строки таблицы остаться. Доказательство — этот файл и
  `tests/VR.RoutePlanner.Tests.Integration/Migrations/RouteSegmentMigrationDownTests.cs`
  (там же проверено на `rms_vrp_test`).
- Поведение на стенде двух роботов: после отказа резерва участок в `vrt_RouteSegment` должен иметь
  `Status = 7` (`FAILED`), а на следующем `state` с новым узлом появиться строка со следующим номером.
  Доказательство — `tests/VR.RoutePlanner.Tests.Unit/Robots/SegmentOrderDeliveryTests.cs`.

## Замечание по стенду

Тестовый прогон на `rms_vrp_test` до этой правки удалил таблицу `vrt_RouteSegment` (старый `Down`),
поэтому интеграционные тесты набора падали: строка истории миграций осталась, `MigrateAsync` таблицу
не создает. Теперь откат не удаляет непустую таблицу, а `RouteSegmentMigrationDownTests` сам
восстанавливает таблицу из идемпотентного наката, если ее нет.
