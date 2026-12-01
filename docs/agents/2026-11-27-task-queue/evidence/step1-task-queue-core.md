# Шаг 1: ядро очереди задач (О-1 … О-5, О-9)

Дата: 2026-11-27. Ветка `ai/task-queue` от `ai/charging-parking` (HEAD 7d7c74b).

## Что сделано

- `src/VR.RoutePlanner.Application/Tasks/RobotTaskQueueItem.cs` — элемент очереди, источники
  (Operator, Auto, Wms), виды запроса, ключи дедупликации О-3 и базовые приоритеты О-1.
- `src/VR.RoutePlanner.Application/Tasks/RobotTaskQueue.cs` — очередь: `Enqueue`, `TryDequeue`,
  `Snapshot`, `Remove`, `PurgeExpired`, `Count`; единое правило порядка `Compare`.
- `src/VR.RoutePlanner.Application/Configuration/TaskQueueOptions.cs` — секция `Routing:TaskQueue`,
  дефолты 200 / 10 / 1 / -1000 / 30 и `TaskQueueOptionsValidator` по образцу `ChargingOptions`.
- `tests/VR.RoutePlanner.Tests.Unit/Tasks/RobotTaskQueueTests.cs` — критерии 1-8.
- `tests/VR.RoutePlanner.Tests.Unit/Configuration/TaskQueueOptionsTests.cs` — дефолты и `Validate`.

## Ключи дедупликации и приоритеты (как реализовано)

| Источник | Ключ | Приоритет |
|---|---|---|
| WMS | `wms:<TaskId>` | из payload, по умолчанию 0 |
| Оператор | `operator:<Serial>:<Kind>:<Target|any>` | -100 |
| Авто | `auto:<Serial>:<Kind>` | -50 |

Порядок выдачи: `IsHighestPriority` по убыванию → эффективный приоритет → `CreatedAt` → `Sequence`.
Эффективный приоритет: `priority - floor(ждал_минут - AgingAfterMinutes) * AgingStep`, не ниже
`MinEffectivePriority`. Ожидание считается от `EnqueuedAt`, который назначает сама очередь по
`TimeProvider`.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit        : пройдено 439, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Integration : пройдено  44, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Contracts   : пройдено  13, не пройдено 0, пропущено 0
```

## Что проверить владельцу (вне роли агента)

- Очередь не зарегистрирована в DI и не подключена к `SimpleTaskWorker`/эндпоинтам: это шаг 2.
  Ни `appsettings.json`, ни `Program.cs` не менялись, секции `Routing:TaskQueue` в конфиге нет —
  работают дефолты `TaskQueueOptions`.
- Решение о снятии по таймауту принимает вызывающий: `PurgeExpired` нужно звать по таймеру
  диспетчера (шаг 2). Пока его не вызывает никто, задачи не истекают.
- Дедупликация О-3 проверяет только присутствие задачи в очереди. Требование «повтор задачи,
  которая уже исполняется или завершена, отбрасывается с записью в журнал» реализуется на шаге 2:
  очереди нужен реестр исполняемых/завершённых `TaskId` из диспетчера.
