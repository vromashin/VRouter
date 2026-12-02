# Этап 6, шаг 2: вид ресурса в резервах

Дата: 2 декабря 2026. Ветка `ai/stage6-traffic`, база `036e569`.

## Что сделано

- `vrt_Reservation.Kind` (smallint, по умолчанию 1), индекс `IX_vrt_Reservation_Resource_Kind`.
- `EX_vrt_Reservation_Resource_Time` стал частичным: `WHERE ("Status" IN (1, 2) AND "Kind" = 1)`.
- Движок резервов: под `SELECT ... FOR UPDATE` по строке `vrt_TrafficResource` проверяет встречное
  направление на направленном ресурсе, вместимость параллельного ресурса и резервы на ресурсах
  из `vrt_TrafficConflict`; при конфликте возвращает `Blocked` с владельцем.
- Направление резерва (`Direction` 1/2) считается сравнением оси ребра с направлением перегона
  (`ReservationDirections.Resolve`), окна `TrafficCoordinator` несут `Kind`, `Capacity`, `Direction`.
- Пересчет ресурсов карты удаляет `vrt_TrafficConflict` по всем ресурсам версии карты.

## Сборка и тесты

```
dotnet build VR.RoutePlanner.sln -c Release --nologo -v q
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (первый прогон)
Пройден!   : не пройдено 0, пройдено 867, пропущено 0, всего 867 - VR.RoutePlanner.Tests.Unit.dll (net9.0)
Пройден!   : не пройдено 0, пройдено  73, пропущено 0, всего  73 - VR.RoutePlanner.Tests.Integration.dll (net9.0)

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (второй прогон)
Пройден!   : не пройдено 0, пройдено 867, пропущено 0, всего 867 - VR.RoutePlanner.Tests.Unit.dll (net9.0)
Пройден!   : не пройдено 0, пройдено  73, пропущено 0, всего  73 - VR.RoutePlanner.Tests.Integration.dll (net9.0)
```

Интеграционные тесты шли на `rms_vrp_test` из `VRP_RMS_CONNECTION` (пропусков 0), боевая `rms`
не затрагивалась.

## Новые тесты

- `ReservationDirectionsTests` (юнит): направление по оси ребра, без оси, чужие виды ресурса.
- `Stage6ReservationKindsMigrationTests` (юнит): текст наката и отката.
- `Traffic.ReservationEngineTests` (юнит, SQLite): одинаковое и встречное направление, вместимость
  параллельного ресурса, конфликт через матрицу, запись `Kind`/`Direction`, эксклюзив без правил.
- `Traffic.ReservationEngineTests` (интеграционные, PostgreSQL): встречное направление блокируется,
  одинаковое проходит, параллельный ресурс держит `Capacity`, матрица блокирует соседний ресурс.
- `ReservationKindMigrationTests` (интеграционные): частичное ограничение разрешает пересечения
  направленных строк и по-прежнему запрещает эксклюзивные; откат сохраняет резервы.

## Что проверить владельцу

- `dotnet ef database update` на стенде: миграция `20261202180000_Stage6_ReservationKinds` не
  проверялась через EF CLI, только через `Database.MigrateAsync` в интеграционных тестах.
- После наката на стенд убедиться, что старые резервы получили `Kind = 1` и их не блокирует
  частичное ограничение: `select "Kind", count(*) from "vrt_Reservation" group by 1;`
