# Правки по замечаниям контролера: откат миграции, полнота телеметрии, окно пропускной способности

Дата: 2026-12-03. Ветка `ai/stage45-telemetry`, база `6d1fc32`.

## 1. Откат миграции не падает при данных

`src/VR.RoutePlanner.Infrastructure/Migrations/2026-12-02_Stage45_Telemetry.cs`, блок `DO $$` в `DownSql`:
`RAISE EXCEPTION` заменен на сбор непустых таблиц и `RAISE NOTICE` с `RETURN`. Таблицы и данные
остаются, представления не снимаются, миграция считается откатанной. Удаление выполняется
только когда все шесть таблиц пусты.

Доказательства:
- `tests/VR.RoutePlanner.Tests.Integration/Telemetry/TelemetryMigrationTests.cs`,
  `Down_WithRows_KeepsTablesAndData`: откат с строкой в `vrt_TelemetryOrder` не бросает исключение,
  строка на месте, повторный откат тоже без ошибок.
- `tests/VR.RoutePlanner.Tests.Unit/Telemetry/TelemetryModelMappingTests.cs`,
  `DownScript_DropsOnlyTelemetryTablesAndGuardsData`: в `DownSql` есть `RAISE NOTICE`, нет `RAISE EXCEPTION`.
- `TelemetryMigrationTests.Down_WithEmptyTables_DropsAndUpRestores`: пустой откат удаляет таблицы,
  повторный накат `UpSql` + `Stage45_TelemetryViews.UpSql` возвращает таблицы и представления.

## 2. Полнота телеметрии после рестарта

`src/VR.RoutePlanner.Application/Telemetry/OrderTelemetryRecorder.cs`:
- ключ строки заказа `OrderRowId(orderId)` = `Guid` из SHA-256 `OrderId` (версия 5 по RFC 4122);
  плановая и фактическая записи дают один и тот же `Id`, поэтому upsert писателя обновляет
  строку, а память процесса больше не нужна;
- при завершении без плановой записи строка создается методом `BaseRecord(order)` из
  `vrt_RobotOrder`: `OrderId`, робот, `CreatedAt`, причина, статус, `CompletedAt`, фактические
  время/остановки/перепланирования;
- `_states` остался только для накопления ожидания, пробега и остановок по потоку `state`.

Доказательства (`tests/VR.RoutePlanner.Tests.Unit/Telemetry/OrderTelemetryRecorderTests.cs`):
- `ЗавершениеБезПлановойЗаписиСоздаетСтрокуСФактическимиПоказателями`;
- `ПовторноеЗавершениеОбновляетТуЖеСтроку` (две записи, один `Id`);
- `КлючСтрокиЗаказаНеЗависитОтПамятиПроцесса` (второй наполнитель дает тот же `Id`, что первый);
- `ЗаглушкаВыключеннойТелеметрииОшибокНеДает` — выключенная телеметрия ничего не ломает.

## 3. Пропускная способность по реальному окну

`src/VR.RoutePlanner.Infrastructure/Migrations/2026-12-02_Stage45_TelemetryViews.cs`,
`vw_TelemetryScenarioSummary`: `ThroughputPerHour` = завершенные / фактический период, где период
это `max(CompletedAt) - min(CreatedAt)` по завершенным заказам группы, обрезанный границами суток
UTC и не меньше 60 секунд. `src/VR.RoutePlanner.Application/Telemetry/TelemetryAggregates.cs`:
`TelemetryAggregateCalculator.ThroughputPerHour(items, day)` считает то же самое для `vrt_TelemetryDaily`.

Доказательства:
- `tests/VR.RoutePlanner.Tests.Unit/Telemetry/TelemetryAggregateCalculatorTests.cs`,
  `Throughput_UsesActualPeriodOfSample`: шесть заказов за 10 минут дают 36 в час, а не 6 / 24;
  `Throughput_ClipsPeriodToDayBoundaries`: заказ 23:55 -> 00:05 дает 12 в час (5 минут в границах суток);
- `tests/VR.RoutePlanner.Tests.Integration/Telemetry/TelemetryAggregateTests.cs`: ожидания
  240, 300 и 300 в час для суточного агрегата и представления (было 4 / 24, 5 / 24, 5 / 24).

## Проверки

- `dotnet build VR.RoutePlanner.sln -c Release` -> 0 предупреждений, 0 ошибок.
- `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1` дважды подряд:
  Unit 799/799, Integration 64/64, Contracts 13/13, Load 1/1, Simulation 1/1, пропущенных 0.
