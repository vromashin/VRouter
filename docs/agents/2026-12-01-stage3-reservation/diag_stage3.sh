#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date +%T)"
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
echo "=== робот ==="
cat > /tmp/rb.sql <<'SQL'
\pset pager off
select "BatteryCharge","LastNodeId","CurrentOrderId","Driving" from "Agvs";
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 3;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/rb.sql | grep -v 'Pager usage'
echo "=== резервы: кто держит OCCUPIED/RESERVED ==="
cat > /tmp/rr.sql <<'SQL'
\pset pager off
select "Status","RobotId","OrderId",count(*),min("StartTime"),max("EndTime")
from "vrt_Reservation" group by 1,2,3 order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/rr.sql | grep -v 'Pager usage'
echo "=== журнал: выдача, резерв, движение ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-6 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'выдана|резерв|CAPACITY|ожидание занятости|занят|стоп' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -12
echo "=== симулятор ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-6 min" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -6
