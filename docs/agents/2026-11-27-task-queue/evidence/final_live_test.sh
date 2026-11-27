#!/bin/bash
# Сводный финальный прогон: приоритеты, отсутствие NO_ACCEPT, чистая база.
S="sudo -S -p '' "
API=5231

task() {
  local name="$1" prio="$2" high="$3" a1="$4" a2="$5"
  python3 - "$name" "$prio" "$high" "$a1" "$a2" <<'PY' > /tmp/fin/$name.json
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
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/fin/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/fin/$name.json'));print('  $name prio=%d high=%s %s' % (d['priority'], d['isHighestPriority'], d['taskId']))"
}

rm -rf /tmp/fin; mkdir -p /tmp/fin

echo "=== сброс симулятора, робот в парковку, заряд 90 ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S systemctl start robots.simulator
sleep 20
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=90&mapId=801&serial=98001"; echo

echo "=== подписка tasks-events ==="
pkill -f "rpk topic consume tasks-events" 2>/dev/null
nohup timeout 600 bash -c 'echo valex024771 | sudo -S -p "" rpk topic consume tasks-events -o end -f "%o %v\n" 2>/dev/null' > /tmp/fin/events.log 2>&1 &
sleep 3

echo "=== занимаем робота ==="
task blocker 0 false wo-3-1 wo-2-7
sleep 12

echo "=== три задачи в очередь: 5, 1, высший ==="
task prio5 5 false wo-2-3 wo-1-6
sleep 1
task prio1 1 false wo-3-19 wo-2-7
sleep 1
task prioHigh 9 true wo-1-6 wo-3-19
sleep 6

echo "=== снимок очереди: ожидаемый порядок высший, 1, 5 ==="
curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" > /tmp/fin/snap.json
python3 - <<'PY'
import json
try:
    data = json.load(open('/tmp/fin/snap.json'))
except Exception as error:
    print('снимок не разобран:', error); raise SystemExit
print('в очереди:', data.get('count'))
for item in data.get('queue') or []:
    print('  %d) prio=%s high=%s waited=%.0f c' % (
        item.get('position'), item.get('priority'), item.get('isHighestPriority'),
        item.get('waitedSeconds', 0)))
PY

echo "=== ждем исполнения 420 с ==="
sleep 420

echo "=== заказы ==="
cat > /tmp/fin/q.sql <<'SQL'
\pset pager off
select "OrderId", "Status", "TargetNodeId", "CreatedAt", "CompletedAt", "FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > now() - interval '20 minutes'
order by "CreatedAt";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/fin/q.sql

echo "=== NO_ACCEPT и Failed за 20 минут ==="
cat > /tmp/fin/q2.sql <<'SQL'
\pset pager off
select "Status", "FailureReason", count(*) from "vrt_RobotOrder"
where "CreatedAt" > now() - interval '20 minutes' group by 1,2 order by 1;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/fin/q2.sql

echo "=== очередь после разбора ==="
curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" | head -c 300; echo

echo "=== события ==="
cat /tmp/fin/events.log | tail -20

echo "=== журнал: порядок выдачи ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-10 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'выдана роботу|выполнена|ошибка исполнения|NO_ACCEPT|DUPLICATE' | grep -av SELECT | tail -n 25

tar -czf /tmp/fin.tgz -C /tmp/fin .
