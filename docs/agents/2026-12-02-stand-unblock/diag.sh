#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date +%T)"
echo "=== роботы ==="
cat > /tmp/b1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","BatteryCharge","PositionX","PositionY" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/b1.sql 2>/dev/null | grep -v 'Pager usage'
echo "=== активные заказы ==="
cat > /tmp/b2.sql <<'SQL'
\pset pager off
select "OrderId","Status","AgvSerialNumber","TargetNodeId","OrderUpdateId","CreatedAt" from "vrt_RobotOrder"
where "Status" in ('Sent','Accepted','Executing') order by "CreatedAt";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/b2.sql 2>/dev/null | grep -v 'Pager usage'
echo "=== активные резервы ==="
cat > /tmp/b3.sql <<'SQL'
\pset pager off
select "RobotId","OrderId","Status",count(*),min("StartTime"),max("EndTime") from "vrt_Reservation"
where "Status" in (1,2) group by 1,2,3 order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/b3.sql 2>/dev/null | grep -v 'Pager usage'
echo "=== очередь ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue; echo
echo "=== журнал: последние 12 значимых ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-20 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'выдана|резерв|CAPACITY|занят|ожидание|истёк|отмен' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -12
