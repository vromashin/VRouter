#!/bin/bash
# Стендовые сценарии очереди задач на одном роботе 98001.
# Каждый сценарий: подготовка, действие, проверка, запись доказательств в /tmp/st/<name>/.
# Итоговая таблица печатается в конце. Многороботные сценарии здесь не проверяются:
# они относятся к этапу управления несколькими роботами.
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
OUT=/tmp/st
PASS=0
FAIL=0
RESULTS=/tmp/st/results.txt

mkdir -p "$OUT"
: > "$RESULTS"

mark() {
  local name="$1" verdict="$2" note="$3"
  printf '%s|%s|%s\n' "$name" "$verdict" "$note" >> "$RESULTS"
  if [ "$verdict" = "PASS" ]; then PASS=$((PASS + 1)); else FAIL=$((FAIL + 1)); fi
  echo ">>> $name: $verdict ($note)"
}

task() {
  local name="$1" prio="$2" high="$3" a1="$4" a2="$5"
  mkdir -p "$OUT/$name"
  python3 - "$name" "$prio" "$high" "$a1" "$a2" "$OUT/$name/task.json" <<'PY'
import json, sys, uuid, datetime
name, prio, high, a1, a2, path = sys.argv[1], int(sys.argv[2]), sys.argv[3] == 'true', sys.argv[4], sys.argv[5], sys.argv[6]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {
 "taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": prio,
 "isHighestPriority": high, "status": "Created",
 "actions": [
   {"id":0,"actionOrder":1,"location":a1,"actionType":0,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":a2,"actionType":1,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(path, 'w', encoding='utf-8').write(json.dumps(payload))
print(payload['taskId'])
PY
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < $OUT/$name/task.json" 2>&1 | tail -1
}

state() {
  local name="$1"
  mkdir -p "$OUT/$name"
  cat > "$OUT/$name/q.sql" <<'SQL'
\pset pager off
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt","FailureReason"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 8;
SQL
  echo valex024771 | $S -u postgres psql -d rms -f "$OUT/$name/q.sql" > "$OUT/$name/db.txt" 2>&1
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" > "$OUT/$name/queue.json" 2>/dev/null
  echo valex024771 | $S journalctl -u vrp-workers --since "-40 min" -o cat --no-pager 2>/dev/null \
    | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT |VALUES \(' > "$OUT/$name/worker.log"
}

reset_robot() {
  echo valex024771 | $S systemctl stop robots.simulator
  sleep 3
  echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
  echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
  echo valex024771 | $S systemctl start robots.simulator
  sleep 20
}

battery() { curl -s -m 10 -X POST "$SIM/charge?value=$1&mapId=801&serial=98001" > /dev/null; sleep 4; }

echo "############ С1: высший приоритет обгоняет числовой ############"
reset_robot
battery 90
task s1.blocker 0 false wo-3-1 wo-2-7
sleep 12
task s1.low 5 false wo-2-3 wo-1-6
sleep 1
task s1.mid 1 false wo-3-19 wo-2-7
sleep 1
task s1.high 9 true wo-1-6 wo-3-19
sleep 6
curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" > "$OUT/s1/queue.json"
python3 - "$OUT/s1/queue.json" "$RESULTS" <<'PY'
import json, sys
data = json.load(open(sys.argv[1]))
order = [(item.get('priority'), item.get('isHighestPriority')) for item in data.get('queue') or []]
print('порядок в очереди:', order)
expected = [(9, True), (1, False), (5, False)]
verdict = 'PASS' if order == expected else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 высший приоритет|%s|%s\n' % (verdict, order))
PY
sleep 240
state s1
LAST=$(grep -a 'выдана роботу' "$OUT/s1/worker.log" | tail -n 4 | sed 's/.*Задача //; s/:.*//')
echo "порядок выдачи: $LAST" >> "$OUT/s1/order.txt"

echo "############ С2: порядок внутри одинакового приоритета ############"
task s2.first 0 false wo-2-3 wo-1-6
sleep 30
state s2

echo "############ С3: оператор обгоняет WMS ############"
reset_robot
battery 90
task s3.wms 0 false wo-3-19 wo-2-7
sleep 10
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}' > "$OUT/s3/operator.json" 2>/dev/null
sleep 5
state s3

echo "############ С4: заряд ############"
reset_robot
battery 90
task s4a.park90 wo-3-1 wo-2-7
sleep 45
state s4a

battery 15
task s4b.park15 wo-2-3 wo-3-19
sleep 45
state s4b

sleep 150
battery 60
task s4c.chg60 wo-2-3 wo-1-6
sleep 50
state s4c

battery 85
sleep 50
state s4d

echo "############ С5: непринятие заказа ############"
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
task s5.noaccept wo-3-1 wo-2-7
sleep 60
state s5
echo valex024771 | $S systemctl start robots.simulator
sleep 40
state s5

echo "############ С6: рестарт в середине ############"
reset_robot
battery 90
task s6.long wo-3-1 wo-2-7
sleep 20
echo valex024771 | $S systemctl restart vrp-workers
sleep 15
task s6.queued wo-2-3 wo-3-19
sleep 90
state s6

echo "############ Итог ############"
cat "$RESULTS"
state final
tar -czf /tmp/st.tgz -C /tmp/st .
