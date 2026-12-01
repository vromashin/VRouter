# Правка MAJOR 1 и MAJOR 2 из review-stage-queue.md

Дата: 2026-12-01, ветка `ai/task-queue`.

## Что изменено

MAJOR 1 — возврат задачи из зарядки:

- `SimpleTaskWorker.Requeue(task, enqueuedAt, reason)` — общий путь возврата: `_registry.Forget`,
  сохранение `enqueuedAt`, строка журнала с причиной;
- `ReleaseChargingAsync` и `TryRequeueNotAcceptedAsync` используют этот путь;
- `ReleaseChargingAsync` получает `enqueuedAt` из выдачи (`ExecuteAsync`).

MAJOR 2 — офсет снятой из очереди задачи:

- `TaskOffsetTracker` стал `public` и зарегистрирован синглтоном (`ServiceCollectionExtensions`),
  один экземпляр у `SimpleTaskWorker` и `TaskCancellationWorker`;
- `TaskCancellationWorker.CancelAsync` после успешного снятия из очереди вызывает
  `_offsets.Complete(taskId)`.

## Проверка в этой сессии

- `dotnet build VR.RoutePlanner.sln -c Release` — 0 предупреждений, 0 ошибок.
- `scripts/test.ps1` — Unit 583, Integration 44, Contracts 13, Load 1, Simulation 1, пропусков 0.

## Тесты, добавленные правкой

- `SimpleTaskWorkerChargingTests.Execute_ChargingNotStopped_ForgetsRegistryAndKeepsWait` —
  реестр не держит задачу, `EnqueuedAt` остается моментом первой постановки.
- `SimpleTaskWorkerChargingTests.Cancel_ChargingRequeue_NoCancelOrderAndNoRedelivery` —
  `cancelOrder` не уходит, задача снята с очереди, повтора выдачи и публикаций нет.
- `TaskOffsetCommitTests.Cancel_QueuedTask_CompletesOffset` — офсет снятой задачи готов к коммиту.
- `TaskOffsetCommitTests.Cancel_RunningTask_CompletesOffsetOnlyByOutcome` — исполняемая задача:
  `cancelOrder` уходит, офсет закрывает только итог исполнения.
- `TaskOffsetCommitTests.Cancel_FirstQueuedThenFinished_CommitsBothOffsets` — отмена из очереди
  и исполнение следующей задачи: граница идет 11 -> 12.
- `TaskOffsetCommitTests.Cancel_LaterQueuedTask_DoesNotJumpOverEarlierOffset` — граница не
  перескакивает через неподтвержденный ранний офсет.

## Проверяется владельцем

- Фактический лаг группы `vrp-fleet` после отмены задачи в очереди: нужен живой брокер и
  читатель, поэтому проверка на стенде, а не в тестах. Доказательство правки —
  `TaskCancellationWorker.cs` (вызов `_offsets.Complete`) и `TaskOffsetCommitTests`.
- Публикация `Cancelled` для задачи, снятой из очереди: по коду О-10 наружу ничего не
  публикуется (так же, как до правки), существующий тест
  `TaskCancellationWorkerTests.Cancel_QueuedTask_RemovedAndNothingPublished` это закрепляет.
