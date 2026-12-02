# Смена плеча и участки: правило завершения заказа (TSK:DZHMB18QH45MSA0ZMDBM99VGRM)

Заказ завершился `Completed`, а средний участок остался `RELEASED` без фактических меток:

```
seq 1 (0..14)   COMPLETED с метками
seq 2 (14..24)  RELEASED без меток
seq 3 (24..54)  COMPLETED с метками
```

## Что изменено

`src/VR.RoutePlanner.Application/Robots/RobotOrderService.cs`, `AppendLegAsync` (~стр. 977):
вместо `ReleaseSegmentsAsync(order.OrderId, "смена плеча", ct)` вызывается
`CompleteSegmentsAsync(order.OrderId, "смена плеча", ct, reachedNodeSequenceId: null,
publishedThroughNodeSequenceId: LastPublishedSequence(order))`.

Итог: участки с `LastNodeSequenceId <= publishedThrough` идут в `COMPLETED` с метками
(`StartedAt` = время публикации строки, `CompletedAt` = момент смены плеча), `RELEASED`
получают только невыданные. Освобождение резервов не менялось: его выполняет
`ITrafficCoordinator` по тому же `OrderId`, вызовы `_traffic.ReleaseAsync` не тронуты.
Схема БД, миграции, HTTP, Kafka и очередь не менялись.

## Проверки (выполнены локально, коммит 2aad04b)

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена.  Предупреждений: 0  Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (два прогона подряд)
  Tests.Unit        794/794 пройдено
  Tests.Integration  64/64  пройдено
  Tests.Contracts    13/13  пройдено
  Tests.Load, Tests.Simulation — 1/1 каждый

dotnet test --filter FullyQualifiedName~SegmentLegSwitchTests
  пройдено 2, всего 2
```

Новые тесты: `tests/VR.RoutePlanner.Tests.Unit/Robots/SegmentLegSwitchTests.cs`
(три участка 0..14 / 14..24 / 24..54, публикация 24 → второй `COMPLETED` с метками, третий
`RELEASED`; публикация 14 → только первый `COMPLETED`).

## Что проверяет владелец

1. На стенде: следующий заказ со сменой плеча pick → drop, затем
   `select "Sequence", "Status", "StartedAt", "CompletedAt" from rms."vrt_RouteSegment" where "OrderId" = '<id>' order by "Sequence";`
   — проеханные участки должны быть `COMPLETED` с метками, `RELEASED` только у невыданных.
2. `PublishedThrough` для смены плеча берется из `order.Nodes` (последний узел с `Released = true`).
   Если на стенде первый узел нового плеча уже опубликован до закрытия старого, значение нужно
   сверять по журналу публикаций (`Публикация плечо: ... sequenceId A..B`).
3. Что реальный `StartedAt`/`CompletedAt` попадают в телеметрию этапа 4.5
   (`RecordOrderFinishedAsync`) для среднего участка — проверяется тем же запросом плюс
   `rms.vrt_OrderTelemetry`.
