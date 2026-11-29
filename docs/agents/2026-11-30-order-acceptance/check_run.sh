#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date '+%H:%M:%S')"
echo "=== процесс прогона ==="
pgrep -af 'launch_v5|runv5' | grep -v pgrep || echo 'прогон не идет'
echo "=== сценарий и вердикты ==="
grep -aE '=====' /tmp/runv5.log | tail -2
cat /tmp/st5/results.txt 2>/dev/null
echo "=== хвост лога прогона ==="
tail -8 /tmp/runv5.log 2>/dev/null
echo "=== робот, заказы, очередь ==="
cat > /tmp/s.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 5;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/s.sql
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 300; echo
echo "=== журнал: последние 10 значимых ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-12 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'в очереди WMS|выдана|занят|действий|не принял|статус Completed|статус Failed|ORD_' \
  | grep -av SELECT | tail -10
