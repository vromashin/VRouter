# Шаг 1 этапа 4: доказательства проверки

Дата проверки: та же сессия, ветка `ai/stage4-segments`.

## Сборка

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

## Тесты

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
Пройден!   : не пройдено 0, пройдено   1, пропущено 0, всего   1 - VR.RoutePlanner.Tests.Load.dll
Пройден!   : не пройдено 0, пройдено   1, пропущено 0, всего   1 - VR.RoutePlanner.Tests.Simulation.dll
Пройден!   : не пройдено 0, пройдено  13, пропущено 0, всего  13 - VR.RoutePlanner.Tests.Contracts.dll
Пройден!   : не пройдено 0, пройдено 620, пропущено 0, всего 620 - VR.RoutePlanner.Tests.Unit.dll
Пройден!   : не пройдено 0, пройдено  49, пропущено 0, всего  49 - VR.RoutePlanner.Tests.Integration.dll
```

## Что покрыто новыми тестами

- `RouteTimelineTests.Calculate_WithTurnsAndHeadway_BuildsArrivalDepartureAndWindows`:
  время прибытия и убытия по ребрам, штраф за поворот 90 градусов, окно
  `[прибытие - 2, убытие + 2]`, слияние узла на стыке двух ребер.
- `RouteTimelineTests.Calculate_WithLoad_AppliesLoadSpeedFactor`: скорость 2 м/с → 1.4 м/с с грузом.
- `RouteTimelineTests.Calculate_WorkingNodeIsNotSafePoint_NoWait` и
  `Calculate_WaitInWaypoint_ShiftsDeparture`: ожидание только в `WAYPOINT`.
- `ResourceWindowPlannerTests.IsFree_IgnoresNonActiveAndNonOverlappingReservations`:
  `RESERVED`/`OCCUPIED` блокируют, `RELEASED` и чужой интервал — нет.
- `ResourceWindowPlannerTests.Decide_ShiftsWindowToSafeWaitPoint`: сдвиг 12 с, точка ожидания `wa1`.
- `ResourceWindowPlannerTests.Decide_PrefersDetour_WhenDetourIsCheaperThanWait` и
  `Decide_Waits_WhenDetourIsMoreExpensiveThanWait`: порог `Routing:Segments:DetourPenaltySeconds`.
- `ResourceWindowPlannerTests.Decide_Blocked_WhenNoSafePointAndNoDetour`.
- `SegmentOptionsTests`: значения по умолчанию из спеки и валидация секции.

## Что проверять владельцу самому

- Привязка секции `Routing:Segments` из конфигурации: `Segments` объявлена вложенным
  свойством `RoutePlannerOptions`, отдельной регистрации `AddOptions` нет. Проверка
  подтверждается тестом `SegmentOptionsTests.RoutePlannerOptions_Validate_RejectsBrokenSegments`
  и файлом `src/VR.RoutePlanner.Application/Configuration/RoutePlannerOptions.cs`.
- Живой расчет по реальной карте 801 и реальным резервам: в шаге 1 новый расчет ни к какому
  вызову не подключен, поэтому проверяется только тестами и шагом 2.
