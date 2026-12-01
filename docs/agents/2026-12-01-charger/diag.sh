#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date +%T)"
echo "=== лаг и офсеты ==="
echo valex024771 | $S rpk group describe vrp-fleet 2>/dev/null | grep -E 'TOTAL-LAG|simple-tasks'
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
echo "=== последние 40 строк журнала без SQL ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-15 min" -o cat --no-pager 2>/dev/null \
  | grep -avE 'Executed DbCommand|^\s*SELECT|^\s*FROM|^\s*WHERE|^\s*ORDER|^\s*LIMIT|^\s*UPDATE|^\s*INSERT|^\s*DELETE|^\s*VALUES|^\s*SET |Worker running' | tail -40
echo "=== робот ==="
cat > /tmp/rz.sql <<'SQL'
\pset pager off
select "BatteryCharge","IsCharging","LastNodeId","CurrentOrderId","Driving" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/rz.sql | grep -v 'Pager usage'
