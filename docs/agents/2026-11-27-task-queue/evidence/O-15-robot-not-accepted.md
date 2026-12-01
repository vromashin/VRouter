# О-15: робот не принял заказ — доказательства

Дата: 2026-11-27. Ветка `ai/task-queue`, база `d6048e5`.

## Что проверено автоматически

| Проверка | Где |
|---|---|
| Отказ до принятия (ошибка сохранения до публикации) возвращает задачу в очередь без `Failed` и без мгновенных действий роботу | `TaskNotAcceptedTests.Execute_SaveFailsBeforePublish_RequeuesWithoutFailed` |
| Причина `NO_ACCEPT` удаляет строку заказа и возвращает задачу в очередь | `TaskNotAcceptedTests.Execute_NoAccept_DeletesOrderAndRequeues` |
| Отказ робота `Rejected` — тоже «не принял»: задача в очередь, `Failed` нет, строка удалена | `TaskNotAcceptedTests.Execute_Rejected_DeletesOrderAndRequeues` |
| Повтор после паузы создает заказ заново с тем же `TSK:`-идентификатором, до конца паузы робот задачу не получает | `TaskNotAcceptedTests.Dispatch_AfterAcceptancePause_CreatesOrderAgain` |
| После принятия заказа поведение прежнее: `PROGRESS_TIMEOUT`, `STATE_SILENCE`, `UPDATE_NOT_ACCEPTED` публикуют `Failed`, строка заказа не удаляется | `TaskNotAcceptedTests.Execute_AcceptedThenFailed_KeepsFailedAndOrder` |
| `Rejected` в хранилище: строка удаляется, заказ создается заново, `Failed` не публикуется | `TaskNotAcceptedTests.Execute_RejectedOrderInStore_DeletesItAndCreatesOrderAgain` |
| `Failed`/`Cancelled` в хранилище по-прежнему дают `DUPLICATE`, второй заказ не создается | `TaskIdempotencyTests.Execute_OrderFailed_PublishesDuplicateWithoutNewOrder` |
| Возврат в очередь не обнуляет ожидание: задача снимается `QUEUE_TIMEOUT` от первой постановки | `TaskNotAcceptedTests.RequeuedTask_KeepsOriginalWaitAndTimesOutWithQueueTimeout` |
| `QUEUE_TIMEOUT` прежним механизмом | `SimpleTaskWorkerQueueTests.PurgeExpired_RemovesTaskAndPublishesFailedQueueTimeout` (не менялся) |

## Команды

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.  Предупреждений: 0  Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
Пройден! : не пройдено 0, пройдено 510, пропущено 0, всего 510 - VR.RoutePlanner.Tests.Unit.dll
Пройден! : не пройдено 0, пройдено  44, пропущено 0, всего  44 - VR.RoutePlanner.Tests.Integration.dll
Пройден! : не пройдено 0, пройдено  13, пропущено 0, всего  13 - VR.RoutePlanner.Tests.Contracts.dll
Пройден! : не пройдено 0, пройдено   1, пропущено 0, всего   1 - VR.RoutePlanner.Tests.Load.dll
Пройден! : не пройдено 0, пройдено   1, пропущено 0, всего   1 - VR.RoutePlanner.Tests.Simulation.dll
```

## Что проверить владельцу на живой базе

`RobotOrderRepository.DeleteAsync` в юнит-тестах закрыт подставным репозиторием, настоящий SQL
удаления на `rms_vrp_test` не исполнялся. Проверить руками:

1. Выдать задачу роботу, который не отвечает `accept`, дождаться `NO_ACCEPT`.
2. `SELECT * FROM rms."vrt_RobotOrder" WHERE "OrderId" = 'TSK:<taskId>'` — строка должна исчезнуть
   вместе со строками `vrt_RobotOrderNode` этого заказа.
3. `SELECT * FROM rms."vrt_RobotOrderNode" WHERE "OrderId" = 'TSK:<taskId>'` — пусто (внешний ключ
   не должен ругаться на порядок удаления).
4. Следующая выдача по тому же `TaskId` создает заказ с тем же `OrderId`.

Миграции не менялись, `dotnet ef` не нужен: схема `vrt_*` уже существует.
