# Разбор зависания робота в симуляторе (opus)

Модель: `workerhub/claude-opus-5-5`, окно 750k, только чтение, 10 шагов из 20.
Исходники: `C:\Projects\VRP-Simulator\core\vdalogic` (ветка `vrp-rotate-timeout`),
`C:\Projects\VRP-Simulator\robotssimulator` (ветка `vrp`).

## Факты со стенда, которые давались на вход

- три робота выстроились в коридоре: `98001 wa65`, `98002 wa66`, `98003 wa185`, у всех
  `driving = true`, координаты не меняются минутами;
- `state` публикуется, позиции в базе и в `state` совпадают;
- строк `rotate blocked ... rotation canceled` в журнале нет;
- наша сторона закрыла заказы по `PROGRESS_TIMEOUT`, резервы и стоянки освободила,
  пересечений резервов не было.

## Главный вывод модели

Робот стоит с `driving = true`, когда траектория не построена: `doControl()` в
`robotssimulator/assets/VDARobots/common/src/RobotsModel/VDARobotModel.cpp:282-283`
делает `return`, не вызывая `setControl(v, w)`, поэтому управление остается нулевым,
а `driving` уже выставлен. Дальше состояние должно сниматься на следующем цикле
(`VDARobotLogic.cpp:273-277` → `nextNode()` → `setDriving(false)`), но если робот
попадает в ожидание действия, цикл движения не выполняется вовсе.

## Ответы по вопросам

1. `driving = true` вне `checkRotate` выставляется в `MotionController.cpp` на строках
   156, 218, 235. Критичный случай: строка 218 ставит `driving = true` до проверки
   `needBraking()`; при пустом `breakPoints` торможение возвращает `true`, и `driving`
   снимается только через две строки.
2. Исчерпание `nodeStates`/`edgeStates` дает короткое окно «`driving = true`, траектории
   нет», затем `nextNode()` снимает `driving`. Постоянного зависания это не дает.
3. Ожидание действия: если в `actionStates` есть `WAITING`/`RUNNING`, `VDARobotLogic`
   не вызывает `MotionController::integrate()`, траектория не строится, робот стоит,
   а `driving` может остаться `true`. Это самый правдоподобный сценарий для стенда,
   и его надо проверить по `state.actionStates`.
4. Наш патч отмены разворота корректен как аварийный выход, но не сбрасывает
   `trajFollow` и `canCheckPose`, поэтому после отмены может использоваться старая
   траектория. Рекомендация: после отмены очистить `trajFollow` и выставить
   `canCheckPose = false`.
5. Для диагностики на стенде: собрать строки `Stop on Node`, `rotate to angle`,
   `rotate blocked`, `breakPoints:`, `start:/end:`, `Have action`, и снять
   `state.actionStates`, `nodeStates`, `edgeStates`, `paused` по каждому роботу.

## Предложенные правки

- Вариант 1: в `doControl()` при отсутствии траектории явно `setControl(0, 0)` и
  запись в журнал «No trajectory, stopping control». Диагностика и предсказуемость.
- Вариант 2: в `MotionController::integrate()` выставлять `setDriving(true)`
  только если `needBraking()` ложно. Убирает окно «едет, но траектории нет».
- Дополнительно: после отмены разворота сбрасывать `trajFollow` и `canCheckPose`.

## Что проверяю на стенде (моя часть)

Первый по важности пункт: есть ли в `state.actionStates` записи `WAITING`/`RUNNING`
у стоящих роботов, и что с `nodeStates`/`edgeStates`. Если действие висит, дальше
смотрим, почему симулятор не завершает его; если `actionStates` пуст, значит версия
«нет траектории при `driving = true`» и правим `MotionController` по варианту 2.

## Проверка на стенде: причина найдена, и она не в симуляторе

Снят полный state робота 98001 в момент простоя:

```
driving = true
paused = false
safetyState = {"eStop": "AUTOACK", "fieldViolation": true}
errors = []
information = []
nodeStates: 5 узлов (все released)
edgeStates: 5 рёбер (все released)
actionStates: []
```

ieldViolation = true означает срабатывание защитного поля (лидар видит препятствие).
Робот исправен и имеет маршрут, но физически заблокирован. Это правдоподобная копия
поведения реальной машины: driving показывает наличие маршрута, а движение запрещено
защитным полем.

Следствия для нас:

1. Наша сторона не учитывает радиус защитного поля. В матрице конфликтов используются
   габариты и радиус разворота (1.19-1.4 м), а защитное поле больше, поэтому роботы
   встают внутри поля друг друга и останавливаются.
2. ieldViolation надо видеть и учитывать: отдельная причина отказа или паузы,
   запись в журнал и метрику, чтобы простой не выглядел как PROGRESS_TIMEOUT.
3. Дефект разворота не при чем: в журнале есть наши строки
   `rotate blocked: ... rotation canceled`, сторож сработал.

Дальше: параметр `SafetyFieldMeters` (порядка 2 м) в матрице конфликтов и обработка
`fieldViolation` в автомате заказа.