# О-7: идемпотентность задач WMS по TaskId (критерий 10)

Ветка `ai/task-queue`, база `913a827`.

## Что сделано

- `RobotOrderService.CreateTaskOrderAsync` принимает необязательный `orderIdOverride`:
  при заданном значении номер из `IRobotOrderNumberSource` не занимается. Ветка
  «робот уже в узле, заказ закрывается сразу» использует его так же.
- `SimpleTaskWorker` создаёт первый заказ задачи с `orderId = "TSK:" + taskId`.
- `SimpleTaskWorker.SkipDuplicateAsync` до создания заказа читает `vrt_RobotOrder`
  по этому идентификатору:
  - `Completed` → повтор пропускается, `Finished` не публикуется, журнал «задача уже выполнена»;
  - `Draft/Sent/Accepted/Executing` → повтор пропускается, журнал «задача уже исполняется»;
  - `Failed/Cancelled/Rejected` → публикуется `Failed` с причиной `DUPLICATE`, новый заказ не создаётся.
- Реестр в памяти не изменён: он ловит повторы внутри процесса, проверка по БД — рестарт процесса.
- Дальнейшие плечи задачи идут `AppendLegAsync` с тем же `orderId` + `orderUpdateId`,
  правило «одна задача = один orderId + updates» не изменено. A*, миграции и форма
  VDA-заказа не тронуты.

## Тесты

`tests/VR.RoutePlanner.Tests.Unit/Tasks/TaskIdempotencyTests.cs`:

- явный `orderId` используется, `FakeNumberSource.Calls == 0`;
- повтор при `Completed`: событий нет (ни `Running`, ни `Finished`), второй заказ не создан;
- повтор при `Sent`/`Accepted`/`Executing`: событий нет, второй заказ не создан;
- повтор при `Failed`/`Cancelled`: одно событие `Failed` с причиной `DUPLICATE`, второй заказ не создан;
- обычный путь: заказ создаётся как `TSK:T-1`, счётчик не растёт.

`SimpleTaskWorkerLegTests.PublishLegs_TwoActions_OneOrderTwoMessages` обновлён: заказ задачи
теперь `TSK:T-1`, счётчик не занимается.

## Прогон

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена.  Предупреждений: 0  Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit        483 пройдено, 0 не пройдено
  VR.RoutePlanner.Tests.Integration  44 пройдено, 0 не пройдено
  VR.RoutePlanner.Tests.Contracts    13 пройдено, 0 не пройдено
  VR.RoutePlanner.Tests.Load          1 пройдено, 0 не пройдено
  VR.RoutePlanner.Tests.Simulation    1 пройдено, 0 не пройдено
```

## Что проверить владельцу

- Живой повтор доставки одной задачи из Kafka после рестарта `vrp-workers`: заказ
  `TSK:<taskId>` уже лежит в `vrt_RobotOrder`, второй не создаётся, в `tasks-events`
  при `Completed` ничего не публикуется. Проверяется только на стенде 131 с Kafka и БД,
  в роли субагента недоступно.
