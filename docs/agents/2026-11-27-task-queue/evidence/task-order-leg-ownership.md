# Плечи задачи WMS продолжаются только в собственном заказе TSK:<taskId>

Дефект стенда: после первого плеча, не потребовавшего движения (робот уже стоял в узле),
продолжение задачи взяло «текущий активный заказ робота» — заказ автопереезда, созданный
параллельно. Задача упала вместе с чужим заказом:

```
Задача 67674521-...: шаг wo-2-7 под заказом ORD_00229, версия 0
Заказ ORD_00229 провален: NO_ACCEPT
System.InvalidOperationException: Заказ ORD_00229 завершился со статусом Failed.
```

## Что изменено

`src/VR.RoutePlanner.Infrastructure/Kafka/SimpleTaskWorker.cs`

- `PublishLegsAsync`: идентификатор заказа задачи (`TaskOrderId(task.TaskId)`) вычисляется один
  раз и передается в `CreateTaskOrderAsync` на **каждом** плече. Раньше `orderIdOverride`
  передавался только для первого заказа, а заказ, закрытый сразу (робот уже стоял в узле),
  получал номер счетчика — и следующее плечо продолжало первый активный заказ робота.
- После создания/продления плеча заказ проверяется `EnsureTaskOrder`: чужой идентификатор —
  ошибка конфигурации, а не повод вести чужой заказ.

`src/VR.RoutePlanner.Application/Robots/RobotOrderService.cs`

- `EnsureTaskOrder(order, taskOrderId)`: `OrderId` должен совпадать с `TSK:<taskId>`, иначе
  ошибка в журнал и `OrderRejectedException(ORDER_NOT_OWNED)`. В `ExecuteAsync` это уходит
  в общий обработчик О-15: задача возвращается в очередь, `Failed` не публикуется, чужой
  заказ не изменяется.
- `CreateTaskOrderAsync`: строка с тем же `orderIdOverride`, но выданная другому роботу,
  не перезаписывается — отказ `ORDER_NOT_OWNED` до публикации (иначе `SaveAsync` обновил бы
  чужой заказ).
- Ветка «робот уже на целевом узле, движение не требуется» сохраняет заказ со своим
  `TSK:`-идентификатором и терминальным статусом `Completed`. Продолжение плеча перезаписывает
  ту же строку по `OrderId`, поэтому в `vrt_RobotOrder` остается одна строка задачи.

## Тесты

`tests/VR.RoutePlanner.Tests.Unit/Robots/TaskOrderLegTests.cs`

- `PublishLegs_FirstLegWithoutMovement_SecondLegCreatesOwnTaskOrder` — задача из двух действий,
  первое не требует движения: второе плечо создает заказ `TSK:T-1`, в хранилище ровно одна
  строка задачи, номер счетчика не занимается, строка закрытого чужого заказа не изменена.
- `PublishLegs_ContinuationKeepsTaskOrder_WhenForeignOrderBecomesActive` — между плечами у робота
  появляется активный заказ автопереезда; оба сообщения уходят под `TSK:T-1`, чужой заказ
  остается в прежней версии и статусе.
- `EnsureTaskOrder_ForeignOrder_ThrowsAndKeepsForeignRow` — чужой заказ дает
  `ORDER_NOT_OWNED`, строка не изменяется, публикации нет.
- `CreateTaskOrder_TaskOrderIdOwnedByAnotherRobot_RejectedAndRowKept` — `TSK:`-идентификатор,
  занятый строкой другого робота, не перезаписывается.

`tests/VR.RoutePlanner.Tests.Unit/Tasks/TaskNotAcceptedTests.cs`

- `Execute_RobotHasForeignActiveOrder_DoesNotAdoptAndCreatesOwnTaskOrder` — робот занят чужим
  заказом: задача не перехватывает его и не изменяет; после освобождения создает свой
  `TSK:T-1`, чужая строка не изменена и не удалена.

## Вывод проверок

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
VR.RoutePlanner.Tests.Simulation.dll  : пройдено 1, не пройдено 0
VR.RoutePlanner.Tests.Load.dll        : пройдено 1, не пройдено 0
VR.RoutePlanner.Tests.Contracts.dll   : пройдено 13, не пройдено 0
VR.RoutePlanner.Tests.Unit.dll        : пройдено 537, не пройдено 0
VR.RoutePlanner.Tests.Integration.dll : пройдено 44, не пройдено 0
```

## Что проверяется владельцем

Сценарий стенда не воспроизведен в юнит-тестах целиком (нужны Kafka, WMS и автопереезды):

1. Дать роботу задачу WMS, у которой первый узел совпадает с текущим положением робота.
2. Параллельно дать этому же роботу автопереезд, чтобы у него появился активный заказ `ORD_`.
3. Проверить в журнале: все шаги задачи идут под одним `TSK:`-заказом; строки `ORD_`
   автопереезда не меняются; при отказе приема задача возвращается в очередь, а не падает.
4. Проверить в базе: `select orderid, status from "vrt_RobotOrder" where orderid like 'TSK:%'`
   — на задачу одна строка, `ORD_`-строки с прежними `orderupdateid`/`status`.

Доказательство правки: `src/VR.RoutePlanner.Infrastructure/Kafka/SimpleTaskWorker.cs`
(`PublishLegsAsync`), `src/VR.RoutePlanner.Application/Robots/RobotOrderService.cs`
(`EnsureTaskOrder`, проверка владельца в `CreateTaskOrderAsync`).
