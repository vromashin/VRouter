#!/bin/bash
S="sudo -S -p '' "
echo "=== очередь до очистки ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 300; echo
echo "=== перезапуск воркеров, чтобы снять зависшую задачу из памяти ==="
echo valex024771 | $S systemctl restart vrp-workers
sleep 25
echo "=== очередь после ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 300; echo
echo "=== робот ==="
cat > /tmp/sc.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/sc.sql | grep -v 'Pager usage'
