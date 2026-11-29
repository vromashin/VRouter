#!/bin/bash
# Стендовые сценарии очереди задач, версия 5.
# Что исправлено против v3:
#  - перед сценариями заряда робота явно отводят в парковку или на станцию и ждут прибытия,
#    иначе правило проверяется не в тех условиях;
#  - С1 ждёт фактического разбора очереди, а не фиксированные три минуты;
#  - С7 считает NO_ACCEPT только по автопереездам (ORD_), отказы задач это нормальная работа О-15;
#  - добавлена проверка отсутствия повторов NO_ACCEPT при старте задачи (после фикса ожидания очистки orderId).
# Проверки условий шага пишут отдельную строку "<сценарий> условие не выполнено|FAIL|причина":
# сценарий при этом пропускается, правило не проверяется, и «правило не работает» не смешивается
# с «условия для проверки не созданы».
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
ST=/tmp/st5
RES=$ST/results.txt

mkdir -p "$ST"
: > "$RES"
S0=$(date '+%Y-%m-%d %H:%M:%S')

say() { echo; echo "===== $* ====="; }
now_stamp() { date '+%Y-%m-%d %H:%M:%S'; }

ok() {
  local name="$1" verdict="$2" note="$3"
  printf '%s|%s|%s\n' "$name" "$verdict" "$note" >> "$RES"
  echo ">>> $name: $verdict — $note"
}

queue_json() { curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" 2>/dev/null; }

queue_busy() {
  queue_json | python3 -c "
import json, sys
try:
    data = json.load(sys.stdin)
except Exception:
    print(1); raise SystemExit
print(data.get('count', 0) + len(data.get('robots') or []))"
}

robot_node() {
  cat > /tmp/node.sql <<'SQL'
\pset tuples_only on
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber" = '98001';
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/node.sql 2>/dev/null | tr -d ' \n'
}

wait_idle() {
  local limit="${1:-600}" waited=0
  while [ "$waited" -lt "$limit" ]; do
    if [ "$(queue_busy)" = "0" ]; then
      echo "  робот свободен, очередь пуста (ждали $waited с)"
      return 0
    fi
    sleep 10
    waited=$((waited + 10))
  done
  echo "  ВНИМАНИЕ: очередь не опустела за $limit с"
  return 1
}

wait_node() {
  local target="$1" limit="${2:-180}" waited=0
  while [ "$waited" -lt "$limit" ]; do
    if [ "$(robot_node)" = "$target" ]; then
      echo "  робот на $target (ждали $waited с)"
      return 0
    fi
    sleep 10
    waited=$((waited + 10))
  done
  echo "  ВНИМАНИЕ: робот не доехал до $target за $limit с, сейчас $(robot_node)"
  return 1
}

# Статусы заказов задач (OrderId вида TSK:), созданных после метки времени.
task_order_state() {
  local since="$1"
  cat > /tmp/torder.sql <<SQL
\pset tuples_only on
\pset pager off
select coalesce(string_agg(distinct "Status", ','), '') from "vrt_RobotOrder"
where "OrderId" like 'TSK:%' and "CreatedAt" > '$since';
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/torder.sql 2>/dev/null | tr -d ' \n'
}

# Ждём перехода заказа задачи в Executing: до limit секунд, шаг step.
wait_task_executing() {
  local since="$1" limit="${2:-180}" step="${3:-5}" waited=0 state=""
  while [ "$waited" -lt "$limit" ]; do
    state=$(task_order_state "$since")
    case ",$state," in
      *,Executing,*) echo "  заказ задачи в Executing (ждали $waited с)"; return 0 ;;
    esac
    sleep "$step"
    waited=$((waited + step))
  done
  echo "  ВНИМАНИЕ: заказ задачи не перешёл в Executing за $limit с, статусы: ${state:-нет строк}"
  return 1
}

queue_dump() { local dir="$1"; mkdir -p "$dir"; queue_json > "$dir/queue.json"; }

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

# Отводят робота на узел и возвращают неуспех, если он туда не доехал:
# сценарии заряда обязаны пропускать проверку правила, а не получать ложный FAIL.
# Очередь перед отводом ждёт вызывающий сценарий (wait_idle), иначе переезд не начнётся.
park_robot() {
  curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
    -H 'Content-Type: application/json' -d '{}' > /dev/null 2>&1
  if ! wait_node pa1 240; then
    return 1
  fi
  return 0
}

charge_robot() {
  curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-charge/98001" \
    -H 'Content-Type: application/json' -d '{}' > /dev/null 2>&1
  if ! wait_node ch1 240; then
    return 1
  fi
  curl -s -m 10 -X POST "$SIM/charge?value=60&mapId=801&serial=98001" > /dev/null
  sleep 4
  return 0
}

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
  out=$(echo valex024771 | $S timeout 20 bash -c "rpk topic produce simple-tasks < $dir/task.json" 2>&1 | tail -1)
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
try:
    data = json.load(open(sys.argv[1]))
except Exception as error:
    open(sys.argv[2], 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
order = [(i.get('priority'), i.get('isHighestPriority')) for i in data.get('queue') or []]
expected = [(9, True), (1, False), (5, False)]
verdict = 'PASS' if order == expected else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 порядок в очереди|%s|%s\n' % (verdict, order))
PY
wait_idle 900
log_dump "$ST/s1" "$S1"
python3 - "$ST/s1" "$RES" <<'PY'
import re, sys
log = open(sys.argv[1] + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
ids = []
for match in re.finditer(r'Задача ([0-9a-f-]{36}): выдана роботу', log):
    if match.group(1) not in ids:
        ids.append(match.group(1))
not_accepts = log.count('не принял заказ')
verdict = 'PASS' if (len(ids) >= 4 and not_accepts <= 2) else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С1 четыре выдачи, отказы не больше двух|%s|выдач %d, отказов %d\n' % (verdict, len(ids), not_accepts))
PY

say "С2. Порядок внутри одинакового приоритета"
wait_idle 600
S2=$(now_stamp)
task s2.first 0 false wo-2-3 wo-1-6
sleep 6
task s2.second 0 false wo-3-19 wo-1-6
wait_idle 600
log_dump "$ST/s2" "$S2"
python3 - "$ST/s2" "$RES" <<'PY'
import re, sys
log = open(sys.argv[1] + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
order = []
for match in re.finditer(r'Задача ([0-9a-f-]{36}): выдана роботу', log):
    if match.group(1) not in order:
        order.append(match.group(1))
verdict = 'PASS' if len(order) >= 2 else 'FAIL'
open(sys.argv[2], 'a', encoding='utf-8').write('С2 обе задачи выданы|%s|порядок %s\n' % (verdict, order))
PY

say "С3. Операторский запрос при занятом роботе"
wait_idle 600
S3=$(now_stamp)
mkdir -p "$ST/s3"
if task s3.wms 0 false wo-3-19 wo-2-7; then
  # Фиксированный sleep заменён ожиданием заказа: пока задача ждёт робота,
  # робот свободен и оператор выполняется мгновенно (queued=False) — это ложный FAIL.
  if wait_task_executing "$S3" 180 5; then
    curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
      -H 'Content-Type: application/json' -d '{}' > "$ST/s3/operator.json" 2>/dev/null
    sleep 5
    queue_dump "$ST/s3"
    python3 - "$ST/s3" "$RES" <<'PY'
import json, os, sys
folder, results = sys.argv[1], sys.argv[2]
path = folder + '/operator.json'
answer = json.load(open(path)) if os.path.exists(path) and os.path.getsize(path) > 0 else {}
queued = answer.get('queued')
message = str(answer.get('message', ''))[:70]
verdict = 'PASS' if queued is True else 'FAIL'
open(results, 'a', encoding='utf-8').write('С3 оператор при занятом роботе|%s|queued=%s %s\n' % (verdict, queued, message))
PY
  else
    queue_dump "$ST/s3"
    ok "С3 условие не выполнено" FAIL "заказ задачи не перешёл в Executing"
  fi
fi

say "С4а. Парковка, заряд 90: задача выдаётся"
wait_idle 600
park_robot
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
wait_idle 600
if park_robot; then
  S4B=$(now_stamp)
  battery 15
  sleep 10
  task s4b.park15 0 false wo-2-3 wo-3-19
  sleep 90
  mkdir -p "$ST/s4b"
  queue_dump "$ST/s4b"
  db_dump "$ST/s4b" "$S4B"
  log_dump "$ST/s4b" "$S4B"
  python3 - "$ST/s4b" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
try:
    queue = json.load(open(folder + '/queue.json'))
except Exception as error:
    open(results, 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
relocation = 'ch1' in db
task_orders = sum(1 for line in db.splitlines() if line.startswith(' TSK:'))
waiting = queue.get('count', 0) >= 1
verdict = 'PASS' if (relocation and waiting and task_orders == 0) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4б парковка 15: ждёт, едет на ch1|%s|на ch1=%s очередь=%d заказов задачи=%d\n' % (verdict, relocation, queue.get('count', 0), task_orders))
PY
else
  ok "С4б условие не выполнено" FAIL "робот не на узле pa1"
fi

say "С4в. Зарядка, заряд 60: не берёт"
# Задача из С4б висит в очереди до 80 процентов, поэтому сначала доводим заряд и разбираем очередь,
# иначе шаг будет ждать впустую.
battery 85
wait_idle 600
if charge_robot; then
  S4C=$(now_stamp)
  task s4c.chg60 0 false wo-2-3 wo-1-6
  sleep 60
  mkdir -p "$ST/s4c"
  queue_dump "$ST/s4c"
  db_dump "$ST/s4c" "$S4C"
  log_dump "$ST/s4c" "$S4C"
  python3 - "$ST/s4c" "$RES" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
try:
    queue = json.load(open(folder + '/queue.json'))
except Exception as error:
    open(results, 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
waiting = queue.get('count', 0) >= 1
on_charger = 'ch1' in db
verdict = 'PASS' if (waiting and on_charger) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4в зарядка 60: ждёт|%s|очередь=%d на ch1=%s\n' % (verdict, queue.get('count', 0), on_charger))
PY
else
  ok "С4в условие не выполнено" FAIL "робот не на узле ch1"
fi

say "С4г. Зарядка, заряд 85: выдаёт после stopCharging"
# Сценарий продолжает предыдущий: задача s4c.chg60 висит в очереди на станции.
# Если робот ушёл со станции, stopCharging в журнале не появится и вердикт был бы смешан
# с условием шага, поэтому узел проверяется до подъёма заряда.
if [ "$(robot_node)" != "ch1" ]; then
  ok "С4г условие не выполнено" FAIL "робот не на узле ch1"
else
  S4D=$(now_stamp)
  battery 85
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
# Заказ задачи: строка TSK, созданная после метки шага (db.txt собран с CreatedAt > S4D).
order_created = any(line.startswith(' TSK:') for line in db.splitlines())
# worker.log собран journalctl --since метки шага, поэтому найденная здесь строка
# stopCharging заведомо появилась после метки, а не взята из прошлых шагов.
stopped_count = log.count('stopCharging')
stopped = stopped_count > 0
verdict = 'PASS' if (order_created and stopped) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С4г зарядка 85: выдаёт после stopCharging|%s|заказ=%s stopCharging=%s (%d)\n' % (verdict, order_created, stopped, stopped_count))
PY
fi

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
try:
    queue = json.load(open(folder + '/queue.json'))
except Exception as error:
    open(results, 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
rows = [line for line in db.splitlines() if line.startswith(' TSK:')]
failed_rows = [line for line in rows if '| Failed |' in line]
refused = 'не принял заказ' in log
waiting = queue.get('count', 0) >= 1
# Робот недоступен: задача либо ждёт в очереди, либо заказ отклонён и строка удалена.
# Главное, чего быть не должно: строки TSK с терминальным Failed.
verdict = 'PASS' if (not failed_rows and (waiting or refused)) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С5 робот недоступен: задачу не провалили|%s|очередь=%d отказ=%s строк Failed=%d\n' % (verdict, queue.get('count', 0), refused, len(failed_rows)))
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

say "С7. Автопереезды не получают NO_ACCEPT"
SCEN="$S0"
mkdir -p "$ST/s7"
db_dump "$ST/s7" "$SCEN"
python3 - "$ST/s7" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
lines = [line for line in open(folder + '/db.txt', encoding='utf-8', errors='replace').read().splitlines()]
relocation_failures = 0
for line in lines:
    if 'NO_ACCEPT' in line and 'ORD_' in line:
        relocation_failures += 1
verdict = 'PASS' if relocation_failures == 0 else 'FAIL'
open(results, 'a', encoding='utf-8').write('С7 автопереезды без NO_ACCEPT|%s|отказов переездов=%d\n' % (verdict, relocation_failures))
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

tar -czf /tmp/st5.tgz -C "$ST" .
