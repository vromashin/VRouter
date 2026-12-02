# Этап 4: продление участка продолжает нумерацию заказа

Заказ стенда `TSK:HAD7P7AXC2H43DWNA212RWDE24`: публикация заказа `orderUpdateId=0`
(узлы 0..14), публикация участка `orderUpdateId=1` снова с `sequenceId = 0`, отказ
симулятора `AGV not valid continuation of the currently still running order`.

## Причина

`VdaOrderUpdater.BuildUpdate` выбирал первый узел обновления по состоянию робота
(`lastNodeId` / `lastNodeSequenceId`, при отсутствии — первый непройденный узел плана).
Состояние робота не является источником нумерации заказа: если оно отдает нулевой узел
или пустой набор пройденных, обновление начиналось с узла 0 полного плана и повторяло
уже отправленные узлы. Плечи нумерацию так не берут: `AppendLegAsync` задает
`SequenceIdBase` из своего последнего опубликованного узла (`LastPlanSequenceId(order)`),
поэтому продолжение плеча идет 24..54 и роботом принимается.

## Правка

- `VdaOrderUpdater.BuildUpdate`: новый параметр `fromNodeSequenceId` — первый узел
  обновления задается заказом (последний опубликованный узел, стык), поиск по состоянию
  робота в этом режиме не используется.
- `RobotOrderService.ExtendSegmentAsync`: `publishedThrough` = максимальный номер
  опубликованного (`released`) узла заказа; он и передается в `fromNodeSequenceId`.
  Продолжение = стык + новые узлы до последнего узла следующего участка.
- Если участок целиком укладывается в опубликованное, `count` узлов меньше двух и
  `BuildUpdate` возвращает `null`: повторной публикации нет.

Форма VDA-заказа, схема БД, HTTP, Kafka, очередь и приоритеты не менялись.

## Тесты

- `OrderUpdateTests.BuildUpdate_FromLastPublishedNode_IgnoresStaleStateAnchor` — состояние
  робота сообщает узел 0, продолжение начинается с последнего опубликованного (4):
  узлы 4, 6, 8, ребра 5, 7.
- `OrderUpdateTests.BuildUpdate_OnlyPublishedNodesLeft_IsNull` — участок уже опубликован,
  обновления нет.
- `SegmentOrderDeliveryTests.Enabled_ContinuationContainsOnlyNewNodesAndGrowsUpdateId`.
- `SegmentOrderDeliveryTests.Enabled_PublishedNodesCoverRouteWithoutGapsOrDuplicates`
  (0,2,2,4,6 — единственный повтор это стык).
- `SegmentOrderDeliveryTests.Enabled_SegmentAlreadyPublished_NoRepeatPublication`.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release        -> 0 предупреждений, 0 ошибок
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  Load 1/1, Simulation 1/1, Contracts 13/13, Unit 669/669, Integration 53/53 — все пройдены
```

## Что проверить владельцу (нужен живой стенд)

1. Повторный прогон заказа на стенде: в логе публикаций участка (`LogPublication`,
   вид `участок`) первое обновление должно начинаться с последнего узла заказа
   (например 14..24), а не с 0; симулятор не должен отдавать
   `AGV not valid continuation`.
2. Состояние `lastNodeId`/`lastNodeSequenceId` у симулятора на первом `state` после
   публикации заказа: если оно приходит нулевым, это больше не влияет на нумерацию, но
   полезно подтвердить, что причина дефекта была именно в нем.
