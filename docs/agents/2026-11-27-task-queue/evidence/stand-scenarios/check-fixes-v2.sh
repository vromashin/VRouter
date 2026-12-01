#!/bin/bash
# Точечная проверка правок О-14 и автопереездов, версия 2 после замечаний контролёра.
# Проверяет: свежий заряд при выборе робота, переезды без Failed/NO_ACCEPT, выдачу при 90 процентах.
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
OUT=/tmp/fix2b
RES=$OUT/results.txt
mkdir -p "$OUT"
: > "$RES"
S0=$(date '+%Y-%m-%d %H:%M:%S')

ok() {
  printf '%s|%s|%s\n' "$1" "$2" "$3" >> "$RES"
  echo ">>> $1: $2 — $3"
}

psql_file() { echo valex024771 | $S -u postgres psql -d rms -f "$1" 2>&1; }

db_snapshot() {
  local file="$1"
  cat > /tmp/qq.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S0' order by "CreatedAt";
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
SQL
  psql_file /tmp/qq.sql > "$file"
}

wait_node() {
  local target="$1" limit="${2:-240}" w=0
  while [ "$w" -lt "$limit" ]; do
    cat > /tmp/qn.sql <<'SQL'
\pset tuples_only on
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
    local node
    node=$(psql_file /tmp/qn.sql | tr -d ' \n')
    [ "$node" = "$target" ] && { echo "  робот на $target ($w с)"; return 0; }
    sleep 10; w=$((w+10))
  done
  echo "  робот не доехал до $target"
  return 1
}

queue_count() {
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" 2>/dev/null | python3 -c "
import json, sys
try:
    data = json.load(sys.stdin)
except Exception:
    print(-1); raise SystemExit
print(data.get('count', 0) + len(data.get('robots') or []))"
}

wait_idle() {
  local limit="${1:-600}" w=0
  while [ "$w" -lt "$limit" ]; do
    [ "$(queue_count)" = "0" ] && { echo "  свободен ($w с)"; return 0; }
    sleep 10; w=$((w+10))
  done
  echo "  очередь не опустела за $limit с"
  return 1
}

battery() { curl -s -m 10 -X POST "$SIM/charge?value=$1&mapId=801&serial=98001" > /dev/null; sleep 4; }

# task <имя> <целевой узел>: pick wo-3-1, drop в указанном узле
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
   {"id":0,"actionOrder":1,"location":"wo-3-1","actionType":0,
    "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"},
   {"id":0,"actionOrder":2,"location":pos,"actionType":1,
    "taskId":"00000000-0000-0000-0000-000000000000","createdAt":now,"status":"Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
with open(path, 'w', encoding='utf-8') as handle:
    handle.write(json.dumps(payload, ensure_ascii=False) + "\n")
print(payload["taskId"])
PY
  local out
  out=$(echo valex024771 | $S timeout 20 bash -c "rpk topic produce simple-tasks < $OUT/$name.json" 2>&1 | tail -1)
  echo "$out" > "$OUT/$name.produce.txt"
  if ! grep -q 'Produced to partition' "$OUT/$name.produce.txt"; then
    ok "$name" "FAIL" "публикация не прошла: $out"
    return 1
  fi
  echo "  опубликовано: $name"
  sleep 4
}

echo "=== шаг 1: парковка, заряд 15 ==="
wait_idle 300
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
  -H 'Content-Type: application/json' -d '{}' > /dev/null 2>&1
wait_node pa1 240
battery 15
sleep 12
S1=$(date '+%Y-%m-%d %H:%M:%S')
if task low15 wo-3-19; then
  sleep 60
  cat > /tmp/q1.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > '$S1' order by "CreatedAt";
select "SerialNumber","BatteryCharge","LastNodeId" from "Agvs";
SQL
  psql_file /tmp/q1.sql > "$OUT/step1.txt"
  python3 - "$OUT/step1.txt" "$RES" <<'PY'
import sys
text = open(sys.argv[1], encoding='utf-8', errors='replace').read()
lines = text.splitlines()
task_rows = [line for line in lines if line.startswith(' TSK:')]
relocation = 'ch1' in text
verdict = 'PASS' if (not task_rows and relocation) else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 парковка 15: задача не выдана, едет на ch1|%s|заказов задачи=%d на ch1=%s\n'
                                             % (verdict, len(task_rows), relocation))
PY
fi

echo "=== шаг 2: заряд 90, переезд в парковку ==="
battery 90
S2=$(date '+%Y-%m-%d %H:%M:%S')
sleep 120
cat > /tmp/q2.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > '$S2' order by "CreatedAt";
SQL
psql_file /tmp/q2.sql > "$OUT/step2.txt"
python3 - "$OUT/step2.txt" "$RES" <<'PY'
import sys
text = open(sys.argv[1], encoding='utf-8', errors='replace').read()
relocation = 'pa1' in text
failed = 'NO_ACCEPT' in text
verdict = 'PASS' if (relocation and not failed) else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С2 заряд 90: переезд в парковку без отказа|%s|переезд=%s NO_ACCEPT=%s\n'
                                             % (verdict, relocation, failed))
PY

echo "=== шаг 3: задача при 90 ==="
wait_idle 300
S3=$(date '+%Y-%m-%d %H:%M:%S')
if task normal90 wo-2-7; then
  sleep 60
  cat > /tmp/q3.sql <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > '$S3' order by "CreatedAt";
SQL
  psql_file /tmp/q3.sql > "$OUT/step3.txt"
  python3 - "$OUT/step3.txt" "$RES" <<'PY'
import sys
text = open(sys.argv[1], encoding='utf-8', errors='replace').read()
task_rows = [line for line in text.splitlines() if line.startswith(' TSK:')]
verdict = 'PASS' if task_rows else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С3 задача при 90: выдана|%s|заказов задачи=%d\n'
                                             % (verdict, len(task_rows)))
PY
fi

echo "=== шаг 4: новые NO_ACCEPT за проверку ==="
cat > /tmp/q4.sql <<SQL
\pset pager off
select count(*) from "vrt_RobotOrder"
where "FailureReason" = 'NO_ACCEPT' and "CreatedAt" > '$S0';
SQL
psql_file /tmp/q4.sql > "$OUT/noaccept.txt"
python3 - "$OUT/noaccept.txt" "$RES" <<'PY'
import re, sys
text = open(sys.argv[1], encoding='utf-8', errors='replace').read()
numbers = [int(match) for match in re.findall(r'\b(\d+)\b', text)]
count = numbers[-1] if numbers else -1
verdict = 'PASS' if count == 0 else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С4 новых NO_ACCEPT нет|%s|строк=%d\n' % (verdict, count))
PY

db_snapshot "$OUT/final.txt"
echo "=== журнал ==="
echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aE 'в очереди WMS|выдана роботу|не принял|готов|устарел' | grep -av SELECT | tail -20 > "$OUT/log.txt"
cat "$OUT/log.txt"

echo "=== Итог ==="
cat "$RES"
python3 - "$RES" <<'PY'
import sys
lines = [line.strip() for line in open(sys.argv[1], encoding='utf-8') if line.strip()]
passed = sum(1 for line in lines if '|PASS|' in line)
failed = sum(1 for line in lines if '|FAIL|' in line)
print('ИТОГО: PASS %d, FAIL %d, всего %d' % (passed, failed, len(lines)))
PY
tar -czf /tmp/fix2b.tgz -C "$OUT" .
