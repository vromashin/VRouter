# Этап 4, шаг 2: безопасные интервалы и учет резервов

Дата: 1 декабря 2026. Ветка `ai/stage4-segments`, база `0c8dad1` (шаг 1).

## Что добавлено

| Файл | Назначение |
|---|---|
| `src/VR.RoutePlanner.Application/Traffic/ActiveReservationQuery.cs` | Запрос активных резервов: версия карты, набор ресурсов, интервал |
| `src/VR.RoutePlanner.Application/Traffic/IReservationEngine.cs` | Метод `GetActiveAsync` |
| `src/VR.RoutePlanner.Infrastructure/Traffic/ReservationEngine.cs` | Реализация на EF: только `RESERVED`/`OCCUPIED`, только своя карта, время сверяется в памяти |
| `src/VR.RoutePlanner.Application/Traffic/SegmentRoutePlanner.cs` | Расчет времен, ожидание в безопасной точке, обход по порогу, отказ `Blocked` с ресурсом и владельцем |
| `src/VR.RoutePlanner.Application/Traffic/SegmentTimelineCache.cs` | Расчет времен по роботу, чтобы диспетчер трафика брал окна ресурсов |
| `src/VR.RoutePlanner.Application/Traffic/TrafficCoordinator.cs` | При `Routing:Segments:Enabled=true` окна по ресурсам из расчета, при `false` прежнее окно на весь горизонт |
| `src/VR.RoutePlanner.Application/Planning/RoutePlanRequest.cs`, `AStarPathPlanner.cs` | Обход с запретом мешающих ресурсов (`ExcludedResourceIds`) |
| `src/VR.RoutePlanner.Infrastructure/ServiceCollectionExtensions.cs` | Регистрация `SegmentOptions` (из `Routing:Segments`), `ResourceWindowPlanner`, `RouteTimelineCalculator`, `SegmentRoutePlanner`, кэша времен |

## Проверки

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
Пройден!: не пройдено 0, пройдено 626, всего 626 - VR.RoutePlanner.Tests.Unit.dll
Пройден!: не пройдено 0, пройдено  50, всего  50 - VR.RoutePlanner.Tests.Integration.dll
Пройден!: не пройдено 0, пройдено  13, всего  13 - VR.RoutePlanner.Tests.Contracts.dll
Пройден!: не пройдено 0, пройдено   1, всего   1 - VR.RoutePlanner.Tests.Simulation.dll
Пройден!: не пройдено 0, пройдено   1, всего   1 - VR.RoutePlanner.Tests.Load.dll
```

## Тесты шага

- `SegmentRoutePlannerTests`: ожидание при занятом ребре, обход дешевле ожидания по
  `DetourPenaltySeconds`, отказ без точки ожидания и без обхода, свои резервы не блокируют.
- `TrafficCoordinatorTests`: при `Enabled=false` окно прежнее (одно на горизонт), при `Enabled=true`
  окна берутся по ресурсам из расчета.
- `ReservationEngineTests.GetActiveAsync_ReturnsOnlyActiveReservationsOfMapAndInterval`
  (PostgreSQL): возвращаются только `RESERVED`/`OCCUPIED`, только нужной карты и только
  пересекающие интервал; пустой набор ресурсов дает пустую выборку.

## Что осталось владельцу

- Подключение `SegmentRoutePlanner` к выдаче заказа (`RobotOrderService`) требует адаптера
  `PlannedRoute` (`RouteSegment`) к `RouteTimeLeg`: в `RouteSegment` нет кодов узлов и типа узла,
  они берутся из графа/карты. Это шаг 3-4, в границах шага 2 не делалось.
- `IRouteDetourSource` в шаге 2 имеет только реализацию в тестах; обход поверх `IPathPlanner`
  с `RoutePlanRequest.ExcludedResourceIds` подключается вместе с адаптером.
