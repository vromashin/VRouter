# Шаг 3: снимок очереди из процесса Workers, Api как прокси (О-8)

Дата: 2026-11-27. Ветка `ai/task-queue`, HEAD до правки 33808c3.

## Что сделано

- `src/VR.RoutePlanner.Infrastructure/Tasks/TaskQueueSnapshot.cs` — записи снимка
  (`TaskQueueItemView`, `TaskQueueRobotView`, `TaskQueueSnapshotView`) переехали из контроллера
  Api сюда, рядом `TaskQueueSnapshot.Build(queue, registry, now)` и константа `Path = "/queue"`.
  Один сборщик снимка на два процесса: его используют прослушиватель воркеров и Api-прокси
  отдает результат как есть.
- `src/VR.RoutePlanner.Workers/TaskQueueSnapshotListener.cs` — `BackgroundService` с
  `System.Net.HttpListener` на `http://127.0.0.1:{Routing:TaskQueue:SnapshotPort}/` (пакетов не
  добавлено). Порт открывается в `StartAsync` (прослушиватель готов сразу после старта хоста),
  только `GET /queue` отдает JSON снимка (`camelCase`, `JsonSerializerDefaults.Web`), остальное —
  `404`; снимок не собрался — `500`. Остановка: `StopAsync`/отмена хоста закрывают
  прослушиватель, `_listener` обнуляется, порт освобождается; `Port` после остановки `null`.
- `src/VR.RoutePlanner.Application/Configuration/TaskQueueOptions.cs` — `SnapshotPort` (по
  умолчанию 5321, `0` выключает прослушиватель) и проверка диапазона 0…65535.
- `src/VR.RoutePlanner.Workers/Program.cs` — `AddHostedService<TaskQueueSnapshotListener>()` вне
  блоков `Routing:Kafka:Enabled`/`Routing:Mqtt:Enabled`: снимок отдается всегда.
- `src/VR.RoutePlanner.Api/Controllers/TaskQueueController.cs` — контроллер стал прокси:
  `IHttpClientFactory` (клиент `task-queue-snapshot`, таймаут 5 секунд), запрос на
  `http://127.0.0.1:{SnapshotPort}/queue`, успех — `Content(json, "application/json; charset=utf-8")`,
  недоступность (`HttpRequestException`/таймаут/не-2xx/порт 0) — `503` с
  `TaskQueueUnavailableView { code, message, queueOwner, port }`, `queueOwner = "vrp-workers"`.
- `src/VR.RoutePlanner.Api/Program.cs` — `AddHttpClient(TaskQueueController.HttpClientName, …)`.
- Тесты: `Tasks/TaskQueueSnapshotListenerTests.cs` (снимок и `404` на чужой путь, остановка
  освобождает порт — повторный прослушиватель на том же порту поднимается, `SnapshotPort = 0`
  выключает), `Tasks/TaskQueueProxyTests.cs` (JSON прослушивателя на свободном порту отдается как
  есть, `503` без воркеров, `503` при выключенном прослушивателе), `Tasks/TestPorts.cs` (свободный
  порт на loopback), `Tasks/OperatorQueueEndpointTests.cs` — снимок проверяется через
  `TaskQueueSnapshot.Build`, `Tasks/TaskQueueRegistrationTests.cs` — провайдер собирается с
  `ValidateScopes = true`, устаревший комментарий про captive dependency убран.

Поведение очереди, правило «одна задача = один `orderId` + `updates`» и миграции не менялись.

## Проверка

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit        : пройдено 475, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Integration : пройдено  44, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Contracts   : пройдено  13, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Simulation  : пройдено   1, не пройдено 0, пропущено 0
  VR.RoutePlanner.Tests.Load        : пройдено   1, не пройдено 0, пропущено 0
```

## Что проверить владельцу (вне роли агента)

- Живой прогон двух процессов: `vrp-workers` слушает `127.0.0.1:5321` (в журнале
  «Снимок очереди задач отдается на …»), `GET /api/tasks/queue` в Api отдает снимок процесса
  воркеров, при остановленном воркере — `503` с `queueOwner = "vrp-workers"`. Подтверждение —
  `TaskQueueSnapshotListener.StartAsync`, `TaskQueueController.GetQueue` и этот файл.
- Windows: префикс `http://127.0.0.1:<порт>/` регистрируется в http.sys; если на машине нет
  резервирования URL для непривилегированного пользователя, `HttpListener.Start()` бросит
  `HttpListenerException` — тогда нужен `netsh http add urlacl` либо запуск воркеров от учетной
  записи с правом на префикс. В юнит-тестах резервирования хватило (прослушиватель на свободном
  порту поднимается), но служебная запись развертывания это не проверяет.
- Порт 5321 должен быть свободен у процесса `vrp-workers`; при `SnapshotPort = 0` прослушиватель
  выключен и Api отвечает `503` — это осознанное поведение, а не ошибка.