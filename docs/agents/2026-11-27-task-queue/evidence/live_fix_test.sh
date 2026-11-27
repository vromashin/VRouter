#!/bin/bash
# Живая проверка: (1) нет колебаний у слота wo-3-1, (2) восстановление после рестарта воркера.
S="sudo -S -p '' "
API=5231

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$name" "$a1" "$a2" <<'PY' > /tmp/fx/$name.json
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
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/fx/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/fx/$name.json'));print('  задача $name', d['taskId'])"
}

rm -rf /tmp/fx; mkdir -p /tmp/fx

echo "=== сброс симулятора ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S systemctl start robots.simulator
sleep 20
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=90&mapId=801&serial=98001"; echo

echo "=== подписка tasks-events ==="
pkill -f "rpk topic consume tasks-events" 2>/dev/null
nohup timeout 420 bash -c 'echo valex024771 | sudo -S -p "" rpk topic consume tasks-events -o end -f "%o %v\n" 2>/dev/null' > /tmp/fx/events.log 2>&1 &
sleep 3

echo "=== задача 1: pick wo-3-1, drop wo-2-7 ==="
task curve wo-3-1 wo-2-7

echo "=== следим за узлом wo-3-1: 40 выборок ==="
timeout 90 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
  -t "APR/v2/Tuskrobots/98001/state" -C 40 2>/dev/null > /tmp/fx/trace.log
python3 - <<'PY'
import json
rows = []
for line in open('/tmp/fx/trace.log', encoding='utf-8', errors='replace'):
    line = line.strip()
    if not line:
        continue
    try:
        d = json.loads(line)
    except Exception:
        continue
    p = d.get('agvPosition') or {}
    rows.append((d.get('lastNodeId'), p.get('x', 0), p.get('y', 0)))
at_slot = [row for row in rows if row[0] == 'wo-3-1']
print('выборок всего: %d, из них на wo-3-1: %d' % (len(rows), len(at_slot)))
if at_slot:
    xs = [row[1] for row in at_slot]
    print('x на слоте: min=%.3f max=%.3f разброс=%.3f' % (min(xs), max(xs), max(xs) - min(xs)))
    print('первые значения:', ['%.3f' % value for value in xs[:12]])
else:
    print('узел wo-3-1 в выборке не встретился, показываю первые значения x:',
          ['%.3f' % row[1] for row in rows[:12]])
PY

echo "=== задача 2 + рестарт воркера в середине ==="
task restart wo-3-1 wo-2-7
sleep 25
date +%T
echo valex024771 | $S systemctl restart vrp-workers
echo "воркер перезапущен, ждем восстановления"
sleep 120

cat > /tmp/fx/q.sql <<'SQL'
\pset pager off
select "OrderId", "Status", "TargetNodeId", "CreatedAt", "CompletedAt", "FailureReason"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 4;
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/fx/q.sql

echo "=== события tasks-events ==="
cat /tmp/fx/events.log | tail -12

echo "=== журнал восстановления ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-8 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'восстанов|Восстанов|восстановлен|Finished|статус Completed|задача уже' | grep -av SELECT | tail -15

tar -czf /tmp/fx.tgz -C /tmp/fx .
