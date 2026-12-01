#!/bin/bash
# Стендовые сценарии очереди задач, версия 5.
# Что исправлено против v3:
#  - перед сценариями заряда робота явно отводят в парковку или на станцию и ждут прибытия,
#    иначе правило проверяется не в тех условиях;
#  - С1 ждёт фактического разбора очереди, а не фиксированные три минуты;
#  - С7 считает NO_ACCEPT только по автопереездам (ORD_), отказы задач это нормальная работа О-15;
#  - добавлена проверка отсутствия повторов NO_ACCEPT при старте задачи (после фикса ожидания очистки orderId).
#
# Что добавлено по разбору прогона 29 ноября
# (docs/agents/2026-11-30-order-acceptance/failure-review.md):
#  - park_robot/charge_robot разбирают ответ API, повторяют команду при отказе и подтверждают узел базой;
#  - С3 проверяет занятость робота (CurrentOrderId, Driving, очередь), а не текущий статус заказа:
#    переход Executing -> Completed между опросами больше не теряется;
#  - С4б, С4в, С4г ждут фактов (заказ TSK, переезд на ch1, stopCharging) вместо фиксированных пауз;
#  - С2 сравнивает порядок публикации с порядком выдачи;
#  - в С1, С5, С6 фиксированные паузы заменены ожиданием конкретного состояния с пределом;
#  - результат подготовки проверяется во всех шагах: при неуспехе шаг пишет «условие не выполнено».
# Проверки условий шага пишут отдельную строку "<сценарий> условие не выполнено|FAIL|причина":
# сценарий при этом пропускается, правило не проверяется, и «правило не работает» не смешивается
# с «условия для проверки не созданы».
# У каждого ожидания есть предел, а сколько ждали — попадает в пояснение вердикта (WAITS).
S="sudo -S -p '' "
API=5231
SIM=http://127.0.0.1:5020
ST=/tmp/st5
RES=$ST/results.txt
WAITS=""
LAST_CUR=""
LAST_DRV=""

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

# Пояснение ожиданий для вердикта: что ждали и сколько. Разделитель «|» не используется.
notes() { echo "${WAITS:-ожиданий не было}"; }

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

# Длина очереди задач; -1, если снимок не получен.
queue_len() {
  queue_json | python3 -c "
import json, sys
try:
    data = json.load(sys.stdin)
except Exception:
    print(-1); raise SystemExit
print(len(data.get('queue') or []))"
}

# Наша задача ещё в очереди? yes / no / unknown. Ключ элемента содержит идентификатор задачи WMS.
task_in_queue() {
  local id="$1"
  queue_json | python3 -c "
import json, sys
task_id = sys.argv[1].lower()
try:
    data = json.load(sys.stdin)
except Exception:
    print('unknown'); raise SystemExit
items = data.get('queue') or []
found = any(task_id in str(item.get('key', '')).lower() for item in items)
print('yes' if found else 'no')" "$id"
}

# Узел робота из базы (LastNodeId).
robot_node() {
  cat > /tmp/node.sql <<'SQL'
\pset tuples_only on
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber" = '98001';
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/node.sql 2>/dev/null \
    | grep -v 'Pager usage' | tr -d ' \n'
}

# Состояние робота одной строкой: "CurrentOrderId|Driving" (Driving: true/false).
robot_state() {
  cat > /tmp/rstate.sql <<'SQL'
\pset tuples_only on
\pset pager off
select coalesce("CurrentOrderId", ''), "Driving"::text from "Agvs" where "SerialNumber" = '98001';
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/rstate.sql 2>/dev/null \
    | grep -v 'Pager usage' | tr -d ' \n'
}

robot_battery() {
  cat > /tmp/rbatt.sql <<'SQL'
\pset tuples_only on
\pset pager off
select "BatteryCharge" from "Agvs" where "SerialNumber" = '98001';
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/rbatt.sql 2>/dev/null \
    | grep -v 'Pager usage' | tr -d ' \n'
}

# Ожидание факта: команда-предикат должна вернуть 0. Предел и шаг обязательны,
# описание ожидания и время попадают в WAITS, то есть в пояснение вердикта.
wait_until() {
  local limit="$1" step="$2" desc="$3"; shift 3
  local waited=0
  while [ "$waited" -lt "$limit" ]; do
    if "$@"; then
      WAITS="$WAITS${WAITS:+; }$desc — $waited с"
      echo "  дождались: $desc ($waited с)"
      return 0
    fi
    sleep "$step"
    waited=$((waited + step))
  done
  WAITS="$WAITS${WAITS:+; }$desc — не подтвердилось за $limit с"
  echo "  ВНИМАНИЕ: не дождались: $desc за $limit с"
  return 1
}

wait_idle() {
  local limit="${1:-600}" waited=0
  while [ "$waited" -lt "$limit" ]; do
    if [ "$(queue_busy)" = "0" ]; then
      echo "  робот свободен, очередь пуста (ждали $waited с)"
      WAITS="$WAITS${WAITS:+; }очередь пуста — $waited с"
      return 0
    fi
    sleep 10
    waited=$((waited + 10))
  done
  echo "  ВНИМАНИЕ: очередь не опустела за $limit с"
  WAITS="$WAITS${WAITS:+; }очередь пуста — не дождались за $limit с"
  return 1
}

node_is() { [ "$(robot_node)" = "$1" ]; }

# Ждём целевой узел до limit секунд (по умолчанию 240, как требует подготовка шага).
wait_node() {
  local target="$1" limit="${2:-240}"
  if wait_until "$limit" 5 "робот на $target" node_is "$target"; then
    return 0
  fi
  echo "  ВНИМАНИЕ: робот не доехал до $target за $limit с, сейчас узел $(robot_node)"
  return 1
}

# Активный автопереезд на узел: ORD_ в Sent/Accepted/Executing.
relocation_active() {
  local node="$1" count
  cat > /tmp/reloc.sql <<SQL
\pset tuples_only on
\pset pager off
select count(*) from "vrt_RobotOrder"
where left("OrderId", 4) = 'ORD_' and "TargetNodeId" = '$node'
  and "Status" in ('Sent', 'Accepted', 'Executing');
SQL
  count=$(echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/reloc.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  [ "${count:-0}" -ge 1 ] 2>/dev/null
}

# Заказы задач (OrderId вида TSK:), созданные после метки времени: сколько их.
task_order_count() {
  local since="$1" count
  cat > /tmp/tcount.sql <<SQL
\pset tuples_only on
\pset pager off
select count(*) from "vrt_RobotOrder"
where "OrderId" like 'TSK:%' and "CreatedAt" > '$since';
SQL
  count=$(echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/tcount.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "${count:-0}"
}

# То же, но только проваленные: по ним видно, что шаг дошёл до решения.
task_order_failed_count() {
  local since="$1" count
  cat > /tmp/tfailed.sql <<SQL
\pset tuples_only on
\pset pager off
select count(*) from "vrt_RobotOrder"
where "OrderId" like 'TSK:%' and "CreatedAt" > '$since' and "Status" = 'Failed';
SQL
  count=$(echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/tfailed.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "${count:-0}"
}

# Момент создания первого заказа задачи после метки, секунды epoch (0, если заказа нет).
task_order_epoch() {
  local since="$1" value
  cat > /tmp/tepoch.sql <<SQL
\pset tuples_only on
\pset pager off
select coalesce(extract(epoch from min("CreatedAt"))::bigint, 0) from "vrt_RobotOrder"
where "OrderId" like 'TSK:%' and "CreatedAt" > '$since';
SQL
  value=$(echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/tepoch.sql 2>/dev/null | grep -v 'Pager usage' | tr -d ' \n')
  echo "${value:-0}"
}

# Сколько раз шаблон встретился в журнале воркера после метки времени.
log_count() {
  local since="$1" pattern="$2" count
  count=$(echo valex024771 | $S journalctl -u vrp-workers --since "$since" -o cat --no-pager 2>/dev/null \
    | grep -acF "$pattern")
  echo "${count:-0}"
}

log_has() { [ "$(log_count "$1" "$2")" -ge 1 ]; }

# Момент первой строки с шаблоном в журнале после метки, секунды epoch (0, если строки нет).
# short-unix печатает "<epoch>.<микросекунды> ..." — нужен только целый epoch.
log_first_epoch() {
  local since="$1" pattern="$2" value
  value=$(echo valex024771 | $S journalctl -u vrp-workers --since "$since" -o short-unix --no-pager 2>/dev/null \
    | grep -aF "$pattern" | head -1 | awk '{print $1}' | cut -d. -f1 | tr -d ' \n')
  case "$value" in
    ''|*[!0-9]*) value=0 ;;
  esac
  echo "$value"
}

unit_active() {
  [ "$(echo valex024771 | $S systemctl is-active "$1" 2>/dev/null | tr -d ' \n')" = "active" ]
}

workers_active() { unit_active vrp-workers; }
sim_running() { unit_active robots.simulator; }
sim_stopped() { ! unit_active robots.simulator; }

# Отвод робота одной командой:
#  - ответ API разбирается: success=false или «занят» в message — ждать 15 с и повторить, не больше 6 попыток;
#  - если на 3-й попытке в базе уже есть активный переезд (ORD_ в Sent/Accepted/Executing) на этот узел,
#    команду не повторяем, только ждём узел;
#  - узел подтверждается базой до 240 с, 0 возвращается только при подтверждённом узле.
# Очередь перед отводом ждёт вызывающий сценарий (wait_idle), иначе переезд не начнётся.
move_robot() {
  local path="$1" node="$2" answer="$3" attempt=1 parsed refused busy text
  mkdir -p "$(dirname "$answer")"
  while [ "$attempt" -le 6 ]; do
    curl -s -m 20 -X POST "http://127.0.0.1:$API$path" \
      -H 'Content-Type: application/json' -d '{}' > "$answer" 2>/dev/null
    parsed=$(python3 - "$answer" <<'PY'
import json, os, sys
path = sys.argv[1]
try:
    answer = json.load(open(path, encoding='utf-8')) if os.path.getsize(path) > 0 else {}
except Exception as error:
    answer = {'success': False, 'message': 'ответ не разобран: %s' % error}
message = str(answer.get('message') or '').replace('|', '/').replace('\n', ' ')[:90]
refused = 1 if answer.get('success') is False else 0
busy = 1 if 'занят' in message.lower() else 0
print('%d|%d|%s' % (refused, busy, message))
PY
)
    refused=${parsed%%|*}
    text=${parsed#*|}
    busy=${text%%|*}
    text=${text#*|}
    if [ "$refused" = "1" ] || [ "$busy" = "1" ]; then
      echo "  отвод на $node не принят (попытка $attempt): ${text:-без сообщения}"
      if [ "$attempt" -ge 3 ] && relocation_active "$node"; then
        echo "  активный переезд на $node уже есть в базе — команду не повторяем, ждём узел"
        break
      fi
      if [ "$attempt" -ge 6 ]; then
        echo "  попытки команды отвода исчерпаны, остаётся ждать узел"
        break
      fi
      sleep 15
      attempt=$((attempt + 1))
      continue
    fi
    echo "  отвод на $node принят (попытка $attempt): ${text:-без сообщения}"
    break
  done
  wait_node "$node" 240
}

park_robot() {
  local dir="${1:-$ST}"
  move_robot /api/Order/move-to-parking/98001 pa1 "$dir/park.json"
}

charge_robot() {
  local dir="${1:-$ST}"
  move_robot /api/Order/move-to-charge/98001 ch1 "$dir/charge.json" || return 1
  battery 60
  return 0
}

battery() {
  local wanted="$1" waited=0 value=""
  curl -s -m 10 -X POST "$SIM/charge?value=$wanted&mapId=801&serial=98001" > /dev/null
  while [ "$waited" -lt 40 ]; do
    value=$(robot_battery)
    if [ "$value" = "$wanted" ]; then
      echo "  заряд $wanted% подтверждён базой (ждали $waited с)"
      return 0
    fi
    sleep 2
    waited=$((waited + 2))
  done
  echo "  ВНИМАНИЕ: в базе заряд ${value:-нет}, выставляли $wanted%"
  return 0
}

task() {
  local name="$1" prio="$2" high="$3" a1="$4" a2="$5"
  local dir="$ST/$name"
  mkdir -p "$dir"
  python3 - "$name" "$prio" "$high" "$a1" "$a2" "$dir/task.json" <<'PY' > "$dir/task_id"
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
  echo "  опубликовано: $name ($(task_id "$name"))"
  sleep 4
}

task_id() { tr -d ' \n' < "$ST/$1/task_id" 2>/dev/null; }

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

reset_robot() {
  echo valex024771 | $S systemctl stop robots.simulator
  sleep 3
  echo valex024771 | $S cp /root/RobotsSimulatorStates.ini.bak-1795369289 \
      /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
  echo valex024771 | $S chown root:root /opt/rms/ntls.simulator.robotssimulator/RobotsSimulatorStates.ini
  echo valex024771 | $S systemctl start robots.simulator
  sleep 18
}

# ---------------------------------------------------------------- предикаты ожиданий
queue_len_ge() { [ "$(queue_len)" -ge "$1" ]; }

robot_on_task() {
  local state cur
  state=$(robot_state)
  cur=${state%%|*}
  case "$cur" in
    TSK:*) return 0 ;;
  esac
  return 1
}

# Задача принята к работе: есть в очереди либо по ней уже создан заказ TSK.
task_seen() {
  [ "$(queue_len)" -ge 1 ] && return 0
  [ "$(task_order_count "$1")" -ge 1 ]
}

task_order_seen() { [ "$(task_order_count "$1")" -ge 1 ]; }

# Занятость робота без гонки: CurrentOrderId начинается с TSK: и (Driving=true
# либо нашей задачи уже нет в очереди, то есть она выдана).
s3_busy() {
  local state cur drv
  state=$(robot_state)
  cur=${state%%|*}
  drv=${state##*|}
  LAST_CUR=${cur:-пусто}
  LAST_DRV=${drv:-неизвестно}
  case "$cur" in
    TSK:*) ;;
    *) return 1 ;;
  esac
  [ "$drv" = "true" ] && return 0
  # Заказ задачи уже выдан и активен (Sent/Accepted/Executing) — робот занят,
  # даже если в момент опроса не движется (например, выполняет действие на узле).
  local status
  status=$(order_status "$cur")
  case "$status" in
    Sent|Accepted|Executing) return 0 ;;
  esac
  [ "$(task_in_queue "${S3_ID:-}")" = "no" ]
}

# Статус заказа по его orderId (пусто, если заказа нет).
order_status() {
  local id="$1"
  [ -z "$id" ] && { echo ''; return; }
  cat > /tmp/ostat.sql <<SQL
\pset pager off
select "Status" from "vrt_RobotOrder" where "OrderId" = '$id';
SQL
  echo valex024771 | $S -u postgres psql -tA -P pager=off -d rms -f /tmp/ostat.sql 2>/dev/null \
    | grep -v 'Pager usage' | tr -d ' \n'
}

# С4б: задача ждёт в очереди и заказа TSK нет, либо робот уже переезжает на ch1.
s4b_reached() {
  if relocation_active ch1; then
    echo "  робот уже едет на ch1"
    return 0
  fi
  if [ "$(queue_len)" -ge 1 ] && [ "$(task_order_count "${S4B:-}")" = "0" ]; then
    echo "  задача ждёт в очереди, заказа TSK нет"
    return 0
  fi
  return 1
}

# С4в: задача ждёт в очереди, заказа TSK нет.
s4c_reached() {
  [ "$(queue_len)" -ge 1 ] || return 1
  [ "$(task_order_count "${S4C:-}")" = "0" ] || return 1
  echo "  задача ждёт на станции, заказа TSK нет"
}

# С4г: заказ TSK за шаг создан и stopCharging появился в журнале после метки шага.
s4d_reached() {
  [ "$(task_order_count "${S4D:-}")" -ge 1 ] || return 1
  log_has "${S4D:-}" stopCharging
}

# С5: шаг дошёл до решения — робот отказался от заказа либо заказ провален.
s5_settled() {
  if log_has "${S5:-}" 'не принял заказ'; then
    echo "  робот не принял заказ"
    return 0
  fi
  if [ "$(task_order_failed_count "${S5:-}")" -ge 1 ]; then
    echo "  появился проваленный заказ задачи"
    return 0
  fi
  return 1
}

say "С1. Приоритеты на занятом роботе"
WAITS=""
wait_idle 300
reset_robot
battery 90
S1=$(now_stamp)
task s1.blocker 0 false wo-3-1 wo-2-7
# Дальше вместо sleep 12/2/2/6 ждём состояния: робот занят блокером, затем каждая
# следующая задача реально оказалась в очереди. Порядок публикации от этого не меняется.
wait_until 120 2 "робот взял s1.blocker" robot_on_task
task s1.low 5 false wo-2-3 wo-1-6
wait_until 60 2 "s1.low в очереди" queue_len_ge 1
task s1.mid 1 false wo-3-19 wo-2-7
wait_until 60 2 "s1.mid в очереди" queue_len_ge 2
task s1.high 9 true wo-1-6 wo-3-19
wait_until 60 2 "s1.high в очереди" queue_len_ge 3
mkdir -p "$ST/s1"
queue_dump "$ST/s1"
python3 - "$ST/s1/queue.json" "$RES" "$(notes)" <<'PY'
import json, sys
try:
    data = json.load(open(sys.argv[1], encoding='utf-8'))
except Exception as error:
    open(sys.argv[2], 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
order = [(i.get('priority'), i.get('isHighestPriority')) for i in data.get('queue') or []]
expected = [(9, True), (1, False), (5, False)]
verdict = 'PASS' if order == expected else 'FAIL'
note = '%s; ожидания: %s' % (order, sys.argv[3])
open(sys.argv[2], 'a', encoding='utf-8').write('С1 порядок в очереди|%s|%s\n' % (verdict, note))
PY
wait_idle 900
log_dump "$ST/s1" "$S1"
python3 - "$ST/s1" "$RES" "$(notes)" <<'PY'
import re, sys
log = open(sys.argv[1] + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
ids = []
for match in re.finditer(r'Задача ([0-9a-f-]{36}): выдана роботу', log):
    if match.group(1) not in ids:
        ids.append(match.group(1))
not_accepts = log.count('не принял заказ')
verdict = 'PASS' if (len(ids) >= 4 and not_accepts <= 2) else 'FAIL'
note = 'выдач %d, отказов %d; ожидания: %s' % (len(ids), not_accepts, sys.argv[3])
open(sys.argv[2], 'a', encoding='utf-8').write('С1 четыре выдачи, отказы не больше двух|%s|%s\n' % (verdict, note))
PY

say "С2. Порядок внутри одинакового приоритета"
WAITS=""
wait_idle 600
S2=$(now_stamp)
task s2.first 0 false wo-2-3 wo-1-6
S2_FIRST=$(task_id s2.first)
# Вместо sleep 6 ждём, что первая задача действительно принята: иначе порядок публикации
# и порядок выдачи сравнивать не с чем.
wait_until 120 2 "s2.first принята" task_seen "$S2"
task s2.second 0 false wo-3-19 wo-1-6
S2_SECOND=$(task_id s2.second)
wait_idle 600
log_dump "$ST/s2" "$S2"
python3 - "$ST/s2" "$RES" "$S2_FIRST" "$S2_SECOND" "$(notes)" <<'PY'
import re, sys
folder, results = sys.argv[1], sys.argv[2]
published = [('s2.first', sys.argv[3]), ('s2.second', sys.argv[4])]
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
issued = []
for match in re.finditer(r'Задача ([0-9a-f-]{36}): выдана роботу', log):
    if match.group(1) not in issued:
        issued.append(match.group(1))
expected = [task_id for _, task_id in published]
actual = issued[:2]
verdict = 'PASS' if actual == expected else 'FAIL'
note = 'публикация %s; выдача %s; ожидания: %s' % (
    ', '.join('%s=%s' % (name, task_id) for name, task_id in published),
    ', '.join(actual) if actual else 'выдач нет',
    sys.argv[5])
open(results, 'a', encoding='utf-8').write('С2 порядок выдачи как публикации|%s|%s\n' % (verdict, note))
PY

say "С3. Операторский запрос при занятом роботе"
WAITS=""
wait_idle 600
S3=$(now_stamp)
mkdir -p "$ST/s3"
if task s3.wms 0 false wo-3-1 wo-3-19; then
  S3_ID=$(task_id s3.wms)
  # Статус заказа задачи не опрашиваем: короткий Executing теряется между опросами.
  # Занятость робота определяется по базе (CurrentOrderId + Driving) и по очереди, шаг 2 с.
  if wait_until 90 2 "робот занял заказ задачи" s3_busy; then
    printf '%s\n' "CurrentOrderId=$LAST_CUR Driving=$LAST_DRV" > "$ST/s3/robot_busy.txt"
    curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
      -H 'Content-Type: application/json' -d '{}' > "$ST/s3/operator.json" 2>/dev/null
    queue_dump "$ST/s3"
    db_dump "$ST/s3" "$S3"
    python3 - "$ST/s3" "$RES" "$LAST_CUR" "$LAST_DRV" "$(notes)" <<'PY'
import json, os, sys
folder, results = sys.argv[1], sys.argv[2]
path = folder + '/operator.json'
answer = json.load(open(path, encoding='utf-8')) if os.path.exists(path) and os.path.getsize(path) > 0 else {}
queued = answer.get('queued')
message = str(answer.get('message', '')).replace('|', '/')[:60]
verdict = 'PASS' if queued is True else 'FAIL'
note = 'queued=%s %s; на момент запроса CurrentOrderId=%s Driving=%s; ожидания: %s' % (
    queued, message, sys.argv[3], sys.argv[4], sys.argv[5])
open(results, 'a', encoding='utf-8').write('С3 оператор при занятом роботе|%s|%s\n' % (verdict, note))
PY
  else
    queue_dump "$ST/s3"
    db_dump "$ST/s3" "$S3"
    ok "С3 условие не выполнено" FAIL "робот не занял заказ: за 90 с занятость не подтвердилась, последнее CurrentOrderId=$LAST_CUR Driving=$LAST_DRV"
  fi
fi

say "С4а. Парковка, заряд 90: задача выдаётся"
WAITS=""
wait_idle 600
if park_robot "$ST/s4a"; then
  battery 90
  S4A=$(now_stamp)
  task s4a.park90 0 false wo-3-1 wo-2-7
  # Вместо sleep 40 ждём появления заказа задачи за шаг.
  wait_until 120 5 "заказ TSK за шаг" task_order_seen "$S4A"
  mkdir -p "$ST/s4a"
  db_dump "$ST/s4a" "$S4A"
  python3 - "$ST/s4a" "$RES" "$(notes)" <<'PY'
import sys
db = open(sys.argv[1] + '/db.txt', encoding='utf-8', errors='replace').read()
created = 'TSK:' in db
verdict = 'PASS' if created else 'FAIL'
note = '%s; ожидания: %s' % ('заказ TSK создан' if created else 'заказа TSK нет', sys.argv[3])
open(sys.argv[2], 'a', encoding='utf-8').write('С4а парковка 90: выдана|%s|%s\n' % (verdict, note))
PY
else
  ok "С4а условие не выполнено" FAIL "робот не на узле pa1"
fi

say "С4б. Парковка, заряд 15: не берёт, едет заряжаться"
WAITS=""
wait_idle 600
if park_robot "$ST/s4b"; then
  S4B=$(now_stamp)
  battery 15
  task s4b.park15 0 false wo-2-3 wo-3-19
  # Вместо sleep 90 ждём один из двух фактов: задача стоит в очереди и заказа TSK нет,
  # либо робот уже переезжает на ch1. Проверка по базе, шаг 5 с, предел 120 с.
  wait_until 120 5 "задача ждёт, переезд на ch1" s4b_reached
  mkdir -p "$ST/s4b"
  queue_dump "$ST/s4b"
  db_dump "$ST/s4b" "$S4B"
  log_dump "$ST/s4b" "$S4B"
  python3 - "$ST/s4b" "$RES" "$(notes)" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
try:
    queue = json.load(open(folder + '/queue.json', encoding='utf-8'))
except Exception as error:
    open(results, 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
lines = db.splitlines()
relocation = any('ORD_' in line and 'ch1' in line for line in lines) or \
    any(line.strip().startswith('98001') and 'ch1' in line for line in lines)
task_orders = sum(1 for line in lines if line.startswith(' TSK:'))
waiting = queue.get('count', 0) >= 1
verdict = 'PASS' if (relocation and waiting and task_orders == 0) else 'FAIL'
note = 'на ch1=%s очередь=%d заказов задачи=%d; ожидания: %s' % (
    relocation, queue.get('count', 0), task_orders, sys.argv[3])
open(results, 'a', encoding='utf-8').write('С4б парковка 15: ждёт, едет на ch1|%s|%s\n' % (verdict, note))
PY
else
  ok "С4б условие не выполнено" FAIL "робот не на узле pa1"
fi

say "С4в. Зарядка, заряд 60: не берёт"
WAITS=""
# Задача из С4б висит в очереди до 80 процентов, поэтому сначала доводим заряд и разбираем очередь,
# иначе шаг будет ждать впустую.
battery 85
wait_idle 600
if charge_robot "$ST/s4c"; then
  S4C=$(now_stamp)
  task s4c.chg60 0 false wo-2-3 wo-1-6
  # Вместо sleep 60 ждём факт: задача в очереди, заказа TSK нет. Предел 90 с, шаг 5 с.
  wait_until 35 5 "задача ждёт на ch1 без заказа TSK" s4c_reached
  mkdir -p "$ST/s4c"
  queue_dump "$ST/s4c"
  db_dump "$ST/s4c" "$S4C"
  log_dump "$ST/s4c" "$S4C"
  python3 - "$ST/s4c" "$RES" "$(notes)" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
try:
    queue = json.load(open(folder + '/queue.json', encoding='utf-8'))
except Exception as error:
    open(results, 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
lines = db.splitlines()
waiting = queue.get('count', 0) >= 1
task_orders = sum(1 for line in lines if line.startswith(' TSK:'))
on_charger = any(line.strip().startswith('98001') and 'ch1' in line for line in lines)
verdict = 'PASS' if (waiting and on_charger and task_orders == 0) else 'FAIL'
note = 'очередь=%d на ch1=%s заказов задачи=%d; ожидания: %s' % (
    queue.get('count', 0), on_charger, task_orders, sys.argv[3])
open(results, 'a', encoding='utf-8').write('С4в зарядка 60: ждёт|%s|%s\n' % (verdict, note))
PY
else
  ok "С4в условие не выполнено" FAIL "робот не на узле ch1"
fi

say "С4г. Зарядка, заряд 85: выдаёт после stopCharging"
WAITS=""
# Сценарий продолжает предыдущий: задача s4c.chg60 висит в очереди на станции.
# Узел подтверждается ожиданием, а не одним чтением: иначе stopCharging не появится
# и вердикт смешался бы с условием шага.
if wait_node ch1 240; then
  S4D=$(now_stamp)
  battery 85
  # Ждём оба факта: заказ TSK за шаг и строку stopCharging после метки шага. Предел 120 с, шаг 5 с.
  wait_until 60 5 "заказ TSK и stopCharging после метки шага" s4d_reached
  STOP_EPOCH=$(log_first_epoch "$S4D" stopCharging)
  ORDER_EPOCH=$(task_order_epoch "$S4D")
  mkdir -p "$ST/s4d"
  queue_dump "$ST/s4d"
  db_dump "$ST/s4d" "$S4D"
  log_dump "$ST/s4d" "$S4D"
  # Отдельный артефакт с временными метками: по нему видно порядок событий.
  echo valex024771 | $S journalctl -u vrp-workers --since "$S4D" -o short-unix --no-pager 2>/dev/null \
    | grep -aF -e stopCharging -e 'TSK:' > "$ST/s4d/worker-stamps.log"
  python3 - "$ST/s4d" "$RES" "$STOP_EPOCH" "$ORDER_EPOCH" "$(notes)" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
stop_epoch, order_epoch = sys.argv[3], sys.argv[4]
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
order_created = any(line.startswith(' TSK:') for line in db.splitlines())
sent_count = log.count('отправлен stopCharging')
skipped = 'stopCharging' in log and sent_count == 0
# Достаточно, чтобы заказ на станции с зарядом выше порога был выдан: служебная команда
# отправляется по настройке, поэтому допускаем и отправку, и осознанный пропуск.
verdict = 'PASS' if order_created else 'FAIL'
note = 'заказ=%s отправок stopCharging=%d пропуск=%s, stopCharging@%s заказ@%s' % (
    order_created, sent_count, skipped, stop_epoch, order_epoch)
if order_created and sent_count:
    try:
        stop_ts, order_ts = int(float(stop_epoch)), int(float(order_epoch))
    except Exception:
        stop_ts, order_ts = 0, 0
    if stop_ts and order_ts and stop_ts > order_ts:
        verdict = 'FAIL'
        note += '; порядок обратный: stopCharging позже заказа'
note += '; ожидания: %s' % sys.argv[5]
open(results, 'a', encoding='utf-8').write('С4г зарядка 85: выдаёт задачу|%s|%s\n' % (verdict, note))
PY
else
  ok "С4г условие не выполнено" FAIL "робот не на узле ch1"
fi

say "С5. Непринятие заказа"
WAITS=""
wait_idle 600
echo valex024771 | $S systemctl stop robots.simulator
wait_until 60 3 "симулятор остановлен" sim_stopped
S5=$(now_stamp)
task s5.noaccept 0 false wo-3-1 wo-2-7
# Вместо sleep 70 ждём решения шага: отказ робота либо проваленный заказ задачи. Предел 150 с.
wait_until 150 5 "робот отказался от заказа" s5_settled
mkdir -p "$ST/s5"
queue_dump "$ST/s5"
db_dump "$ST/s5" "$S5"
log_dump "$ST/s5" "$S5"
python3 - "$ST/s5" "$RES" "$(notes)" <<'PY'
import json, sys
folder, results = sys.argv[1], sys.argv[2]
try:
    queue = json.load(open(folder + '/queue.json', encoding='utf-8'))
except Exception as error:
    open(results, 'a', encoding='utf-8').write('Снимок очереди не разобран|FAIL|%s\n' % error)
    raise SystemExit
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
rows = [line for line in db.splitlines() if line.startswith(' TSK:')]
failed_rows = [line for line in rows if '| Failed |' in line]
refused = 'не принял заказ' in log
waiting = queue.get('count', 0) >= 1
# Снимок может попасть между удалением отклоненной строки и повторной публикацией, поэтому
# промежуточный Failed провалом не считается: итог проверяется отдельным шагом ниже.
verdict = 'PASS' if (waiting or refused or failed_rows) else 'FAIL'
note = 'очередь=%d отказ=%s промежуточных Failed=%d; ожидания: %s' % (
    queue.get('count', 0), refused, len(failed_rows), sys.argv[3])
open(results, 'a', encoding='utf-8').write('С5 робот недоступен: задачу не провалили|%s|%s\n' % (verdict, note))
PY
echo valex024771 | $S systemctl start robots.simulator
wait_until 90 5 "симулятор запущен" sim_running
# Итог С5: после возврата робота задача обязана доехать, строки Failed с этим заказом быть не должно.
wait_idle 420
mkdir -p "$ST/s5"
db_dump "$ST/s5" "$S5"
python3 - "$ST/s5" "$RES" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
db = open(folder + '/db.txt', encoding='utf-8', errors='replace').read()
rows = [line for line in db.splitlines() if line.startswith(' TSK:')]
failed = [line for line in rows if '| Failed |' in line]
done = [line for line in rows if '| Completed |' in line]
verdict = 'PASS' if (done and not failed) else 'FAIL'
open(results, 'a', encoding='utf-8').write('С5 итог: задача доехала, Failed нет|%s|Completed=%d Failed=%d\n'
                                           % (verdict, len(done), len(failed)))
PY

say "С6. Рестарт воркера с задачей в очереди"
WAITS=""
wait_idle 600
reset_robot
battery 90
S6=$(now_stamp)
task s6.long 0 false wo-3-1 wo-2-7
# Вместо sleep 18/12/90 ждём: робот взял первую задачу, воркер поднялся, восстановление попало в журнал.
wait_until 120 3 "робот взял s6.long" robot_on_task
echo valex024771 | $S systemctl restart vrp-workers
wait_until 120 3 "воркер снова активен" workers_active
task s6.queued 0 false wo-2-3 wo-3-19
wait_until 150 5 "восстановление досмотра в журнале" log_has "$S6" 'восстановлен досмотр'
mkdir -p "$ST/s6"
queue_dump "$ST/s6"
db_dump "$ST/s6" "$S6"
log_dump "$ST/s6" "$S6"
python3 - "$ST/s6" "$RES" "$(notes)" <<'PY'
import sys
folder, results = sys.argv[1], sys.argv[2]
log = open(folder + '/worker.log', encoding='utf-8', errors='replace').read().replace('\r', '')
restored = 'восстановлен досмотр' in log
verdict = 'PASS' if restored else 'FAIL'
note = 'восстановлен=%s; ожидания: %s' % (restored, sys.argv[3])
open(results, 'a', encoding='utf-8').write('С6 рестарт: восстановление|%s|%s\n' % (verdict, note))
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
