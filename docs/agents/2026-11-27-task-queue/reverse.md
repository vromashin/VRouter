# Очередь задач WMS и приоритезация в AGVControl (эталон)

Вопрос: как в `AGVFleetManager` устроены приём задач из Kafka, приоритезация, выдача роботу и обработка событий парка.

## 1. Точки входа

- `AGVFleetManager\Program.cs:14` `KafkaConsumerService` (hosted), `:15` `TaskWorker` (hosted), `:17` `SimpleTaskQueueService` как **Singleton**, `:18` `TaskCompletionProducer`.
- `AGVFleetManager\Services\KafkaConsumerService.cs:194` `ExecuteAsync` (приём Kafka), `:308` `HandleTasksEvents`, `:393` `HandleBatteryState`, `:438` `HandleWaitingState`.
- `AGVFleetManager\Services\TaskWorker.cs:424` `ProcessTasksAsync` (единственный потребитель очереди).
- API-сторона: `AGVControlApi\Controllers\AgvTaskController.cs:38,52,69,106`, `AGVControlApi\Services\AGVTaskService.cs:90,147`, `AGVControlApi\Services\AGVOrderService.cs:96,168`.

## 2. Поток

1. Kafka, один consumer на 4 топика: `simple-tasks`, `tasks-events`, `agv-low-battery`, `agv-waiting` (`KafkaConsumerService.cs:218`), цикл последовательный (`:222-291`).
2. `simple-tasks`: десериализация (`:240`), пропуск `IsTemplate == true` (`:241`), `OrderId = "TSK:{taskId}"` (`:243`), `EnqueueTask` (`:246`), лог (`:248`), `Commit` (`:250`).
3. `tasks-events` → событие `TaskEvent` (`:319-324`) → обработчики `OnTaskCancelled/OnTaskRunning/OnTaskFinished/OnTaskPaused` (`:83-86`). Cancelled и Finished тоже кладутся в ту же очередь (`:340`, `:378`).
4. `agv-low-battery` CRITICAL → элемент очереди с `AgvSerialNumber` (`:406-415`); `agv-waiting` WAITING → то же (`:446-455`).
5. `TaskWorker` (N воркеров, по умолчанию 1, `TaskWorker.cs:48`) берёт элемент `DequeueTaskAsync` (`:430`), ветвится по `wmsTaskStatus` (`:433,491,502,512,520`).
6. Ветка Created: `TryAssignAgvAsync` (`:455`, владелец узла из трафика) → `AgvAssignAsync` (`:458`, POST `api/AgvTask/assign`) → `ValidateRouteAsync` (`:463`) → POST `api/AgvTask/process/{agv}` (`:405`) → API `AGVOrderService.ExecuteTaskAsync`.

## 3. Структура очереди

| Что | Где | Значение |
|---|---|---|
| Основное хранилище | `SimpleTaskQueueService.cs:21` | `ConcurrentDictionary<Guid, TaskQueueItem> _pending`, ключ = `TaskMessage.TaskId` |
| Сигнал | `SimpleTaskQueueService.cs:23` | `SemaphoreSlim _signal = new(0)`, Release на новый ключ |
| Наследие (не используется) | `SimpleTaskQueueService.cs:19` | `ConcurrentQueue<TaskQueueItem> _taskQueue`, наполняется только `EnqueueTask_Q` (`:101`), вызовов нет |
| Назначения | `SimpleTaskQueueService.cs:17` | `Dictionary<Guid,string> AssignedTasks`, обычный Dictionary без блокировки |
| Списки статусов | `SimpleTaskQueueService.cs:11-16` | `List<string>`, не потокобезопасны |
| Персистентность | не найдено | ни БД, ни Kafka-state; очередь только в памяти процесса |

- Очередь **одна на всех роботов**; на робота очередей нет. Привязка к роботу возможна только через поле элемента `TaskQueueItem.AgvSerialNumber` (`AGVModels\WMS\TaskQueueItem.cs:15`).

## 4. Поля приоритета

| Поле | Тип | Значение по умолчанию | Где |
|---|---|---|---|
| `TaskMessage.Priority` | `int`, JSON `priority` | `0` | `AGVModels\WMS\TaskMessage.cs:25-26` |
| `TaskMessage.IsHighestPriority` | `bool`, JSON `isHighestPriority` | `false` | `TaskMessage.cs:40-41` |
| `TaskQueueItem.EnqueuedAt` | `DateTime` | `DateTime.UtcNow` (инициализатор) | `TaskQueueItem.cs:12` |
| `TaskQueueItem.wmsTaskStatus` | `string` | `WMSTaskStatus.Created` | `TaskQueueItem.cs:14` |

- Других полей приоритета в задаче нет. `Order.Priority` (`AGVModels\VDA\Order.cs:59`) и `ActionPriority` (`AGVModels\VDA\VDAAction.cs:41`) относятся к VDA-заказу, не к очереди.
- Известное сообщение WMS: `priority: 0`, `isHighestPriority: true` (`doc\agents\2026-11-21-stage1.5-contracts\evidence\kafka-simple-tasks.json:1`).

## 5. Правило сортировки

`SimpleTaskQueueService.cs:56-60` (`DequeueTaskAsync`):

```csharp
_pending.Values
  .OrderByDescending(t => t.TaskMessage.IsHighestPriority)
  .ThenBy(t => t.TaskMessage.Priority)
  .ThenBy(t => t.EnqueuedAt)
  .FirstOrDefault();
```

Итог: 1) `isHighestPriority=true` раньше; 2) `priority` **по возрастанию** (0 раньше 5); 3) `EnqueuedAt` по возрастанию (FIFO). Сортировка LINQ по всему словарю на каждый dequeue, O(n log n).

- `PeekTaskAsync` (`:75-79`) использует `ThenByDescending(Priority)` и даёт другой порядок; метод нигде не вызывается (проверено grep по решению).

## 6. Kafka: офсет, рестарт, дубли

- Конфиг: `AutoOffsetReset=Earliest`, `EnableAutoCommit=true`, `AutoCommitIntervalMs=5000`, `SessionTimeoutMs=6000`, `MaxPollIntervalMs=300000` (`KafkaConsumerService.cs:69-79`); группа `rms-wms-task-proc`, топик `simple-tasks` (`AGVFleetManager\appsettings.json:18-27`).
- Порядок: `Consume` → десериализация → `EnqueueTask` → явный `Commit` (`:229-251`). Коммит только в ветке с не-template сообщением.
- Рестарт: очередь в памяти, при падении/перезапуске всё, что не выдано, теряется; уже закоммиченные офсеты WMS не повторяет, повторной заявки нет. Потери задачи WMS не видит (нет ни восстановления из Kafka, ни запроса состояния).
- Дубли: `EnableAutoCommit=true` вместе с явным `Commit` означает, что авто-коммит может зафиксировать офсет до постановки в очередь (окно между `Consume` и `EnqueueTask`). Дедуп по `TaskId` работает только внутри процесса (`:37-44`), после рестарта защиты нет.
- Ошибка обработки сообщения: лог и `Task.Delay(5000)`, офсет не откатывается (`:274-278`).

## 7. Выдача роботу

- Одновременно обрабатывается столько задач, сколько воркеров: `workersCount = Test:WorkersCount`, по умолчанию 1 (`TaskWorker.cs:22,48,56-59`).
- Робот получает задачу, только если API найдёт свободного: фильтр `CurrentState == IDLE && !Driving && (!checkNoLoadOnAgv || !HasLoad) && (!IsCharging || BatteryCharge >= ChargeTargetLevel)` и выбор ближайшего по узлу (`AGVOrderService.cs:113-136`).
- Ожидание робота внутри HTTP: `maxRetries=90`, `retryDelaySeconds=10`, `maxTotalWaitMinutes=30` (`AGVTaskService.cs:18-20,103-124`); по истечении задача помечается Failed и отправляется в WMS (`:126-135`). Т.е. очередь «ждёт» до 30 минут, блокируя единственного воркера.
- Если робот занят, а в очереди есть более приоритетная задача: вытеснения нет. `DequeueTaskAsync` возьмёт приоритетную первой, но работающую задачу никто не отменяет. Отмена приходит только отдельным событием `Cancelled` из WMS → POST `/api/AgvCommand/{agv}/cancel-order` в `Task.Run` (fire-and-forget) (`KafkaConsumerService.cs:336-353,515-537`).
- Занятость робота на время выполнения задачей не резервируется: `_activeTasks[serial] = taskId` (`AGVOrderService.cs:188`) и сразу удаляется в `finally` этой же функции (`:236-239`), т.е. удержание действует только в пределах создания заказа.
- `AGVTaskService` Singleton с одним полем `_TaskMessage` (`AGVTaskService.cs:14,189-192`): одновременные `assign`/`process` перетирают друг друга.

## 8. CRITICAL и WAITING

- Идут **через ту же очередь**: `HandleBatteryState:406-415`, `HandleWaitingState:446-455`, элемент создаётся `SendTaskQueueItem` (`:359-364`).
- Приоритет не повышается: `Priority=0`, `IsHighestPriority=false`, `EnqueuedAt=now` (инициализатор `TaskQueueItem.cs:12`). При равном priority они самые новые, поэтому в конце FIFO-хвоста: зарядка встанет после всех уже стоящих задач с priority 0.
- Обработка в `TaskWorker.cs:491-511`: CRITICAL → `POST /api/order/move-to-charge/{agv}` (`:336`), WAITING → `/api/order/move-to-parking/{agv}` (`:376`). Ни повторов, ни отчёта в WMS, ни обработки отказа (`:496-510` только лог об успехе).
- Ветка CRITICAL проверяет последний узел и `getready` (`TaskWorker.cs:288-352`): если робот не IDLE, задача просто теряется.

## 9. Дедупликация и отказ робота

- Дедуп только по `TaskId`: `_pending.TryAdd` (`SimpleTaskQueueService.cs:37`); дубль перезаписывает элемент и **не** добавляет сигнал (`:43`).
- Перезапись может уничтожить ещё не выданную задачу: событие Finished/Cancelled для того же `TaskId` создаёт элемент без `Actions` и с новым статусом (`KafkaConsumerService.cs:361-363`) и затирает Created в очереди; воркер уйдёт в ветку Cancelled/Finished (`TaskWorker.cs:512-526`).
- Отказ робота: отдельного протокола отклонения нет. Любая неудача (нет робота, маршрут недоступен, `process` вернул false) → `FailTaskAsync` (`TaskWorker.cs:531-536`): задача помечается Failed и отправляется `TaskCompletionMessage{Status=Failed}` в `tasks-events` (`TaskCompletionProducer.cs:27,41-46`). Повторной постановки в очередь нет.
- Просрочка: `CreatedAt < UtcNow - 24h` → сразу Failed (`TaskWorker.cs:435-441`).
- `MarkTaskAsRunning` из очереди не вызывается, `IsRunning` не используется; `IsFailed` смотрит в список отменённых (`SimpleTaskQueueService.cs:175`), т.е. проваленные не распознаются.

## 10. Логи и метрики

- Приём: `Received message from partition/offset` (`KafkaConsumerService.cs:233`), `[QUEUE] Задача ... добавлена в очередь. Очередь: N` (`:248`), `Message committed. Offset` (`:251`).
- Выдача: `Задача {TaskId} назначена на AGV` (`TaskWorker.cs:473`), `отправлена на исполнение. В очереди: N` (`:482`), `провалена` (`:535`), `устарела` (`:439`), `ранее была отменена` (`:445`), зарядка/паркинг (`:498,509`). API: `AGVOrderService.cs:187,261,266`, `AGVTaskService.cs:119-120,164-167`.
- Счётчиков, гистограмм, таймингов нет; `QueueCount` (`SimpleTaskQueueService.cs:181`) считает неиспользуемый `_taskQueue`, поэтому в логах всегда `0`.

## 11. Ограничения и таймауты

- Ограничения размера очереди: не найдено (искал `MaxQueue`, `QueueLimit`, `Queue:`, `QueueTimeout`, `DequeueTimeout` по всему решению).
- Таймаута ожидания в очереди нет; проверки только после извлечения: возраст 24 ч (`TaskWorker.cs:435`), HTTP-таймаут клиента 10 мин (`TaskWorker.cs:43`, `KafkaConsumerService.cs:64`), пауза 1 с перед назначением (`:451`) и 5 с после успеха (`:483`).
- `MaxPollIntervalMs = 300000` (`KafkaConsumerService.cs:78`).

## 12. Дефекты эталона (номера строк)

1. `SimpleTaskQueueService.cs:181` `QueueCount` всегда 0, метрика в логах бесполезна.
2. `SimpleTaskQueueService.cs:56-60` против `:75-79` разный порядок при равном приоритете (Peek перевёрнут).
3. `SimpleTaskQueueService.cs:175` `IsFailed` читает `_cancelledTasks`.
4. `SimpleTaskQueueService.cs:17` и `:11-16` не потокобезопасны при 2+ воркерах и параллельном consumer.
5. `KafkaConsumerService.cs:410,450` ключ элемента `Guid.Empty` для CRITICAL и WAITING: события разных роботов схлопываются в один элемент на `_pending`.
6. `KafkaConsumerService.cs:74` авто-коммит вместе с явным `Commit`, потеря сообщения при падении между `Consume` и `EnqueueTask`.
7. `TaskWorker.cs:458-489`: взятая из очереди задача при отсутствии готового робота не возвращается в очередь, а сразу Failed.
8. `AGVOrderService.cs:188` + `:236-239`: `_activeTasks` не удерживает робота на время выполнения.
9. `KafkaConsumerService.cs:349` отмена в `Task.Run` без ожидания результата; ошибка отмены только в лог.
10. Очередь не персистентна: рестарт `AGVFleetManager` = потеря всех не выданных задач без уведомления WMS.

## 13. Что повторить у нас (правила)

- Порядок выбора: `isHighestPriority` (true первым), затем `priority` по возрастанию, затем время постановки (FIFO). Это единственный контракт приоритета, его и переносим.
- Ключ очереди = `taskId`; повторная постановка того же `taskId` не создаёт второй элемент.
- Отдельная ветка поведения по статусу задачи: Created (выдача), CRITICAL (на зарядку), WAITING (на паркинг), Cancelled/Finished (снятие назначения).
- Отчёт в WMS о неудаче: `tasks-events` с ключом `taskId` и `Status=Failed`.
- Приём: сначала постановка в очередь, затем коммит офсета.

Явно **не** переносим: отсутствие персистентности, схлопывание CRITICAL/WAITING по `Guid.Empty`, немедленный Failed вместо возврата в очередь, `_activeTasks`, снимаемый в `finally`, неиспользуемый `_taskQueue` и `QueueCount`.

## 14. Что проверить на стенде

1. Две задачи `priority=5` и `priority=0`, `isHighestPriority=true` у второй: первая на исполнение должна уйти вторая.
2. Две задачи `priority=0`, у второй `isHighestPriority=true`, поставить в обратном порядке: проверить, что highest забирается первой.
3. Повторная публикация того же `taskId` в `simple-tasks`: в очереди одна запись, ошибок нет.
4. Kill `AGVFleetManager` с 3 задачами в очереди: зафиксировать, что задачи теряются и WMS молчит (воспроизводим дефект, чтобы решить, как у нас).
5. Один робот занят, две задачи в очереди: убедиться, что уходит вторая (приоритетная) только после освобождения, вытеснения нет.
6. CRITICAL от двух роботов подряд, пока очередь не пуста: у нас не должно быть потери второго события (в эталоне теряется).
7. WAITING при `CurrentState != IDLE`: в эталоне событие теряется; проверить наш вариант.
8. Отказ робота на `process` (например, `HasLoad=false` для DROP, `AGVOrderService.cs:199-203`): проверить, что в `tasks-events` приходит ровно одно `Failed` по этому `taskId`.
9. Cancelled для ещё не выданной задачи: задача не должна попасть на робота и не должна блокировать очередь.
10. Задача старше 24 ч: ожидаем Failed; убедиться, что сообщение не уходит дважды.
