#!/bin/bash
S="sudo -S -p '' "
RID=20261130-165303
echo "время: $(date +%T)"
echo "=== шаг и последние вердикты ==="
grep -aE '=====|RUN_FINISHED' /tmp/run-$RID.log | tail -2
cat /tmp/st-$RID/results.txt | tail -4
echo "=== робот ==="
cat > /tmp/sx.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/sx.sql | grep -v 'Pager usage'
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 250; echo
echo "=== последние заказы ==="
cat > /tmp/oy.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","CreatedAt" from "vrt_RobotOrder" order by "CreatedAt" desc limit 3;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/oy.sql | grep -v 'Pager usage'
echo "=== хвост лога прогона ==="
tail -6 /tmp/run-$RID.log
