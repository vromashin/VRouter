# Проверка занятости робота вместо ожидания очистки `orderId`

Отменяет `order-clear-before-publish.md`. Причина: `4a62316` исходил из неверного
предположения, что робот очищает `orderId` после завершения заказа. Стенд показал
обратное: заказ `TSK:3Z7T2CA6NAD47BNJPKK5AR4CDC` завершен в 20:14:26, а `state` робота
продолжает отдавать `orderId=TSK:3Z7T2CA6NAD47BNJPKK5AR4CDC`, `driving=false`. Робот
хранит `orderId` последнего выполненного заказа постоянно — это штатное поведение
VDA5050. Условие «`orderId` пуст или равен нашему» не выполнялось никогда: задача
уходила в `ORDER_NOT_CLEARED` по кругу (5, 10, 20, 40, 80, 160, 300 с), `cancelOrder`
уходил вхолостую, очередь стояла.

## Что сделано

- `SimpleTaskWorker.WaitOrderClearedAsync` и `PollOrderClearedAsync` удалены вместе с
  отправкой `cancelOrder`, причиной `ORDER_NOT_CLEARED` и настройкой
  `Routing:Kafka:OrderAcceptTimeoutSeconds`.
- `SimpleTaskWorker.WaitRobotReadyAsync` — одна проверка перед публикацией: `driving=false`
  и нет действий в `PENDING`/`RUNNING`. Опрос с шагом `Routing:Charging:PollSeconds`,
  срок `RobotBusyWait` (5 с). Не дождались — заказ не публикуется, задача возвращается
  в очередь по О-15 с прежней причиной отказа принятия (`TryRequeueNotAcceptedAsync`
  без `failureReason`), `cancelOrder` не отправляется. Нет свежего `state` — публикация
  сразу, как было до `4a62316`.
- Идемпотентность: если `orderId` в `state` робота уже равен публикуемому, повторной
  публикации нет.
- `RobotOrderService.GetRobotOrderIdAsync` заменен на `GetRobotStateAsync` (снимок
  `state` нужен и для занятости, и для идемпотентности).

## Тесты

`tests/VR.RoutePlanner.Tests.Unit/Tasks/TaskOrderReadinessTests.cs` (заменил
`TaskOrderClearTests.cs`):

| Тест | Что проверяет |
|---|---|
| `Execute_ForeignRobotOrderId_PublishesImmediately` | чужой `orderId` публикацию не блокирует, `cancelOrder` нет |
| `Execute_RobotDriving_WaitsForIdleThenPublishes` | публикация ждет окончания движения |
| `Execute_ActiveRobotAction_WaitsForFinishThenPublishes` | публикация ждет окончания действия (`RUNNING`, `PENDING`) |
| `Execute_SameOrderIdAlreadyHeld_DoesNotPublishTwice` | повторная публикация того же заказа не дублируется |
| `Execute_RobotStaysBusy_RequeuesWithoutCancelOrder` | робот занят — возврат в очередь по О-15, без `cancelOrder` |

## Что проверить владельцу

1. Стенд: задача не ждет очистки `orderId`. Ожидаемые строки в журнале worker:
   `робот <serial> свободен, ожидание занятости ...` либо публикация без ожидания;
   строк `ORDER_NOT_CLEARED` и `отправляется cancelOrder` быть не должно.
2. О-15 на отказ робота: заказ отклонен (`Rejected`/`NO_ACCEPT`) — задача возвращается
   в очередь строкой `не принял заказ ... задача возвращена в очередь`, пауза
   удваивается.
3. Робот, реально занятый движением, задачу не получает: журнал `робот <serial> занят
   (driving=True, действий N) дольше 5.0 с, заказ ... не опубликован`.

`dotnet build VR.RoutePlanner.sln -c Release`: 0 предупреждений, 0 ошибок.
`scripts\test.ps1`: Unit 549/549, Integration 44/44, Contracts 13/13, Simulation 1/1,
Load 1/1, пропущенных нет.
