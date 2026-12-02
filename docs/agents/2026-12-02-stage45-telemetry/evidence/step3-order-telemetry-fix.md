# Шаг 3, доработка: реальные счетчики снимка и фактические метки участков

Дата: 2 декабря 2026. Ветка `ai/stage45-telemetry`, база `60b4aa6`.

## Что изменено

- `ITelemetryWarehouseState` (Application) и `TelemetryWarehouseState` (Infrastructure):
  активные роботы из `IRobotStateReader`, занятые и зарезервированные ресурсы из
  `IReservationEngine.GetActiveAsync` по версии карты и ресурсам маршрута, глубина очереди
  из `RobotTaskQueue.Count`.
- `OrderTelemetryRecorder.RecordSnapshotAsync`: снимок пишется по счетчикам источника,
  ошибка источника дает нули и не покидает наполнитель.
- `OrderTelemetryRecorder.RecordOrderFinishedAsync`: участки читаются из
  `IRouteSegmentRepository.GetByOrderAsync`, фактические `StartedAt`/`CompletedAt` и статус
  переносятся в строки телеметрии, ожидание участка = фактический конец минус плановый конец.
- `NarrowSections`, `OppositeFlows`, `TaskRate` остаются нулями до этапа 6.

## Что проверено локально

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (дважды)
  VR.RoutePlanner.Tests.Unit         не пройдено 0, пройдено 761, всего 761
  VR.RoutePlanner.Tests.Integration  не пройдено 0, пройдено  60, всего  60
  VR.RoutePlanner.Tests.Contracts    не пройдено 0, пройдено  13, всего  13
  VR.RoutePlanner.Tests.Simulation   не пройдено 0, пройдено   1, всего   1
  VR.RoutePlanner.Tests.Load         не пройдено 0, пройдено   1, всего   1
```

## Проверяется владельцем

- Реальные значения `OccupiedResources`/`ReservedResources` на стенде: `GetActiveAsync`
  выбирает резервы по интервалу окон маршрута, а не всю таблицу. Доказательство:
  `TelemetryWarehouseState` строит `ActiveReservationQuery` из `RouteTimeline.Entries`
  (`RobotOrderService`, блок снимка склада).
- Фактические метки участков в `vrt_TelemetrySegment` после прогона: сравнить
  `select "Sequence", "ActualStart", "ActualEnd", "WaitSeconds"` с
  `vrt_RouteSegment` по тому же `OrderId`.
- Очередь: длина берется из `RobotTaskQueue.Count` процесса; в Api и Workers это разные
  процессы, поэтому снимок показывает очередь того процесса, который выдал заказ.
