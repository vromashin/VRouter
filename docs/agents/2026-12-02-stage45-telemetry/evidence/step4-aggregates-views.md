# Шаг 4: суточные агрегаты, представления выгрузки и хеш параметров маршрутизации

Дата: 2 декабря 2026. Ветка `ai/stage45-telemetry`, база `216178f`.

## Что сделано

- Расчет суточных агрегатов по дням и сценариям (`TelemetryAggregateCalculator`):
  заказы, завершенные, проваленные и отмененные, среднее, медиана, p95, p99 времени
  и ожидания, суммарный пробег, суммарные и средние репланы и конфликты, пропускная
  способность (завершенных в час за сутки), доли незавершенных и заблокированных.
  Перцентили считаются как `percentile_cont`: ранг `p * (n - 1)` с линейной интерполяцией.
- Фоновая запись раз в сутки (`TelemetryAggregateService`, вчерашние сутки UTC) и ручной
  пересчет за период (`TelemetryDailyRecalculator.RecalculateAsync`). Повторный расчет
  обновляет строку `vrt_TelemetryDaily` по ключу «день + сценарий», день без данных теряет строку.
- `J = w1*T + w2*D + w3*W + w4*R + w5*C` по весам `Telemetry:MetricWeights`
  (`TelemetryMetricScore`, `TelemetryDailyAggregate.Score`); значения пишутся в журнал расчета.
- Представления `vw_TelemetryOrder`, `vw_TelemetrySegment`, `vw_TelemetryScenarioSummary`,
  `vw_TelemetryMetric` созданы миграцией `20261202110000_Stage45_TelemetryViews`
  (`CREATE OR REPLACE VIEW`, откат удаляет только представления).
- `ParametersHash` считается по параметрам маршрутизации (`Routing`, `Routing:Cost`,
  `Routing:Segments`, `Routing:Reservation`) и версии сборки: `RoutingParametersFingerprint`.
  Параметры телеметрии в хеш больше не входят; значения передаются в наполнитель через
  `IOptions<RoutePlannerOptions>` и `IOptions<ReservationOptions>`.
- Откат миграции таблиц снимает зависимые представления внутри `DO`-блока после проверки
  на непустые таблицы, иначе PostgreSQL не дает удалить `vrt_TelemetryScenario`.

## Что проверено локально

```
dotnet build VR.RoutePlanner.sln -c Release --nologo -v q
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (дважды, exit 0)
  VR.RoutePlanner.Tests.Unit         не пройдено 0, пройдено 780, всего 780
  VR.RoutePlanner.Tests.Integration  не пройдено 0, пройдено  62, всего  62
  VR.RoutePlanner.Tests.Contracts    не пройдено 0, пройдено  13, всего  13
  VR.RoutePlanner.Tests.Simulation   не пройдено 0, пройдено   1, всего   1
  VR.RoutePlanner.Tests.Load         не пройдено 0, пройдено   1, всего   1
```

Интеграционный тест `TelemetryAggregateTests` работает на стендовой базе `vrp_telemetry`:
сеет сценарий, 5 заказов и участок, дважды пересчитывает агрегаты и сверяет значения таблицы
и всех четырех представлений; строки удаляются в `finally`.

## Проверяется владельцем

- Генерация SQL миграции: `dotnet ef migrations script` для `TelemetryDbContext` не запускался
  (миграции написаны вручную идемпотентным SQL, как в шагах 1-3). Проверить:
  `dotnet ef migrations script --context TelemetryDbContext --project src\VR.RoutePlanner.Infrastructure`.
- Ночной запуск расчета на стенде: в журнале строка «Телеметрия: агрегат ... J ...» раз в сутки,
  в `vrt_TelemetryDaily` появляется строка за вчерашние сутки. Доказательство:
  `TelemetryAggregateService.ExecuteAsync` (`docs`-файл шага, `src/VR.RoutePlanner.Infrastructure/Telemetry/TelemetryAggregateService.cs`).
- Выгрузка CSV/parquet (`scripts/export-telemetry.ps1`) в этом шаге не делалась: представления
  готовы, скрипт относится к следующему шагу.
