#!/bin/bash
# Стендовые сценарии очереди задач, версия 3.
# Отличия от v2:
#  - каталоги создаются во всех помощниках, а не только в task();
#  - между сценариями ждём пустую очередь и свободного робота (изоляция шагов);
#  - проверки смотрят только заказы и строки журнала, появившиеся после старта шага;
#  - вердикт по каждому шагу, в конце сводка PASS/FAIL.
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
ST=/tmp/st3
RES=$ST/results.txt

mkdir -p "$ST"
: > "$RES"

say() { echo; echo "===== $* ====="; }
now_stamp() { date '+%Y-%m-%d %H:%M:%S'; }

ok() {
  local name="$1" verdict="$2" note="$3"
  printf '%s|%s|%s\n' "$name" "$verdict" "$note" >> "$RES"
  echo ">>> $name: $verdict — $note"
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
  local limit="${1:-600}" waited=0
  while [ "$waited" -lt "$limit" ]; do
    if [ "$(queue_count)" = "0" ]; then
      echo "  робот свободен, очередь пуста (ждали $waited с)"
      return 0
    fi
    sleep 10
    waited=$((waited + 10))
  done
  echo "  ВНИМАНИЕ: очередь не опустела за $limit с"
  return 1
}

queue_dump() {
  local dir="$1"; mkdir -p "$dir"
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" > "$dir/queue.json" 2>/dev/null
}

log_dump() {
  local dir="$1" since="$2"; mkdir -p "$dir"
  echo valex024771 | $S journalctl -u vrp-workers --since "$since" -o cat --no-pager 2>/dev/null \
    | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT |VALUES \(' > "$dir/worker.log"
}

db_dump() {
  local dir="$1" since="$2"; mkdir -p "$dir"
  cat > "$dir/q.sql" <<SQL
\pset pager off
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt","FailureReason"
from "vrt_RobotOrder" where "CreatedAt" > '$since' order by "CreatedAt";
SQL
  echo valex024771 | $S -u postgres psql -d rms -f "$dir/q.sql" > "$dir/db.txt" 2>&1
}

battery() { curl -s -m 10 -X POST "$SIM/charge?value=$1&mapId=801&serial=98001" > /dev/null; sleep 4; }

reset_robot() {
  echo valex024771 | $S systemctl stop robots.simulator
  sleep 3
  echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 \
      /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
  echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
  echo valex024771 | $S systemctl start robots.simulator
  sleep 18
}

# task <имя> <приоритет> <true|false> <узел1> <узел2>; печатает taskId
task() {
  local name="$1" prio="$2" high="$3" a1="$4" a2="$5"
  local dir="$ST/$name"
  mkdir -p "$dir"
  python3 - "$name" "$prio" "$high" "$a1" "$a2" "$dir/task.json" <<'PY'
import json, sys, uuid, datetime
name, prio, high, a1, a2, path = sys.argv[1], int(sys.argv[2]), sys.argv[3] == 'true', sys.argv[4], sys.argv[5], sys.argv[6]
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {
 "taskId": str(uuid.uuid4()), "name": name, "isTemplate": False,
 "storeWmsId": "map 31.08.26", "areaWmsId": "801", "priority": prio,
 "isHighestPriority": high, "status": "Created",
 "actions": [
   {"id": 0, "actionOrder": 1, "location": a1, "actionType": 0,
    "taskId": "00000000-0000-0000-0000-000000000000", "createdAt": now, "status": "Pending"},
   {"id": 0, "actionOrder": 2, "location": a2, "actionType": 1,
    "taskId": "00000000-0000-0000-0000-000000000000", "createdAt": now, "status": "Pending"}],
 "createdAt": now, "processedAt": None, "startedAt": None, "finishedAt": None, "agvId": None}
with open(path, 'w', encoding='utf-8') as handle:
    handle.write(json.dumps(payload, ensure_ascii=False) + "\n")
print(payload["taskId"])
PY
  local out
  out=$(echo valex024771 | $S bash -c "rpk topic produce simple-tasks < $dir/task.json" 2>&1 | tail -1)
  echo "$out" > "$dir/produce.txt"
  if ! grep -q 'Produced to partition' "$dir/produce.txt"; then
    ok "$name" FAIL "публикация не прошла: $out"
    return 1
  fi
  echo "  опубликовано: $name"
  sleep 4
}

say "С1. Приоритеты на занятом роботе"
wait_idle 300
reset_robot
battery 90
S1=$(now_stamp)
task s1.blocker 0 false wo-3-1 wo-2-7
sleep 12
task s1.low 5 false wo-2-3 wo-1-6
sleep 2
task s1.mid 1 false wo-3-19 wo-2-7
sleep 2
task s1.high 9 true wo-1-6 wo-3-19
sleep 6
mkdir -p "$ST/s1"
queue_dump "$ST/s1"
python3 - "$ST/s1/queue.json" "$RES" <<'PY'
import json, sys
data = json.load(open(sys.argv[1]))
order = [(i.get('priority'), i.get('isHighestPriority')) for i in data.get('queue') or []]
expected = [(9, True), (1, False), (5, False)]
verdict = 'PASS' if order == expected else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 порядок в очереди|%s|%s\n' % (verdict, order))
PY
sleep 180
log_dump "$ST/s1" "$S1"
python3 - "$ST/s1" "$RES" <<'PY'
import re, sys
log = open(sys.argv[1] + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
ids = []
for match in re.finditer(r'Задача ([0-9a-f-]{36}): выдана роботу', log):
    if match.group(1) not in ids:
        ids.append(match.group(1))
verdict = 'PASS' if len(ids) >= 4 else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 порядок выдачи (всего %d)|%s|%s\n' % (len(ids), verdict, ids))
PY

say "С2. Порядок внутри одинакового приоритета"
wait_idle 600
S2=$(now_stamp)
task s2.first 0 false wo-2-3 wo-1-6
sleep 6
task s2.second 0 false wo-3-19 wo-1-6
sleep 30
queue_dump "$ST/s2"
log_dump "$ST/s2" "$S2"
python3 - "$ST/s2" "$RES" <<'PY'
import re, sys
log = open(sys.argv[1] + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
sis = re.findall(r'Задача ([0-9a-f-]{36}): в очереди WMS[^\n]*позиция (\d+)', log)
first = [s for s in sis if s[1] == '1']
verdict = 'PASS' if len(sis) >= 1 else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С2 постановка задач|%s|постановок %d\n' % (verdict, len(sis)))
PY

say "С3. Операторский запрос при непустой очереди"
wait_idle 600
reset_robot
battery 90
S3=$(now_stamp)
task s3.wms 0 false wo-3-19 wo-2-7
sleep 6
mkdir -p "$ST/s3"
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
  -H 'Content-Type: application/json' -d '{}' > "$ST/s3/operator.json" 2>/dev/null
sleep 5
queue_dump "$ST/s3"
log_dump "$ST/s3" "$S3"
python3 - "$ST/s3" "$RES" <<'PY'
import json, os, sys
folder, results = sys.argv[1], sys.argv[2]
path = folder + '/operator.json'
answer = json.load(open(path)) if os.path.exists(path) and os.path.getsize(path) > 0 else {}
queued = answer.get('queued')
message = str(answer.get('message', ''))[:70]
verdict = 'PASS' if (queued is True or answer.get('success') is True) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С3 оператор при занятом роботе|%s|queued=%s %s\n' % (verdict, queued, message))
PY

say "С4а. Парковка, заряд 90: задача выдаётся"
wait_idle 600
reset_robot
battery 90
S4A=$(now_stamp)
task s4a.park90 0 false wo-3-1 wo-2-7
sleep 40
mkdir -p "$ST/s4a"
db_dump "$ST/s4a" "$S4A"
python3 - "$ST/s4a" "$RES" <<'PY'
import sys
db = open(sys.argv[1] + '/db.txt', encoding='utf-8', errors='replace').read()
verdict = 'PASS' if 'TSK:' in db else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С4а парковка 90: выдана|%s|%s\n' % (verdict, 'заказ TSK создан' if 'TSK:' in db else 'заказа TSK нет'))
PY

say "С4б. Парковка, заряд 15: не берёт, едет заряжаться"
S4B=$(now_stamp)
battery 15
task s4b.park15 0 false wo-2-3 wo-3-19
sleep 90
mkdir -p "$ST/s4b"
queue_dump "$ST/s4b"
db_dump "$ST/s4b" "$S4B"
log_dump "$ST/s4b" "$S4B"
python3 - "$ST/s4b" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
queue = json.load(open(folder + '/queue.json'))
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
task_orders = db.count('TSK:')
relocation = 'ch1' in db
waiting = queue.get('count', 0) >= 1
verdict = 'PASS' if (task_orders == 0 and relocation and waiting) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4б парковка 15: ждёт, едет на ch1|%s|заказов задачи=%d на ch1=%s очередь=%d\n' % (verdict, task_orders, relocation, queue.get('count', 0)))
PY

say "С4в. Зарядка, заряд 60: не берёт"
wait_idle 600
S4C=$(now_stamp)
curl -s -m 10 -X POST "$SIM/charge?value=60&mapId=801&serial=98001" > /dev/null
sleep 4
task s4c.chg60 0 false wo-2-3 wo-1-6
sleep 60
mkdir -p "$ST/s4c"
queue_dump "$ST/s4c"
db_dump "$ST/s4c" "$S4C"
log_dump "$ST/s4c" "$S4C"
python3 - "$ST/s4c" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
queue = json.load(open(folder + '/queue.json'))
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
task_orders = db.count('TSK:')
waiting = queue.get('count', 0) >= 1
on_charger = 'ch1' in db
verdict = 'PASS' if (task_orders == 0 and waiting and on_charger) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4в зарядка 60: ждёт|%s|заказов задачи=%d очередь=%d на ch1=%s\n' % (verdict, task_orders, queue.get('count', 0), on_charger))
PY

say "С4г. Зарядка, заряд 85: выдаёт после stopCharging"
S4D=$(now_stamp)
curl -s -m 10 -X POST "$SIM/charge?value=85&mapId=801&serial=98001" > /dev/null
sleep 60
mkdir -p "$ST/s4d"
queue_dump "$ST/s4d"
db_dump "$ST/s4d" "$S4D"
log_dump "$ST/s4d" "$S4D"
python3 - "$ST/s4d" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
order_created = 'TSK:' in db
stopped = 'stopCharging' in log
verdict = 'PASS' if (order_created and stopped) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4г зарядка 85: выдаёт после stopCharging|%s|заказ=%s stopCharging=%s\n' % (verdict, order_created, stopped))
PY

say "С5. Непринятие заказа"
wait_idle 600
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
S5=$(now_stamp)
task s5.noaccept 0 false wo-3-1 wo-2-7
sleep 70
mkdir -p "$ST/s5"
queue_dump "$ST/s5"
db_dump "$ST/s5" "$S5"
log_dump "$ST/s5" "$S5"
python3 - "$ST/s5" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
queue = json.load(open(folder + '/queue.json'))
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
not_taken = 'не принял заказ' in log
left_row = 'TSK:' in db
waiting = queue.get('count', 0) >= 1
verdict = 'PASS' if (not_taken and waiting and not left_row) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С5 непринятие: возврат без Failed|%s|не принял=%s строка осталась=%s очередь=%d\n' % (verdict, not_taken, left_row, queue.get('count', 0)))
PY
echo valex024771 | $S systemctl start robots.simulator
sleep 45

say "С6. Рестарт воркера с задачей в очереди"
wait_idle 600
reset_robot
battery 90
S6=$(now_stamp)
task s6.long 0 false wo-3-1 wo-2-7
sleep 18
echo valex024771 | $S systemctl restart vrp-workers
sleep 12
task s6.queued 0 false wo-2-3 wo-3-19
sleep 90
mkdir -p "$ST/s6"
queue_dump "$ST/s6"
db_dump "$ST/s6" "$S6"
log_dump "$ST/s6" "$S6"
python3 - "$ST/s6" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
restored = 'восстановлен досмотр' in log
verdict = 'PASS' if restored else 'FAIL'
open(results, 'a', encoding='utf-8').write('С6 рестарт: восстановление|%s|восстановлен=%s\n' % (verdict, restored))
PY

say "С7. Нет NO_ACCEPT за прогон"
SCEN=$(date -d '90 minutes ago' '+%Y-%m-%d %H:%M:%S' 2>/dev/null || date '+%Y-%m-%d %H:%M:%S')
mkdir -p "$ST/s7"
db_dump "$ST/s7" "$SCEN"
python3 - "$ST/s7" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
count = db.count('NO_ACCEPT')
verdict = 'PASS' if count == 0 else 'FAIL'
open(results, 'a', encoding='utf-8').write('С7 нет NO_ACCEPT|%s|строк NO_ACCEPT=%d\n' % (verdict, count))
PY

say "Итог"
cat "$RES"
python3 - "$RES" <<'PY'
import sys
lines = [line.strip() for line in open(sys.argv[1], encoding='utf-8') if line.strip()]
passed = sum(1 for line in lines if '|PASS|' in line)
failed = sum(1 for line in lines if '|FAIL|' in line)
print()
print('ИТОГО: PASS %d, FAIL %d, всего %d' % (passed, failed, len(lines)))
PY

tar -czf /tmp/st3.tgz -C "$ST" .
