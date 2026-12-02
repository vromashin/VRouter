# Этап 4.5, шаг 1: конфигурация, контекст и миграции `vrp_telemetry`

Дата: 2 декабря 2026. Ветка: `ai/stage45-telemetry` от `ai/stage4-fixes` (572f6b2).

## Вывод сборки

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

## Вывод тестов

```
.\scripts\test.ps1
Пройден!   : не пройдено 0, пройдено   1, пропущено 0, всего   1 - VR.RoutePlanner.Tests.Simulation.dll
Пройден!   : не пройдено 0, пройдено  13, пропущено 0, всего  13 - VR.RoutePlanner.Tests.Contracts.dll
Пройден!   : не пройдено 0, пройдено   1, пропущено 0, всего   1 - VR.RoutePlanner.Tests.Load.dll
Пройден!   : не пройдено 0, пройдено 736, пропущено 0, всего 736 - VR.RoutePlanner.Tests.Unit.dll
Пройден!   : не пройдено 0, пройдено  58, пропущено 0, всего  58 - VR.RoutePlanner.Tests.Integration.dll
```

Интеграционных тестов было 55, стало 58: добавлены `TelemetryMigrationTests` (накат, откат
непустых таблиц, откат пустых таблиц с повторным накатом). База `vrp_telemetry` на 131
используется как есть, схема `rms` не менялась.

## Что проверяется тестами

- `TelemetryOptionsTests` — значения по умолчанию, положительность всех числовых параметров,
  разбор весов из строки `1,1,1,1,1`, пустая строка подключения выключает телеметрию.
- `TelemetryRegistrationTests` — при пустой строке фабрика `TelemetryDbContext` не регистрируется,
  при заданной регистрируется со своей историей миграций; невалидные значения падают на старте.
- `TelemetryModelMappingTests` — таблицы, колонки и индексы модели совпадают со SQL миграции,
  миграция принадлежит только `TelemetryDbContext` и неизвестна контексту базы `rms`,
  откат содержит защиту от удаления непустых таблиц.
- `TelemetryMigrationTests` — реальный PostgreSQL, база `vrp_telemetry`: накат создает шесть
  таблиц и `__EFMigrationsHistory_Telemetry`, откат с данными прерывается и данные остаются.

## Что проверяет владелец

- Применение миграции на стенде: `dotnet ef` для `TelemetryDbContext` не настроен
  (нет design-time фабрики и снапшота), накат идет через `TelemetryMigrationRunner.ApplyAsync`
  или идемпотентный SQL `Stage45_Telemetry.UpSql` из тестов.
- Строка `Telemetry:ConnectionString` в конфигурации стенда (в репозиторий не добавлялась).
