# Одновременность циклов SimpleTaskWorker (ai/task-queue)

Проверка живого стенда недоступна в роли агента (запуск сервисов запрещён), поэтому ниже
команды и их результат, по которым владелец воспроизводит проверку сам.

## Правка

`src/VR.RoutePlanner.Infrastructure/Kafka/SimpleTaskWorker.cs` — оба цикла запускаются
через `Task.Run` в `Task.WhenAll` (`RunLoopsAsync`). До правки первый аргумент выполнялся
синхронно: `consumer.Consume(TimeSpan)` блокирует поток, `EnqueueTaskAsync` завершается
синхронно, поэтому `DispatchLoopAsync` не запускался вовсе.

## Регрессия

Тест `VR.RoutePlanner.Tests.Unit.Tasks.SimpleTaskWorkerConcurrencyTests.ConsumeBlocked_DispatcherIssuesTaskFromQueue`:
подставной `IConsumer` отдаёт сообщение и встаёт на следующем `Consume`, диспетчер обязан
за это время выдать задачу из очереди.

Доказательство, что тест ловит дефект: при временно возвращённом прямом
`Task.WhenAll(ConsumeLoopAsync, DispatchLoopAsync)` тест падает по сроку ожидания заказа:

```
[xUnit.net 00:00:10.47] SimpleTaskWorkerConcurrencyTests.ConsumeBlocked_DispatcherIssuesTaskFromQueue [FAIL]
  Сообщение об ошибке:
   Условие не выполнено за 10 секунд
Не пройден!: не пройдено 1, пройдено 0, пропущено 0, всего 1
```

С правкой:

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1
  VR.RoutePlanner.Tests.Unit: не пройдено 0, пройдено 489, пропущено 0, всего 489
  VR.RoutePlanner.Tests.Integration: не пройдено 0, пройдено 44, пропущено 0, всего 44
```

## Что проверить владельцу на стенде

- Задачи WMS из `simple-tasks` выдаются роботу без ожидания следующего сообщения:
  в журнале появляются строки «Задача ...: в очереди WMS» и «Задача ...: выдана роботу ...».
- Остановка сервиса: в журнале «Диспетчер: остановка, исполняемых задач N», затем
  «исполнение прервано остановкой сервиса» и отсутствие статуса `Failed` по этим задачам.
