#!/bin/bash
S="sudo -S -p '' "
echo "время: $(date '+%T')"
echo "=== ход сценария ==="
tail -18 /tmp/cross6i.log 2>/dev/null

echo "=== роботы ==="
cat > /tmp/z1.sql <<'SQL'
\pset pager off
select "SerialNumber","LastNodeId","CurrentOrderId","Driving","BatteryCharge" from "Agvs" order by 1;
select "OrderId","Status","AgvSerialNumber","TargetNodeId","OrderUpdateId","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > now() - interval '60 minutes' and "OrderId" like 'TSK:%'
order by "CreatedAt" desc limit 4;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/z1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== резервы ==="
cat > /tmp/z2.sql <<'SQL'
\pset pager off
select case when e."TrafficResourceId" is not null then 'edge' else 'node' end as k,
       res."RobotId", res."Status", res."Kind", res."Direction", count(*),
       min(res."StartTime"), max(res."EndTime")
from "vrt_Reservation" res
left join "vrt_TrafficResourceEdge" e on e."TrafficResourceId" = res."ResourceId"
where res."CreatedAt" > now() - interval '60 minutes'
group by 1,2,3,4,5 order by 1,2,3;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/z2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== участки ==="
cat > /tmp/z3.sql <<'SQL'
\pset pager off
select "OrderId","Sequence","FirstNodeSequenceId","LastNodeSequenceId","Status","StartedAt","CompletedAt"
from "vrt_RouteSegment" where "CreatedAt" > now() - interval '60 minutes'
order by "OrderId","Sequence";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/z3.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== телеметрия заказов ==="
cat > /tmp/z4.sql <<'SQL'
\pset pager off
select "OrderId","RobotId","Status","PlannedDistanceMeters","PlannedDurationSeconds",
       "ActualDurationSeconds","ActualWaitingSeconds","Stops","Replans","Conflicts","CreatedAt"
from "vrt_TelemetryOrder" where "CreatedAt" > now() - interval '60 minutes' order by "CreatedAt" desc limit 4;
select "OrderId","Sequence","Status","PlannedStart","ActualStart","ActualEnd","WaitSeconds"
from "vrt_TelemetrySegment" where "CreatedAt" > now() - interval '60 minutes'
order by "PlannedStart" desc nulls last limit 6;
SQL
echo valex024771 | $S -u postgres psql -d vrp_telemetry -f /tmp/z4.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== журнал: ожидания, отказы, продления ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-30 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'окна резерва|трафик занят|direction-queue|участок .* выдан|Публикация участок|не найдена позиция|истёк' \
  | grep -avE 'SELECT |INSERT |UPDATE ' | tail -20
