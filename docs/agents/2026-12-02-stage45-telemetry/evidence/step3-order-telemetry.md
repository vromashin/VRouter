# Шаг 3: наполнение телеметрии из потока заказа

Дата: 2 декабря 2026. Ветка `ai/stage45-telemetry`, база `3a80630`.

## Что проверено локально

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (дважды)
  VR.RoutePlanner.Tests.Unit         не пройдено 0, пройдено 754, всего 754
  VR.RoutePlanner.Tests.Integration  не пройдено 0, пройдено  60, всего  60
  VR.RoutePlanner.Tests.Contracts    не пройдено 0, пройдено  13, всего  13
  VR.RoutePlanner.Tests.Simulation   не пройдено 0, пройдено   1, всего   1
  VR.RoutePlanner.Tests.Load         не пройдено 0, пройдено   1, всего   1
```

## Проверяется владельцем

- Реальная запись в `vrp_telemetry`: строки заказа, участков, альтернатив и снимка на стенде
  (`Telemetry:ConnectionString` на тестовую базу). Доказательство: `OrderTelemetryRecorder`
  ставит записи только в `ITelemetrySink`, а `TelemetryWriter` вставляет пачку одной транзакцией.
- Дописывание фактических показателей обновляет строку, а не вставляет вторую: ключ строки
  (`TelemetryOrderRecord.Id`) один и тот же при создании и завершении, `TelemetryWriter`
  вызывает `FindAsync` + `SetValues`. Проверяется запросом `select count(*) from
  public."vrt_TelemetryOrder" where "OrderId" = '...'` после прогона.
- Телеметрия выключена (`Telemetry:ConnectionString` пуст): в DI подставлен `NullTelemetrySink`,
  записи не принимаются. Проверяется журналом сервиса (нет строк «Телеметрия: записано»)
  и пустой таблицей.
- Отказ базы `vrp_telemetry`: пачка теряется, счетчик потерь растет, заказы идут.
