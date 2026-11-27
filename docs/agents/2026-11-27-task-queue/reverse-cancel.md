# Отмена задач WMS, статусы и выбор AGV (эталон AGVControl)

Разбор по коду `C:\Projects\VRouter\AGVControl`. Собран по запросу к реверс-инженеру,
привязки к строкам указаны в тексте.

## 1. Отмена задачи WMS

- Fleet Manager подписан на `tasks-events` и читает события с полями `TaskId`, `Status`,
  `AgvId` (`AGVFleetManager/Services/KafkaConsumerService.cs:218-219,254-257`,
  `AGVModels/DTOs/TaskEventMessage.cs:5-9`).
- Отмена определяется значением `Status = "Cancelled"`
  (`AGVModels/Enums/WMSTaskStatus.cs:10-18`).
- Обработка `Cancelled` (`KafkaConsumerService.cs:336-352`): создается элемент очереди,
  AGV выбирается из `AssignedTasks` по `TaskId`, иначе берется `AgvId` из события,
  затем вызывается HTTP-отмена и задача помечается отмененной в локальной очереди.
- HTTP: `POST /api/AgvCommand/{serial}/cancel-order` с телом `{ taskId }`
  (`KafkaConsumerService.cs:515-525`). Контроллер тело не принимает и отменяет текущий
  заказ робота (`AGVControlApi/Controllers/AgvCommandController.cs:88-92`,
  `AGVControlApi/Services/AgvCommandService.cs:726-752`).
- Задача ещё в очереди: отдельного удаления по `TaskId` нет, она снова попадает
  в `EnqueueTask`, а worker позже пропускает отмененную
  (`KafkaConsumerService.cs:359-364`, `AGVFleetManager/Services/TaskWorker.cs:433-447`).
  Постановка может перезаписать существующий элемент `_pending`
  (`SimpleTaskQueueService.cs:29-44`).
- Задача в работе: выбирается назначенный AGV, уходит VDA-команда `cancelOrder`, если робот
  онлайн и у него есть текущий заказ (`AgvCommandService.cs:730-744`). Событие `Cancelled`
  публикуется монитором при получении состояния отмененного заказа
  (`AGVControlApi/Monitor/StateMonitorService.cs:1517-1547`).
- Задача уже завершена: проверки завершенности в `OnTaskCancelled` нет
  (`KafkaConsumerService.cs:336-352`), активного заказа нет, `cancel-order` вернет ошибку
  (`AgvCommandService.cs:736-740`). Сообщение `Cancelled` при этом все равно может попасть
  в очередь.
- Дефект: в `tasks-events` уходит `TaskId`, `Status`, `AgvId`
  (`StateMonitorService.cs:1526-1537`), идентификатора заказа в теле нет, а `TaskId`
  из HTTP-запроса контроллером не используется (`KafkaConsumerService.cs:521-522`,
  `AgvCommandController.cs:88-92`).

## 2. Статусы `tasks-events`

| Статус | Когда | Где |
|---|---|---|
| `Running` | начало обработки задачи | `AGVControlApi/Services/AGVOrderService.cs:565-579` |
| `Finished` | состояние робота о завершении заказа | `Monitor/StateMonitorService.cs:1487-1515` |
| `Cancelled` | состояние робота об отмене заказа | `StateMonitorService.cs:1517-1547` |
| `Failed` | ошибка выполнения, назначения или состояние ошибки | `StateMonitorService.cs:1550-1579`, `TaskWorker.cs:531-535`, `AGVOrderService.cs:541-562` |

- Публикатор по умолчанию пишет в `tasks-events`
  (`AGVControlApi/Services/KafkaCompletionProducer.cs:27,35-41`).
- `Created` есть как значение по умолчанию DTO, отправки не найдено
  (`AGVModels/Kafka/TaskCompletionMessage.cs:10-14`).
- `Paused` есть в константах, публикации в `tasks-events` не найдено; входящее событие лишь
  меняет локальное состояние (`KafkaConsumerService.cs:384-389`).
- Статуса `Queued` или `Waiting` в `tasks-events` нет: постановка в очередь не публикуется.

## 3. Выбор робота

- Очередь обрабатывается по одной задаче за итерацию (`TaskWorker.cs:424-430`).
- Для задач без заранее заданного робота вызывается `api/AgvTask/assign`
  (`TaskWorker.cs:237-251`).
- Кандидат: `ONLINE`, `IDLE`, не едет; при нескольких действиях требуется отсутствие груза;
  заряжающийся робот допускается только при заряде не ниже целевого порога
  (`AGVControlApi/Services/AGVOrderService.cs:106-118`).
- Среди подходящих выбирается ближайший к узлу первого действия по квадрату расстояния XY
  (`AGVOrderService.cs:127-141`). Это не первый свободный и не ротация; фильтров по
  грузоподъемности и типу в этом выборе нет.
- Нет свободных: `TryGetAvailableAgvAsync` возвращает `null` (`AGVOrderService.cs:120-125`),
  `AGVTaskService.AgvAssignTaskAsync` повторяет попытки каждые 10 секунд, максимум 90 раз
  или 30 минут, затем публикует `Failed` (`AGVControlApi/Services/AGVTaskService.cs:18-20,98-134`,
  `TaskWorker.cs:480-489`).

## 4. Робот ушёл офлайн

- При новом выборе офлайн-робот исключается (`AGVOrderService.cs:106-118`).
- Для уже назначенной задачи переназначения, повторной постановки или публикации `Failed`
  при переходе робота в офлайн не найдено. Искали в `TaskWorker.cs`, `AGVOrderService.cs`,
  `StateMonitorService.cs` по `ConnectionState`, `OFFLINE`, `AssignedTasks`, `TaskId`.

## Что из этого применяем у нас

1. Отмена задачи приходит событием `Cancelled` в `tasks-events`: подписаться и снимать
   задачу с очереди, не отправляя заказ; если заказ уже исполняется, отменять его
   (`cancelOrder`) и публиковать `Cancelled`.
2. Публикуем те же статусы, что эталон: `Running`, `Finished`, `Failed`, `Cancelled`.
   `Queued` наружу не отправляем, чтобы не ломать ожидания WMS.
3. Выбор робота: ближайший к узлу первого действия среди подходящих. Это уточняет нашу
   текущую схему с одним роботом и заранее готово к нескольким.
4. Офлайн назначенного робота: считаем дефектом эталона, у нас задача возвращается в очередь
   и переназначается, время ожидания в очереди при этом продолжает идти.
