# Этап 3: ReservationEngine на PostgreSQL

Дата: 1 декабря 2026. Ветка: `ai/task-queue` (продолжение) или новая `ai/stage3-reservation`.
Основание: `docs/A297_Plan_RoutePlanner_TrafficManager.md` (этап 3),
`docs/A297_RoutePlanner_TrafficManager.md` (раздел 6), решения владельца от 1 декабря.

## Решения владельца

| Вопрос | Решение |
|---|---|
| Объём | только перенос резервирования в PostgreSQL; SIPP, сегменты, коридоры, deadlock не входят |
| Миграции | разрешены, включая `CREATE EXTENSION btree_gist` |
| Аварийное освобождение | `EXPIRED` по таймауту с записью «требуется разбор», без тихого снятия |
| Мультиэкземплярность | на стенде и в проде один экземпляр; защита в БД всё равно делается |
| Запас по времени | `HeadwaySeconds` в конфигурации, значение подбираю по стенду |
| Конфликт резерва | сразу пробовать другого робота, потом возврат в очередь |
| Кто резервирует | все заказы: WMS, операторские, автопереезды |
| История | `vrt_ReservationHistory` в этом этапе |
| Приёмка | интеграционный тест на локальном PostgreSQL, два подключения |
| Ёмкость больше одного | остаётся на этап 6 |

## Что есть сейчас

- `TrafficCoordinator` + `TrafficReservationRegistry`: резервирование в памяти процесса,
  используется `RobotOrderService`, очистка в `TrafficReservationCleanupWorker`.
- Ресурсы: `vrt_TrafficResourceNode` и `vrt_TrafficResourceEdge` по профилю робота,
  строятся `TrafficResourceBuilder`.
- Горизонт резервирования: `TrafficHorizon`, `TrafficHorizonCalculator`.

Этап 3 заменяет память процесса таблицей и защитой от пересечений на уровне БД.

## Схема данных

### `vrt_Reservation`

| Колонка | Тип | Назначение |
|---|---|---|
| `Id` | uuid | первичный ключ |
| `RobotId` | varchar(64) | серийный номер робота |
| `OrderId` | varchar(64) | заказ, к которому относится резерв (`TSK:`/`ORD_`) |
| `MapVersionId` | uuid | версия карты |
| `ResourceId` | uuid | ресурс из `vrt_TrafficResource*` |
| `SegmentId` | uuid null | зарезервировано под этап 4 |
| `StartTime` | timestamptz | начало интервала `[`)` |
| `EndTime` | timestamptz | конец интервала |
| `Direction` | smallint null | зарезервировано под этап 6 |
| `Status` | smallint | 1 `RESERVED`, 2 `OCCUPIED`, 3 `RELEASED`, 4 `CANCELLED`, 5 `EXPIRED` |
| `CreatedAt` | timestamptz | создание |
| `UpdatedAt` | timestamptz | обновление |

Ограничение (проверено на PostgreSQL 14.25 стенда, `gist_uuid_ops` есть):

```sql
CREATE EXTENSION IF NOT EXISTS btree_gist;

ALTER TABLE "vrt_Reservation"
ADD CONSTRAINT "EX_vrt_Reservation_Resource_Time"
EXCLUDE USING gist (
    "ResourceId" WITH =,
    tstzrange("StartTime", "EndTime", '[)') WITH &&
) WHERE ("Status" IN (1, 2));
```

Индексы: `(RobotId, Status)`, `(OrderId)`, `(EndTime)` для свипа.

### `vrt_ReservationHistory`

| Колонка | Тип | Назначение |
|---|---|---|
| `Id` | uuid | первичный ключ |
| `ReservationId` | uuid | ссылка на резерв |
| `RobotId` | varchar(64) | робот |
| `ResourceId` | uuid | ресурс |
| `FromStatus` | smallint null | было |
| `ToStatus` | smallint | стало |
| `Reason` | varchar(128) | причина перехода |
| `ChangedAt` | timestamptz | когда |

Пишется в той же транзакции, что и изменение резерва. Отключение через
`Routing:Reservation:HistoryEnabled` (по умолчанию включено).

## Контракт движка

```csharp
public interface IReservationEngine
{
    Task<ReservationResult> TryReserveAsync(ReservationRequest request, CancellationToken ct);
    Task<int> MarkOccupiedAsync(string robotId, int lastNodeSequenceId, CancellationToken ct);
    Task<int> ReleaseAsync(string robotId, ReservationReleaseReason reason, CancellationToken ct);
    Task<int> SweepExpiredAsync(DateTimeOffset now, CancellationToken ct);
}
```

`ReservationRequest`: робот, заказ, версия карты, список окон
`(ResourceId, StartTime, EndTime)`, посчитанных из маршрута и `HeadwaySeconds`.

Правила:

1. Окна сортируются по `ResourceId`, вставка идёт одной транзакцией, при конфликте
   откат всей операции и возврат `Blocked` с ресурсом и владельцем.
2. `StartTime` окна = время прибытия минус `HeadwaySeconds`, `EndTime` = время убытия
   плюс `HeadwaySeconds`; перекрытие с чужим резервом запрещено ограничением БД.
3. `MarkOccupiedAsync` переводит в `OCCUPIED` резервы, чей узел робот уже прошёл
   по `lastNodeSequenceId`, и освобождает пройденные.
4. `ReleaseAsync` вызывается при завершении, отмене и смене заказа.
5. `SweepExpiredAsync`: `RESERVED` без перехода в `OCCUPIED` дольше
   `ReservedExpirySeconds` и `OCCUPIED` без подтверждения состояния дольше
   `OccupiedExpirySeconds` переводятся в `EXPIRED` с записью уровня `Warning`
   «резерв истёк, требуется разбор».

Конфигурация `Routing:Reservation`:

| Ключ | По умолчанию | Смысл |
|---|---|---|
| `HeadwaySeconds` | 2 | запас до и после окна |
| `ReservedExpirySeconds` | 300 | сколько ждать перехода в `OCCUPIED` |
| `OccupiedExpirySeconds` | 600 | сколько ждать подтверждения состояния |
| `HistoryEnabled` | true | писать историю |
| `SweepSeconds` | 30 | период свипа |

## Интеграция

- `TrafficCoordinator` остаётся точкой входа; вместо `TrafficReservationRegistry`
  работает `IReservationEngine`. Интерфейс `ITrafficCoordinator` не меняется,
  чтобы не трогать вызовы в `RobotOrderService`.
- Диспетчер задач: при `Blocked` пробует следующего кандидата, если кандидатов нет —
  возвращает задачу в очередь с причиной `CAPACITY_BLOCKED` и паузой.
- Автопереезды и операторские заказы идут через тот же путь, отдельной логики нет.
- `TrafficReservationCleanupWorker` заменяется свипом движка.

## Тесты

Юнит:

- расчёт окон: прибытие, убытие, `HeadwaySeconds`, порядок сортировки;
- конфликт двух роботов на одном ресурсе: второй получает `Blocked` с владельцем;
- `MarkOccupiedAsync` освобождает пройденные узлы и переводит текущий в `OCCUPIED`;
- `ReleaseAsync` освобождает всё по роботу, пишет историю;
- свип переводит просроченные в `EXPIRED` и пишет предупреждение;
- `HistoryEnabled=false` не пишет историю.

Интеграционные (локальный PostgreSQL, `rms_vrp_test`):

- две параллельные транзакции на один ресурс: ровно одна проходит, вторая получает
  конфликт ограничения и обрабатывается как `Blocked`;
- повторы после освобождения проходят;
- история содержит все переходы;
- миграция применяется и откатывается на чистой базе.

## Критерии приёмки

1. Сборка без предупреждений, все наборы зелёные, включая новые интеграционные.
2. Параллельные запросы не создают пересекающихся интервалов (тест на двух подключениях).
3. Освобождение происходит по состоянию робота, а не по таймеру; истечение резерва
   пишется в журнал и историю.
4. Стенд: задачи WMS, операторские и автопереезды проходят как раньше, резервы
   освобождаются после завершения, в `vrt_Reservation` не остаётся `OCCUPIED`.
5. Отчёт по стенду и доказательства в `docs/agents`.

## Вне объёма

- Ёмкость узла больше одного, `DIRECTIONAL`, `PARALLEL`, конфликтные зоны.
- `IntersectionController`, `DeadlockDetector`, `DeadlockResolver`.
- SIPP, `SegmentManager`, rolling horizon.
- Мультиэкземплярный запуск сервиса (защита в БД есть, но второй экземпляр не запускаем).

## Порядок работ

1. Миграция и сущности: `vrt_Reservation`, `vrt_ReservationHistory`, расширение, ограничение.
2. `ReservationEngine`: резервирование, переход в `OCCUPIED`, освобождение, свип, история.
3. Перевод `TrafficCoordinator` на движок, удаление регистра из памяти.
4. Обработка `Blocked` в диспетчере: следующий кандидат, затем очередь.
5. Тесты: юнит и интеграционные на PostgreSQL.
6. Стенд: прогон сценариев очереди и переездов, проверка освобождения и отсутствия висящих резервов.
7. Приёмка контролёром.
