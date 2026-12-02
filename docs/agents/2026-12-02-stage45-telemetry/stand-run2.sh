#!/bin/bash
S="sudo -S -p '' "
OUT=/tmp/tel45b
mkdir -p "$OUT"
API=5231

echo "=== 1. роботы ==="
cat > /tmp/g1.sql <<'SQL'
\pset pager off
select "SerialNumber","ConnectionState","LastNodeId","CurrentOrderId" from "Agvs" order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/g1.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 2. ждём 45 секунд простоя: переездов быть не должно ==="
before=$(cat > /tmp/g2.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder" where "OrderId" like 'ORD\_%' and "CreatedAt" > now() - interval '5 minutes';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/g2.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
sleep 45
after=$(cat > /tmp/g3.sql <<'SQL'
\pset pager off
select count(*) from "vrt_RobotOrder" where "OrderId" like 'ORD\_%' and "CreatedAt" > now() - interval '5 minutes';
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/g3.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
echo "  ORD за 5 минут: было $before, стало $after"
[ "$before" = "$after" ] && echo "  новых переездов нет" || echo "  ВНИМАНИЕ: переезды создаются"
echo "  журнал:"
echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'не в сети|не создаются' | tail -2

echo "=== 3. публикуем задачу ==="
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "tel45b", "isTemplate": False,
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
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/tel45b/task.json' | tail -1

for i in $(seq 1 24); do
  sleep 15
  status=$(cat > /tmp/g4.sql <<'SQL'
\pset pager off
select "Status" from "vrt_RobotOrder" where "OrderId" like 'TSK:%' order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/g4.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "  $((i*15)) с: $status"
  case "$status" in Completed|Failed|Cancelled) break ;; esac
done

echo "=== 4. участки в rms ==="
cat > /tmp/g5.sql <<'SQL'
\pset pager off
select "OrderId","Sequence","FirstNodeSequenceId","LastNodeSequenceId","Status","StartedAt","CompletedAt"
from "vrt_RouteSegment" where "OrderId" like 'TSK:%' order by "CreatedAt" desc, "Sequence" limit 4;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/g5.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 5. телеметрия участков ==="
cat > /tmp/g6.sql <<'SQL'
\pset pager off
select "OrderId","Sequence","PlannedStart","ActualStart","ActualEnd","WaitSeconds","Status"
from "vrt_TelemetrySegment" order by "PlannedStart" desc nulls last limit 4;
select "OrderId","Status","ActualDurationSeconds","ActualWaitingSeconds" from "vrt_TelemetryOrder" order by "CreatedAt" desc limit 1;
SQL
echo valex024771 | $S -u postgres psql -d vrp_telemetry -f /tmp/g6.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== 6. журнал ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-12 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'закрыто участков|InProgress -> Completed|Телеметрия:' | grep -avE 'SELECT |INSERT |UPDATE ' | tail -8
