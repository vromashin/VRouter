# Этап 6, шаг 4: очередь направлений в выдаче заказа

Доказательство проверок шага. Ветка `ai/stage6-direction-queue`.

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
Пройден! : не пройдено 0, пройдено   1, всего   1  - VR.RoutePlanner.Tests.Load.dll
Пройден! : не пройдено 0, пройдено   1, всего   1  - VR.RoutePlanner.Tests.Simulation.dll
Пройден! : не пройдено 0, пройдено  13, всего  13  - VR.RoutePlanner.Tests.Contracts.dll
Пройден! : не пройдено 0, пройдено 881, всего 881  - VR.RoutePlanner.Tests.Unit.dll
Пройден! : не пройдено 0, пройдено  73, всего  73  - VR.RoutePlanner.Tests.Integration.dll
EXIT=0
```

Прогон выполнен дважды подряд, оба раза `EXIT=0`.

## Новые тесты шага

- `Tasks/TaskTrafficCapacityTests.Dispatch_DirectionQueue_WaitsInQueueAndRetriesAfterRelease` —
  причина `direction-queue` не проваливает задачу: заказ не создан, `Failed` не публикуется,
  задача в очереди, повтор после освобождения ресурса и паузы выдает заказ.
- `Traffic/DirectionalQueueTests.BusinessPriority_HigherTaskPassesFirst` — порядок по `P_business`.
- `Traffic/DirectionalQueueTests.HighestPriorityFlag_PassesAheadOfHigherBusinessPriority` —
  `isHighestPriority` выводит задачу на верх шкалы.
- `Traffic/DirectionalQueueTests.AgedWmsTask_BeatsOperatorRequestThatCameLater` — источник и
  приоритет задачи WMS против операторского запроса, пришедшего позже.
- `Traffic/DirectionalQueueTests.Coordinator_TakesSourceAndPriorityFromCallerNotOrderPrefix` —
  приоритет передается вызывающим до резервирования, а не угадывается по префиксу `OrderId`.
- `Tasks/TaskCancellationWorkerTests.Cancel_TaskWaitingInDirectionQueue_RemovesDirectionQueueEntry` —
  отмена задачи снимает ее ожидание из очереди направления.

## Что проверить владельцу самому

- Реальную БД `rms` и `dotnet ef` в этой роли не запускал: шаг не меняет модель и миграции.
- Поведение на стенде с настоящими роботами (паузы между повторами, журнал
  `Позиция в очереди`) — проверяется запуском воркера `VR.RoutePlanner.Workers`, в моей роли
  запуск сервисов запрещен. Подтверждение: тест на стенде диспетчера
  `tests/VR.RoutePlanner.Tests.Unit/Tasks/TaskTrafficCapacityTests.cs`.
