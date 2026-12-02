#!/bin/bash
S="sudo -S -p '' "
API=5231
OUT=/tmp/stage3-live
mkdir -p "$OUT"

q() {
  cat > /tmp/rs.sql <<'SQL'
\pset pager off
select "Status", count(*) from "vrt_Reservation" group by "Status" order by 1;
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/rs.sql 2>/dev/null | grep -v 'Pager usage'
}

echo "=== до задачи ==="
q
echo "=== публикуем задачу ==="
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "stage3-live", "isTemplate": False,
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
S0=$(date '+%Y-%m-%d %H:%M:%S')
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/stage3-live/task.json' | tail -1

for i in $(seq 1 12); do
  sleep 10
  busy=$(curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" | python3 -c "
import json,sys
try: d=json.load(sys.stdin)
except Exception: print(-1); raise SystemExit
print(d.get('count',0)+len(d.get('robots') or []))")
  echo "--- через $((i*10)) с, очередь $busy"
  q
  [ "$busy" = "0" ] && [ "$i" -gt 3 ] && break
done

echo "=== после задачи: статусы и история ==="
cat > /tmp/rs2.sql <<SQL
\pset pager off
select "Status", count(*) from "vrt_Reservation" group by "Status" order by 1;
select "ToStatus", "Reason", count(*) from "vrt_ReservationHistory"
where "ChangedAt" > '$S0' group by 1,2 order by 1;
select count(*) as occupied_left from "vrt_Reservation" where "Status" = 2;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/rs2.sql 2>/dev/null | grep -v 'Pager usage'

echo "=== журнал по резервам ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'резерв|reservation|CAPACITY_BLOCKED|истёк' | grep -av SELECT | tail -10
