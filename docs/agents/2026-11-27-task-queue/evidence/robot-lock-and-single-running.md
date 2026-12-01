# Блокировка робота, один Running на задачу, серийник в SkipDuplicateAsync

Задача: убрать гонку «диспетчер задач vs планировщик автопереездов», публиковать `Running`
один раз на задачу, не считать чужую строку заказа своим заказом.

## Что сделано

- `VR.RoutePlanner.Application/Robots/IRobotOperationLock.cs`, `RobotOperationLock.cs`:
  singleton-блокировка по серийному номеру, `TryEnterAsync(serial, wait, ct)` возвращает
  `IAsyncDisposable` либо `null` после ожидания.
- `SimpleTaskWorker`: блокировка берется после выбора робота и держится до конца исполнения
  (`finally` в `ExecuteAsync`), в том числе через `PublishLegsAsync`; если блокировка не взята,
  задача остается в очереди и повторяется на следующем проходе.
- `RobotRelocationWorker`: `TryRelocateLockedAsync` — блокировка, внутри повторная проверка
  занятости `SkipBusyAsync` и создание заказа автопереезда.
- `RobotTaskRegistry.TryMarkRunningPublished`: признак первой выдачи задачи, переживает
  `Forget` (возврат в очередь), снимается в `Finish`.
- `SimpleTaskWorker.SkipDuplicateAsync` принимает `serialNumber` и не считает дублем строку
  `TSK:<taskId>`, выданную другому роботу.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Load         пройдено 1
  VR.RoutePlanner.Tests.Simulation   пройдено 1
  VR.RoutePlanner.Tests.Contracts    пройдено 13
  VR.RoutePlanner.Tests.Unit         пройдено 544
  VR.RoutePlanner.Tests.Integration  пройдено 44
  не пройдено 0, пропущено 0
```

Интеграционные тесты не пропущены: `VRP_RMS_CONNECTION`/`VRP_MAP_RASTER` разрешились из
области `User`, стенд `rms_vrp_test` на 131 отвечал.

## Новые тесты

- `Tasks/RobotOperationLockTests.cs` — два компонента на одной блокировке: пока диспетчер
  держит, у робота один заказ; переезд ждет и создает свой после освобождения; занятая
  попытка с нулевым ожиданием возвращает `null`; разные роботы не блокируют друг друга.
- `Tasks/TaskIdempotencyTests.Execute_RepeatedDispatch_PublishesRunningOnce` — после возврата
  задачи в очередь (О-15) повторная выдача не публикует второй `Running`.
- `Tasks/TaskIdempotencyTests.SkipDuplicate_ForeignSerial_DoesNotBlockTask` — строка
  `TSK:T-1` у робота `98002` не блокирует задачу робота `98001`.
- `Tasks/TaskIdempotencyTests.SkipDuplicate_OwnSerial_StillBlocks` — своя активная строка
  по-прежнему считается дублем.

## Что проверить владельцу

- Прогон на стенде с реальными Kafka/MQTT и двумя роботами: одновременная выдача задачи и
  автопереезда одному роботу не должна давать `NO_ACCEPT`; в `tasks-events` на задачу ровно
  один `Running`.
- `SkipDuplicateAsync` для чужого серийника возвращает `false`, а `CreateTaskOrderAsync`
  при том же `orderId` бросает `ORDER_NOT_OWNED` (`RobotOrderService`, проверка
  `sameId.AgvSerialNumber`): задача уходит в ветку `TryRequeueNotAcceptedAsync`, строку
  чужого робота никто не удаляет. Сценарий требует решения владельца: перевыдача задачи
  другому роботу с тем же `TSK:`-идентификатором конфликтует с этой проверкой.
