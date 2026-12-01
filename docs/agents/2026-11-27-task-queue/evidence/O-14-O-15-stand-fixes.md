# Две правки по фактам стендового прогона

Ветка `ai/task-queue`, HEAD на момент начала работы `624826d`.

## Дефект 1: заряд и узел из устаревшей строки `Agvs`

Симптом: робот в парковке с зарядом 15 % получил задачу WMS и выполнил ее.

Правка: `SimpleTaskWorker` в решении О-14 берет заряд и `lastNodeId` из свежего состояния
робота (`RobotOrderService.GetRobotStateAsync`, тот же снимок, что у проверки занятости).
Состояние старше `Routing:Kafka:StateFreshSeconds` (новый параметр, по умолчанию 20 с)
заменяется строкой `Agvs`, предупреждение пишется один раз на робота.

Тесты: `SimpleTaskWorkerChargingTests`
- `Dispatch_FreshStateBelowLowerLimit_OverridesParkingRow`
- `Dispatch_FreshStateAboveLowerLimit_OverridesParkingRow`
- `Dispatch_StaleState_FallsBackToAgvsRowWithSingleWarning`
- `Dispatch_ChargePolicy_IsBuiltOnFreshState` (парковка 15/90, станция 60/85, обычный узел)

## Дефект 2: автопереезды падают с NO_ACCEPT

Симптом: `ORD_00240`–`ORD_00243` в базе `Failed` с причиной `NO_ACCEPT`.

Правка:
- `RobotRelocationWorker`: перед созданием заказа переезда ожидание готовности робота
  (`driving == false`, нет действий `PENDING`/`RUNNING`), не дольше 5 с; при отказе робота
  строка заказа удаляется, пауза и счетчик попыток идут прежним механизмом; после
  исчерпания попыток в журнал пишется причина и новые строки не создаются.
- `RobotRelocationService.DropNotAcceptedAsync`: удаляет строку заказа переезда, который
  робот не принял (`Rejected` либо `Failed` с `NO_ACCEPT`).

Тесты: `RobotRelocationWorkerTests`, `RobotRelocationServiceTests`
- `TickAsync_ReadyRobot_GetsRelocation`
- `TickAsync_RobotDriving_DoesNotCreateOrderAndWaits`
- `TickAsync_RobotHasRunningAction_DoesNotCreateOrder`
- `TickAsync_RobotHasPendingAction_DoesNotCreateOrder`
- `TickAsync_RobotBecameReadyDuringWait_CreatesOrder`
- `TickAsync_OrderNotAccepted_RowDeletedAndRetryAfterPause`
- `TickAsync_MaxAttemptsAfterNoAccept_NoNewRowsAndReasonLogged`
- `DropNotAccepted_NotAcceptedOrder_RowDeleted`
- `DropNotAccepted_ExecutingOrder_KeepsRow`

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
    Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
    Unit: 566 пройдено, 0 не пройдено
    Integration: 44 пройдено, 0 не пройдено
    Contracts/Load/Simulation: по 1/1/13, не пройдено 0
```

## Что проверить владельцу на стенде

1. Что робот с зарядом ниже 20 % в парковке не получает задачу WMS при свежем `state`
   (в журнале нет предупреждения про устаревшее состояние).
2. Что после завершения задачи WMS переезд создается не раньше готовности робота и в базе
   нет новых строк `vrt_RobotOrder` со статусом `Failed` и причиной `NO_ACCEPT`.
