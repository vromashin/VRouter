#!/bin/bash
# Матрица заряда: что робот делает с задачей на разных уровнях и в разных местах.
# 1) парковка, 90%  -> берет задачу
# 2) парковка, 15%  -> не берет, едет заряжаться
# 3) зарядка, 60%   -> не берет, продолжает заряжаться
# 4) зарядка, 85%   -> берет после stopCharging
S="sudo -S -p '' "
API=5231

task() {
  local name="$1" a1="$2" a2="$3"
  python3 - "$name" "$a1" "$a2" <<'PY' > /tmp/bat/$name.json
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
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < /tmp/bat/$name.json" 2>&1 | tail -1
  python3 -c "import json;d=json.load(open('/tmp/bat/$name.json'));print('  задача $name:', d['taskId'])"
}

report() {
  local step="$1"
  echo "--- $step: робот и очередь ---"
  cat > /tmp/bat/q.sql <<'SQL'
\pset pager off
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/bat/q.sql
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" | head -c 320; echo
  echo valex024771 | $S journalctl -u vrp-workers --since "-3 min" -o cat --no-pager 2>/dev/null \
    | grep -aE 'выдана роботу|подходящего|не принял|очередь WMS|stopCharging|снял признак' | grep -av SELECT | tail -n 8
}

rm -rf /tmp/bat; mkdir -p /tmp/bat

echo "=== сброс и базовая подготовка ==="
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S systemctl start robots.simulator
sleep 20

echo "=== 1. парковка, заряд 90: задача должна выполняться ==="
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=90&mapId=801&serial=98001" > /dev/null
sleep 5
report "до задачи"
task park90 wo-3-1 wo-2-7
sleep 60
report "после 60 с"

echo "=== 2. возвращаем в парковку и разряжаем до 15 ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" -H 'Content-Type: application/json' -d '{}'; echo
sleep 120
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=15&mapId=801&serial=98001"; echo
sleep 8
task park15 wo-2-3 wo-3-19
sleep 45
report "через 45 с (ожидается: задача ждет, робот едет на ch1)"

echo "=== 3. ждем станции, ставим 60 и даем задачу ==="
sleep 150
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=60&mapId=801&serial=98001"; echo
sleep 8
task chg60 wo-2-3 wo-1-6
sleep 60
report "через 60 с (ожидается: задача ждет, зарядка продолжается)"

echo "=== 4. ставим 85 и ждем выдачу со stopCharging ==="
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=85&mapId=801&serial=98001"; echo
sleep 60
report "через 60 с (ожидается: выдача после stopCharging)"

echo "=== итог: заказы за прогон ==="
cat > /tmp/bat/q2.sql <<'SQL'
\pset pager off
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > now() - interval '25 minutes' order by "CreatedAt";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/bat/q2.sql

echo "=== итог: события ==="
echo valex024771 | $S journalctl -u vrp-workers --since "-25 min" -o cat --no-pager 2>/dev/null \
  | grep -aE 'stopCharging|снял признак|выдана роботу|подходящего робота нет' | grep -av SELECT | tail -n 20
