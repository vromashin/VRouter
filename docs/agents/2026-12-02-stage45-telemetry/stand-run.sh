#!/bin/bash
S="sudo -S -p '' "
OUT=/tmp/tel45
mkdir -p "$OUT"
API=5231

echo "=== до прогона ==="
cat > /tmp/e0.sql <<'SQL'
\pset pager off
select (select count(*) from "vrt_TelemetryOrder") as orders,
       (select count(*) from "vrt_TelemetrySegment") as segments,
       (select count(*) from "vrt_TelemetryAlternative") as alternatives,
       (select count(*) from "vrt_TelemetrySnapshot") as snapshots;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d vrp_telemetry -f /tmp/e0.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== публикуем задачу ==="
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "telemetry45", "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
  {"id":0,"actionOrder":1,"location":"wo-3-1","actionType":0,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
  {"id":0,"actionOrder":2,"location":"wo-2-7","actionType":1,
   "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(sys.argv[1],'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
PY
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/tel45/task.json' | tail -1

for i in $(seq 1 24); do
  sleep 15
  status=$(cat > /tmp/e1.sql <<'SQL'
\pset pager off
select "Status" from "vrt_RobotOrder" where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/e1.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  $((i*15)) с: задача $status"
  case "$status" in Completed|Failed|Cancelled) break ;; esac
done

echo "=== телеметрия после прогона ==="
cat > /tmp/e2.sql <<'SQL'
\pset pager off
select (select count(*) from "vrt_TelemetryOrder") as orders,
       (select count(*) from "vrt_TelemetrySegment") as segments,
       (select count(*) from "vrt_TelemetryAlternative") as alternatives,
       (select count(*) from "vrt_TelemetrySnapshot") as snapshots;
select "OrderId","RobotId","Status","PlannedDistanceMeters","PlannedDurationSeconds",
       "ActualDurationSeconds","ActualWaitingSeconds","Replans","Conflicts","ParametersHash"
from "vrt_TelemetryOrder" order by "CreatedAt" desc limit 2;
select "OrderId","Sequence","PlannedStart","ActualStart","ActualEnd","WaitSeconds","Status"
from "vrt_TelemetrySegment" order by "PlannedStart" desc nulls last limit 4;
select "OrderId","Rank","DistanceMeters","DurationSeconds","Chosen","Reason"
from "vrt_TelemetryAlternative" order by "OrderId","Rank" limit 4;
SQL
echo valex024771 | $S -u postgres psql -d vrp_telemetry -f /tmp/e2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== представления ==="
cat > /tmp/e3.sql <<'SQL'
\pset pager off
select count(*) as metric_rows from "vw_TelemetryMetric";
select * from "vw_TelemetryOrder" order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -d vrp_telemetry -f /tmp/e3.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== журнал телеметрии ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-12 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'Телеметрия:' | tail -6
