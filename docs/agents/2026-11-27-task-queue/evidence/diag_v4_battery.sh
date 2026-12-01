#!/bin/bash
echo "=== С4б: база ==="
cat /tmp/st4/s4b/db.txt 2>/dev/null | head -25
echo
echo "=== С4б: очередь ==="
cat /tmp/st4/s4b/queue.json 2>/dev/null | head -c 400; echo
echo
echo "=== С4б: строки журнала про переезды и выдачу ==="
grep -aE 'переезд|Переезд|заряд|занят|выдана|в очереди WMS|подходящего' /tmp/st4/s4b/worker.log 2>/dev/null | tail -20
echo
echo "=== С5: строка заказа после отказа ==="
cat /tmp/st4/s5/db.txt 2>/dev/null | head -25
echo
echo "=== NO_ACCEPT по переездам: контекст ==="
grep -aB3 'ORD_001[0-9][0-9].*NO_ACCEPT\|провален: NO_ACCEPT' /tmp/st4/s7/db.txt 2>/dev/null | head -10
cat > /tmp/ord.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" where "FailureReason" = 'NO_ACCEPT'
order by "CreatedAt" desc limit 5;
SQL
echo valex024771 | sudo -S -p '' -u postgres psql -d rms -f /tmp/ord.sql
