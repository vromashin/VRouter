# Ожидание очистки `orderId` перед публикацией заказа (О-15, `ORDER_NOT_CLEARED`)

Дефект стенда: новый заказ уходил роботу, пока тот держал `orderId` прошлого заказа,
робот отвечал `NO_ACCEPT`, задача возвращалась в очередь и повторялась с потерей времени.

## Что сделано

- `SimpleTaskWorker.WaitOrderClearedAsync` — перед публикацией заказа читает свежий `state`
  робота (`RobotOrderService.GetRobotOrderIdAsync`):
  - пусто, совпадает с публикуемым `TSK:<taskId>` или свежих данных нет — публикация сразу;
  - чужой `orderId` — опрос с шагом `Routing:Charging:PollSeconds`, срок
    `Routing:Kafka:OrderAcceptTimeoutSeconds` (по умолчанию 15 с);
  - срок истек — роботу уходит `cancelOrder` для устаревшего идентификатора и ожидание
    повторяется столько же;
  - не очистилось и после этого — заказ не публикуется, задача возвращается в очередь
    по О-15 с причиной `ORDER_NOT_CLEARED`.
- Ожидание выполняется в фоновом исполнении (`Launch` → `ExecuteAsync`), цикл выдачи задач
  не блокируется: пока первый робот ждет, второй получает следующую задачу.
- Журнал: `робот {Serial} держит orderId {Stale}, ожидание очистки {Wait} с истекло`,
  `робот {Serial} освободился после cancelOrder, ожидание очистки {Wait} с из {Timeout} с`,
  `заказ {OrderId} не опубликован, причина ORDER_NOT_CLEARED`, плюс штатная строка
  возврата в очередь с причиной `ORDER_NOT_CLEARED`.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
  Предупреждений: 0   Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit        пройдено 549, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Integration пройдено  44, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Contracts   пройдено  13, не пройдено 0, пропущено 0

dotnet test ...Unit.csproj --filter FullyQualifiedName~TaskOrderClearTests
  пройдено 5, не пройдено 0
```

Новые тесты (`tests/VR.RoutePlanner.Tests.Unit/Tasks/TaskOrderClearTests.cs`):

| Тест | Что проверяет |
|---|---|
| `Execute_EmptyRobotOrderId_PublishesImmediately` | публикация при пустом `orderId`, без `cancelOrder` |
| `Execute_RobotClearsOrderId_PublishesAfterWait` | ожидание и публикация после очистки состояния |
| `Execute_LongClear_SendsCancelOrderAndPublishes` | `cancelOrder` при затянувшейся очистке, публикация после отмены |
| `Execute_OrderIdNotCleared_RequeuesWithOrderNotCleared` | нет публикации, возврат в очередь с `ORDER_NOT_CLEARED`, `Failed` не отправлен |
| `Dispatch_FirstTaskWaitsForClear_SecondTaskStillDispatched` | вторая задача выдается, пока первая ждет очистки |

## Что проверить владельцу

1. Стендовый прогон с настоящим симулятором: в журнале не должно быть `NO_ACCEPT` по новым
   задачам, вместо него — строки ожидания очистки и (при необходимости) `cancelOrder`.
   Запуск сервисов в роли субагента запрещен, поэтому прогон не делался.
2. Значения настроек на стенде: `Routing:Kafka:OrderAcceptTimeoutSeconds` (15 с по умолчанию)
   и `Routing:Charging:PollSeconds` (5 с) — от них зависит общая задержка выдачи.
3. Симулятор должен очищать `orderId` в `state` по `cancelOrder`: если он этого не делает,
   задачи уйдут в повтор с `ORDER_NOT_CLEARED` — это ожидаемое поведение правила.
