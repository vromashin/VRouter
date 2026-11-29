-- Проверка владельцем на стенде rms_vrp_test (192.168.89.131): мусорных строк автопереездов не осталось.
-- Ожидание: пусто. Строки ORD_* со статусом Failed и причиной NO_ACCEPT должны удаляться
-- тиком автопереездов (RobotRelocationWorker.DropNotAcceptedAsync), а не копиться в базе.

SELECT "OrderId", "AgvSerialNumber", "Status", "FailureReason", "CreatedAt"
FROM "vrt_RobotOrder"
WHERE "OrderId" LIKE 'ORD\_%'
  AND ("FailureReason" = 'NO_ACCEPT' OR "Status" = 'Rejected')
  AND "CreatedAt" >= now() - interval '24 hours'
ORDER BY "CreatedAt";
