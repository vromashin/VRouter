#!/bin/bash
# Эксперимент: один stopCharging при роботе на зарядке — принимает ли робот заказ.
S="sudo -S -p '' "
API=5231
OUT=/tmp/charger-exp
mkdir -p "$OUT"

node() {
  cat > /tmp/n.sql <<'SQL'
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/n.sql 2>/dev/null \
    | grep -v 'Pager usage' | tr -d ' \n'
}

state_line() {
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > "$OUT/state.json"
  python3 - "$OUT/state.json" <<'PY'
import json, sys
try:
    d = json.load(open(sys.argv[1]))
except Exception as e:
    print('нет state:', e); raise SystemExit
b = d.get('batteryState') or {}
print('order=%s upd=%s driving=%s node=%s charging=%s errors=%d actions=%s' % (
    d.get('orderId'), d.get('orderUpdateId'), d.get('driving'), d.get('lastNodeId'),
    b.get('charging'), len(d.get('errors') or []),
    [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []]))
print('errors:', [e.get('errorDescription') for e in d.get('errors') or []][:3])
PY
}

echo "1. Сброс симулятора в чистое состояние"
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 \
   /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
echo valex024771 | $S systemctl start robots.simulator
sleep 20
echo "   узел: $(node)"

echo "2. Отвод на зарядку"
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-charge/98001" \
  -H 'Content-Type: application/json' -d '{}' > "$OUT/move.json" 2>&1
cat "$OUT/move.json"; echo
for i in $(seq 1 40); do
  [ "$(node)" = "ch1" ] && break
  sleep 10
done
echo "   узел: $(node)"

echo "3. Заряд 30, ждём начала зарядки"
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=30&mapId=801&serial=98001"; echo
sleep 10
state_line | tee "$OUT/state_before.txt"

echo "4. Публикуем задачу WMS"
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "charger-exp", "isTemplate": False,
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
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/charger-exp/task.json' | tail -1

echo "5. Наблюдаем 90 секунд"
sleep 90
state_line | tee "$OUT/state_after.txt"

echo "6. Заказы за эксперимент"
cat > /tmp/oe.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S0' order by "CreatedAt";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/oe.sql | grep -v 'Pager usage'

echo "7. Журнал воркера"
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aE 'stopCharging|зарядк|выдана|не принял|свободен|занят' | grep -av SELECT | tail -12

tar -czf /tmp/charger-exp.tgz -C "$OUT" .
