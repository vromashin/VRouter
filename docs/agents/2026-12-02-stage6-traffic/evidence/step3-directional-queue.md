# Шаг 3: DirectionalQueue, приоритет и защита от голодания

Ветка `ai/stage6-traffic`, коммит с правкой: `6a01554`.

## Что сделано

- `src/VR.RoutePlanner.Application/Traffic/DirectionalQueueContracts.cs` — `IDirectionalQueue`,
  `DirectionalQueueRequest`, `DirectionalQueueDecision`, снимок очереди, код причины `direction-queue`.
- `src/VR.RoutePlanner.Application/Traffic/DirectionalQueuePriority.cs` — формула
  `P = base + Alpha*T_wait + Beta*P_deadline + Gamma*P_business`, шкалы 0/50/100 и 0..100.
- `src/VR.RoutePlanner.Application/Traffic/DirectionalQueue.cs` — очередь в памяти процесса:
  разрешение одному направлению, удержание направления, переключение по пустой очереди или
  по голоданию противоположной головы, снятие по отмене и освобождению, снимок для журнала.
- `TrafficCoordinator` — перед резервом спрашивает очередь по окнам `DIRECTIONAL`, после
  успешного резерва подтверждает и снимает робота из очереди, `ReleaseAsync` снимает всегда.
- `TrafficReservationResult` — `ReasonDirectionQueue = "direction-queue"`, `QueuePosition`.
- `ServiceCollectionExtensions` — регистрация `IDirectionalQueue` синглтоном.
- `tests/.../Traffic/DirectionalQueueTests.cs` — 8 тестов шага.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
-> Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (первый прогон)
-> Unit 875/875, Integration 73/73, Contracts 13/13, Load 1/1, Simulation 1/1

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (второй прогон)
-> Unit 875/875, Integration 73/73, Contracts 13/13, Load 1/1, Simulation 1/1

dotnet test tests\VR.RoutePlanner.Tests.Unit --filter FullyQualifiedName~DirectionalQueueTests
-> пройдено 8, всего 8, длительность 73 ms
```

## Что проверить владельцу

1. Поведение выдачи заказа при отказе очереди: `RobotOrderService.ExecuteAsync` реагирует только
   на `TRAFFIC_BLOCKED`, причина `direction-queue` до него не доведена (форма заказа и HTTP
   в границах шага не менялись). Файл: `src/VR.RoutePlanner.Application/Robots/RobotOrderService.cs:486`,
   `src/VR.RoutePlanner.Api/Controllers/AgvController.cs:82-91`. Решение о 409/ожидании принимает архитектор.
2. Очередь живет в памяти процесса Workers: при рестарте ожидание теряется, направление
   восстанавливается первым запросом. Таблиц нет по условию шага.
