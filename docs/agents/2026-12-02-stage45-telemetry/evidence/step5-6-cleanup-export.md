# Этап 4.5, шаги 5 и 6: чистка по сроку хранения и скрипт выгрузки

Дата: 2 декабря 2026. Ветка: `ai/stage45-telemetry`.

## Что проверено в этой среде

| Проверка | Команда | Результат |
|---|---|---|
| Сборка без предупреждений | `dotnet build VR.RoutePlanner.sln -c Release` | предупреждений 0, ошибок 0 |
| Полный прогон | `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1` | Unit 784 из 784, Integration 64 из 64 |
| Чистка на стендовой базе | тесты `TelemetryCleanupTests` (Integration) | старые строки удалены, свежие остались, `vrt_TelemetryDaily` и `vrt_TelemetryScenario` не тронуты |
| Удаление пачками | `TelemetryCleanupTests.DeleteOlderThan_LargeTable_DeletedInSeveralBatches` | 2500 заказов удалены за 3 пачки по `TelemetryCleanupService.BatchSize` = 1000 |
| Ошибка базы не пробрасывается | `TelemetryCleanupServiceTests.CleanupAsync_DatabaseUnavailable_DoesNotThrowAndReportsFailure` | исключения нет, `Succeeded = false`, предупреждение в журнале |
| Запрет боевой базы в выгрузке | `export-telemetry.ps1 -Connection '...Database=rms...'` | `Выгрузка из боевой базы rms запрещена`, код 1 |
| Синтаксис скрипта | `Parser::ParseFile` через PowerShell 5.1 | ошибок разбора 0 |

Границы срока в тестах чистки далеки от текущей даты (1998 и 1999 год), поэтому данные
стенда в `vrp_telemetry` не затрагиваются.

## Что проверить владельцу

1. Выгрузка CSV и TSV на стенде: в этой среде `psql` не установлен (проверено поиском
   в `C:\Program Files`, `C:\Program Files (x86)`, `C:\tools`, `C:\PostgreSQL` и по `PATH`),
   поэтому `COPY ... TO STDOUT` и `-o` не выполнялись.

   ```powershell
   $env:Telemetry__ConnectionString = 'Host=192.168.89.131;Port=5432;Database=vrp_telemetry;Username=rms;Password=ntls'
   .\scripts\export-telemetry.ps1 -From 2026-12-01 -To 2026-12-02 -View vw_TelemetryOrder -Path .\telemetry-orders.csv
   .\scripts\export-telemetry.ps1 -From 2026-12-01 -To 2026-12-02 -View vw_TelemetryMetric -Format tsv -Path .\metric.tsv
   ```

   Ожидаемо: строка `Выгружено строк: N, файл: ..., формат: csv` и файл с заголовком;
   при отсутствии данных - `За период ... строк нет`, код 0.

2. Ручная чистка на стенде: вызвать `TelemetryCleanupService.CleanupAsync` (публичный метод),
   в журнале появится `Телеметрия: чистка старше ...: удалено заказов ... за N пачек.`
   Строки `vrt_TelemetryDaily` и `vrt_TelemetryScenario` должны остаться.

3. Фоновое расписание: сервис запускается раз в сутки (как расчет агрегатов), первый запуск -
   сразу при старте хоста, поэтому на стенде чистка отработает при первом запуске сервиса.
