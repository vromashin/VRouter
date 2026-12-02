# Доказательства: ключ строки участка телеметрии

Правка: `OrderTelemetryRecorder` — ключ строки `vrt_TelemetrySegment` выводится из `OrderId` и
`Sequence`, участки создаются при завершении заказа, если планового комплекта в памяти нет.

## Команды

```
dotnet build VR.RoutePlanner.sln -c Release
  Сборка успешно завершена. Предупреждений: 0, Ошибок: 0

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 1)
  VR.RoutePlanner.Tests.Unit        : не пройдено 0, пройдено 802, всего 802
  VR.RoutePlanner.Tests.Integration : не пройдено 0, пройдено  64, всего  64
  VR.RoutePlanner.Tests.Contracts   : не пройдено 0, пройдено  13, всего  13
  VR.RoutePlanner.Tests.Load        : не пройдено 0, пройдено   1, всего   1
  VR.RoutePlanner.Tests.Simulation  : не пройдено 0, пройдено   1, всего   1

powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1   (прогон 2)
  VR.RoutePlanner.Tests.Unit        : не пройдено 0, пройдено 802, всего 802
  VR.RoutePlanner.Tests.Integration : не пройдено 0, пройдено  64, всего  64
```

## Новые тесты (`tests/VR.RoutePlanner.Tests.Unit/Telemetry/OrderTelemetryRecorderTests.cs`)

- `ЗавершениеБезПлановогоКомплектаСоздаетСтрокиУчастковПоКлючуЗаказа`
- `ПовторноеЗавершениеБезПлановогоКомплектаНеДублируетУчастки`
- `ВыключеннаяТелеметрияНеЛомаетЗавершениеБезПлановогоКомплекта`

## Что проверяется только владельцем

- Реальная запись в `vrp_telemetry`: `vrt_TelemetrySegment` получает строки после рестарта сервиса,
  повторное завершение заказа обновляет те же строки. Проверка требует живой БД телеметрии и
  запуска сервиса, в этой роли недоступна. Файл-доказательство логики обновления:
  `src/VR.RoutePlanner.Infrastructure/Telemetry/TelemetryWriter.cs` (`UpsertAsync` по первичному ключу).
