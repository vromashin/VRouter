#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date +%T)"
echo "=== роботы ==="
cat > /tmp/s1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","PositionX","PositionY" from "Agvs" order by 1;
select "OrderId","Status","AgvSerialNumber","TargetNodeId","FailureReason" from "vrt_RobotOrder"
where "Status" in ('Sent','Accepted','Executing') order by "CreatedAt";
select "RobotId","Status",count(*) from "vrt_Reservation" where "Status" in (1,2) group by 1,2;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/s1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== журнал очереди направлений и резервов, 15 минут ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-15 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'очередь направлен|direction-queue|Позиция|направлен|CAPACITY|Blocked|блокир' \
  | grep -avE 'SELECT |INSERT |UPDATE ' | tail -20

echo "=== симулятор: последние перегоны ==="
echo valex024771 | $S journalctl -u robots.simulator --since "-6 min" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -10
