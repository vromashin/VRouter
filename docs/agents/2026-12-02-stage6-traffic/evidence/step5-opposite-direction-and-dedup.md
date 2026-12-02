# Шаг 5: встречное движение на любом ресурсе, консервативная классификация, одна строка ресурса на профиль

Дата: 2026-12-02. Ветка `ai/stage6-traffic`.

## Что изменено в поведении

1. `ReservationRules.Evaluate` блокирует встречное направление на любом рёберном ресурсе
   (`DIRECTIONAL` и `PARALLEL`), независимо от `Kind` и `Capacity`. Вместимость больше
   единицы разрешает только попутное движение: `CapacityConflict` считает попутные резервы.
   `ReservationDirections.Resolve` теперь возвращает направление 1/2 и для `PARALLEL`
   (иначе встречу не с чем сравнивать); `null` остаётся только у `EXCLUSIVE`.
2. `ResourceClassifier.ClassifyCorridor` принимает `double?`: неизвестная или не измеренная
   по данным карты ширина даёт `DIRECTIONAL` с вместимостью 1. `WidthSource=Default`,
   отсутствие траектории/растра и общий `ManualCorridorWidth` без привязки к коридору
   карты считаются неизмеренной шириной (`Known=false`), класс в этом случае не шире C1.
3. `TrafficResourceBuilder` пишет одну строку `TrafficResourceEdge` на пару
   (ребро, профиль): строка `BACKWARD` больше не создаётся. Направление перегона задаёт
   план заказа, обратное направление двустороннего ребра достраивается при чтении
   (`ResourceEdgeRepository`, `TrafficResourceLookup`), ось ребра хранится одна.

## Проверки

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 1)
Пройден! : не пройдено 0, пройдено 884, пропущено 0, всего 884 - VR.RoutePlanner.Tests.Unit.dll
Пройден! : не пройдено 0, пройдено  73, пропущено 0, всего  73 - VR.RoutePlanner.Tests.Integration.dll
Пройден! : не пройдено 0, пройдено  13, пропущено 0, всего  13 - VR.RoutePlanner.Tests.Contracts.dll
```

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 2)
Пройден! : не пройдено 0, пройдено 884, пропущено 0, всего 884 - VR.RoutePlanner.Tests.Unit.dll
Пройден! : не пройдено 0, пройдено  73, пропущено 0, всего  73 - VR.RoutePlanner.Tests.Integration.dll
Пройден! : не пройдено 0, пройдено  13, пропущено 0, всего  13 - VR.RoutePlanner.Tests.Contracts.dll
```

## Новые тесты

- `ReservationEngineTests.TryReserveAsync_ParallelOppositeDirection_BlockedDespiteCapacity` (unit):
  встречный резерв на `PARALLEL` с вместимостью 3 блокируется, отказ указывает владельца.
- `ReservationEngineTests.TryReserveAsync_ParallelBelowCapacity_Accepted` (unit):
  попутное движение в пределах вместимости разрешено.
- `TrafficResourceBuilderTests.BuildAsync_UnknownWidth_GivesDirectionalResourceWithOneSlot`:
  неизвестная ширина даёт `DIRECTIONAL`, вместимость 1, класс C1, `ClearanceMeters = null`.
- `TrafficResourceBuilderTests.BuildAsync_ManualWidthWithoutCorridor_TreatsWidthAsUnknown`:
  общий `ManualCorridorWidth` без коридора карты не делает коридор широким.
- `TrafficResourceBuilderTests.BuildAsync_SingleBidirectionalEdge_CreatesEdgeAndNodeResources`:
  дублей строк ресурса на пару (ребро, профиль) не создаётся.
- `ReservationDirectionsTests.Resolve_Parallel_ComparesAxisLikeDirectional`:
  направление считается и для `PARALLEL`.

## Что проверить владельцу (вне роли агента)

1. `vrt_TrafficResourceEdge` после пересчёта ресурсов карты 801 на стенде: одна строка на
   пару (`EdgeId`, `AgvProfile`), строк `Direction = 'BACKWARD'` больше нет, `Kind` и
   `Capacity` у профилей одинаковых рёбер совпадают. Запрос в `docs/agents/2026-12-02-stage6-traffic/stuck-diag.sh`
   (SQL о ресурсах), доказательство по шагу — этот файл, раздел «Проверки».
2. Сценарий `98001` (`wa148 → wa187`) против `98002` на `wa187`: второй робот должен получить
   отказ `Blocked` с указанием владельца ресурса, а не разрешение войти в коридор.
   Проверяется запуском сервиса на стенде (в роли агента запуск запрещён).
3. Если на стенде таблица `vrt_Reservation` содержит старые строки с `Kind = 3` без
   `Direction`, встречные резервы по ним блокируются консервативно (направление неизвестно).
   Это осознанное поведение; проверить по логу отказов `Direction`.
