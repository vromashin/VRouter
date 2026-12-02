# Закрытие опубликованных участков при завершении заказа

Ветка `ai/stage45-telemetry`, база `547c031`.

## Правка

- `src/VR.RoutePlanner.Application/Traffic/SegmentOrderFlow.cs`:
  - `CompleteAsync` получил параметр `publishedThroughNodeSequenceId` (последний опубликованный узел заказа);
  - `issued` = `RESERVED`/`IN_PROGRESS` **или** `LastNodeSequenceId <= publishedThroughNodeSequenceId`;
  - `PLANNED`-участок, признанный выданным, проходит `PLANNED -> RESERVED -> IN_PROGRESS -> COMPLETED`,
    `StartedAt` берется из `UpdatedAt` строки (время создания/публикации), `CompletedAt` — момент закрытия.
  - `RELEASED` остается участку, чей диапазон не попал в опубликованный.
- `src/VR.RoutePlanner.Application/Robots/RobotOrderService.cs`: оба вызова `CompleteSegmentsAsync`
  передают `LastPublishedSequence(order)` (он же `publishedThrough` при продлении);
  `CompleteSegmentsAsync` пробрасывает номер в `SegmentOrderFlow.CompleteAsync`.
- `tests/VR.RoutePlanner.Tests.Unit/Traffic/SegmentOrderFlowCompletionTests.cs`: три теста
  (`Complete_AllSegmentsPublished_AllCompletedWithMarks`, `Complete_TwoSegmentsPublished_ThirdReleased`,
  `Complete_PlannedNotPublished_IsReleased`) на участках стенда 0..14, 14..24, 24..54.

Сравнение идет по `LastNodeSequenceId`, а не по `FirstNodeSequenceId`: продолжение начинается
с последнего узла предыдущего участка (`CreateContinuationAsync`, `last.LastNodeSequenceId`),
поэтому у участка 3 (24..54) первый узел 24 равен `publishedThrough` после публикации участка 2.
Сравнение по первому узлу пометило бы невыданный участок выданным.

## Проверка (локальные команды)

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 1)
  Unit 792/792, Integration 64/64, Contracts 13/13, Simulation 1/1, Load 1/1, EXIT=0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 2)
  Unit 792/792, Integration 64/64, Contracts 13/13, Simulation 1/1, Load 1/1, EXIT=0
```

## Что проверить владельцу

1. SQL на стенде после повторного прогона заказа (боевую `rms` не трогать, работает стендовая база):

   ```sql
   select "Sequence", "Status", "FirstNodeSequenceId", "LastNodeSequenceId",
          "StartedAt", "CompletedAt"
   from rms.vrt_RouteSegment
   where "OrderId" = 'TSK:ZV8SWJAAZSNMNB5E8XHTQDA34G'
   order by "Sequence";
   ```

   Ожидание: участки 1..3 в `Status = 5` (`COMPLETED`) с заполненными `StartedAt`/`CompletedAt`,
   если робот проехал весь маршрут и продолжения публиковались. `Status = 3` (`RELEASED`) допустим
   только для участков, чей диапазон не публиковался.

2. В журнале строка `Заказ ...: закрыто участков N` должна показывать число опубликованных участков,
   а не только тех, что успели дойти до `RESERVED`/`IN_PROGRESS`.

3. Миграции и схема не менялись (`git show --stat HEAD` — только три `.cs` файла).
