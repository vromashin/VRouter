# Дефекты живого прогона: OrderId длиннее varchar(32) и публикация до сохранения

Ветка `ai/task-queue`, коммит `9f9a6b6`.

## Что исправлено

1. `vrt_RobotOrder.OrderId` — `varchar(32)`, а `"TSK:" + taskId` для GUID давал 40 символов
   (PostgreSQL 22001, заказ не сохранялся). `SimpleTaskWorker.TaskOrderId` теперь детерминирован
   и не длиннее 32 символов: короткий TaskId остается `TSK:<taskId>`, GUID сжимается до
   `"TSK:" + Guid.ToString("N")[..28]` (ровно 32), нестандартный длинный TaskId — до первых
   28 hex-символов SHA256. То же значение используется в проверке повтора (`SkipDuplicateAsync`)
   и в журнале (`orderId` берется из сохраненного заказа).
2. `RobotOrderService.CreateTaskOrderAsync` и `AppendLegCoreAsync`: сначала
   `IRobotOrderRepository.SaveAsync`, затем `IRobotOrderPublisher.PublishAsync`. При ошибке
   сохранения сообщение роботу не публикуется; исключение уходит в `SimpleTaskWorker.ExecuteAsync`,
   где задача завершается по общему обработчику (`Failed` в `tasks-events` + запись в журнал).
   Правило «одна задача = один orderId + updates» не менялось: `orderIdOverride` и нумерация
   `orderUpdateId` остались прежними.

## Проверка в моей роли (без запуска сервисов)

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
VR.RoutePlanner.Tests.Unit.dll        не пройдено 0, пройдено 502, пропущено 0
VR.RoutePlanner.Tests.Integration.dll не пройдено 0, пройдено  44, пропущено 0
VR.RoutePlanner.Tests.Contracts.dll   не пройдено 0, пройдено  13, пропущено 0
VR.RoutePlanner.Tests.Simulation.dll  не пройдено 0, пройдено   1, пропущено 0
VR.RoutePlanner.Tests.Load.dll        не пройдено 0, пройдено   1, пропущено 0
```

Новые тесты:

- `TaskIdempotencyTests.TaskOrderId_LongGuid_FitsColumnAndIsDeterministic` — длина <= 32,
  одинаковый результат для одного TaskId (в т.ч. в верхнем регистре);
- `TaskIdempotencyTests.Execute_LongTaskId_SavesOrderWithIdFittingColumn` — задача с GUID TaskId
  создает заказ с укороченным идентификатором;
- `TaskIdempotencyTests.Execute_SaveFails_DoesNotPublishOrderToRobot` — при ошибке сохранения
  робот не получает заказ, задача завершается `Failed` с записью в журнал;
- `TaskOrderServiceTests.CreateTaskOrder_SaveFails_DoesNotPublishToRobot` и
  `TaskOrderServiceTests.AppendLeg_SaveFails_DoesNotPublishToRobot` — создание заказа и плечо
  при ошибке сохранения не публикуются (в т.ч. для продлений).

## Что проверить владельцу на стенде

1. Повторить реальный прогон задачи WMS и убедиться, что `vrt_RobotOrder` получает строку:

   ```sql
   SELECT "OrderId", length("OrderId") AS len FROM rms."vrt_RobotOrder" ORDER BY "CreatedAt" DESC LIMIT 5;
   ```

   Ожидание: `len <= 32`, `OrderId` начинается с `TSK:` и одинаков для повторной доставки
   того же TaskId.
2. По журналу сервиса убедиться, что строка «Заказ ... роботу ...: узлов ...» появляется после
   сохранения, а сообщение MQTT публикуется после нее; при ошибке БД сообщения роботу нет.
   Проверка на живой БД/брокере в моей роли невозможна (запуск сервисов запрещен).
