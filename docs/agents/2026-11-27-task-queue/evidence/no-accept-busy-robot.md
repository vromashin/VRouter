# NO_ACCEPT при автопереездах: робот занят заказом или задачей очереди

Причина шума на стенде (`ORD_00223`, `ORD_00224`, `ORD_00225` со статусом `Failed`,
`NO_ACCEPT`): `RobotRelocationWorker` создавал VDA-заказ переезда роботу, который уже занят
заказом задачи WMS. Робот отказывал в приеме, заказ оставался в `vrt_RobotOrder` в статусе
`Failed`, в журнале появлялась ошибка.

## Что изменено

`src/VR.RoutePlanner.Workers/RobotRelocationWorker.cs`

- На тик строится карта занятых роботов: серийный номер → причина (`активный заказ` из
  `IRobotOrderRepository.GetActiveAsync`, `исполняемая задача очереди` из
  `RobotTaskRegistry.Running()`).
- Занятые роботы исключаются из пакета зарядки и из пакета парковки (в дополнение к
  существующему правилу О-14: непустая очередь отменяет парковку по простою).
- Перед созданием заказа занятость перепроверяется точечно через
  `IRobotOrderRepository.GetActiveForRobotAsync`: снимок `GetActiveAsync` сделан в начале тика,
  а заказ задачи WMS мог появиться между снимком и выдачей переезда.
- Если робот занят, заказ не создается, в журнал уходит одна строка уровня `Debug`
  (`переезд на {Type} не создается, робот занят ({Reason})`). Счетчик попыток не растет,
  повтор происходит на следующем тике обычным порядком.

## Тесты

`tests/VR.RoutePlanner.Tests.Unit/Robots/RobotRelocationWorkerTests.cs`

- `TickAsync_QueueTaskRunning_DoesNotParkIdleRobot` — робот с исполняемой задачей очереди
  не получает переезд в парковку после `WaitingMinutes` простоя.
- `TickAsync_QueueTaskRunning_DoesNotSendRobotToCharge` — то же для зарядки по низкому заряду.
- `TickAsync_OrderAppearedAfterTickSnapshot_DoesNotPark` — заказ, которого не видит снимок
  тика, но видит точечный запрос: парковка не создается.
- `TickAsync_OrderAppearedAfterTickSnapshot_DoesNotCharge` — то же для зарядки.
- Свободный робот получает переезд как раньше: `TickAsync_Parking_AfterWaitingMinutes`,
  `TickAsync_ChargePriority_LowestBatteryGoesFirst`, `TickAsync_BusyRobot_DoesNotBlockOtherRobot`.

Подстановочный репозиторий получил `InvisibleToActiveList` — заказы, видимые только
`GetActiveForRobotAsync`; так воспроизводится гонка между началом тика и выдачей задачи WMS.

## Вывод проверки

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
VR.RoutePlanner.Tests.Simulation.dll  : пройдено 1, пропущено 0
VR.RoutePlanner.Tests.Load.dll        : пройдено 1, пропущено 0
VR.RoutePlanner.Tests.Contracts.dll   : пройдено 13, пропущено 0
VR.RoutePlanner.Tests.Unit.dll        : пройдено 532, пропущено 0
VR.RoutePlanner.Tests.Integration.dll : пройдено 44, пропущено 0
```

## Что проверить владельцу

Живой стенд: юнит-тестами не проверяется поведение VDA-обмена и фактический отказ робота.
Проверка после выкладки:

1. Робот занят задачей WMS (в `vrt_RobotOrder` есть заказ в `Sent`/`Accepted`/`Executing`
   либо задача исполняется по реестру).
2. Дождаться простоя дольше `Routing:Charging:WaitingMinutes`.
3. Ожидание: новых строк `vrt_RobotOrder` со статусом `Failed` и причиной `NO_ACCEPT` нет;
   в журнале Debug одна строка «робот занят» на робота за тик.
4. После завершения заказа робот получает переезд в парковку на ближайшем тике.

Файл-доказательство правки: `src/VR.RoutePlanner.Workers/RobotRelocationWorker.cs`
(методы `BusyRobots`, `SkipBusyAsync`, `ChargeBatchAsync`, `ParkingBatchAsync`).
