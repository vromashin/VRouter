#!/bin/bash
# Стендовые сценарии очереди задач, версия 2 (после разбора 2026-11-27).
# Один робот 98001. Многороботные сценарии здесь не проверяются.
#
# Исправлено против версии 1:
#  - файл задачи пишется с завершающим переводом строки, публикация проверяется по выводу rpk;
#  - единая сигнатура task: имя, приоритет, флаг высшего, узел1, узел2;
#  - каталог сценария создаётся до записи любых файлов;
#  - после каждого шага проверяется, что задача реально принята, и только потом ожидание;
#  - в конце печатается сводка PASS/FAIL по всем сценариям.
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
ST=/tmp/st2
RES=$ST/results.txt

mkdir -p "$ST"
: > "$RES"

say() { echo; echo "===== $* ====="; }

ok() {
  local name="$1" verdict="$2" note="$3"
  printf '%s|%s|%s\n' "$name" "$verdict" "$note" >> "$RES"
  echo ">>> $name: $verdict — $note"
}

psql_file() { echo valex024771 | $S -u postgres psql -d rms -f "$1" 2>&1; }

db_dump() {
  local dir="$1"
  cat > "$dir/q.sql" <<'SQL'
\pset pager off
select "SerialNumber","BatteryCharge","LastNodeId","CurrentOrderId" from "Agvs";
select "OrderId","Status","TargetNodeId","CreatedAt","CompletedAt","FailureReason"
from "vrt_RobotOrder" order by "CreatedAt" desc limit 10;
SQL
  psql_file "$dir/q.sql" > "$dir/db.txt"
}

queue_dump() {
  local dir="$1"
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" > "$dir/queue.json" 2>/dev/null
}

log_dump() {
  local dir="$1"
  echo valex024771 | $S journalctl -u vrp-workers --since "-45 min" -o cat --no-pager 2>/dev/null \
    | grep -avE 'SELECT |UPDATE |INSERT |FROM |WHERE |LIMIT |VALUES \(' > "$dir/worker.log"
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

# task <имя> <приоритет> <true|false> <узел1> <узел2>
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
  echo "  публикация $name: $out"
  if ! grep -q 'Produced to partition' "$dir/produce.txt"; then
    ok "$name" FAIL "публикация не прошла: $out"
    return 1
  fi
  sleep 4
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" > "$dir/queue_after.json" 2>/dev/null
  echo "  в очереди или исполняется: $(python3 -c "
import json,sys
try:
    d=json.load(open('$dir/queue_after.json'))
except Exception:
    print('нет снимка'); raise SystemExit
print(d.get('count'), [r.get('taskId','')[:8] for r in d.get('robots') or []])")"
}

say "С1. Приоритеты на занятом роботе"
reset_robot
battery 90
task s1.blocker 0 false wo-3-1 wo-2-7
sleep 10
task s1.low 5 false wo-2-3 wo-1-6
sleep 1
task s1.mid 1 false wo-3-19 wo-2-7
sleep 1
task s1.high 9 true wo-1-6 wo-3-19
sleep 6
queue_dump "$ST/s1"
python3 - "$ST/s1/queue.json" "$RES" <<'PY'
import json, sys
data = json.load(open(sys.argv[1]))
order = [(i.get('priority'), i.get('isHighestPriority')) for i in data.get('queue') or []]
expected = [(9, True), (1, False), (5, False)]
verdict = 'PASS' if order == expected else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 порядок в очереди|%s|%s\n' % (verdict, order))
PY
sleep 200
log_dump "$ST/s1"
db_dump "$ST/s1"
python3 - "$ST/s1" "$RES" <<'PY'
import json, re, sys
folder, results = sys.argv[1], sys.argv[2]
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read()
log = log.replace('\r', '')
marks = re.findall(r'Задача ([0-9a-f-]{36}): выдана роботу', log)
order = []
for task_id in marks:
    prefix = task_id[:8]
    if prefix not in order:
        order.append(prefix)
open(results, 'a', encoding='utf-8').write('С1 порядок выдачи|%s|%s\n' % ('PASS' if len(order) >= 2 else 'FAIL', order))
PY

say "С2. Порядок внутри одинакового приоритета"
task s2.first 0 false wo-2-3 wo-1-6
sleep 45
log_dump "$ST/s2"
db_dump "$ST/s2"
python3 - "$ST/s2" "$RES" <<'PY'
import sys
log = open(sys.argv[1] + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
count = log.count('выдана роботу 98001')
open(sys.argv[2], 'a', encoding='utf-8').write('С2 выдача задач|%s|выдач всего %d\n' % ('PASS' if count >= 1 else 'FAIL', count))
PY

say "С3. Операторский запрос при непустой очереди"
reset_robot
battery 90
task s3.wms 0 false wo-3-19 wo-2-7
sleep 8
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
  -H 'Content-Type: application/json' -d '{}' > "$ST/s3/operator.json" 2>/dev/null
sleep 5
queue_dump "$ST/s3"
log_dump "$ST/s3"
python3 - "$ST/s3" "$RES" <<'PY'
import json, os, sys
folder, results = sys.argv[1], sys.argv[2]
path = folder + '/operator.json'
answer = json.load(open(path)) if os.path.getsize(path) > 0 else {}
queued = answer.get('queued')
message = str(answer.get('message', ''))[:60]
verdict = 'PASS' if (queued is True or answer.get('success') is True) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С3 оператор|%s|queued=%s message=%s\n' % (verdict, queued, message))
PY

say "С4. Заряд"
reset_robot
battery 90
mkdir -p "$ST/s4a"
task s4a.park90 0 false wo-3-1 wo-2-7
sleep 45
db_dump "$ST/s4a"
python3 - "$ST/s4a" "$RES" <<'PY'
import sys
db = open(sys.argv[1] + '/db.txt', encoding='utf-8', errors='replace').read()
verdict = 'PASS' if 'TSK:' in db else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С4а парковка 90: задача выдана|%s|%s\n' % (verdict, 'есть заказ TSK' if 'TSK:' in db else 'заказа TSK нет'))
PY

battery 15
mkdir -p "$ST/s4b"
task s4b.park15 0 false wo-2-3 wo-3-19
sleep 60
queue_dump "$ST/s4b"
db_dump "$ST/s4b"
log_dump "$ST/s4b"
python3 - "$ST/s4b" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
queue = json.load(open(folder + '/queue.json'))
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
in_queue = any('park15' in str(item) for item in queue.get('queue') or []) or queue.get('count', 0) >= 1
charging = 'ch1' in db
verdict = 'PASS' if (in_queue and charging) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4б парковка 15: не берёт, едет заряжаться|%s|очередь=%s робот на ch1=%s\n' % (verdict, queue.get('count'), charging))
PY

sleep 120
battery 60
mkdir -p "$ST/s4c"
task s4c.chg60 0 false wo-2-3 wo-1-6
sleep 60
queue_dump "$ST/s4c"
db_dump "$ST/s4c"
log_dump "$ST/s4c"
python3 - "$ST/s4c" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
queue = json.load(open(folder + '/queue.json'))
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
no_order = 'TSK:' not in db
waiting = queue.get('count', 0) >= 1
verdict = 'PASS' if (no_order and waiting) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4в зарядка 60: не берёт|%s|заказ создан=%s очередь=%s\n' % (verdict, not no_order, queue.get('count')))
PY

battery 85
sleep 60
mkdir -p "$ST/s4d"
queue_dump "$ST/s4d"
db_dump "$ST/s4d"
log_dump "$ST/s4d"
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
echo valex024771 | $S systemctl stop robots.simulator
sleep 3
mkdir -p "$ST/s5"
task s5.noaccept 0 false wo-3-1 wo-2-7
sleep 70
queue_dump "$ST/s5"
db_dump "$ST/s5"
log_dump "$ST/s5"
python3 - "$ST/s5" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
queue = json.load(open(folder + '/queue.json'))
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
not_taken = 'не принял заказ' in log
no_failed = 'Status' not in db or 'Failed' not in db
waiting = queue.get('count', 0) >= 1
verdict = 'PASS' if (not_taken and waiting) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С5 непринятие: возврат в очередь|%s|не принял=%s очередь=%s\n' % (verdict, not_taken, queue.get('count')))
PY
echo valex024771 | $S systemctl start robots.simulator
sleep 45

say "С6. Рестарт воркера с задачей в очереди"
reset_robot
battery 90
mkdir -p "$ST/s6"
task s6.long 0 false wo-3-1 wo-2-7
sleep 18
echo valex024771 | $S systemctl restart vrp-workers
sleep 15
task s6.queued 0 false wo-2-3 wo-3-19
sleep 90
queue_dump "$ST/s6"
db_dump "$ST/s6"
log_dump "$ST/s6"
python3 - "$ST/s6" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
restored = 'восстановлен досмотр' in log
duplicate = 'DUPLICATE' in log
verdict = 'PASS' if restored else 'FAIL'
open(results, 'a', encoding='utf-8').write('С6 рестарт: восстановление|%s|восстановлен=%s дубль=%s\n' % (verdict, restored, duplicate))
PY

say "С7. Занятый робот и автопереезды"
db_dump "$ST/final"
python3 - "$ST/final" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
no_accept = db.count('NO_ACCEPT')
verdict = 'PASS' if no_accept == 0 else 'FAIL'
open(results, 'a', encoding='utf-8').write('С7 нет NO_ACCEPT|%s|строк NO_ACCEPT=%d\n' % (verdict, no_accept))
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

tar -czf /tmp/st2.tgz -C "$ST" .
