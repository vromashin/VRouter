# Шаг 2a: очередь в обработчике WMS (О-1, О-2, О-5, О-6, О-8, О-12)

Дата: 2026-11-27. Ветка `ai/task-queue`, HEAD до правки 55bbb46.

## Что сделано

- `src/VR.RoutePlanner.Infrastructure/Kafka/WmsTaskParser.cs` — у `WmsTask` поля `Priority`
  (из `priority`, по умолчанию 0) и `IsHighestPriority` (из `isHighestPriority`, по умолчанию false).
- `src/VR.RoutePlanner.Infrastructure/Kafka/SimpleTaskWorker.cs` — два независимых цикла под
  `Task.WhenAll`: чтение (Consume → Parse → проверка старых задач → Enqueue → журнал) и диспетчер
  (PurgeExpired → выбор задачи и робота → `Remove` → `ExecuteAsync`). Исполнения в цикле чтения нет.
- `src/VR.RoutePlanner.Infrastructure/Kafka/ITaskEventPublisher.cs`,
  `KafkaTaskEventPublisher.cs` — публикация в `tasks-events` вынесена из воркера (продюсер в
  отдельном классе, как `KafkaRobotEventPublisher`), чтобы диспетчер и отказы очереди проверялись
  тестами без брокера.
- `src/VR.RoutePlanner.Application/Tasks/RobotCandidate.cs` — `RobotCandidate` и
  `RobotCandidateSelector` (О-12): ближайший по квадрату расстояния к узлу первого действия,
  при нескольких действиях груженый робот не берется, тай-брейк по серийному номеру.
- `src/VR.RoutePlanner.Infrastructure/ServiceCollectionExtensions.cs` — регистрация
  `ITaskEventPublisher`.
- `src/VR.RoutePlanner.Workers/Program.cs` — `TaskQueueOptions` из `Routing:TaskQueue` с
  `ValidateOnStart` и валидатором, `RobotTaskQueue` синглтоном (в блоке `Routing:Kafka:Enabled`).
- Тесты: `tests/.../Tasks/WmsTaskParserTests.cs`, `RobotCandidateSelectorTests.cs`,
  `SimpleTaskWorkerQueueTests.cs`, `TaskQueueFakes.cs`; `Robots/TaskOrderLegTests.cs` приведен
  к новому конструктору воркера.

## Порядок выдачи и робот (как реализовано)

- Диспетчер берет `queue.Snapshot(now)` (то же правило `Compare`, что у `TryDequeue`), проходит
  по задачам в порядке выдачи и снимает задачу по ключу (`queue.Remove`) только после того, как
  нашелся подходящий робот. Если подходящих нет, задача остается в очереди и не теряет
  `EnqueuedAt` — снятие и повторная постановка обнулили бы ожидание О-4/О-5.
- Кандидаты: строки `Agvs` с `ConnectionState = ONLINE` и без активного заказа
  (`IRobotOrderRepository.GetActiveAsync`). Задача с несколькими действиями требует порожнего
  робота, с одним — груз не важен. Цель — узел `Actions[0].Location` на карте `AreaWmsId`.
- `PurgeExpired` вызывается в каждом шаге диспетчера; каждая снятая задача публикуется в
  `tasks-events` как `Failed` с `Reason = QUEUE_TIMEOUT` и пишется в журнал. Отказ `QUEUE_FULL`
  при постановке публикуется так же (`Reason = QUEUE_FULL`), `DUPLICATE` — только в журнал.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit        : пройдено 454, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Integration : пройдено  44, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Contracts   : пройдено  13, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Simulation  : пройдено   1, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Load        : пройдено   1, не пройдено 0, пропущено 0
```

## Что проверить владельцу (вне роли агента)

- Живой прогон Kafka на стенде 131: три задачи с `priority` 5, 1 и `isHighestPriority=true` при
  занятом роботе должны выполниться в порядке высшая → 1 → 5, а в журнале `vrp-workers` должны
  быть строки постановки («в очереди WMS, … размер, позиция»), выдачи («выдана роботу …,
  ожидание N с») и, при превышении `MaxWaitMinutes`, снятия с `QUEUE_TIMEOUT`.
  Подтверждение — `SimpleTaskWorker.cs` (методы `EnqueueTaskAsync`, `DispatchOnceAsync`,
  `PurgeExpiredAsync`) и этот файл; прогон требует брокера и робота, в роли агента недоступен.
- Реальная занятость робота берется из `vrt_RobotOrder` (`GetActiveAsync`) и `public."Agvs"`
  (`ConnectionState = ONLINE`): на стенде стоит проверить, что AGVControl действительно пишет
  `ONLINE` в `Agvs`, иначе кандидатов не будет и очередь будет стоять (журнал: «подходящего
  робота нет, остается в очереди»).
- Секция `Routing:TaskQueue` в `appsettings.json` не добавлялась: работают дефолты 200 / 10 / 1 /
  -1000 / 30. Если на стенде нужен другой `MaxWaitMinutes`, его задает владелец конфигурации.
- Повторная доставка уже исполненной задачи (О-3: «исполняется или завершена») по-прежнему не
  отбрасывается — нужен реестр исполняемых/завершенных `TaskId`, это шаг 2b вместе с
  идемпотентностью `orderId`.
