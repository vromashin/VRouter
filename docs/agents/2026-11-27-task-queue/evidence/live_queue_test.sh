#!/bin/bash
# Живой прогон очереди: занятый робот, три задачи WMS с разными приоритетами,
# снимок очереди, отмена в очереди и операторский запрос.
S="sudo -S -p '' "
API=5231
Q=http://127.0.0.1:5321/queue

run_task() {
  local name="$1" prio="$2" high="$3" a1="$4" a2="$5"
  python3 - "$name" "$prio" "$high" "$a1" "$a2" <<'PY' > /tmp/q/$name.json
import json, sys, uuid, datetime
name, prio, high, a1, a2 = sys.argv[1], int(sys.argv[2]), sys.argv[3] == 'true', sys.argv[4], sys.argv[5]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({
 "taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": prio,
 "isHighestPriority": high, "status": "Created",
 "actions": [
   {"id":0,"actionOrder":1,"location":a1,"actionType":0,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":a2,"actionType":1,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}))
PY
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/q/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/q/$name.json'));print('$name', d['taskId'], 'priority', d['priority'], 'high', d['isHighestPriority'])"
}

rm -rf /tmp/q; mkdir -p /tmp/q

echo "=== 1. задача-блокировщик: занять робота ==="
run_task blocker 0 false wo-2-7 wo-0-1
sleep 12
curl -s -m 5 "$API/api/tasks/queue" | head -c 400; echo

echo "=== 2. три задачи в очередь: приоритеты 5, 1, высший ==="
run_task prio5 5 false wo-3-1 wo-1-6
sleep 1
run_task prio1 1 false wo-2-3 wo-3-19
sleep 1
run_task prioHigh 9 true wo-1-6 wo-2-7
sleep 5

echo "=== 3. снимок очереди: порядок должен быть prioHigh, prio1, prio5 ==="
curl -s -m 5 "$API/api/tasks/queue" > /tmp/q/snapshot.json
python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/q/snapshot.json'))
except Exception as e:
    print('снимок не разобран:', e); raise SystemExit
items = d.get('queue') or d.get('items') or []
print('в очереди:', len(items))
for i, it in enumerate(items, 1):
    print('  %d) %s src=%s prio=%s high=%s waited=%.0f c' % (
        i, it.get('key'), it.get('source'), it.get('priority'), it.get('isHighestPriority'),
        (it.get('waitedMs') or 0)/1000))
print('роботы:', [(r.get('serialNumber'), r.get('taskKey')) for r in (d.get('robots') or [])])
PY

echo "=== 4. отмена задачи prio5 (стоящей в очереди) ==="
TID=$(python3 -c "import json;print(json.load(open('/tmp/q/prio5.json'))['taskId'])")
python3 - "$TID" <<'PY' > /tmp/q/cancel.json
import json, sys, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({"TaskId": sys.argv[1], "Status": "Cancelled", "AgvId": "00000000-0000-0000-0000-000000000000", "Timestamp": now}))
PY
echo valex024771 | $S bash -c "rpk topic produce tasks-events < /tmp/q/cancel.json" 2>&1 | tail -1
sleep 8

echo "=== 5. снимок после отмены ==="
curl -s -m 5 "$API/api/tasks/queue" | head -c 500; echo

echo "=== 6. операторский запрос при непустой очереди ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}'; echo

echo "=== 7. ждём разбора очереди (240 с) ==="
sleep 240

echo "=== 8. заказы в БД ==="
cat > /tmp/q/db.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 8;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/q/db.sql

echo "=== 9. журнал диспетчера ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-8 min" -o cat --no-pager 2>/dev/null \
  | grep -aiE 'очеред|выдан|освобожд|отмен|DUPLICATE|QUEUE' | grep -av SELECT | tail -40
