# 2026-12-03 11:49-11:58: мелкие дефекты этапа 6

Сборка: `VR.RoutePlanner.Infrastructure.dll` от 11:48, коммит `fb6c238`.
Стенд 131, `98001` и `98002`, карта 801, сценарий `crossing-test2.sh` после разблокировки.

## 1. Гонка по соседям `vrt_TrafficConflict`

Было: `ReservationEngine.TryReserveOnceAsync` блокировал строку только своего ресурса
(`SELECT ... FOR UPDATE` по запрошенным окнам), а `FindRuleConflictAsync` читал ещё и соседей
из матрицы конфликтов. Два процесса на разных ресурсах с общим соседом оба видели пустой снимок
и оба получали резерв.

Стало:

- перед проверкой правил берутся `pg_advisory_xact_lock(hashtextextended('vrt-reservation:' || id, 0))`
  по всем ресурсам запроса плюс соседям, в порядке возрастания идентификатора
  (`ReservationEngine.LockResourcesAsync`, `FindRelatedResourcesAsync`);
- выяснилось, что прежний `SELECT ... FOR UPDATE` молча ничего не блокировал, если строки ресурса
  нет в `vrt_TrafficResource` (тестовые и новые ресурсы). Advisory-блокировка от наличия строки
  не зависит.

Доказательство, тест `TryReserveAsync_ParallelThroughSharedNeighbour_OnlyOnePasses`:

```
без блокировки соседей: приняты оба резерва   (тест падает: 2 вместо 1)
с блокировкой соседей:  принят один резерв    (тест проходит)
```

## 2. `Agvs.CurrentOrderId` не очищался

Было: `RobotOrderWorker` писал `status?.OrderId` в `Agvs` всегда, включая закрытые заказы,
поэтому карта показывала робота занятым завершенным заказом.

Стало: пишется номер заказа только при `RobotOrderStatuses.IsActive` (`Sent`, `Accepted`,
`Executing`), иначе `null`. Проверка на стенде после прогона:

```
 SerialNumber | LastNodeId | CurrentOrderId
--------------+------------+----------------
 98001        | pa1        |
 98002        | wo-1-6     |
```

Обе ссылки пусты при завершенных заказах. До правки у 98001 висел `TSK:J7KRMQW...` в `Completed`.

## 3. Вместимость выше единицы

Решение оставлено консервативным: один робот на реберном ресурсе, направление и вместимость
не учитываются, приоритет у безопасности груза. Убран мертвый код, который создавал видимость
работающей вместимости: `CapacityConflict`, `DirectionalConflict`, `Opposite`, `Pair`,
`IsOpposite`, `Overlaps` в `ReservationRules`. В описании класса прямо записано, что вместимость
больше единицы не работает до появления достоверного направления.

## Регрессия прогона

```
            OrderId             |  Status   | Робот | Target |  Причина
--------------------------------+-----------+-------+--------+---------
 ORD_00329                      | Completed | 98001 | pa1    |
 TSK:N7RGM4R78ZSM34YX5W4CV3NS4W | Completed | 98001 | wo-2-7 |
 TSK:B9TM310XEQ04QDK51WA1DM15T8 | Completed | 98002 | wo-1-6 |

 активных резервов: 0
```

В журнале за прогон уровня warning и выше: ни одной строки про `TRAFFIC_DEADLOCK`, сторожа
офлайна, отказы резервов и провалы заказов. Роботы разъехались, коридор занят по очереди.

## Тесты

Unit 927 (было 917), Integration 76 (было 75). Новые: `RobotOrderStatusesTests` (7 случаев
активных и терминальных статусов) и `TryReserveAsync_ParallelThroughSharedNeighbour_OnlyOnePasses`.
