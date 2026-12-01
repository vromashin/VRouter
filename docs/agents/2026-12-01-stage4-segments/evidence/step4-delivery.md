# Этап 4, шаг 4: выдача движения участками — доказательства

Репозиторий: VR.RoutePlanner, ветка `ai/stage4-segments`.

## Сборка

```
dotnet build VR.RoutePlanner.sln -c Release
Сборка успешно завершена.
    Предупреждений: 0
    Ошибок: 0
```

## Тесты

Новые тесты шага 4:

- `tests/VR.RoutePlanner.Tests.Unit/Traffic/RouteSegmentSplitTests.cs` — разбиение маршрута по горизонту и безопасным точкам, лимит участков, времена узлов;
- `tests/VR.RoutePlanner.Tests.Unit/Robots/SegmentOrderDeliveryTests.cs` — первый участок как заказ, продление по `ExtendAtPercent` с растущим `orderUpdateId`, отказ резерва следующего участка, обход дешевле ожидания, жизненный цикл и освобождение при отмене, `Enabled=false`.

```
dotnet test tests/VR.RoutePlanner.Tests.Unit/VR.RoutePlanner.Tests.Unit.csproj -c Release --filter "FullyQualifiedName~SegmentOrderDeliveryTests|FullyQualifiedName~RouteSegmentSplitTests"
Пройден!: не пройдено 0, пройдено 12, пропущено 0, всего 12
```

Полный прогон: `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1` (см. результат ниже по файлу, вывод владельцу).

## Что проверить владельцу самому

- Резервы участков в PostgreSQL: `vrt_RouteSegment` (`PLANNED` → `RESERVED` → `IN_PROGRESS` → `COMPLETED`/`RELEASED`) и строки `vrt_Reservation` с тем же `OrderId`.
- Поведение робота: продолжение участка приходит отдельным order update; при отказе резерва робот остается на последнем узле текущего участка (проверяется на стенде, шаг 5).
- Обход: `PlannerRouteDetourSource` использует `RoutePlanRequest.ExcludedResourceIds`; проверить на карте 801, что обход строится и укладывается в `DetourPenaltySeconds`.
