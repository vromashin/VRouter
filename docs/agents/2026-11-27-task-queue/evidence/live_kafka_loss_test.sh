#!/bin/bash
# Проверка: задача, стоявшая в очереди в момент рестарта воркера, не теряется.
S="sudo -S -p '' "

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$name" "$a1" "$a2" <<'PY' > /tmp/kl/$name.json
import json, sys, uuid, datetime
name, a1, a2 = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({
 "taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
   {"id":0,"actionOrder":1,"location":a1,"actionType":0,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":a2,"actionType":1,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}))
PY
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/kl/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/kl/$name.json'));print('  задача $name:', d['taskId'])"
}

publish_finished() {
  python3 - "$1" <<'PY' > /tmp/kl/fin.json
import json, sys, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
print(json.dumps({"TaskId": sys.argv[1], "Status": "Finished",
                  "AgvId": "d6159363-43a0-4d60-9ae8-96a3b84d53fc", "Timestamp": now}))
PY
  echo valex024771 | $S bash -c "rpk topic produce tasks-events < /tmp/kl/fin.json" 2>&1 | tail -1
}

rm -rf /tmp/kl; mkdir -p /tmp/kl

echo "=== чистим зависшие тестовые задачи в WMS ==="
publish_finished "afc945c6-45f0-4cad-b412-be34e276d096"
publish_finished "8dc65222-3477-4f42-9ff8-c63d13a5b45e"

echo "=== подписка tasks-events ==="
pkill -f "rpk topic consume tasks-events" 2>/dev/null
nohup timeout 600 bash -c 'echo valex024771 | sudo -S -p "" rpk topic consume tasks-events -o end -f "%o %v\n" 2>/dev/null' > /tmp/kl/events.log 2>&1 &
sleep 3

echo "=== задача 1 занимает робота ==="
task blocker wo-3-1 wo-2-7
sleep 15

echo "=== задача 2 встает в очередь ==="
task queued wo-2-3 wo-3-19
sleep 8
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 400; echo

echo "=== рестарт воркера с задачей в очереди ==="
date +%T
echo valex024771 | $S systemctl restart vrp-workers
sleep 20
echo "=== после рестарта: очередь должна снова содержать задачу 2 ==="
curl -s -m 5 http://127.0.0.1:5231/api/tasks/queue | head -c 500; echo
echo valex024771 | $S journalctl -u vrp-workers --since "-2 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'в очереди WMS|повтор|DUPLICATE|восстанов' | grep -av SELECT | tail -n 12

echo "=== ждем разбора 240 с ==="
sleep 240

echo "=== заказы ==="
cat > /tmp/kl/q.sql <<'SQL'
\pset pager off
select "OrderId", "Status", "TargetNodeId", "CreatedAt", "CompletedAt" from "vrt_RobotOrder" order by "CreatedAt" desc limit 5;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/kl/q.sql

echo "=== события ==="
cat /tmp/kl/events.log | tail -14

echo "=== журнал ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-8 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'в очереди WMS|выдана|DUPLICATE|восстанов|выполнена|ошибка' | grep -av SELECT | tail -n 20

tar -czf /tmp/kl.tgz -C /tmp/kl .
