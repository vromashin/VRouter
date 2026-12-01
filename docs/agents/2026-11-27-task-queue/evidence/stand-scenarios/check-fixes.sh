#!/bin/bash
# Точечная проверка двух правок: свежий заряд при выборе робота и переезды без NO_ACCEPT.
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
OUT=/tmp/fix2
mkdir -p "$OUT"

psql_q() { echo valex024771 | $S -u postgres psql -d rms -f "$1" 2>&1; }
now_stamp() { date '+%Y-%m-%d %H:%M:%S'; }
queue_busy() {
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" 2>/dev/null | python3 -c "
import json, sys
try: d = json.load(sys.stdin)
except Exception: print(1); raise SystemExit
print(d.get('count', 0) + len(d.get('robots') or []))"
}
wait_idle() {
  local limit="${1:-600}" w=0
  while [ "$w" -lt "$limit" ]; do
    [ "$(queue_busy)" = "0" ] && { echo "  свободен ($w с)"; return 0; }
    sleep 10; w=$((w+10))
  done
  echo "  очередь не опустела за $limit с"
}
robot_node() {
  cat > /tmp/n.sql <<'SQL'
\pset tuples_only on
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/n.sql 2>/dev/null | tr -d ' \n'
}
wait_node() {
  local t="$1" limit="${2:-240}" w=0
  while [ "$w" -lt "$limit" ]; do
    [ "$(robot_node)" = "$t" ] && { echo "  на $t ($w с)"; return 0; }
    sleep 10; w=$((w+10))
  done
  echo "  не доехал до $t, сейчас $(robot_node)"
}
task() {
  local name="$1" pos="$2"
  python3 - "$name" "$pos" "$OUT/$name.json" <<'PY'
import json, sys, uuid, datetime
name, pos, path = sys.argv[1], sys.argv[2], sys.argv[3]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": 0,
 "isHighestPriority": False, "status": "Created",
 "actions": [
   {"id":0,"actionOrder":1,"location":"wo-3-1","actionType":0,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":pos,"actionType":1,"taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
open(path,'w',encoding='utf-8').write(json.dumps(payload, ensure_ascii=False) + "\n")
print(payload["taskId"])
PY
  echo valex024771 | $S bash -c "rpk topic produce simple-tasks < $OUT/$name.json" 2>&1 | tail -1
}

echo "=== старт: состояние ==="
date +%T
wait_idle 300
psql_q <(cat <<'SQL'
\pset pager off
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
SQL
) > "$OUT/before.txt" 2>/dev/null || true

echo "=== шаг 1: робот в парковке, заряд 15 ==="
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
  -H 'Content-Type: application/json' -d '{}' > /dev/null 2>&1
wait_node pa1 240
curl -s -m 10 -X POST "$SIM/charge?value=15&mapId=801&serial=98001" > /dev/null
sleep 12
S1=$(now_stamp)
task low15 wo-3-19
sleep 60
cat > /tmp/q1.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S1' order by "CreatedAt";
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
SQL
psql_q /tmp/q1.sql | tee "$OUT/step1.txt"

echo "=== шаг 2: возвращаем заряд 90, ждём переезд в парковку ==="
curl -s -m 10 -X POST "$SIM/charge?value=90&mapId=801&serial=98001" > /dev/null
S2=$(now_stamp)
sleep 120
cat > /tmp/q2.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S2' order by "CreatedAt";
SQL
psql_q /tmp/q2.sql | tee "$OUT/step2.txt"

echo "=== шаг 3: задача при 90 и последующий переезд ==="
task normal90 wo-2-7
sleep 150
cat > /tmp/q3.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S2' order by "CreatedAt";
SQL
psql_q /tmp/q3.sql | tee "$OUT/step3.txt"

echo "=== новые строки NO_ACCEPT за проверку ==="
cat > /tmp/q4.sql <<SQL
\pset pager off
select count(*) as no_accept from "vrt_RobotOrder"
where "FailureReason" = 'NO_ACCEPT' and "CreatedAt" > '$S1';
SQL
psql_q /tmp/q4.sql | tee "$OUT/noaccept.txt"

echo "=== журнал: свежесть состояния и готовность ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S1" -o cat --no-pager 2>/dev/null \
  | grep -aE 'состояни|устарел|готов|не принял|NO_ACCEPT|заряд' | grep -av SELECT | tail -20 | tee "$OUT/log.txt"

date +%T
tar -czf /tmp/fix2.tgz -C "$OUT" .
