#!/bin/bash
# Точечная проверка правки: задача WMS, затем сразу переезд в парковку.
# Ждём, что переезд не отклоняется, робот доезжает до pa1, новых NO_ACCEPT нет.
S="sudo -S -p '' "
API=5231
OUT=/tmp/fix3
mkdir -p "$OUT"
: > "$OUT/timeline.txt"
log() { echo "$(date '+%H:%M:%S') $*" | tee -a "$OUT/timeline.txt"; }
S0=$(date '+%Y-%m-%d %H:%M:%S')

queue_busy() {
  curl -s -m 5 "http://127.0.0.1:$API/api/tasks/queue" 2>/dev/null | python3 -c "
import json, sys
try: d = json.load(sys.stdin)
except Exception: print(1); raise SystemExit
print(d.get('count', 0) + len(d.get('robots') or []))"
}

robot_node() {
  cat > /tmp/n.sql <<'SQL'
\pset tuples_only on
\pset pager off
select "LastNodeId" from "Agvs" where "SerialNumber"='98001';
SQL
  echo valex024771 | $S -u postgres psql -d rms -f /tmp/n.sql 2>/dev/null | tr -d ' \n'
}

log "старт, очередь $(queue_busy), робот $(robot_node)"

# 1. Задача WMS
python3 - "$OUT/task.json" <<'PY'
import json, sys, uuid, datetime
now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
payload = {"taskId": str(uuid.uuid4()), "name": "fix3", "isTemplate": False,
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
log "публикую задачу"
echo valex024771 | $S timeout 20 bash -c "rpk topic produce simple-tasks < $OUT/task.json" | tail -1 | tee -a "$OUT/timeline.txt"

for i in $(seq 1 40); do
  [ "$(queue_busy)" = "0" ] && break
  sleep 10
done
log "задача разобрана, робот $(robot_node), очередь $(queue_busy)"

# 2. Сразу переезд в парковку
log "запрашиваю парковку"
curl -s -m 20 -X POST "http://127.0.0.1:$API/api/Order/move-to-parking/98001" \
  -H 'Content-Type: application/json' -d '{}' | tee -a "$OUT/timeline.txt"
echo | tee -a "$OUT/timeline.txt"

# 3. Ждём прибытия
for i in $(seq 1 30); do
  node=$(robot_node)
  log "узел: $node"
  [ "$node" = "pa1" ] && break
  sleep 10
done

log "итог: робот $(robot_node), очередь $(queue_busy)"

cat > "$OUT/orders.sql" <<SQL
\pset pager off
select "OrderId","Status","TargetNodeId","FailureReason","CreatedAt","CompletedAt"
from "vrt_RobotOrder" where "CreatedAt" > '$S0' order by "CreatedAt";
select count(*) as no_accept from "vrt_RobotOrder"
where "FailureReason"='NO_ACCEPT' and "CreatedAt" > '$S0';
SQL
echo valex024771 | $S -u postgres psql -d rms -f "$OUT/orders.sql" | tee -a "$OUT/timeline.txt"

echo valex024771 | $S journalctl -u vrp-workers --since "$S0" -o cat --no-pager 2>/dev/null \
  | grep -aE 'не принял|NO_ACCEPT|ORD_|занят|ожидание занятости|not FINISHED' | grep -av SELECT > "$OUT/worker.log"
wc -l < "$OUT/worker.log" | tee -a "$OUT/timeline.txt"
tar -czf /tmp/fix3.tgz -C "$OUT" .
log "готово"
