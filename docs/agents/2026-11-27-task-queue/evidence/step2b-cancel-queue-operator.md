# Шаг 2b: отмена, смотрелка очереди и операторские запросы через очередь (О-3, О-8, О-10, О-11)

Дата: 2026-11-27. Ветка `ai/task-queue`, HEAD до правки eb2676e.

## Что сделано

- `src/VR.RoutePlanner.Workers/TaskCancellationWorker.cs` — фоновый сервис отмены (О-10). Читает
  топик событий задач (`Routing:Kafka:EventsTopic`, по умолчанию `tasks-events`) отдельной
  группой `Routing:Kafka:CancellationGroupId` (по умолчанию `vrp-fleet-cancel`) и реагирует
  только на `Status = "Cancelled"`: задача в очереди — `RobotTaskQueue.Remove("wms:<taskId>")`,
  заказ не создается, обратно ничего не публикуется; задача исполняется —
  `RobotOrderService.SendInstantActionAsync(serial, "cancelOrder", …)` и публикация `Cancelled`
  с `TaskId`, `AgvId` и `AgvSerialNumber`; задача завершена или неизвестна — только журнал.
- `src/VR.RoutePlanner.Application/Tasks/RobotTaskRegistry.cs` — реестр диспетчера (О-3, О-10):
  `taskId → (serial, orderId, state, cancelRequested)`, потокобезопасен, помнит последние
  `DefaultCapacity = 1000` завершенных задач (запущенные не вытесняются).
- `src/VR.RoutePlanner.Infrastructure/Kafka/TaskEventParser.cs` — разбор события задачи
  (`TaskId`, `Status`, `AgvId`, `AgvSerialNumber`), чужие сообщения топика пропускаются.
- `src/VR.RoutePlanner.Infrastructure/Kafka/SimpleTaskWorker.cs` — дедупликация по реестру
  (`DUPLICATE` в журнал, без публикации), `TryStart`/`SetOrderId`/`Finish` вокруг исполнения,
  подавление `Failed` при отмене WMS, ветка диспетчера для операторских элементов очереди.
- `src/VR.RoutePlanner.Application/Tasks/OperatorTaskService.cs` — операторские запросы:
  активный заказ у робота — элемент очереди с источником `Operator` и приоритетом
  `RobotTaskQueueItem.OperatorPriority` (-100), свободный робот — прежний немедленный путь;
  `ExecuteQueuedAsync` повторяет вызов, когда диспетчер выдал элемент.
- `src/VR.RoutePlanner.Api/Controllers/TaskQueueController.cs` — `GET /api/tasks/queue` (О-8):
  очередь в порядке выдачи (позиция, источник, ключ, приоритет, флаг высшего, время постановки,
  ожидание, цель) и исполняемые задачи по роботам (серийник, `TaskId`, `orderId`, состояние,
  время старта, длительность).
- `src/VR.RoutePlanner.Api/Controllers/LegacyOrderController.cs` — move-to-node / move-to-charge /
  move-to-parking идут через `OperatorTaskService`: при занятом роботе ответ успешный с
  `queued: true` и `taskKey`, существующие поля (`success`, `orderId`, `orderUpdateId`,
  `sequenceId`, `agvSerialNumber`, `actionId`, `message`) сохранены, добавлен `queued` (у
  немедленного исполнения `false`).
- `src/VR.RoutePlanner.Infrastructure/ServiceCollectionExtensions.cs` — `Routing:TaskQueue`,
  `RobotTaskQueue`, `RobotTaskRegistry` и `OperatorTaskService` регистрируются в
  `AddInfrastructure`, чтобы снимок и операторские эндпоинты собирались в процессе Api.
- `src/VR.RoutePlanner.Workers/Program.cs` — регистрация `TaskCancellationWorker` в блоке
  `Routing:Kafka:Enabled`; регистрация очереди из `AddInfrastructure` больше не дублируется.
- `src/VR.RoutePlanner.Workers/VR.RoutePlanner.Workers.csproj` — `InternalsVisibleTo` для тестов
  (по образцу Infrastructure): проверяются `HandleEventAsync`/`CancelAsync`.
- Тесты: `Tasks/TaskCancellationWorkerTests.cs` (отмена в очереди, отмена исполняемой,
  неизвестная, завершенная, `DUPLICATE` для завершенной, чужой статус),
  `Tasks/OperatorQueueEndpointTests.cs` (занятый робот — очередь и `queued: true` для
  move-to-node и move-to-charge, свободный — прежний ответ, снимок очереди и роботов),
  `Tasks/TaskQueueRegistrationTests.cs` (сборка очереди, реестра и операторского сервиса из
  `AddInfrastructure`), `Tasks/OperatorQueueFixtures.cs` (подстановки).
  Стенды `WorkerStand` и `TaskOrderStand` приведены к новому конструктору обработчика.

## Порядок выдачи и отмена (как реализовано)

- Отмена снимает элемент по ключу `wms:<taskId>`: `RobotTaskQueueItem.WmsKey`.
- Реестр заполняется в `ExecuteAsync` до первой публикации `Running`, `orderId` пишется в
  `PublishLegsAsync` сразу после создания заказа. Вторая доставка того же `TaskId` из Kafka не
  ставится в очередь (`DUPLICATE`), пока задача есть в реестре.
- `Cancelled` публикует только обработчик отмены: `ExecuteAsync` при статусе заказа `Cancelled`
  (или при `CancelRequested`) в журнал пишет причину и `Failed` не отправляет (О-11).
- Операторский элемент исполняет диспетчер: робот из элемента должен быть среди кандидатов
  (`ONLINE`, без активного заказа), иначе элемент остается в очереди до освобождения робота.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit        : пройдено 467, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Integration : пройдено  44, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Contracts   : пройдено  13, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Simulation  : пройдено   1, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Load        : пройдено   1, не пройдено 0, пропущено 0
```

## Что проверить владельцу (вне роли агента)

- Живой прогон на стенде 131: отмена из WMS (`Status = "Cancelled"`) для задачи в очереди —
  строка «снята с очереди по отмене WMS» в журнале `vrp-workers`, робот не двигается; для
  исполняемой — `cancelOrder` в MQTT и ровно одно событие `Cancelled` в `tasks-events`.
  Подтверждение — `TaskCancellationWorker.CancelAsync` и этот файл; прогон требует брокера и
  робота.
- Группа чтения отмены `vrp-fleet-cancel` должна быть создана на брокере стенда (обычно создается
  автоматически при `auto.create.topics.enable`); если автосоздание групп запрещено, `TaskId`
  отмены не придут.
- `GET /api/tasks/queue` в процессе Api видит свою (пустую) очередь: очередь и реестр живут в
  `vrp-workers`, а Api — отдельный процесс. Снимок содержателен, только если эндпоинт отдается
  процессом Workers; выбор процесса — решение архитектора (в шаге 2b не менялся).
- Локальный `dotnet run` Api падает на валидации DI (`LegacyAgvRepository` — синглтон со
  scoped-`LegacyReadDbContext`) на коммите eb2676e тоже, к правкам очереди отношения не имеет;
  поэтому живой HTTP-прогон эндпоинта в роли агента невозможен. Подтверждение — вывод
  `dotnet run` до и после правки, `ServiceCollectionExtensions.AddInfrastructure`.
