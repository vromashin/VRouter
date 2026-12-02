# Этап 6, шаг 1: сборка, тесты, доказательства

Ветка `ai/stage6-traffic`, база от `93dabca` (`ai/stage45-telemetry`).

## Сборка

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

## Полный прогон на живой базе (дважды подряд)

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1        # первый прогон
Пройден!: не пройдено 0, пройдено 838, пропущено 0, всего 838 — Tests.Unit
Пройден!: не пройдено 0, пройдено  67, пропущено 0, всего  67 — Tests.Integration
Пройден!: не пройдено 0, пройдено  13, пропущено 0, всего  13 — Tests.Contracts
Пройден!: не пройдено 0, пройдено   1, пропущено 0, всего   1 — Tests.Load
Пройден!: не пройдено 0, пройдено   1, пропущено 0, всего   1 — Tests.Simulation

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1        # второй прогон
Те же результаты: 0 не пройдено во всех пяти сборках (838 / 67 / 13 / 1 / 1).
```

Пропущенных тестов нет: переменные стенда заданы, интеграционные проверки шли на `rms_vrp_test`.
Боевая база `rms` в тестах не участвует.

## Что проверяет миграция 20261202120000_Stage6_Traffic

* Колонки `Kind`, `Capacity`, `AxisDirection`, `ClearanceMeters`, `WaitPointNodeId` в
  `vrt_TrafficResourceEdge`; `Kind`, `Capacity`, `WaitPointNodeId` в `vrt_TrafficResourceNode`.
* Таблица `vrt_TrafficConflict` (`Id`, `FirstResourceId`, `SecondResourceId`, `Kind`, `CreatedAt`),
  уникальный индекс `UQ_vrt_TrafficConflict_Pair_Kind`, индекс `IX_vrt_TrafficConflict_Second`.
* Накат идемпотентный (`ADD COLUMN IF NOT EXISTS`, `CREATE TABLE/INDEX IF NOT EXISTS`).
* Откат: если хотя бы в одной из трех таблиц есть строки, пишется `RAISE NOTICE` и ничего не удаляется
  (правило телеметрии); пустые таблицы — удаляются колонки и `vrt_TrafficConflict`.

Проверки в коде: `tests/VR.RoutePlanner.Tests.Integration/Migrations/TrafficMigrationTests.cs`
(`Up_CreatesColumnsAndConflictTable_Idempotently`, `Down_ConflictTableHasRows_KeepsSchemaAndData`,
`Down_EmptyTables_DropsConflictTableAndColumns`), сверка модели с базой —
`ModelSchemaTests` (`SchemaComparison`).

## Что проверить владельцу самому

* Откат на копии боевой базы: `dotnet ef database update` не используется, откат выполняется
  скриптом `Stage6_Traffic.DownSql` под advisory lock сервиса. Скрипт: `2026-12-02_Stage6_Traffic.cs`.
* Накат на боевой `rms` после выкладки: проверить, что строки `vrt_TrafficResourceEdge`
  пересчитаны прогревом карты (старые строки получают `Kind = 1` из `DEFAULT 1`).
* Прогон миграции на реальном объеме ресурсов: время `ALTER TABLE ... ADD COLUMN ... DEFAULT 1`
  на таблице `vrt_TrafficResourceEdge`. Доказательство — план `EXPLAIN` и лог `MigrationRunner`.
