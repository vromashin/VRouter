# Доказательства: участки завершенного заказа и автопереезд только ONLINE

Ветка `ai/stage45-telemetry`, база `4b43b05`.

## Что проверено локально

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 1 и прогон 2)
  Tests.Contracts    : пройдено 13, не пройдено 0
  Tests.Simulation   : пройдено 1,  не пройдено 0
  Tests.Load         : пройдено 1,  не пройдено 0
  Tests.Unit         : пройдено 789, не пройдено 0
  Tests.Integration  : пройдено 64, не пройдено 0
```

Новые тесты (Unit): `Traffic/SegmentOrderFlowCompletionTests` —
`Complete_WithoutLastNode_IssuedSegmentsCompleted_UnissuedReleased`,
`Complete_ReservedSegment_LastNodeBehindBoundary_BecomesCompletedWithMarks`;
`Robots/RobotRelocationWorkerTests` — `TickAsync_OfflineRobot_DoesNotGetChargeOrder`,
`TickAsync_OnlineRobot_GetsChargeOrder`, `TickAsync_UnknownConnectionState_DoesNotGetRelocation`,
`TickAsync_OfflineRobot_DoesNotParkAndLogsOncePerTick`.

## Что проверяет владелец на стенде

1. Завершить заказ так, чтобы `state` робота не присылал `lastNodeSequenceId` (или присылал
   номер меньше границы участка), и после закрытия выполнить:

   ```sql
   SELECT "Sequence", "FirstNodeSequenceId", "LastNodeSequenceId", "Status", "StartedAt", "CompletedAt"
   FROM public."vrt_RouteSegment" WHERE "OrderId" = '<orderId>' ORDER BY "Sequence";
   ```

   Ожидается у выданных участков `Status = 4` (`COMPLETED`) и заполненные `StartedAt`/`CompletedAt`;
   `Status = 3` (`RELEASED`) только у участков, которые роботу не публиковались.
   Телеметрия участка (`ActualStart`/`ActualEnd`) заполняется из этих же строк
   (`OrderTelemetryRecorder.RecordOrderFinished`).

2. Перевести робота в `Agvs.ConnectionState = 'OFFLINE'`, дождаться тика автопереездов:
   новых строк в `vrt_RobotOrder` по этому роботу быть не должно, в журнале
   `VR.RoutePlanner.Workers.RobotRelocationWorker` — одна строка уровня Debug на тик
   «Автопереезды не создаются: роботы не в сети».

Боевая база `rms` в рамках правки не затрагивалась, миграций нет.
