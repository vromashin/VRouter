# Архитектурный разбор дефекта: встречные резервы на одном коридоре

**Репозиторий:** VR.RoutePlanner
**Ветка:** ai/stage6-traffic
**HEAD:** 60fc51b
**Дата разбора:** 2026-12-02

## Факт со стенда

Два робота едут навстречу по коридору wa104 - wa148 и физически упираются. Резервы при этом у обоих:

- 98001: wa104, driving=true, рёберные RESERVED: направление 1 (3 шт) и направление 2 (1 шт), узлы 5
-  98002: wa148, driving=true, рёберные RESERVED: направление 1 (14 шт) и направление 2 (1 шт), узлы 11
- оба стоят больше четырёх минут

Направление считается верно: в логе для оси 53.85 есть "перегон Forward -> направление 1" и "перегон Backward -> направление 2".

**Инвариант:** на одном ресурсе не более одного направления в статусе RESERVED или OCCUPIED.

## Корневая причина

**src/VR.RoutePlanner.Infrastructure/Traffic/ReservationEngine.cs:244** (блокировка), **:289** (проверка правил)
**src/VR.RoutePlanner.Infrastructure/Traffic/ReservationRules.cs:45** (проверка встречного резерва по ResourceId)

### Механизм нарушения

Блокировка строк vrt_TrafficResource через SELECT ... FOR UPDATE идет по ResourceId из окон запроса (ReservationEngine.cs:235-246). Проверка встречных направлений в ReservationRules.Evaluate ищет активные резервы на том же ResourceId (ReservationRules.cs:45).

Если два робота резервируют встречные направления на одном физическом коридоре (один и тот же EdgeId из графа), но под разными AgvProfile или MapVersionId, они получают разные ResourceId из TrafficResourceLookup.GetAsync (TrafficResourceLookup.cs:96: фильтр WHERE row.MapVersionId == mapVersionId && row.AgvProfile == agvProfile).

Следствие:
1. Блокировки FOR UPDATE не пересекаются: процессы блокируют разные строки vrt_TrafficResource.
2. Оба процесса проходят FindRuleConflictAsync одновременно.
3. Каждый не видит резервов другого (поиск идет по своему ResourceId).
4. Оба вставляют встречные резервы на один физический коридор.
