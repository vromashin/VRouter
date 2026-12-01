#!/bin/bash
# Проверка О-14 на станции: заряд 85 при роботе на ch1, задача должна быть взята.
S="sudo -S -p '' "
API=5231
OUT=/tmp/charger85
mkdir -p "$OUT"

state_line() {
  timeout 20 mosquitto_sub -h 127.0.0.1 -p 1883 -u rcs -P ntls1234 \
    -t "APR/v2/Tuskrobots/98001/state" -C 1 2>/dev/null > "$OUT/state.json"
  python3 - "$OUT/state.json" <<'PY'
import json, sys
try:
    d = json.load(open(sys.argv[1]))
except Exception:
    print('нет state'); raise SystemExit
b = d.get('batteryState') or {}
print('order=%s driving=%s node=%s battery=%.1f charging=%s errors=%d actions=%s' % (
    d.get('orderId'), d.get('driving'), d.get('lastNodeId'), b.get('batteryCharge', 0),
    b.get('charging'), len(d.get('errors') or []),
    [(a.get('actionType'), a.get('actionStatus')) for a in d.get('actionStates') or []]))
PY
}

echo "1. Заряд 85 при роботе на ch1"
curl -s -m 10 -X POST "http://127.0.0.1:5020/charge?value=85&mapId=801&serial=98001"; echo
sleep 8
state_line

echo "2. Публикуем задачу"
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "charger85", "isTemplate": False,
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
echo valex024771 | $S timeout 20 bash -c 'rpk topic produce simple-tasks < /tmp/charger85/task.json' | tail -1

echo "3. Наблюдаем 120 секунд"
for i in $(seq 1 8); do
  sleep 15
  echo "  --- через $((i*15)) с"
  state_line
done

echo "4. Заказы за проверку"
cat > /tmp/oc.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S0' order by "CreatedAt";
SQL
echo valex024771 | $S -u postgres psql -d rms -f /tmp/oc.sql | grep -v 'Pager usage'

echo "5. Журнал воркера"
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aE 'stopCharging|зарядк|выдана|не принял|свободен|занят|заказ создается' | grep -av SELECT | tail -12

echo "6. Журнал симулятора"
echo valex024771 | $S journalctl -u robots.simulator --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -av AuthenticationRequiredError | tail -15

tar -czf /tmp/charger85.tgz -C "$OUT" .
